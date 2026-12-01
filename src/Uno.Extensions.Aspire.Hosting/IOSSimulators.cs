using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace Aspire.Hosting;

/// <summary>
/// Finds the iOS simulator a head runs on. <c>dotnet run</c> lists every simulator installed, and without a terminal to ask
/// in, it stops unless it is given one.
/// </summary>
internal static class IOSSimulators
{
	private const string BootedState = "Booted";

	// A runtime key reads com.apple.CoreSimulator.SimRuntime.iOS-26-0; watchOS, tvOS and visionOS ones are left out.
	private const string IOSRuntimeMarker = ".SimRuntime.iOS-";

	private static readonly TimeSpan ListTimeout = TimeSpan.FromSeconds(30);

	internal static async Task<string> FindBootedAsync(string headName, CancellationToken cancellationToken)
	{
		if (!OperatingSystem.IsMacOS())
		{
			throw new DistributedApplicationException($"'{headName}' runs on an iOS simulator, which needs the AppHost to run on macOS.");
		}

		return SelectBooted(await ListBootedAsync(headName, cancellationToken).ConfigureAwait(false), headName);
	}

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
			[var simulator] => simulator.Udid!,
			[] => throw new DistributedApplicationException(
				$"'{headName}' found no booted iOS simulator. Boot one, for example with Xcode's Simulator app, or name one with WithDevice."),
			_ => throw new DistributedApplicationException(
				$"'{headName}' found several booted iOS simulators ({string.Join(", ", booted.Select(simulator => $"{simulator.Name} {simulator.Udid}"))}). Name one with WithDevice."),
		};
	}

	private static async Task<string> ListBootedAsync(string headName, CancellationToken cancellationToken)
	{
		var start = new ProcessStartInfo("xcrun")
		{
			RedirectStandardOutput = true,
			RedirectStandardError = true,
			UseShellExecute = false,
		};
		foreach (var argument in new[] { "simctl", "list", "devices", "booted", "--json" })
		{
			start.ArgumentList.Add(argument);
		}

		Process process;
		try
		{
			process = Process.Start(start) ?? throw new DistributedApplicationException("xcrun could not be started.");
		}
		catch (Win32Exception exception)
		{
			throw new DistributedApplicationException($"'{headName}' needs Xcode's command line tools to find its simulator: {exception.Message}", exception);
		}

		using (process)
		{
			using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
			timeout.CancelAfter(ListTimeout);
			var output = process.StandardOutput.ReadToEndAsync(timeout.Token);
			var error = process.StandardError.ReadToEndAsync(timeout.Token);
			try
			{
				await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
			}
			catch (OperationCanceledException)
			{
				DotnetCommand.StopTree(process);
				if (cancellationToken.IsCancellationRequested)
				{
					throw;
				}

				throw new DistributedApplicationException($"xcrun simctl did not list the simulators for '{headName}' in {ListTimeout.TotalSeconds} seconds.");
			}

			if (process.ExitCode != 0)
			{
				throw new DistributedApplicationException($"xcrun simctl could not list the simulators for '{headName}': {await error.ConfigureAwait(false)}");
			}

			return await output.ConfigureAwait(false);
		}
	}
}
