using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting;

/// <summary>
/// Finds the iOS simulator a head runs on, and closes the head's app there. <c>dotnet run</c> lists every simulator installed,
/// and without a terminal to ask in, it stops unless it is given one.
/// </summary>
[Experimental(UnoAppDiagnostics.ExperimentalId)]
internal static class IOSSimulators
{
	private const string BootedState = "Booted";

	// The stub every macOS has, which runs the tool of the active Xcode: a bare name would be looked up in the working folder too.
	private const string Xcrun = "/usr/bin/xcrun";

	// A runtime key reads com.apple.CoreSimulator.SimRuntime.iOS-26-0; watchOS, tvOS and visionOS ones are left out.
	private const string IOSRuntimeMarker = ".SimRuntime.iOS-";

	// The first simctl call after a restart starts the simulator service, which takes a few seconds.
	private static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(30);

	private static readonly TimeSpan TerminateTimeout = TimeSpan.FromSeconds(10);

	// An evaluation, without a restore or a build.
	private static readonly TimeSpan ApplicationIdTimeout = TimeSpan.FromMinutes(1);

	/// <summary>
	/// Fails the start of a head unless the AppHost runs on macOS, where the simulators are.
	/// </summary>
	internal static void EnsureHost(string headName)
	{
		if (!OperatingSystem.IsMacOS())
		{
			throw new DistributedApplicationException($"'{headName}' runs on an iOS simulator, which needs the AppHost to run on macOS.");
		}
	}

	/// <summary>
	/// The UDID of the simulator named <paramref name="device"/>, by name or UDID, else of the one booted, checked before the
	/// build: a UDID differs from Mac to Mac.
	/// </summary>
	internal static async Task<string> SelectAsync(string headName, string? device, CancellationToken cancellationToken) =>
		Select(await ListAsync(headName, cancellationToken).ConfigureAwait(false), headName, device);

	/// <summary>
	/// The UDID, in upper case as .NET for iOS compares it, of the simulator to run on, from the output of
	/// <c>xcrun simctl list devices --json</c>.
	/// </summary>
	internal static string Select(string json, string headName, string? device)
	{
		var simulators = Read(json, headName);
		var udid = device is null ? SelectBooted(simulators, headName) : SelectNamed(simulators, headName, device);
		if (!Guid.TryParseExact(udid, "D", out _))
		{
			throw new DistributedApplicationException($"xcrun simctl gave '{headName}' the simulator UDID '{udid}', which is not one.");
		}

		return udid.ToUpperInvariant();
	}

	/// <summary>
	/// The app's bundle identifier, its <c>ApplicationId</c> as the head's build options set it, or <c>null</c>, with a
	/// warning saying why, when it cannot be read.
	/// </summary>
	/// <param name="head">The head.</param>
	/// <param name="buildArguments">The options the head is built with, its configuration among them.</param>
	/// <param name="logger">The head's log.</param>
	/// <param name="cancellationToken">Stops the read.</param>
	internal static async Task<string?> ApplicationIdAsync(UnoHeadResource head, IReadOnlyList<string> buildArguments, ILogger logger, CancellationToken cancellationToken)
	{
		var output = new OutputLines();
		var error = new OutputLines();
		var applicationId = "";
		string? problem;
		try
		{
			// dotnet build, not msbuild: the options keep their meaning (-r is the runtime, not a restore), and with
			// -getProperty and no target it only evaluates the project.
			var exitCode = await ChildProcess.RunAsync(
				["build", head.Project.ProjectPath, "-f", head.TargetFramework, "--no-restore", "-getProperty:ApplicationId", "-nologo", .. buildArguments],
				head.Project.ProjectDirectory,
				ApplicationIdTimeout,
				output.Add,
				error.Add,
				cancellationToken).ConfigureAwait(false);
			applicationId = output.LastLine();
			problem = exitCode switch
			{
				null => $"reading its ApplicationId took over {ApplicationIdTimeout.TotalSeconds} seconds",
				not 0 => $"reading its ApplicationId failed (exit code {exitCode}): {error.LastLine()} {applicationId}",
				_ when applicationId.Length == 0 => "the project sets no ApplicationId",
				_ when !IsBundleIdentifier(applicationId) => $"its ApplicationId '{applicationId}' is not a bundle identifier",
				_ => null,
			};
		}
		catch (Exception exception) when (exception is Win32Exception or DistributedApplicationException)
		{
			problem = exception.Message;
		}

		if (problem is null)
		{
			return applicationId;
		}

		logger.LogWarning("Stopping '{Head}' will leave its app running on the simulator: {Problem}.", head.Name, problem.Trim());
		return null;
	}

