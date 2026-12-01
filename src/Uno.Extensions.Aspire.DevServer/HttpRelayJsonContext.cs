using System.Text.Json.Serialization;

namespace Uno.Extensions.Aspire.DevServer;

/// <summary>
/// Source-generated serialization of the HTTP frames the app sends this add-in.
/// </summary>
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(HttpRelayRequest))]
[JsonSerializable(typeof(HttpRelayCancel))]
internal sealed partial class HttpRelayJsonContext : JsonSerializerContext;
