namespace Aspire.Hosting;

/// <summary>
/// Where a head's telemetry goes: the OTLP endpoint Aspire gave it. The dev server add-in of Uno.Extensions.Aspire reads it.
/// </summary>
/// <remarks>Keep in step with TelemetryDestination in Uno.Extensions.Aspire.DevServer.</remarks>
/// <param name="Endpoint">The value of <c>OTEL_EXPORTER_OTLP_ENDPOINT</c>.</param>
/// <param name="Protocol">The value of <c>OTEL_EXPORTER_OTLP_PROTOCOL</c>.</param>
/// <param name="Headers">The value of <c>OTEL_EXPORTER_OTLP_HEADERS</c>, which carries the dashboard's API key.</param>
internal sealed record TelemetryDestination(string Endpoint, string Protocol, string? Headers);
