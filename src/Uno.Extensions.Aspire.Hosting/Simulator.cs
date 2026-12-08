using System.Text.Json.Serialization;

namespace Aspire.Hosting;

/// <summary>
/// One simulator in the output of <c>xcrun simctl list devices --json</c>.
/// </summary>
internal sealed record Simulator(
	[property: JsonPropertyName("udid")] string? Udid,
	[property: JsonPropertyName("name")] string? Name,
	[property: JsonPropertyName("state")] string? State,
	[property: JsonPropertyName("isAvailable")] bool? IsAvailable = null)
{
	[JsonIgnore]
	internal string? Runtime { get; init; }
}
