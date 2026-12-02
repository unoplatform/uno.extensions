using System.ComponentModel;
using System.Text;
using System.Text.Json;

namespace Aspire.Hosting;

/// <summary>
/// Finds the iOS simulator a head runs on. <c>dotnet run</c> lists every simulator installed, and without a terminal to ask
/// in, it stops unless it is given one.
/// </summary>
internal static class IOSSimulators
{
	private const string BootedState = "Booted";

	// The stub every macOS has, which runs the tool of the active Xcode: a bare name would be looked up in the working folder too.
	private const string Xcrun = "/usr/bin/xcrun";

	// A runtime key reads com.apple.CoreSimulator.SimRuntime.iOS-26-0; watchOS, tvOS and visionOS ones are left out.
	private const string IOSRuntimeMarker = ".SimRuntime.iOS-";

	// The first simctl call after a restart starts the simulator service, which takes a few seconds.
	private static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(30);

	/// <summary>
	/// Fails the start of a head unless the AppHost runs on macOS, where the simulators are.
	/// </summary>
	internal static void EnsureHost(string headName, bool isMacOS)
	{
		if (!isMacOS)
		{
			throw new DistributedApplicationException($"'{headName}' runs on an iOS simulator, which needs the AppHost to run on macOS.");
		}
	}

	internal static async Task<string> FindBootedAsync(string headName, CancellationToken cancellationToken) =>
		SelectBooted(await ListBootedAsync(headName, cancellationToken).ConfigureAwait(false), headName);

	/// <summary>
	/// The UDID of the one booted iOS simulator in the output of <c>xcrun simctl list devices booted --json</c>.
	/// </summary>
	internal static string SelectBooted(string json, string headName)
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

		var booted = (list?.Devices ?? [])
			.Where(runtime => runtime.Key.Contains(IOSRuntimeMarker, StringComparison.Ordinal))
			.SelectMany(runtime => runtime.Value)
			.Where(simulator => simulator.State == BootedState && !string.IsNullOrEmpty(simulator.Udid))
			.ToList();

		return booted switch
		{
			[{ Udid: { } udid }] => udid,
			[] => throw new DistributedApplicationException(
				$"'{headName}' found no booted iOS simulator. Boot one, for example with Xcode's Simulator app, or name one with WithDevice."),
			_ => throw new DistributedApplicationException(
				$"'{headName}' found several booted iOS simulators ({string.Join(", ", booted.Select(simulator => $"{simulator.Name} {simulator.Udid}"))}). Name one with WithDevice."),
		};
	}

	private static async Task<string> ListBootedAsync(string headName, CancellationToken cancellationToken)
	{
		var output = new StringBuilder();
		var error = new StringBuilder();
		int? exitCode;
		try
		{
			exitCode = await DotnetCommand.RunAsync(
				Xcrun,
				["simctl", "list", "devices", "booted", "--json"],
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
