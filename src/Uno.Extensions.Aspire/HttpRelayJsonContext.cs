using System.Text.Json.Serialization;

namespace Uno.Extensions;

/// <summary>
/// Source-generated serialization of what the dev server add-in sends the app.
/// </summary>
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(HttpRelayResponseFrame))]
internal sealed partial class HttpRelayJsonContext : JsonSerializerContext;