	/// <summary>
	/// Closes the app the head launched on its simulator, if it has not been closed yet: stopping <c>dotnet run</c> and
	/// mlaunch leaves it running.
	/// </summary>
	internal static async Task TerminateAsync(UnoiOSSimulatorResource head, ILogger logger, CancellationToken cancellationToken)
	{
		if (head.TakeLaunchedApp() is not { } app)
		{
			return;
		}

		try
		{
			// Fails when the app is not running, closed on the simulator for example.
			var exitCode = await ChildProcess.RunAsync(Xcrun, ["simctl", "terminate", app.Udid, app.BundleIdentifier], Environment.CurrentDirectory, TerminateTimeout, _ => { }, _ => { }, cancellationToken).ConfigureAwait(false);
			if (exitCode is 0)
			{
				logger.LogInformation("Closed {BundleIdentifier} on the iOS simulator {Udid}.", app.BundleIdentifier, app.Udid);
			}
		}
		catch (Exception exception) when (exception is Win32Exception or DistributedApplicationException)
		{
			logger.LogWarning(exception, "{BundleIdentifier} could not be closed on the iOS simulator {Udid}.", app.BundleIdentifier, app.Udid);
		}
	}

	// Letters, digits, hyphens and periods: also keeps a stray output line from reaching simctl's command line.
	private static bool IsBundleIdentifier(string value) =>
		value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '.');

	private static List<Simulator> Read(string json, string headName)
	{
		SimulatorList? list;
		try
		{
			list = JsonSerializer.Deserialize(json, SimctlJsonContext.Default.SimulatorList);
		}
		catch (JsonException exception)
		{
			throw new DistributedApplicationException($"The simulators for '{headName}' could not be read from xcrun simctl: {exception.Message}", exception);
		}

		return (list?.Devices ?? [])
			.Where(runtime => runtime.Key.Contains(IOSRuntimeMarker, StringComparison.Ordinal))
			.SelectMany(runtime => runtime.Value)
			// An unavailable one is left by a runtime Xcode no longer has: its build succeeds and its launch fails.
			.Where(simulator => !string.IsNullOrEmpty(simulator.Udid) && simulator.IsAvailable != false)
			.ToList();
	}

	private static string SelectBooted(List<Simulator> simulators, string headName)
	{
		var booted = simulators.Where(IsBooted).ToList();
		return booted switch
		{
			[{ Udid: { } udid }] => udid,
			[] => throw new DistributedApplicationException(
				$"'{headName}' found no booted iOS simulator. Boot one, for example with Xcode's Simulator app, or name one with WithDevice."),
			_ => throw new DistributedApplicationException(
				$"'{headName}' found several booted iOS simulators ({Describe(booted)}). Name one with WithDevice."),
		};
	}

	// A name can be on several runtimes: the booted one is taken.
	private static string SelectNamed(List<Simulator> simulators, string headName, string device)
	{
		var named = simulators
			.Where(simulator => string.Equals(simulator.Udid, device, StringComparison.OrdinalIgnoreCase)
				|| string.Equals(simulator.Name, device, StringComparison.OrdinalIgnoreCase))
			.ToList();
		if (named.Count > 1 && named.Count(IsBooted) == 1)
		{
			named = named.Where(IsBooted).ToList();
		}

		return named switch
		{
			[{ Udid: { } udid }] => udid,
			[] => throw new DistributedApplicationException(
				$"'{headName}' found no iOS simulator '{device}' on this Mac: xcrun simctl list devices available lists them."),
			_ => throw new DistributedApplicationException(
				$"'{headName}' found several iOS simulators named '{device}' ({Describe(named)}). Name one by its UDID, or boot one of them."),
		};
	}

	private static bool IsBooted(Simulator simulator) => simulator.State == BootedState;

	private static string Describe(List<Simulator> simulators) =>
		string.Join(", ", simulators.Select(simulator => $"{simulator.Name} {simulator.Udid}"));

	private static async Task<string> ListAsync(string headName, CancellationToken cancellationToken)
	{
		var output = new OutputLines();
		var error = new OutputLines();
		int? exitCode;
		try
		{
			exitCode = await ChildProcess.RunAsync(
				Xcrun,
				["simctl", "list", "devices", "--json"],
				Environment.CurrentDirectory,
				ListTimeout,
				output.Add,
				error.Add,
				cancellationToken).ConfigureAwait(false);
		}
		catch (Win32Exception exception)
		{
			throw new DistributedApplicationException(
				$"'{headName}' needs Xcode's command line tools to find its simulator ({exception.Message}). Install them with xcode-select --install.",
				exception);
		}

		return exitCode switch
		{
			null => throw new DistributedApplicationException($"xcrun simctl did not list the simulators for '{headName}' in {ListTimeout.TotalSeconds} seconds."),
			0 => string.Join('\n', output.ToArray()),
			_ => throw new DistributedApplicationException($"xcrun simctl could not list the simulators for '{headName}' (exit code {exitCode}): {string.Join(' ', error.ToArray()).Trim()}"),
		};
	}
}
