using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting;

/// <summary>
/// Extensions that add an Uno Platform app and its heads to an Aspire application model.
/// </summary>
[Experimental(UnoAppDiagnostics.ExperimentalId)]
public static class UnoProjectBuilderExtensions
{
	// Deploys to the running emulator, not to a connected device.
	private const string EmulatorTargetArgument = "-p:AdbTarget=-e";

	// The simulator dotnet run deploys to, as its --device option sets it, which older SDKs do not have.
	private const string DevicePropertyPrefix = "-p:Device=";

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
	/// A browser has no process environment, so the addresses of referenced services are written into the app
	/// when it is built. Nothing else is: use <see cref="WithClientEnvironment(IResourceBuilder{UnoWebAssemblyResource}, string)"/>
	/// to add a variable by name. The app reads them through the build logic of the Uno.Extensions.Aspire package, which it has
	/// to reference. The app is served on the endpoint <see cref="UnoWebAssemblyResource.EndpointName"/>, and the API has to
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
	/// An Android app does not inherit the environment of <c>dotnet run</c>, so the addresses of referenced services are written
	/// into the app when it is built, as for <see cref="AddWebAssembly"/>. A service address on the host's loopback is written with
	/// <c>10.0.2.2</c>, the emulator's address for the host machine, and only over <c>http</c>. The app has to allow cleartext
	/// traffic to that address. With the AppHost setting <c>Uno:DevServer:RelayServices</c> set to <c>true</c>, the app calls
	/// those services through its dev server connection instead, over <c>https</c> when they have it.
	/// Exactly one emulator has to be running; booting it is not part of the head.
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

