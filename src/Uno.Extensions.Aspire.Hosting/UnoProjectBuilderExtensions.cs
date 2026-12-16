using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting;

/// <summary>
/// Extensions that add an Uno Platform app and its heads to an Aspire application model.
/// </summary>
#pragma warning disable ASPIREINTERACTION001 // Mobile pre-start callbacks use Aspire’s experimental dashboard interaction service.
[Experimental(UnoAppDiagnostics.ExperimentalId)]
public static class UnoProjectBuilderExtensions
{
	// Deploys to the running emulator, not to a connected device.
	private const string EmulatorTargetArgument = "-p:AdbTarget=-e";

	// The simulator dotnet run deploys to, as its --device option sets it, which older SDKs do not have.
	// Device is read by the iOS SDK 26.2 and later, _DeviceName by every one.
	private const string DevicePropertyPrefix = "-p:Device=";
	private const string DeviceNamePropertyPrefix = "-p:_DeviceName=:v2:udid=";

	// With no output path and no terminal, mlaunch reads the app through simctl launch --console, whose FIFO froze the app
	// on a log entry over 8 KB; with one, it relays a pty. Only the internal names: newer SDKs copy a StandardOutputPath or
	// StandardErrorPath the app or AppHost sets over them, and a later -p: wins. See spec 027, iOS simulator.
	private static readonly string[] AppOutputArguments =
		["-p:_MlaunchStandardOutputPath=/dev/stdout", "-p:_MlaunchStandardErrorPath=/dev/stderr"];

	/// <summary>
	/// Adds the project of an Uno Platform app. It starts nothing until a head is added, for example with <see cref="AddDesktop"/>.
	/// </summary>
	/// <remarks>
	/// The project is not a resource of the model: references, waits and environment are set on its heads.
	/// </remarks>
	/// <param name="builder">The application builder.</param>
	/// <param name="name">The name of the resource.</param>
	/// <param name="projectPath">The path of the app's project file, relative to the AppHost folder or absolute.</param>
	/// <returns>A builder for the project.</returns>
	[Experimental(UnoAppDiagnostics.ExperimentalId)]
	public static IResourceBuilder<UnoProjectResource> AddUnoProject(
		this IDistributedApplicationBuilder builder,
		[ResourceName] string name,
		string projectPath)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentException.ThrowIfNullOrEmpty(name);
		ArgumentException.ThrowIfNullOrEmpty(projectPath);

		var fullPath = Path.GetFullPath(projectPath, builder.AppHostDirectory);
		IReadOnlyList<string> targetFrameworks = [];
		// Heads are left out of a publish, which may run where the app is not checked out.
		if (builder.ExecutionContext.IsRunMode)
		{
			if (!File.Exists(fullPath))
			{
				throw new DistributedApplicationException($"The project file of the Uno app '{name}' was not found at '{fullPath}'.");
			}

			targetFrameworks = ProjectTargetFrameworks.Read(fullPath);
		}

		var project = new UnoProjectResource(name, fullPath, targetFrameworks);
		if (builder.ExecutionContext.IsRunMode)
		{
			project.DevServer = UnoDevServer.GetOrAdd(builder, project);
		}

