using System.Text.Json.Serialization;

namespace Uno.Extensions.Aspire.DevServer;

/// <summary>
/// Source-generated serialization of <see cref="TelemetryDestination"/>, which the AppHost writes and this add-in reads.
/// </summary>
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(TelemetryDestination))]
internal sealed partial class TelemetryDestinationJsonContext : JsonSerializerContext;
