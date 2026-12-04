using System.Text.Json.Serialization;

namespace Uno.Extensions.Aspire.DevServer;

/// <summary>
/// Source-generated serialization of what the app sends this add-in.
/// </summary>
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(TelemetryExport))]
internal sealed partial class TelemetryJsonContext : JsonSerializerContext;
