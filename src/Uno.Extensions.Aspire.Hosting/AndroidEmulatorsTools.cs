using System.ComponentModel;
using System.Diagnostics;

namespace Aspire.Hosting;

internal class AndroidEmulatorsTools
{
	private readonly string? _adb;
	private readonly string? _emulator;

	internal AndroidEmulatorsTools()
	{
		_adb = FindTool("platform-tools", "adb");
		_emulator = FindTool("emulator", "emulator");
	}

	internal virtual bool CanLaunch => _emulator is not null;

	internal virtual async Task<Result> RunAsync(bool emulator, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		var tool = (emulator ? _emulator : _adb) ?? throw new DistributedApplicationException(AndroidEmulators.Guidance);
		var output = new OutputLines();
		try
		{
			var exitCode = await ChildProcess.RunAsync(tool, arguments, Environment.CurrentDirectory,
				TimeSpan.FromSeconds(10), output.Add, _ => { }, cancellationToken).ConfigureAwait(false);
			cancellationToken.ThrowIfCancellationRequested();
			return new(exitCode, string.Join('\n', output.ToArray()));
		}
		catch (Win32Exception exception)
		{
			throw new DistributedApplicationException("Android SDK tooling could not be started. " + AndroidEmulators.Guidance, exception);
		}
	}

	internal virtual Launch Start(string avd)
	{
		var start = CreateStartInfo(_emulator ?? throw new DistributedApplicationException(AndroidEmulators.Guidance), avd);
		try
		{
			return new ProcessLaunch(Process.Start(start) ?? throw new DistributedApplicationException("Android emulator could not be started. " + AndroidEmulators.Guidance));
		}
		catch (Win32Exception exception)
		{
			throw new DistributedApplicationException("Android emulator could not be started. " + AndroidEmulators.Guidance, exception);
		}
	}

	internal static ProcessStartInfo CreateStartInfo(string emulatorPath, string avd)
	{
		var start = new ProcessStartInfo(emulatorPath) { UseShellExecute = false };
		start.ArgumentList.Add("-avd");
		start.ArgumentList.Add(avd);
		start.ArgumentList.Add("-no-snapshot-load");
		return start;
	}

	internal virtual Task DelayAsync(CancellationToken cancellationToken) => Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);

	private static string? FindTool(string directory, string name)
	{
		var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		var defaultRoot = OperatingSystem.IsMacOS() ? Path.Join(profile, "Library", "Android", "sdk")
			: OperatingSystem.IsWindows() ? Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk")
			: Path.Join(profile, "Android", "Sdk");
		return FindTool(directory, OperatingSystem.IsWindows() ? name + ".exe" : name,
			[Environment.GetEnvironmentVariable("ANDROID_HOME"), Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT"), defaultRoot],
			Environment.GetEnvironmentVariable("PATH"), File.Exists);
	}

	internal static string? FindTool(string directory, string executable, IEnumerable<string?> roots, string? path, Func<string, bool> exists)
	{
		foreach (var root in roots)
		{
			if (!string.IsNullOrWhiteSpace(root) && Path.IsPathFullyQualified(root))
			{
				var candidate = Path.Join(root, directory, executable);
				if (exists(candidate))
				{
					return candidate;
				}
			}
		}
		foreach (var entry in (path ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
		{
			if (Path.IsPathFullyQualified(entry))
			{
				var candidate = Path.Join(entry, executable);
				if (exists(candidate))
				{
					return candidate;
				}
			}
		}
		return null;
	}

	internal sealed record Result(int? ExitCode, string Output);

	internal abstract class Launch : IDisposable
	{
		internal abstract int? ExitCode { get; }
		public abstract void Dispose();
	}

	private sealed class ProcessLaunch(Process process) : Launch
	{
		internal override int? ExitCode => process.HasExited ? process.ExitCode : null;
		public override void Dispose() => process.Dispose();
	}
}
