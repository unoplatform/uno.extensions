using System.Text.Json.Serialization;

namespace Uno.Extensions.Aspire.DevServer;

/// <summary>
/// Source-generated serialization of <see cref="ServiceRelayTargets"/>, which the AppHost writes and this add-in reads.
/// </summary>
[JsonSourceGenerationOptions(PropertyNameCaseInsensitive = true)]
[JsonSerializable(typeof(ServiceRelayTargets))]
internal sealed partial class ServiceRelayTargetsJsonContext : JsonSerializerContext;
