using AspireE2E.Api;
using OpenTelemetry;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);

// The limit tests send bodies past the relay's 16 MB.
builder.WebHost.ConfigureKestrel(kestrel => kestrel.Limits.MaxRequestBodySize = 64 * 1024 * 1024);

// So the dashboard shows the API's span under the app's: the relayed request carries the app's traceparent.
if (!string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]))
{
	builder.Services.AddOpenTelemetry()
		.WithTracing(tracing => tracing.AddAspNetCoreInstrumentation())
		.UseOtlpExporter();
}

var app = builder.Build();

app.MapE2E();

await app.RunAsync();