		// Not added to the model: the app runs nothing, only its heads appear in the dashboard.
		return builder.CreateResourceBuilder(project);
	}

	/// <summary>
	/// Adds the desktop head of the app. It starts with the AppHost.
	/// </summary>
	/// <remarks>
	/// The target framework is the project's <c>-desktop</c> one, or the AppHost's .NET version when the project computes
	/// its target frameworks from properties. Use <see cref="WithTargetFramework"/> to choose another one.
	/// </remarks>
	/// <param name="builder">The app builder.</param>
	/// <param name="name">The name of the head, <c>&lt;app&gt;-desktop</c> when omitted.</param>
	/// <returns>A builder for the head.</returns>
	[Experimental(UnoAppDiagnostics.ExperimentalId)]
	public static IResourceBuilder<UnoDesktopResource> AddDesktop(
		this IResourceBuilder<UnoProjectResource> builder,
		[ResourceName] string? name = null)
	{
		ArgumentNullException.ThrowIfNull(builder);

		var head = new UnoDesktopResource(name ?? $"{builder.Resource.Name}-desktop", builder.Resource);

		return builder.ApplicationBuilder.AddHead(head)
			.WithArgs(context => AddRunArguments(head, context.Args))
			.WithOtlpExporter();
	}

	/// <summary>
	/// Adds the WebAssembly head of the app. It is started from the dashboard, not with the AppHost.
	/// </summary>
	/// <remarks>
	/// A browser has no process environment, so the head's environment variables, the addresses of referenced services among
	/// them, are written into every Debug build of the app, where anyone who loads the page can read them. The app reads them
	/// through the build logic of the Uno.Extensions.Aspire package, which it has to reference. The app is served on the endpoint <see cref="UnoWebAssemblyResource.EndpointName"/>, and the API has to
	/// allow that origin in its CORS policy.
	/// </remarks>
	/// <param name="builder">The app builder.</param>
	/// <param name="name">The name of the head, <c>&lt;app&gt;-wasm</c> when omitted.</param>
	/// <returns>A builder for the head.</returns>
	[Experimental(UnoAppDiagnostics.ExperimentalId)]
	public static IResourceBuilder<UnoWebAssemblyResource> AddWebAssembly(
		this IResourceBuilder<UnoProjectResource> builder,
		[ResourceName] string? name = null)
	{
		ArgumentNullException.ThrowIfNull(builder);

		var head = new UnoWebAssemblyResource(name ?? $"{builder.Resource.Name}-wasm", builder.Resource);

		return builder.ApplicationBuilder.AddHead(head, BakedEnvironment.ForWebAssembly)
			.WithArgs(context => AddRunArguments(head, context.Args))
			.WithHttpEndpoint(name: UnoWebAssemblyResource.EndpointName)
			.WithEnvironment(context => context.EnvironmentVariables[BakedEnvironment.ServerUrlsVariable] =
				ReferenceExpression.Create($"http://localhost:{head.GetEndpoint(UnoWebAssemblyResource.EndpointName).Property(EndpointProperty.TargetPort)}"))
			// Healthy once the app is served.
			.WithHttpHealthCheck("/", endpointName: UnoWebAssemblyResource.EndpointName)
			// Started by hand, so a run does not build every head.
			.WithExplicitStart();
	}

	/// <summary>
	/// Adds the Android head of the app, deployed to the running emulator. It is started from the dashboard, not with the AppHost.
	/// </summary>
	/// <remarks>
	/// An Android app does not inherit the environment of <c>dotnet run</c>, so the head's environment variables are written
	/// into the app when it is built, as for <see cref="AddWebAssembly"/>. Local services are called through the Uno dev server. The emulator needs neither a cleartext policy nor trust
	/// in the host's development certificate. Endpoints outside the host's loopback are called directly.
	/// Select an Android Virtual Device at Start, or pin a running emulator serial with WithDevice.
	/// </remarks>
	/// <param name="builder">The app builder.</param>
	/// <param name="name">The name of the head, <c>&lt;app&gt;-android</c> when omitted.</param>
	/// <returns>A builder for the head.</returns>
	[Experimental(UnoAppDiagnostics.ExperimentalId)]
	public static IResourceBuilder<UnoAndroidEmulatorResource> AddAndroidEmulator(
		this IResourceBuilder<UnoProjectResource> builder,
		[ResourceName] string? name = null)
	{
		ArgumentNullException.ThrowIfNull(builder);

		var head = new UnoAndroidEmulatorResource(name ?? $"{builder.Resource.Name}-android", builder.Resource);

		return builder.ApplicationBuilder.AddHead(head, BakedEnvironment.ForAndroid, SelectEmulatorAsync)
			.WithArgs(context =>
			{
				AddRunArguments(head, context.Args);
				if ((head.SelectedDevice ?? head.Device) is { } serial)
				{
					context.Args.Add($"{DevicePropertyPrefix}{serial}");
					context.Args.Add($"-p:AdbTarget=-s {serial}");
				}
				else
				{
					context.Args.Add(EmulatorTargetArgument);
				}
			})
			// Selection happens at Start, not while constructing the AppHost.
			.WithExplicitStart();
	}

	/// <summary>Adds a dashboard-started Android head for a physical device. Local services use the Uno dev server.</summary>
	/// <param name="builder">The app builder.</param>
	/// <param name="name">The resource name, or <c>&lt;app&gt;-android-device</c> by default.</param>
	/// <param name="deviceId">An adb serial, including a paired wireless device, or <c>null</c> to select from authorized USB phones at Start.</param>
	/// <returns>A builder for the device head.</returns>
	[Experimental(UnoAppDiagnostics.ExperimentalId)]
	public static IResourceBuilder<UnoAndroidDeviceResource> AddAndroidDevice(
		this IResourceBuilder<UnoProjectResource> builder, [ResourceName] string? name = null, string? deviceId = null)
	{
		ArgumentNullException.ThrowIfNull(builder);
		if (deviceId is not null && !PhysicalDeviceId.IsAndroid(deviceId))
		{
			throw new ArgumentException("Use a physical device serial from adb devices.", nameof(deviceId));
		}

		var head = new UnoAndroidDeviceResource(name ?? $"{builder.Resource.Name}-android-device", builder.Resource, deviceId);
		return builder.ApplicationBuilder.AddHead(head, BakedEnvironment.ForAndroid, SelectPhysicalDeviceAsync)
			.WithArgs(context =>
			{
				AddDeviceRunArguments(head, context.Args);
				if (head.SelectedDevice is { } serial)
				{
					context.Args.Add($"{DevicePropertyPrefix}{serial}");
					context.Args.Add($"-p:AdbTarget=-s {serial}");
				}
				else
				{
					context.Args.Add("-p:AdbTarget=-d");
				}
			})
			.WithExplicitStart();
	}

	/// <summary>Adds a dashboard-started iOS head for a physical device paired with the AppHost's Mac.</summary>
	/// <param name="builder">The app builder.</param>
	/// <param name="name">The resource name, or <c>&lt;app&gt;-ios-device</c> by default.</param>
	/// <param name="deviceId">A hardware UDID from Xcode, or <c>null</c> to select from available physical iOS devices at Start.</param>
	/// <returns>A builder for the device head.</returns>
	[Experimental(UnoAppDiagnostics.ExperimentalId)]
	public static IResourceBuilder<UnoiOSDeviceResource> AddiOSDevice(
		this IResourceBuilder<UnoProjectResource> builder, [ResourceName] string? name = null, string? deviceId = null)
	{
		ArgumentNullException.ThrowIfNull(builder);
		if (deviceId is not null && !PhysicalDeviceId.IsIOS(deviceId))
		{
			throw new ArgumentException("Use a physical iOS hardware UDID from Xcode.", nameof(deviceId));
		}

		var head = new UnoiOSDeviceResource(name ?? $"{builder.Resource.Name}-ios-device", builder.Resource, deviceId);
		return builder.ApplicationBuilder.AddHead(head, BakedEnvironment.ForIOSDevice, SelectPhysicalDeviceAsync)
			.WithArgs(context =>
			{
				AddDeviceRunArguments(head, context.Args);
				context.Args.Add("-r");
				context.Args.Add("ios-arm64");
				if (head.SelectedDevice is { } udid)
				{
					context.Args.Add($"{DevicePropertyPrefix}{udid}");
					context.Args.Add($"-p:_DeviceName={udid}");
				}
			})
			.WithExplicitStart();
	}

	private static Task<string> SelectEmulatorAsync(UnoAndroidEmulatorResource head, IInteractionService interactions, CancellationToken cancellationToken) =>
		head.Device is { } pin ? Task.FromResult(pin) : AndroidEmulators.SelectAsync(interactions, cancellationToken);

	private static Task<string> SelectPhysicalDeviceAsync(UnoDeviceResource head, IInteractionService interactions, CancellationToken cancellationToken)
	{
		if (head.IsIOS && !OperatingSystem.IsMacOS())
		{
			throw new DistributedApplicationException($"'{head.Name}' needs a macOS AppHost with Xcode to deploy to an iOS device.");
		}

		return head.SelectDeviceAsync((ios, ct) => PhysicalDeviceSelector.SelectAsync(ios, interactions, ct), cancellationToken);
	}

	private static void AddDeviceRunArguments(UnoDeviceResource head, IList<object> args)
	{
		AddRunArguments(head, args);
		args.Add("--artifacts-path");
		args.Add(head.ArtifactsPath);
		args.Add($"-p:UnoAspireDeviceSession={head.TelemetryRelayId}");
	}

	/// <summary>
	/// Adds the iOS head of the app, run on a simulator. It is started from the dashboard, not with the AppHost.
	/// </summary>
	/// <remarks>
	/// The AppHost has to run on macOS, with Xcode. An iOS app does not inherit the environment of <c>dotnet run</c>, so the
	/// head's environment variables are written into the app when it is built, as for <see cref="AddWebAssembly"/>. The
	/// simulator shares the host's loopback, so an address there is kept, but only over <c>http</c>, since the simulator
	/// does not trust the development certificate. Choose an available iOS simulator at Start, or pin a name or UDID with WithDevice.
	/// </remarks>
	/// <param name="builder">The app builder.</param>
	/// <param name="name">The name of the head, <c>&lt;app&gt;-ios</c> when omitted.</param>
	/// <returns>A builder for the head.</returns>
	[Experimental(UnoAppDiagnostics.ExperimentalId)]
	public static IResourceBuilder<UnoiOSSimulatorResource> AddiOSSimulator(
		this IResourceBuilder<UnoProjectResource> builder,
		[ResourceName] string? name = null)
	{
		ArgumentNullException.ThrowIfNull(builder);

		var head = new UnoiOSSimulatorResource(name ?? $"{builder.Resource.Name}-ios", builder.Resource);

		if (builder.ApplicationBuilder.ExecutionContext.IsRunMode)
		{
			CloseTheAppWithTheAppHost(builder.ApplicationBuilder, head);
		}

		return builder.ApplicationBuilder.AddHead(head, BakedEnvironment.ForIOSSimulator, SelectSimulatorAsync, RecordTheAppAsync)
			.WithArgs(context =>
			{
				AddRunArguments(head, context.Args);
				// Without it, dotnet run lists every simulator installed and, with no terminal to ask in, stops.
				if (head.SelectedDevice is { } udid)
				{
					context.Args.Add($"{DevicePropertyPrefix}{udid}");
					context.Args.Add($"{DeviceNamePropertyPrefix}{udid}");
				}

				foreach (var argument in AppOutputArguments)
				{
					context.Args.Add(argument);
				}
			})
			.OnResourceStopped((head, @event, cancellationToken) =>
				IOSSimulators.TerminateAsync(head, @event.Services.GetRequiredService<ResourceLoggerService>().GetLogger(head), cancellationToken))
			// Started by hand so selection does not block AppHost startup.
			.WithExplicitStart();
	}

	// The AppHost can exit before the head's stop is reported.
	private static void CloseTheAppWithTheAppHost(IDistributedApplicationBuilder builder, UnoiOSSimulatorResource head) =>
		builder.Eventing.Subscribe<BeforeStartEvent>((@event, _) =>
		{
			// The AppHost's own log: at stop, the dashboard that shows a head's log is going away.
			var logger = @event.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(UnoProjectBuilderExtensions));
			@event.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(() =>
			{
				try
				{
					// A sync bridge: the stopping callbacks run synchronously, and TerminateAsync ends within its own timeout.
					IOSSimulators.TerminateAsync(head, logger, CancellationToken.None).GetAwaiter().GetResult();
				}
				catch (Exception exception)
				{
					// The AppHost's stop goes on: the app is only left running.
					logger.LogWarning(exception, "The app of '{Head}' could not be closed on its simulator.", head.Name);
				}
			});
			return Task.CompletedTask;
		});

	/// <summary>Skips the target picker and runs the Android head on an already running emulator.</summary>
	/// <param name="builder">The emulator head builder.</param>
	/// <param name="device">An adb emulator serial, for example <c>emulator-5554</c>.</param>
	/// <returns>The same head builder.</returns>
	[Experimental(UnoAppDiagnostics.ExperimentalId)]
	public static IResourceBuilder<UnoAndroidEmulatorResource> WithDevice(this IResourceBuilder<UnoAndroidEmulatorResource> builder, string device)
	{
		ArgumentNullException.ThrowIfNull(builder);
		const string prefix = "emulator-";
		if (device is null || !device.StartsWith(prefix, StringComparison.Ordinal) || !ushort.TryParse(device.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var port) || port == 0)
		{
			throw new ArgumentException("Specify a running adb emulator serial, such as emulator-5554.", nameof(device));
		}

		builder.Resource.Device = device;
		return builder;
	}

	/// <summary>
	/// Runs the head on the simulator with this name or UDID, as <c>xcrun simctl list devices</c> shows them, instead of
	/// choosing at Start. A name, such as <c>iPhone 17</c>, works on every Mac; a UDID only on the Mac that created the simulator.
	/// </summary>
	/// <param name="builder">The head builder.</param>
	/// <param name="device">The name or UDID of the simulator. The head's start fails when no simulator of this Mac has it.</param>
	/// <returns>The same head builder.</returns>
	[Experimental(UnoAppDiagnostics.ExperimentalId)]
	public static IResourceBuilder<UnoiOSSimulatorResource> WithDevice(this IResourceBuilder<UnoiOSSimulatorResource> builder, string device)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentException.ThrowIfNullOrWhiteSpace(device);

		builder.Resource.Device = device;
		return builder;
	}

	/// <summary>
	/// Sets the target framework the head is built and run for.
	/// </summary>
	/// <param name="builder">The head builder.</param>
	/// <param name="targetFramework">The target framework, for example <c>net10.0-desktop</c>.</param>
	/// <returns>The same head builder.</returns>
	[Experimental(UnoAppDiagnostics.ExperimentalId)]
	public static IResourceBuilder<T> WithTargetFramework<T>(this IResourceBuilder<T> builder, string targetFramework)
		where T : UnoHeadResource
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentException.ThrowIfNullOrEmpty(targetFramework);

		builder.Resource.TargetFramework = targetFramework;
		return builder;
	}

	/// <summary>
	/// Runs the desktop head with a launch profile of the app. Environment variables of the profile override the ones Aspire injects.
	/// </summary>
	/// <remarks>
	/// Not offered for the WebAssembly head: a profile's application URL overrides the address the AppHost serves it on.
	/// </remarks>
	/// <param name="builder">The head builder.</param>
	/// <param name="profileName">The name of the launch profile.</param>
	/// <returns>The same head builder.</returns>
	[Experimental(UnoAppDiagnostics.ExperimentalId)]
	public static IResourceBuilder<UnoDesktopResource> WithLaunchProfile(this IResourceBuilder<UnoDesktopResource> builder, string profileName)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentException.ThrowIfNullOrEmpty(profileName);

		builder.Resource.LaunchProfile = profileName;
		return builder;
	}

	/// <param name="builder">The application builder.</param>
	/// <param name="head">The head to add.</param>
	/// <param name="clientEnvironment">
	/// For a head without a process environment, what of its environment is written into the app before it is built.
	/// </param>
	/// <param name="selectTarget">Selects the mobile deployment target before Start or Restart is committed.</param>
	/// <param name="afterBuild">What the head does once it is built, with the options of its build, before it runs.</param>
	private static IResourceBuilder<T> AddHead<T>(
		this IDistributedApplicationBuilder builder,
		T head,
		Func<BakePlan, BakePlan>? clientEnvironment = null,
		Func<T, IInteractionService, CancellationToken, Task<string>>? selectTarget = null,
		Func<T, IReadOnlyList<string>, ILogger, CancellationToken, Task>? afterBuild = null)
		where T : UnoHeadResource
	{
		var resource = builder.AddResource(head)
			// dotnet run without a launch profile does not set it, and Hot Reload needs it.
			.WithEnvironment(BakedEnvironment.ModifiableAssembliesVariable, "debug")
			// As Aspire does for its projects; the app exports telemetry only in Development.
			.WithEnvironment(BakedEnvironment.EnvironmentVariable, "Development")
			.ExcludeFromManifest();

		if (!builder.ExecutionContext.IsRunMode)
		{
			return resource;
		}

		if (clientEnvironment is not null)
		{
			ClientEnvironment.RemoveOutsideTheRun(builder, head);
		}

		// The dev server relays the telemetry of a head whose environment is written into the app: a browser or an emulator
		// cannot reach the dashboard. A desktop app exports to it directly.
		TelemetryProbeResource? telemetryProbe = null;
		if (head.Project.DevServer is not null && clientEnvironment is not null)
		{
			telemetryProbe = TelemetryRelay.CreateProbe(builder, head);
			TelemetryRelay.RemoveOutsideTheRun(builder, head);
		}

		MobileTargetCommand? selection = null;
		if (selectTarget is not null)
		{
			selection = new((services, ct) => selectTarget(head, services.GetRequiredService<IInteractionService>(), ct));
			// Aspire has added the standard executable commands by the time it initializes this resource.
			resource.OnInitializeResource((head, _, _) =>
			{
				selection.Attach(head);
				return Task.CompletedTask;
			});
		}

		resource.OnBeforeResourceStarted(async (head, @event, cancellationToken) =>
		{
			var logger = @event.Services.GetRequiredService<ResourceLoggerService>().GetLogger(head);
			var executionContext = @event.Services.GetRequiredService<DistributedApplicationExecutionContext>();
			var notifications = @event.Services.GetRequiredService<ResourceNotificationService>();
			if (selection is not null)
			{
				await head.ResolveTargetAsync(ct => selection.TargetForStartAsync(@event.Services, ct), cancellationToken).ConfigureAwait(false);
				// Hardware serials and UDIDs identify a person's device: name only emulators and simulators.
				if (head is UnoDeviceResource)
				{
					logger.LogInformation("Deploying to the selected physical device.");
				}
				else
				{
					logger.LogInformation("Deploying to {Target}.", head.SelectedDevice);
				}
			}

			// Before the dev server restores the app and before the build: Aspire's own wait runs after this, and its build
			// of a dependency can share a project with the app.
			await WaitForDependenciesAsync(head, notifications, cancellationToken).ConfigureAwait(false);

			if (head.Project.DevServer is { } devServer)
			{
				UnoDevServer.EnsureStarted(devServer, @event.Services);
			}

			var relaysTelemetry = telemetryProbe is not null
				&& await TelemetryRelay.WriteAsync(head, telemetryProbe, executionContext, logger, cancellationToken).ConfigureAwait(false);

			// Written right before the build, under its lock: the head runs with --no-build.
			Action? writeClientEnvironment = null;
			if (clientEnvironment is not null)
			{
				IReadOnlyCollection<KeyValuePair<string, string>> telemetryVariables = !relaysTelemetry
					? []
					: [.. TelemetryRelay.ClientVariables(head, await TelemetryRelay.ResourceIdAsync(head, notifications, cancellationToken).ConfigureAwait(false))];
				var resolved = await ClientEnvironment.ResolveAsync(head, clientEnvironment, telemetryVariables, executionContext, logger, cancellationToken).ConfigureAwait(false);
				writeClientEnvironment = () => ClientEnvironment.Write(head, resolved, logger);
			}

			var buildArguments = await HeadBuild.RunAsync(head, notifications, executionContext, logger, writeClientEnvironment, cancellationToken).ConfigureAwait(false);
			if (afterBuild is not null)
			{
				await afterBuild(head, buildArguments, logger, cancellationToken).ConfigureAwait(false);
			}

			if (clientEnvironment is not null)
			{
				ClientEnvironment.WarnIfTheAppDoesNotReadIt(logger, head);
			}
		});

		return resource;
	}

	// As Aspire's own wait does: it ends when the dependencies are ready, or when the Start command takes the head out of
	// Waiting.
	private static async Task WaitForDependenciesAsync(UnoHeadResource head, ResourceNotificationService notifications, CancellationToken cancellationToken)
	{
		if (!head.TryGetAnnotationsOfType<WaitAnnotation>(out _))
		{
			return;
		}

		using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		var wasWaiting = false;
		// Watched from before the wait, which can end without yielding.
		var leftWaiting = notifications.WaitForResourceAsync(
			head.Name,
			update =>
			{
				if (update.Snapshot.State?.Text == KnownResourceStates.Waiting)
				{
					wasWaiting = true;
					return false;
				}

				return wasWaiting;
			},
			stop.Token);
		try
		{
			var ready = notifications.WaitForDependenciesAsync(head, stop.Token);
			await (await Task.WhenAny(ready, leftWaiting).ConfigureAwait(false)).ConfigureAwait(false);
		}
		finally
		{
			await stop.CancelAsync().ConfigureAwait(false);
		}
	}

	private static Task<string> SelectSimulatorAsync(UnoiOSSimulatorResource head, IInteractionService interactions, CancellationToken cancellationToken)
	{
		IOSSimulators.EnsureHost(head.Name);
		return IOSSimulators.SelectAsync(head.Name, head.Device, interactions, cancellationToken);
	}

	// What closes the app when the head or the AppHost stops: the run that follows launches it there.
	private static async Task RecordTheAppAsync(UnoiOSSimulatorResource head, IReadOnlyList<string> buildArguments, ILogger logger, CancellationToken cancellationToken)
	{
		if (head.SelectedDevice is { } udid
			&& await IOSSimulators.ApplicationIdAsync(head, buildArguments, logger, cancellationToken).ConfigureAwait(false) is { } bundleIdentifier)
		{
			head.SetLaunchedApp(new(udid, bundleIdentifier));
		}
	}

	private static void AddRunArguments(UnoHeadResource head, IList<object> args)
	{
		args.Add("run");
		args.Add("--project");
		args.Add(head.Project.ProjectPath);
		args.Add("-f");
		args.Add(head.TargetFramework);
		// Built just before, under the app's build lock.
		args.Add("--no-build");

		// The deploy of an Android head compiles the app again: without the port, it would connect to no dev server.
		if (head.Project.DevServer?.Port is { IsCompletedSuccessfully: true, Result: { } port })
		{
			args.Add($"-p:{UnoDevServer.PortProperty}={port.ToString(CultureInfo.InvariantCulture)}");
		}

		if (head.LaunchProfile is null)
		{
			args.Add("--no-launch-profile");
			return;
		}

		args.Add("--launch-profile");
		args.Add(head.LaunchProfile);
	}
}
#pragma warning restore ASPIREINTERACTION001
