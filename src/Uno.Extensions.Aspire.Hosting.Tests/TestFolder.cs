using System.Diagnostics;

namespace Uno.Extensions.Aspire.Hosting.Tests;

/// <summary>
/// A folder in the temp directory for the processes a test starts.
/// </summary>
internal static class TestFolder
{
	// A killed process lets go of its working folder, and of the dll it runs, shortly after.
	private static readonly TimeSpan ReleaseWait = TimeSpan.FromSeconds(30);

	internal static string Create(string prefix)
	{
		var path = Path.Join(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}");
		Directory.CreateDirectory(path);
		return path;
	}

	internal static void Delete(string path)
	{
		var waited = Stopwatch.StartNew();
		while (true)
		{
			try
			{
				Directory.Delete(path, recursive: true);
				return;
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException && waited.Elapsed < ReleaseWait)
			{
				Thread.Sleep(TimeSpan.FromMilliseconds(200));
			}
		}
	}
}
