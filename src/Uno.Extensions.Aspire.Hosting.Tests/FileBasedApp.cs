using System.Collections.Concurrent;
using Aspire.Hosting;
using FluentAssertions;

namespace Uno.Extensions.Aspire.Hosting.Tests;

/// <summary>
/// Builds a one-file app once, so a test runs its dll and no build happens while it is timed.
/// </summary>
internal static class FileBasedApp
{
	/// <summary>
	/// Builds <paramref name="source"/> in <paramref name="folder"/> and returns the path of its dll.
	/// </summary>
	internal static async Task<string> BuildAsync(string folder, string name, string source)
	{
		File.WriteAllText(Path.Join(folder, $"{name}.cs"), source);

		// No build server outlives the build: one would keep the folder open.
		var output = new ConcurrentQueue<string>();
		var exitCode = await DotnetCommand.RunAsync(
			["build", $"{name}.cs", "-o", name, "--disable-build-servers"], folder, TimeSpan.FromMinutes(3), output.Enqueue, output.Enqueue, CancellationToken.None);
		exitCode.Should().Be(0, string.Join(Environment.NewLine, output));

		return Path.Join(folder, name, $"{name}.dll");
	}
}
