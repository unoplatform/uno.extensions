namespace Uno.Extensions.Aspire.DevServer;

/// <summary>
/// Where the Aspire AppHost receives a head's telemetry: its dashboard's OTLP endpoint.
/// </summary>
/// <remarks>
/// Uno.Extensions.Aspire.Hosting compiles this file too, and writes the destination with it.
/// </remarks>
/// <param name="Endpoint">The value of <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> Aspire gave the head.</param>
/// <param name="Protocol">The value of <c>OTEL_EXPORTER_OTLP_PROTOCOL</c>: <c>grpc</c> or <c>http/protobuf</c>.</param>
/// <param name="Headers">The value of <c>OTEL_EXPORTER_OTLP_HEADERS</c>, which carries the dashboard's API key.</param>
internal sealed record TelemetryDestination(string Endpoint, string Protocol, string? Headers)
{
	// Security: Headers holds the dashboard's API key, so ToString leaves it out.
	private bool PrintMembers(System.Text.StringBuilder builder)
	{
		builder.Append("Endpoint = ").Append(Endpoint).Append(", Protocol = ").Append(Protocol);
		return true;
	}
}
