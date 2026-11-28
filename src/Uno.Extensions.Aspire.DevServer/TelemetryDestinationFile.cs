using System.Text.Json;

namespace Uno.Extensions.Aspire.DevServer;

/// <summary>
/// The file in which the Aspire AppHost tells this add-in where a head's telemetry goes. It holds the dashboard's API key, so
/// it stays in the user's profile and never reaches the app, which only knows the relay id.
/// </summary>
/// <remarks>
/// Uno.Extensions.Aspire.Hosting compiles this file too, and writes to <see cref="PathOf"/>: change <see cref="FormatVersion"/>
/// with the format.
/// </remarks>
internal static class TelemetryDestinationFile
{
	internal const string FormatVersion = "v1";

	internal static string Folder { get; } = Path.Combine(
		Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
		"Uno Platform",
		"Aspire",
		"telemetry");

	internal static string PathOf(string relayId) => Path.Combine(Folder, $"{relayId}.{FormatVersion}.json");

	/// <summary>
	/// The destination of <paramref name="relayId"/>, or <c>null</c> when the id is malformed or the AppHost wrote no file.
	/// </summary>
	/// <exception cref="IOException">The file could not be read.</exception>
	/// <exception cref="JsonException">The file is not a destination.</exception>
	internal static TelemetryDestination? Read(string relayId)
	{
		// The id comes from the app: only a bare GUID may become part of a path.
		if (!Guid.TryParseExact(relayId, "N", out _))
		{
			return null;
		}

		var path = PathOf(relayId);
		if (!File.Exists(path))
		{
			return null;
		}

		return JsonSerializer.Deserialize(File.ReadAllText(path), TelemetryDestinationJsonContext.Default.TelemetryDestination);
	}
}
