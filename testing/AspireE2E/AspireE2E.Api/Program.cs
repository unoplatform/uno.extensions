using AspireE2E.Api;
using OpenTelemetry;
using OpenTelemetry.Trace;

var builder = WebApplication.CreateBuilder(args);

builder.Services.AddCors();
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

// The AppHost passes the WebAssembly head's origin.
if (app.Configuration["Cors:Origin"] is { } origin)
{
	app.UseCors(policy => policy
		.WithOrigins(origin)
		.AllowAnyHeader()
		.AllowAnyMethod()
		.WithExposedHeaders("X-Reply", "X-Reply-Multi", "ETag", "Content-Disposition", "Location", "X-Uncompressed-Sha", "X-E2E-Seen-Cookie", "Content-Encoding", "Content-Length"));
}

app.MapE2E();

await app.RunAsync();
