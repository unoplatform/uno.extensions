using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting;

/// <summary>
/// Never added to the model: resolves the OTLP environment Aspire gives a resource, for the dev server to forward a head's
/// telemetry with, without putting the dashboard's key in the environment of a head that has no use for it.
/// </summary>
/// <param name="name">A name for the probe, after its head.</param>
internal sealed class TelemetryProbeResource(string name) : Resource(name), IResourceWithEnvironment;
