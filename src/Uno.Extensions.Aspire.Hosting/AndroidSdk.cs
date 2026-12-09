namespace Aspire.Hosting;

/// <summary>
/// Finds Android SDK tools the AppHost runs itself, for emulator and physical-device heads alike.
/// </summary>
internal static class AndroidSdk
{
	/// <summary>
	/// The tool's path in the SDK, or <c>null</c>: <c>ANDROID_HOME</c>, <c>ANDROID_SDK_ROOT</c>, the default locations
	/// Android Studio and Visual Studio install to, then <c>PATH</c>.
	/// </summary>
	internal static string? FindTool(string directory, string name) =>
		FindTool(directory, OperatingSystem.IsWindows() ? name + ".exe" : name,
			[Environment.GetEnvironmentVariable("ANDROID_HOME"), Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT"), .. DefaultRoots()],
			Environment.GetEnvironmentVariable("PATH"), File.Exists);

	/// <summary>Where the SDK is when no variable names it.</summary>
	internal static IReadOnlyList<string> DefaultRoots()
	{
		var profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
		return OperatingSystem.IsMacOS() ? [Path.Join(profile, "Library", "Android", "sdk")]
			: OperatingSystem.IsWindows() ?
			[
				Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk"),
				// Visual Studio's Android workload installs the SDK here.
				Path.Join(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "Android", "android-sdk"),
			]
			: [Path.Join(profile, "Android", "Sdk")];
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

		// Relative and empty PATH entries would search the working directory.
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
}
