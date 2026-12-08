using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Aspire.Hosting;

// Aspire dashboard interactions are experimental in the pinned hosting version.
#pragma warning disable ASPIREINTERACTION001
internal static class PhysicalDeviceSelector
{
	// Xcode can take tens of seconds to initialize its device services before its five-second scan begins.
	private static readonly TimeSpan DiscoveryTimeout = TimeSpan.FromMinutes(1);
	private const string Guidance = "Connect and authorize one physical device over USB, or pass deviceId explicitly when multiple devices are connected.";

	internal static async Task<string> SelectAsync(bool ios, IInteractionService interactions, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		if (ios && !OperatingSystem.IsMacOS())
		{
			throw new DistributedApplicationException("Physical iOS device discovery requires macOS and Xcode. " + Guidance);
		}

		var tool = ios ? "/usr/bin/xcrun" : FindAdb(
			Environment.GetEnvironmentVariable("ANDROID_HOME"),
			Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT"),
			Environment.GetEnvironmentVariable("PATH"));
		var output = new OutputLines();
		int? exitCode;
		try
		{
			exitCode = await ChildProcess.RunAsync(
				tool,
				ios ? ["xcdevice", "list", "--timeout", "5"] : ["devices", "-l"],
				Environment.CurrentDirectory,
				DiscoveryTimeout,
				output.Add,
				_ => { },
				cancellationToken).ConfigureAwait(false);
		}
		catch (Exception exception) when (exception is Win32Exception or IOException or DistributedApplicationException)
		{
			// Tool diagnostics can contain device identifiers; do not retain them in the exception.
			throw new DistributedApplicationException("Device discovery could not start. Check the platform tools installation. " + Guidance);
		}

		cancellationToken.ThrowIfCancellationRequested();
		ValidateExitCode(exitCode);
		var targets = ios
			? DiscoverIOS(output.ToArray())
			: await DiscoverAndroidAsync(output.ToArray(), async (serial, token) =>
			{
				var path = new OutputLines();
				var result = await ChildProcess.RunAsync(tool, ["-s", serial, "get-devpath"],
					Environment.CurrentDirectory, DiscoveryTimeout, path.Add, _ => { }, token).ConfigureAwait(false);
				token.ThrowIfCancellationRequested();
				ValidateExitCode(result);
				return string.Join("", path.ToArray());
			}, OperatingSystem.IsWindows(), cancellationToken).ConfigureAwait(false);
		return await MobileTargetPicker.SelectAsync(targets, ios ? "physical iOS device" : "physical Android USB device",
			Guidance, interactions, cancellationToken).ConfigureAwait(false);
	}

	private static void ValidateExitCode(int? exitCode)
	{
		if (exitCode is null)
		{
			throw new DistributedApplicationException("Device discovery timed out waiting for the platform tools. " + Guidance);
		}

		if (exitCode != 0)
		{
			throw new DistributedApplicationException($"Device discovery exited with code {exitCode}. " + Guidance);
		}
	}

	internal static string SelectFromOutput(bool ios, int? exitCode, string[] lines)
	{
		ValidateExitCode(exitCode);
		var targets = ios ? DiscoverIOS(lines) : ParseAndroid(lines).Where(device => device.Usb).Select(device => device.Target).ToArray();
		return targets.Count == 1 ? targets[0].Key
			: throw new DistributedApplicationException("Discovery did not find one authorized physical USB device. " + Guidance);
	}

	internal static async Task<IReadOnlyList<KeyValuePair<string, string>>> DiscoverAndroidAsync(string[] lines,
		Func<string, CancellationToken, Task<string?>> getDevicePath, bool windows, CancellationToken cancellationToken)
	{
		var targets = new List<KeyValuePair<string, string>>();
		foreach (var device in ParseAndroid(lines))
		{
			cancellationToken.ThrowIfCancellationRequested();
			var usb = device.Usb;
			if (!usb)
			{
				var path = await getDevicePath(device.Target.Key, cancellationToken).ConfigureAwait(false);
				// The native Windows USB backend registers no devpath. ADB reports "unknown";
				// TCP and mDNS serials have already been excluded before this fallback.
				usb = path is not null && (path.StartsWith("usb:", StringComparison.Ordinal)
					|| windows && path == "unknown");
			}

			if (usb)
			{
				targets.Add(device.Target);
			}
		}

		cancellationToken.ThrowIfCancellationRequested();
		return targets;
	}

