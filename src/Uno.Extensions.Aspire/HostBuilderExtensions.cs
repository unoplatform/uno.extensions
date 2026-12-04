using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Uno.Extensions.Http;

namespace Uno.Extensions;

/// <summary>
/// Extensions that let an app take part in an Aspire-orchestrated solution.
/// </summary>
public static class HostBuilderExtensions
{
	private const string OtlpEndpointKey = "OTEL_EXPORTER_OTLP_ENDPOINT";

	private static readonly object OptionsKey = typeof(AspireOptions);

	/// <summary>
	/// Adds service discovery and the standard resilience handler to every <see cref="HttpClient"/>,
	/// and exports OpenTelemetry in the Development environment when an OTLP endpoint is configured.
	/// The app's counterpart of the <c>AddServiceDefaults()</c> call the Aspire template generates for a service.
	/// </summary>
	/// <remarks>
	/// <list type="bullet">
	/// <item><description>A service Aspire passes addresses for uses those only: they replace that service's section of the app's settings files.</description></item>
	/// <item><description>The resilience handler applies to every client, authentication, upload and download ones
	/// included: each attempt times out after 10 seconds, the whole request after 30, and a circuit breaker stops
	/// calls for 5 seconds when 10% of at least 100 calls in 30 seconds fail. Change it with
	/// <see cref="AspireOptions.ConfigureResilience"/>, or turn it off with
	/// <see cref="AspireOptions.UseResilience"/>.</description></item>
	/// <item><description>Unsafe methods (<c>POST</c>, <c>PUT</c>, <c>PATCH</c>, <c>DELETE</c>) are never retried.</description></item>
	/// <item><description>Kiota clients stop adding their own retries, so a request is retried by one layer only.</description></item>
	/// <item><description>Telemetry is exported only in the Development environment, unless
	/// <see cref="AspireOptions.ExportTelemetryInAllEnvironments"/> is set, and never on WebAssembly.</description></item>
	/// <item><description>Every call changes the same options, in call order, and the parts are added when the host is
	/// built. A library can call it first and the app change its choice afterwards.</description></item>
	/// </list>
	/// </remarks>
	/// <param name="builder">The host builder to configure.</param>
	/// <param name="configure">Turns the resilience handler or the telemetry off, or changes the resilience handler.</param>
	/// <returns>The same <see cref="IHostBuilder"/> for chaining.</returns>
	public static IHostBuilder UseAspire(this IHostBuilder builder, Action<AspireOptions>? configure = null)
	{
		ArgumentNullException.ThrowIfNull(builder);

		var isFirstCall = !builder.Properties.TryGetValue(OptionsKey, out var stored);
		var options = stored as AspireOptions ?? new AspireOptions();
		builder.Properties[OptionsKey] = options;
		configure?.Invoke(options);

		// Set at call time, not in ConfigureServices: client registrations read it whatever the call order.
		builder.Properties[HttpRetryOwnership.ResilienceHandlerKey] = options.UseResilience;

		if (!isFirstCall)
		{
			return builder;
		}

		// A host configuration step runs before every app configuration step, so the source added here comes after
		// the app's settings files whatever the call order.
		builder.ConfigureHostConfiguration(_ => builder.ConfigureAppConfiguration((_, config) =>
			config.Add(new ServiceAddresses())));

		return builder.ConfigureServices((context, services) =>
		{
			services.AddServiceDiscovery();
			services.ConfigureHttpClientDefaults(http =>
			{
				if (options.UseResilience)
				{
					http.AddStandardResilienceHandler(resilience =>
					{
						resilience.Retry.DisableForUnsafeHttpMethods();
						options.ConfigureResilience?.Invoke(resilience);
					});
				}

				http.AddServiceDiscovery();
			});

			// Inline so the linker folds it and drops the OpenTelemetry path on WebAssembly.
			if (OperatingSystem.IsBrowser())
			{
				return;
			}

			if (ShouldExportTelemetry(options, context))
			{
				AddOpenTelemetry(services);
			}
		});
	}

	private static bool ShouldExportTelemetry(AspireOptions options, HostBuilderContext context) =>
		options.UseTelemetry
		&& !string.IsNullOrWhiteSpace(context.Configuration[OtlpEndpointKey])
		&& (options.ExportTelemetryInAllEnvironments || context.HostingEnvironment.IsDevelopment());

	private static void AddOpenTelemetry(IServiceCollection services)
	{
		services.AddLogging(logging => logging.AddOpenTelemetry(options =>
		{
			options.IncludeFormattedMessage = true;
			options.IncludeScopes = true;
		}));

		services.AddOpenTelemetry()
			.WithMetrics(metrics => metrics.AddHttpClientInstrumentation().AddRuntimeInstrumentation())
			.WithTracing(tracing => tracing.AddHttpClientInstrumentation())
			.UseOtlpExporter();
	}
}
