using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Aspire.Hosting;

internal static class PhysicalDeviceSelector
{
	// Xcode can take tens of seconds to initialize its device services before its five-second scan begins.
	private static readonly TimeSpan DiscoveryTimeout = TimeSpan.FromMinutes(1);
	private const string Guidance = "Connect and authorize one physical device over USB, or pass deviceId explicitly when multiple devices are connected.";

	internal static async Task<string> SelectAsync(bool ios, CancellationToken cancellationToken)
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
				ios ? ["xcdevice", "list", "--timeout", "5"] : ["-d", "get-serialno"],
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
		return SelectFromOutput(ios, exitCode, output.ToArray());
	}

	internal static string SelectFromOutput(bool ios, int? exitCode, string[] lines)
	{
		if (exitCode is null)
		{
			throw new DistributedApplicationException("Device discovery timed out waiting for the platform tools. " + Guidance);
		}

		if (exitCode != 0)
		{
			throw new DistributedApplicationException($"Device discovery exited with code {exitCode}. " + Guidance);
		}

		if (!ios)
		{
			// Some adb releases print daemon startup notices on stdout before the serial.
			var values = lines.Where(line => line.Length != 0
				&& !line.StartsWith("* daemon not running; starting now at ", StringComparison.Ordinal)
				&& line != "* daemon started successfully").ToArray();
			if (values is [var serial] && PhysicalDeviceId.IsAndroid(serial)
				&& !string.Equals(serial, "unknown", StringComparison.OrdinalIgnoreCase))
			{
				return serial;
			}

			throw new DistributedApplicationException("ADB did not return one authorized physical USB device. " + Guidance);
		}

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

			identifiers.Add(identifier);
		}

		return identifiers.Count == 1
			? identifiers.Single()
			: throw new DistributedApplicationException("Xcode did not find exactly one available physical iOS device. Trust this computer on the device and enable Developer Mode. " + Guidance);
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

internal sealed class PhysicalDeviceDiscoveryEntry
{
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
