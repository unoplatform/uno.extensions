using System.Text.Json.Serialization;

namespace Aspire.Hosting;

/// <summary>
/// The output of <c>xcrun simctl list devices --json</c>: the simulators of each runtime.
/// </summary>
internal sealed record SimulatorList(
	[property: JsonPropertyName("devices")] Dictionary<string, List<Simulator>>? Devices);
