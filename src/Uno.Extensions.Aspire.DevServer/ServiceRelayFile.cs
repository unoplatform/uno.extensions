using System.Text.Json;

namespace Uno.Extensions.Aspire.DevServer;

/// <summary>
/// The file in which the Aspire AppHost tells this add-in which services a head may call through the dev server, and where
/// they are. The app only knows the relay id and the placeholders.
/// </summary>
/// <remarks>
/// Uno.Extensions.Aspire.Hosting compiles this file too, and writes to <see cref="PathOf"/>: change <see cref="FormatVersion"/>
/// with the format. See specs/027-aspire-support/spec.md, "API calls through the dev server".
/// </remarks>
internal static class ServiceRelayFile
{
	internal const string FormatVersion = "v1";

	/// <summary>
	/// What every placeholder host ends with. Uno.Extensions.Aspire recognizes the same suffix: keep the two in step.
	/// </summary>
	/// <remarks>The <c>.invalid</c> domain never resolves: an app without the relay fails on the name.</remarks>
	internal const string PlaceholderSuffix = ".uno-relay.invalid";

	internal static string Folder { get; } = Path.Combine(
		Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
		"Uno Platform",
		"Aspire",
		"services");

	internal static string PathOf(string relayId) => Path.Combine(Folder, $"{relayId}.{FormatVersion}.json");

	/// <summary>
	/// The origin a placeholder address is looked up by: its scheme and host, in lower case.
	/// </summary>
	internal static string OriginOf(Uri placeholder) => $"{placeholder.Scheme}://{placeholder.Host}";

	/// <summary>
	/// The targets of <paramref name="relayId"/>, or <c>null</c> when the id is malformed or the AppHost wrote no file.
	/// </summary>
	/// <exception cref="IOException">The file could not be read.</exception>
	/// <exception cref="JsonException">The file does not hold targets.</exception>
	internal static ServiceRelayTargets? Read(string relayId)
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

		return JsonSerializer.Deserialize(File.ReadAllText(path), ServiceRelayTargetsJsonContext.Default.ServiceRelayTargets);
	}
}
