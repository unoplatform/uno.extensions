using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.Json;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting;

/// <summary>
/// Finds the iOS simulator a head runs on. <c>dotnet run</c> lists every simulator installed, and without a terminal to ask
/// in, it stops unless it is given one.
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

	// Reads what the build just wrote, without building again.
	private static readonly TimeSpan BundleIdentifierTimeout = TimeSpan.FromMinutes(1);

	// .NET for iOS reads the bundle identifier from ApplicationId, else from the Info.plist, into this property of this target.
	private const string ReadAppManifestTarget = "_ReadAppManifest";
	private const string BundleIdentifierProperty = "_BundleIdentifier";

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
	/// The bundle identifier of the app the head just built, or <c>null</c> when it cannot be read.
	/// </summary>
	/// <param name="head">The head.</param>
	/// <param name="buildArguments">The options the head was built with, its configuration among them.</param>
	/// <param name="cancellationToken">Stops the read.</param>
	internal static async Task<string?> ApplicationIdAsync(UnoHeadResource head, IReadOnlyList<string> buildArguments, CancellationToken cancellationToken)
	{
		var output = new OutputLines();
		var exitCode = await ChildProcess.RunAsync(
			["build", head.Project.ProjectPath, "-f", head.TargetFramework, "--no-restore", $"-t:{ReadAppManifestTarget}", $"-getProperty:{BundleIdentifierProperty}", "-nologo", .. buildArguments],
			head.Project.ProjectDirectory,
			BundleIdentifierTimeout,
			output.Add,
			_ => { },
			cancellationToken).ConfigureAwait(false);

		return exitCode is 0 && output.LastLine() is { Length: > 0 } applicationId ? applicationId : null;
	}

	/// <summary>
	/// Closes the head's app on its simulator: stopping <c>dotnet run</c> and mlaunch leaves it running.
	/// </summary>
	internal static async Task TerminateAsync(UnoiOSSimulatorResource head, ILogger logger, CancellationToken cancellationToken)
	{
		if (head.TakeRunningDevice() is not { } udid || head.ApplicationId is not { } applicationId)
		{
			return;
		}

		try
		{
			// Fails when the app is not running, closed on the simulator for example.
			var exitCode = await ChildProcess.RunAsync(Xcrun, ["simctl", "terminate", udid, applicationId], Environment.CurrentDirectory, TerminateTimeout, _ => { }, _ => { }, cancellationToken).ConfigureAwait(false);
			if (exitCode is 0)
			{
				logger.LogInformation("Closed {ApplicationId} on the iOS simulator {Udid}.", applicationId, udid);
			}
		}
		catch (Exception exception) when (exception is Win32Exception or DistributedApplicationException)
		{
			logger.LogWarning(exception, "{ApplicationId} could not be closed on the iOS simulator {Udid}.", applicationId, udid);
		}
	}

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
		var output = new StringBuilder();
		var error = new StringBuilder();
		int? exitCode;
		try
		{
			exitCode = await ChildProcess.RunAsync(
				Xcrun,
				["simctl", "list", "devices", "--json"],
				Environment.CurrentDirectory,
				ListTimeout,
				line => output.AppendLine(line),
				line => error.AppendLine(line),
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
			0 => output.ToString(),
			_ => throw new DistributedApplicationException($"xcrun simctl could not list the simulators for '{headName}' (exit code {exitCode}): {error.ToString().Trim()}"),
		};
	}
}