	private static IReadOnlyList<(KeyValuePair<string, string> Target, bool Usb)> ParseAndroid(string[] lines)
	{
		var devices = new List<(KeyValuePair<string, string> Target, bool Usb)>();
		var identifiers = new HashSet<string>(StringComparer.Ordinal);
		foreach (var line in lines)
		{
			var fields = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
			if (fields.Length < 2 || fields[1] != "device")
			{
				continue;
			}

			var serial = fields[0];
			if (!PhysicalDeviceId.IsAndroid(serial) || serial.Equals("unknown", StringComparison.OrdinalIgnoreCase)
				|| serial.Contains(':') || serial.Contains("._adb", StringComparison.OrdinalIgnoreCase)
				|| !identifiers.Add(serial))
			{
				continue;
			}

			var model = fields.FirstOrDefault(field => field.StartsWith("model:", StringComparison.Ordinal))?[6..].Replace('_', ' ');
			devices.Add((new(serial, $"{(string.IsNullOrWhiteSpace(model) ? "Android device" : model)} ({serial})"),
				fields.Any(field => field.StartsWith("usb:", StringComparison.Ordinal) && field.Length > 4)));
		}

		return devices;
	}

	internal static IReadOnlyList<KeyValuePair<string, string>> DiscoverIOS(string[] lines)
	{
		PhysicalDeviceDiscoveryEntry?[]? devices;
		try
		{
			devices = JsonSerializer.Deserialize(string.Join('\n', lines), PhysicalDeviceDiscoveryJsonContext.Default.PhysicalDeviceDiscoveryEntryArray);
		}
		catch (JsonException)
		{
			throw new DistributedApplicationException("Xcode returned invalid device discovery output. " + Guidance);
		}

		var identifiers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
		var targets = new List<KeyValuePair<string, string>>();
		foreach (var device in devices ?? [])
		{
			if (device is not { Available: true, Simulator: false, Platform: "com.apple.platform.iphoneos" })
			{
				continue;
			}

			if (device.Identifier is not { } identifier || !PhysicalDeviceId.IsIOS(identifier))
			{
				throw new DistributedApplicationException("Xcode returned an invalid physical device identifier. " + Guidance);
			}

			if (identifiers.Add(identifier))
			{
				targets.Add(new(identifier, $"{(string.IsNullOrWhiteSpace(device.Name) ? "iOS device" : device.Name)} ({identifier})"));
			}
		}

		return targets;
	}

	internal static string FindAdb(string? androidHome, string? androidSdkRoot, string? path)
	{
		var executable = OperatingSystem.IsWindows() ? "adb.exe" : "adb";
		foreach (var root in new[] { androidHome, androidSdkRoot })
		{
			if (!string.IsNullOrEmpty(root) && Path.IsPathFullyQualified(root))
			{
				var candidate = Path.Join(root, "platform-tools", executable);
				if (File.Exists(candidate))
				{
					return candidate;
				}
			}
		}

		foreach (var directory in (path ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
		{
			// Relative and empty PATH entries would search the working directory.
			if (Path.IsPathFullyQualified(directory))
			{
				var candidate = Path.Join(directory, executable);
				if (File.Exists(candidate))
				{
					return candidate;
				}
			}
		}

		throw new DistributedApplicationException("ADB was not found. Set ANDROID_HOME or ANDROID_SDK_ROOT, or add platform-tools to PATH. " + Guidance);
	}
}

#pragma warning restore ASPIREINTERACTION001

internal sealed class PhysicalDeviceDiscoveryEntry
{
	[JsonPropertyName("name")]
	public string? Name { get; set; }

	[JsonPropertyName("identifier")]
	public string? Identifier { get; set; }

	[JsonPropertyName("available")]
	public bool Available { get; set; }

	[JsonPropertyName("simulator")]
	public bool? Simulator { get; set; }

	[JsonPropertyName("platform")]
	public string? Platform { get; set; }
}

[JsonSerializable(typeof(PhysicalDeviceDiscoveryEntry[]))]
internal sealed partial class PhysicalDeviceDiscoveryJsonContext : JsonSerializerContext;
