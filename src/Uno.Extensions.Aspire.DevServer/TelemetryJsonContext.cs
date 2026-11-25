using System.Text.Json.Serialization;

namespace Uno.Extensions.Aspire.DevServer;

/// <summary>
/// Source-generated serialization of what the app and the AppHost send this add-in.
/// </summary>
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(TelemetryExport))]
[JsonSerializable(typeof(TelemetryDestination))]
internal sealed partial class TelemetryJsonContext : JsonSerializerContext;
