using System.Collections.Concurrent;
using System.Runtime.CompilerServices;

namespace Aspire.Hosting;

// The dashboard interaction API is experimental in the pinned Aspire release.
#pragma warning disable ASPIREINTERACTION001
internal static class AndroidEmulators
{
	internal const string Guidance = "Create or start an AVD in Android Studio Device Manager. Install Android SDK platform-tools and emulator tools; set ANDROID_HOME or ANDROID_SDK_ROOT, or add them to PATH. Pin a running emulator with WithDevice(serial).";

	// Dashboard interaction services are scoped to one AppHost. Prompts never hold a boot lock.
	private static readonly ConditionalWeakTable<IInteractionService, ConcurrentDictionary<string, SemaphoreSlim>> BootLocks = new();

	internal static Task<string> SelectAsync(IInteractionService interactions, CancellationToken cancellationToken) =>
		SelectAsync(new AndroidEmulatorsTools(),
			(targets, token) => MobileTargetPicker.SelectAsync(targets, "Android emulator", Guidance, interactions, token), cancellationToken, BootLocks.GetOrCreateValue(interactions));

	internal static async Task<string> SelectAsync(AndroidEmulatorsTools tools,
		Func<IReadOnlyList<KeyValuePair<string, string>>, CancellationToken, Task<string>> select,
		CancellationToken cancellationToken, ConcurrentDictionary<string, SemaphoreSlim>? bootLocks = null)
	{
		cancellationToken.ThrowIfCancellationRequested();
		var running = await ListRunningAsync(tools, cancellationToken).ConfigureAwait(false);
		var installed = tools.CanLaunch
			? ParseAvds(await tools.RunAsync(true, ["-list-avds"], cancellationToken).ConfigureAwait(false))
			: [];
		var targets = running.Where(device => device.Online).Select(device =>
			new KeyValuePair<string, string>(device.Serial, $"{device.Name ?? device.Serial} ({device.Serial}, running)")).ToList();
		foreach (var name in installed.Where(name => !running.Any(device => device.Online && device.Name == name)))
		{
			targets.Add(new("avd:" + name, name.Replace('_', ' ') + " (start emulator)"));
		}

		var selected = await select(targets, cancellationToken).ConfigureAwait(false);
		cancellationToken.ThrowIfCancellationRequested();
		if (!targets.Any(target => target.Key == selected))
		{
			throw new DistributedApplicationException("The selected Android emulator was not offered by this resource.");
		}

		var avd = selected.StartsWith("avd:", StringComparison.Ordinal) ? selected[4..] : null;
		var serial = avd is null ? selected : null;
		var expectedName = avd ?? running.First(device => device.Serial == selected).Name;
		var gate = avd is not null ? bootLocks?.GetOrAdd(avd, static _ => new SemaphoreSlim(1, 1)) : null;
		if (gate is not null)
		{
			await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
		}
		// Cold boots can take minutes, but unresponsive adb commands must not extend that budget.
		using var startup = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		startup.CancelAfter(TimeSpan.FromMinutes(3));
		var startupToken = startup.Token;
		try
		{
			// The emulator belongs to the developer, including after cancellation; dispose only our process handle.
			using var launch = avd is null ? null : await StartUnlessRunningAsync(tools, avd, startupToken).ConfigureAwait(false);

			// Also bound the probe count for tooling implementations with an immediate delay.
			for (var attempt = 0; attempt < 90; attempt++)
			{
				startupToken.ThrowIfCancellationRequested();
				if (launch?.ExitCode is { } exitCode)
				{
					throw new DistributedApplicationException($"Android emulator '{avd}' exited before becoming ready (exit code {exitCode}). " + Guidance);
				}
				running = await ListRunningAsync(tools, startupToken, serial).ConfigureAwait(false);
				var device = running.FirstOrDefault(device => device.Online && (serial is null ? device.Name == avd : device.Serial == serial));
				// A failed console query reports no name; only a different name means the serial was reused.
				if (device is not null && expectedName is not null && device.Name is not null && device.Name != expectedName)
				{
					throw new DistributedApplicationException("The selected emulator changed while starting. Start the resource again to choose its target.");
				}
				if (device is not null)
				{
					serial = device.Serial;
					var boot = await tools.RunAsync(false, ["-s", device.Serial, "shell", "getprop", "sys.boot_completed"], startupToken).ConfigureAwait(false);
					if (boot.ExitCode == 0 && boot.Output.Trim() == "1")
					{
						return device.Serial;
					}
				}
				await tools.DelayAsync(startupToken).ConfigureAwait(false);
			}
			throw new DistributedApplicationException($"Timed out waiting for Android emulator '{avd ?? selected}' to finish booting. " + Guidance);
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
		{
			throw new DistributedApplicationException($"Timed out waiting for Android emulator '{avd ?? selected}' to finish booting. " + Guidance);
		}
		finally
		{
			gate?.Release();
		}
	}

	/// <summary>Starts the AVD unless it is already running; <c>null</c> when it is.</summary>
	private static async Task<AndroidEmulatorsTools.Launch?> StartUnlessRunningAsync(AndroidEmulatorsTools tools, string avd, CancellationToken startupToken)
	{
		// Another resource or Android Studio may have started it while the picker was open.
		var running = await ListRunningAsync(tools, startupToken).ConfigureAwait(false);
		if (running.Any(device => device.Name == avd))
		{
			return null;
		}

		if (running.Any(device => device.Name is null && !device.Online))
		{
			throw new DistributedApplicationException("An offline emulator has not reported its AVD name. Wait for it to start or start the selected AVD manually. " + Guidance);
		}

		startupToken.ThrowIfCancellationRequested();
		return tools.Start(avd);
	}

	internal static IReadOnlyList<string> ParseAvds(AndroidEmulatorsTools.Result result)
	{
		EnsureSuccess(result, "list installed AVDs");
		return Lines(result.Output).Where(line => line.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '-' or '.'))
			.Distinct(StringComparer.Ordinal).ToArray();
	}

	private static async Task<List<Device>> ListRunningAsync(AndroidEmulatorsTools tools, CancellationToken cancellationToken, string? serial = null)
	{
		var result = await tools.RunAsync(false, ["devices"], cancellationToken).ConfigureAwait(false);
		EnsureSuccess(result, "list running emulators");
		var devices = new List<Device>();
		foreach (var line in Lines(result.Output))
		{
			var columns = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
			if (columns.Length < 2 || (serial is not null && serial != columns[0]) || !columns[0].StartsWith("emulator-", StringComparison.Ordinal)
				|| !columns[0][9..].All(char.IsAsciiDigit) || columns[0].Length == 9)
			{
				continue;
			}
			var name = await tools.RunAsync(false, ["-s", columns[0], "emu", "avd", "name"], cancellationToken).ConfigureAwait(false);
			var avd = name.ExitCode == 0 ? Lines(name.Output).FirstOrDefault(value => value != "OK" && !value.StartsWith("KO:", StringComparison.Ordinal)) : null;
			if (!devices.Any(device => device.Serial == columns[0]))
			{
				devices.Add(new(columns[0], avd, columns[1] == "device"));
			}
		}
		return devices;
	}

	private static string[] Lines(string output) => output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

	private static void EnsureSuccess(AndroidEmulatorsTools.Result result, string operation)
	{
		if (result.ExitCode != 0)
		{
			throw new DistributedApplicationException($"Unable to {operation} (exit code {result.ExitCode?.ToString() ?? "timeout"}). {Guidance}");
		}
	}

	private sealed record Device(string Serial, string? Name, bool Online);
}
#pragma warning restore ASPIREINTERACTION001