		return builder.ApplicationBuilder.AddHead(head, BakedEnvironment.ForAndroidEmulator, cannotReachTheHost: true)
			.WithArgs(context =>
			{
				AddRunArguments(head, context.Args);
				context.Args.Add(EmulatorTargetArgument);
			})
			// Started by hand: it needs a running emulator.
			.WithExplicitStart();
	}

	/// <summary>
	/// Adds the iOS head of the app, run on a simulator. It is started from the dashboard, not with the AppHost.
	/// </summary>
	/// <remarks>
	/// The AppHost has to run on macOS, with Xcode. An iOS app does not inherit the environment of <c>dotnet run</c>, so the
	/// addresses of referenced services are written into the app when it is built, as for <see cref="AddWebAssembly"/>. The
	/// simulator shares the host's loopback, so a service address there is kept, but only over <c>http</c>, since the simulator
	/// does not trust the development certificate. The head runs on the one booted simulator; use <see cref="WithDevice"/> to
	/// choose another one. Booting it is not part of the head.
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

		return builder.ApplicationBuilder.AddHead(head, BakedEnvironment.ForIOSSimulator, SelectSimulatorAsync)
			.WithArgs(context =>
			{
				AddRunArguments(head, context.Args);
				// Without it, dotnet run lists every simulator installed and, with no terminal to ask in, stops.
				if (head.SelectedDevice is { } device)
				{
					context.Args.Add($"{DevicePropertyPrefix}{device}");
				}
			})
			// Started by hand: it needs a booted simulator.
			.WithExplicitStart();
	}

	/// <summary>
	/// Runs the head on the simulator with this UDID, as <c>xcrun simctl list devices</c> shows it, instead of the one booted.
	/// </summary>
	/// <param name="builder">The head builder.</param>
	/// <param name="udid">The UDID of the simulator.</param>
	/// <returns>The same head builder.</returns>
	/// <exception cref="ArgumentException"><paramref name="udid"/> is not a simulator's UDID.</exception>
	[Experimental(UnoAppDiagnostics.ExperimentalId)]
	public static IResourceBuilder<UnoiOSSimulatorResource> WithDevice(this IResourceBuilder<UnoiOSSimulatorResource> builder, string udid)
	{
		ArgumentNullException.ThrowIfNull(builder);
		ArgumentException.ThrowIfNullOrEmpty(udid);
		if (!Guid.TryParseExact(udid, "D", out _))
		{
			throw new ArgumentException($"'{udid}' is not the UDID of a simulator, as xcrun simctl list devices shows it.", nameof(udid));
		}

		builder.Resource.Device = udid;
		return builder;
	}

	/// <summary>
	/// Writes one more environment variable of the head into the app. Anyone who loads the page can read it.
	/// </summary>
	/// <param name="builder">The head builder.</param>
	/// <param name="name">The name of a variable set on the head, for example with <c>WithEnvironment</c>.</param>
	/// <returns>The same head builder.</returns>
	[Experimental(UnoAppDiagnostics.ExperimentalId)]
	public static IResourceBuilder<UnoWebAssemblyResource> WithClientEnvironment(
		this IResourceBuilder<UnoWebAssemblyResource> builder,
		string name)
	{
		ArgumentNullException.ThrowIfNull(builder);

		AddClientEnvironmentName(builder.Resource, name);
		return builder;
	}

	/// <summary>
	/// Writes one more environment variable of the head into the app, with its name in upper case. A <c>services__</c> variable is
	/// treated as a service address. Anyone who unpacks the APK can read it.
	/// </summary>
	/// <param name="builder">The head builder.</param>
	/// <param name="name">The name of a variable set on the head, for example with <c>WithEnvironment</c>.</param>
	/// <returns>The same head builder.</returns>
	[Experimental(UnoAppDiagnostics.ExperimentalId)]
	public static IResourceBuilder<UnoAndroidEmulatorResource> WithClientEnvironment(
		this IResourceBuilder<UnoAndroidEmulatorResource> builder,
		string name)
	{
		ArgumentNullException.ThrowIfNull(builder);

		AddClientEnvironmentName(builder.Resource, name);
		return builder;
	}

	/// <summary>
	/// Writes one more environment variable of the head into the app. A <c>services__</c> variable is treated as a service address.
	/// Anyone who unpacks the app can read it.
	/// </summary>
	/// <param name="builder">The head builder.</param>
	/// <param name="name">The name of a variable set on the head, for example with <c>WithEnvironment</c>.</param>
	/// <returns>The same head builder.</returns>
	[Experimental(UnoAppDiagnostics.ExperimentalId)]
	public static IResourceBuilder<UnoiOSSimulatorResource> WithClientEnvironment(
		this IResourceBuilder<UnoiOSSimulatorResource> builder,
		string name)
	{
		ArgumentNullException.ThrowIfNull(builder);

		AddClientEnvironmentName(builder.Resource, name);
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
	/// <param name="prepare">What the head does first when it starts, before its run arguments are read.</param>
	/// <param name="cannotReachTheHost">
	/// Whether the head runs where the host's loopback is not its own: the dev server can relay its calls to the services.
	/// </param>
	private static IResourceBuilder<T> AddHead<T>(
		this IDistributedApplicationBuilder builder,
		T head,
		Func<BakePlan, BakePlan>? clientEnvironment = null,
		Func<T, ILogger, CancellationToken, Task>? prepare = null,
		bool cannotReachTheHost = false)
		where T : UnoHeadResource
	{
		var relayServices = ServiceRelay.AppliesTo(builder.Configuration[ServiceRelay.EnabledSetting], head, cannotReachTheHost);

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

		// The dev server relays the telemetry of every head, so a browser or an emulator reaches the dashboard too.
		TelemetryProbeResource? telemetryProbe = null;
		if (head.Project.DevServer is not null)
		{
			telemetryProbe = TelemetryRelay.CreateProbe(builder, head);
			TelemetryRelay.RemoveOutsideTheRun(builder, head);
		}

		// A head whose environment is written into the app gets the relay id there, before its dev server is known.
		if (telemetryProbe is not null && clientEnvironment is null)
		{
			// Read when the head starts, after it waited for the dev server: without one, the desktop app exports directly.
			resource.WithEnvironment(context =>
			{
				if (head.Project.DevServer?.Port is { IsCompletedSuccessfully: true, Result: not null })
				{
					context.EnvironmentVariables[TelemetryRelay.RelayIdVariable] = head.TelemetryRelayId;
				}
			});
		}

		resource.OnBeforeResourceStarted(async (head, @event, cancellationToken) =>
		{
			var logger = @event.Services.GetRequiredService<ResourceLoggerService>().GetLogger(head);
			var executionContext = @event.Services.GetRequiredService<DistributedApplicationExecutionContext>();
			var notifications = @event.Services.GetRequiredService<ResourceNotificationService>();
			if (prepare is not null)
			{
				await prepare(head, logger, cancellationToken).ConfigureAwait(false);
			}

			if (telemetryProbe is not null)
			{
				await TelemetryRelay.WriteAsync(head, telemetryProbe, executionContext, logger, cancellationToken).ConfigureAwait(false);
			}

			// Written right before the build, under its lock: the head runs with --no-build.
			Action? writeClientEnvironment = null;
			if (clientEnvironment is not null)
			{
				IReadOnlyCollection<KeyValuePair<string, string>> telemetryVariables = telemetryProbe is null
					? []
					: [.. TelemetryRelay.ClientVariables(head, await TelemetryRelay.ResourceIdAsync(head, notifications, cancellationToken).ConfigureAwait(false))];
				var resolved = await ClientEnvironment.ResolveAsync(head, clientEnvironment, telemetryVariables, relayServices, executionContext, logger, cancellationToken).ConfigureAwait(false);
				writeClientEnvironment = () => ClientEnvironment.Write(head, resolved, logger);
			}

			await HeadBuild.RunAsync(head, notifications, executionContext, logger, writeClientEnvironment, cancellationToken).ConfigureAwait(false);

			if (clientEnvironment is not null)
			{
				ClientEnvironment.WarnIfTheAppDoesNotReadIt(logger, head);
			}
		});

		return resource;
	}

	private static async Task SelectSimulatorAsync(UnoiOSSimulatorResource head, ILogger logger, CancellationToken cancellationToken)
	{
		IOSSimulators.EnsureHost(head.Name, OperatingSystem.IsMacOS());
		head.SelectedDevice = head.Device ?? await IOSSimulators.FindBootedAsync(head.Name, cancellationToken).ConfigureAwait(false);
		logger.LogInformation("Running on the iOS simulator {Udid}.", head.SelectedDevice);
	}

	private static void AddClientEnvironmentName(UnoHeadResource head, string name)
	{
		ArgumentException.ThrowIfNullOrEmpty(name);
		// Security: the dashboard's key. The dev server sends the app's telemetry with it, so the app never holds it.
		if (BakedEnvironment.IsOtlpHeaders(name))
		{
			throw new ArgumentException($"'{name}' holds the key of the Aspire dashboard, which must not be written into the app.", nameof(name));
		}

		head.ClientEnvironmentNames.Add(name);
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
