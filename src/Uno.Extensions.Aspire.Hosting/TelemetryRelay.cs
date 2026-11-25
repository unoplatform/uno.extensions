using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting;

/// <summary>
/// Sends a head's telemetry through the dev server: the head gets a relay id, and the dev server add-in of Uno.Extensions.Aspire
/// finds the dashboard's endpoint and API key under that id, in a file in the user's profile. The key never reaches the app.
/// See specs/027-aspire-support/spec.md, "Telemetry".
/// </summary>
[Experimental(UnoAppDiagnostics.ExperimentalId)]
internal static class TelemetryRelay
{
	/// <summary>The variable that carries the relay id. Uno.Extensions.Aspire reads the same name.</summary>
	internal const string RelayIdVariable = "UNO_ASPIRE_TELEMETRY_RELAY";

	internal const string ServiceNameVariable = "OTEL_SERVICE_NAME";
	internal const string ResourceAttributesVariable = "OTEL_RESOURCE_ATTRIBUTES";

	private const string EndpointVariable = "OTEL_EXPORTER_OTLP_ENDPOINT";
	private const string ProtocolVariable = "OTEL_EXPORTER_OTLP_PROTOCOL";
	private const string HeadersVariable = "OTEL_EXPORTER_OTLP_HEADERS";
	private const string DefaultProtocol = "grpc";

	// A starting head has a state already; without one the telemetry still arrives, shown apart from the head.
	private static readonly TimeSpan ResourceIdWait = TimeSpan.FromSeconds(2);

	// Part of the file name; the add-in reads only its own version. Keep in step with TelemetryDestinationFile there.
	private const string FormatVersion = "v1";

	internal static string Folder { get; } = Path.Combine(
		Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
		"Uno Platform",
		"Aspire",
		"telemetry");

	internal static string DestinationPath(UnoHeadResource head) => Path.Combine(Folder, $"{head.TelemetryRelayId}.{FormatVersion}.json");

	// The file holds only while this AppHost runs: its dashboard and key go with it.
	internal static void RemoveOutsideTheRun(IDistributedApplicationBuilder builder, UnoHeadResource head) =>
		builder.Eventing.Subscribe<BeforeStartEvent>((@event, _) =>
		{
			var logger = @event.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(UnoProjectBuilderExtensions));
			Delete(head, logger);
			@event.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(() => Delete(head, logger));
			return Task.CompletedTask;
		});

	internal static TelemetryProbeResource CreateProbe(IDistributedApplicationBuilder builder, UnoHeadResource head)
	{
		var probe = new TelemetryProbeResource($"{head.Name}-telemetry");
		builder.CreateResourceBuilder(probe).WithOtlpExporter();
		return probe;
	}

	/// <summary>
	/// Writes where the head's telemetry goes: the OTLP environment Aspire gives <paramref name="probe"/>.
	/// </summary>
	internal static async Task WriteAsync(
		UnoHeadResource head,
		TelemetryProbeResource probe,
		DistributedApplicationExecutionContext executionContext,
		ILogger logger,
		CancellationToken cancellationToken)
	{
		var configuration = await ExecutionConfigurationBuilder.Create(probe)
			.WithEnvironmentVariablesConfig()
			.BuildAsync(executionContext, logger, cancellationToken)
			.ConfigureAwait(false);

		if (configuration.Exception is { } failure)
		{
			throw new DistributedApplicationException($"The telemetry endpoint of '{head.Name}' could not be resolved: {failure.Message}", failure);
		}

		var environment = configuration.EnvironmentVariablesWithUnprocessed.ToDictionary(variable => variable.Key, variable => variable.Value.Item2, StringComparer.Ordinal);
		if (!environment.TryGetValue(EndpointVariable, out var endpoint) || string.IsNullOrWhiteSpace(endpoint))
		{
			logger.LogInformation("Aspire gave '{Head}' no OTLP endpoint, so its telemetry reaches no dashboard.", head.Name);
			return;
		}

		var destination = new TelemetryDestination(
			endpoint,
			environment.GetValueOrDefault(ProtocolVariable) ?? DefaultProtocol,
			environment.GetValueOrDefault(HeadersVariable));
		BakedEnvironment.Write(head.Name, DestinationPath(head), JsonSerializer.Serialize(destination, TelemetryJsonContext.Default.TelemetryDestination));
	}

	/// <summary>
	/// For a head whose environment is written into the app, before its dev server is known: the relay id, which it has no other
	/// way to use, and the names under which the dashboard shows its telemetry, which Aspire leaves for the process launcher.
	/// </summary>
	/// <summary>
	/// The id the dashboard knows the head by, from the state of the starting head; its name when no state is known yet.
	/// </summary>
	internal static async Task<string> ResourceIdAsync(UnoHeadResource head, ResourceNotificationService notifications, CancellationToken cancellationToken)
	{
		using var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		wait.CancelAfter(ResourceIdWait);
		try
		{
			var current = await notifications.WaitForResourceAsync(head.Name, _ => true, wait.Token).ConfigureAwait(false);
			return current.ResourceId;
		}
		catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
		{
			return head.Name;
		}
	}

	/// <param name="head">The head.</param>
	/// <param name="resourceId">The id the dashboard knows the head by: its name and an instance suffix.</param>
	internal static IEnumerable<KeyValuePair<string, string>> ClientVariables(UnoHeadResource head, string resourceId)
	{
		yield return new(RelayIdVariable, head.TelemetryRelayId);
		yield return new(ServiceNameVariable, head.Name);

		// The dashboard matches telemetry to the resource whose id is "<service name>-<instance id>".
		if (resourceId.StartsWith($"{head.Name}-", StringComparison.Ordinal))
		{
			yield return new(ResourceAttributesVariable, $"service.instance.id={resourceId[(head.Name.Length + 1)..]}");
		}
	}

	private static void Delete(UnoHeadResource head, ILogger logger)
	{
		try
		{
			File.Delete(DestinationPath(head));
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			logger.LogWarning(exception, "The telemetry destination of '{Head}' could not be removed from '{Path}'.", head.Name, DestinationPath(head));
		}
	}
}
