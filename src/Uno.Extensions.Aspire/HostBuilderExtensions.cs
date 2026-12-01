using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;
using OpenTelemetry;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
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

	// Set by Uno.Extensions.Aspire.Hosting on a head when the dev server relays its telemetry; keep the two in step.
	private const string TelemetryRelayKey = "UNO_ASPIRE_TELEMETRY_RELAY";

	// The AppHost sets a separate HTTP key even when no telemetry destination is available.
	private const string HttpRelayKey = "UNO_ASPIRE_HTTP_RELAY";

	// Never contacted: the relay handler takes every request.
	private static readonly Uri RelayEndpoint = new("http://uno-devserver.invalid/");

	// While the dev server is not connected yet, or reconnects.
	private static readonly TimeSpan RelayRetryDelay = TimeSpan.FromSeconds(1);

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
	/// <see cref="AspireOptions.ExportTelemetryInAllEnvironments"/> is set. A head the Aspire AppHost starts with a
	/// dev server sends it over the dev server connection, so a WebAssembly or Android head reaches the dashboard too; a
	/// WebAssembly app exports nothing otherwise, and metrics only off WebAssembly.</description></item>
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
			config.Add(new ServiceAddresses(useRelayedAddresses: HttpRelay() is not null))));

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

			// A head that cannot reach the AppHost's machine calls its services through the dev server.
			// The switch is tested inline so the linker folds it and drops the relay from any other app.
			if (DevServerHttpRelay.IsSupported && HttpRelay() is var (relay, httpRelayId))
			{
				services.AddSingleton<IHttpMessageHandlerBuilderFilter>(new DevServerHttpHandlerFilter(relay, httpRelayId));
			}

			// Inline so the linker folds it and drops the OpenTelemetry path on WebAssembly, unless the dev server relays it.
			if (OperatingSystem.IsBrowser() && !DevServerTelemetry.IsSupported)
			{
				return;
			}

			if (!ShouldExportTelemetry(options, context))
			{
				return;
			}

			if (context.Configuration[TelemetryRelayKey] is { Length: > 0 } relayId && DevServerTelemetry.Send is { } send)
			{
				AddRelayedOpenTelemetry(services, new DevServerTelemetryHandler(new DevServerTelemetryQueue(relayId, send, RelayRetryDelay)));
			}
			else if (!OperatingSystem.IsBrowser() && !string.IsNullOrWhiteSpace(context.Configuration[OtlpEndpointKey]))
			{
				AddOpenTelemetry(services);
			}
		});
	}

	// Read from the environment, where the AppHost puts it, and not from the configuration: the addresses are chosen while the
	// configuration is built, and the handler has to be there exactly when the placeholders are. Without a placeholder there
	// is nothing to relay, and the app's clients are left as they are.
	private static (DevServerHttpRelayClient Relay, string RelayId)? HttpRelay() =>
		DevServerHttpRelay.IsSupported
		&& DevServerHttpRelay.Current is { } relay
		&& Environment.GetEnvironmentVariable(HttpRelayKey) is { Length: > 0 } relayId
		&& ServiceAddresses.HasRelayedAddresses()
			? (relay, relayId)
			: null;

	private static bool ShouldExportTelemetry(AspireOptions options, HostBuilderContext context) =>
		options.UseTelemetry
		&& (options.ExportTelemetryInAllEnvironments || context.HostingEnvironment.IsDevelopment());

	// Every exporter speaks OTLP over HTTP to the handler, which sends the export over the dev server connection. The dev server
	// forwards it to the dashboard in the protocol the dashboard uses.
	private static void AddRelayedOpenTelemetry(IServiceCollection services, DevServerTelemetryHandler relay)
	{
		// A WebAssembly app has a single thread: it exports as it logs, instead of from a background thread.
		var processorType = OperatingSystem.IsBrowser() ? ExportProcessorType.Simple : ExportProcessorType.Batch;

		void UseRelay(OtlpExporterOptions exporter, string signal)
		{
			exporter.Protocol = OtlpExportProtocol.HttpProtobuf;
			exporter.Endpoint = new Uri(RelayEndpoint, signal);
			exporter.HttpClientFactory = () => new HttpClient(relay, disposeHandler: false);
			exporter.ExportProcessorType = processorType;
		}

		var telemetry = services.AddOpenTelemetry()
			.WithLogging(
				logging => logging.AddOtlpExporter((exporter, processor) =>
				{
					UseRelay(exporter, "v1/logs");
					processor.ExportProcessorType = processorType;
				}),
				options =>
				{
					options.IncludeFormattedMessage = true;
					options.IncludeScopes = true;
				})
			.WithTracing(tracing => tracing
				.AddHttpClientInstrumentation()
				.AddSource(DevServerHttpHandler.ActivitySourceName)
				.AddOtlpExporter(exporter => UseRelay(exporter, "v1/traces")));

		// Metrics are read from a background thread, which a WebAssembly app does not have.
		if (!OperatingSystem.IsBrowser())
		{
			telemetry.WithMetrics(metrics => metrics
				.AddHttpClientInstrumentation()
				.AddRuntimeInstrumentation()
				.AddOtlpExporter((exporter, _) => UseRelay(exporter, "v1/metrics")));
		}
	}

	private static void AddOpenTelemetry(IServiceCollection services)
	{
		services.AddLogging(logging => logging.AddOpenTelemetry(options =>
		{
			options.IncludeFormattedMessage = true;
			options.IncludeScopes = true;
		}));

		services.AddOpenTelemetry()
			.WithMetrics(metrics => metrics.AddHttpClientInstrumentation().AddRuntimeInstrumentation())
			.WithTracing(tracing => tracing.AddHttpClientInstrumentation().AddSource(DevServerHttpHandler.ActivitySourceName))
			.UseOtlpExporter();
	}
}
