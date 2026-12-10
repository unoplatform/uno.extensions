using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Uno.Extensions.Aspire.DevServer;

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

	private const string TemporarySuffix = ".tmp";

	// The files hold the dashboard's API key: only the user may read them.
	private const UnixFileMode UserOnlyFolderMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
	private const UnixFileMode UserOnlyFileMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

	// While the AppHost runs it renews its files this often; a file not renewed for StaleAfter was left by a killed one.
	private static readonly TimeSpan LeaseRenewal = TimeSpan.FromMinutes(1);
	internal static readonly TimeSpan StaleAfter = TimeSpan.FromMinutes(5);

	internal static string DestinationPath(UnoHeadResource head) => TelemetryDestinationFile.PathOf(head.TelemetryRelayId);

	// The files the dev server add-in reads for the head: where its telemetry goes, and the services its calls are relayed to.
	private static string[] RelayFiles(UnoHeadResource head) => [DestinationPath(head), ServiceRelay.TargetsPath(head)];

	// The files hold only while this AppHost runs: its dashboard, key and services go with it. A killed AppHost cannot delete
	// its files, so the next one removes those it stopped renewing.
	internal static void RemoveOutsideTheRun(IDistributedApplicationBuilder builder, UnoHeadResource head) =>
		builder.Eventing.Subscribe<BeforeStartEvent>((@event, _) =>
		{
			var logger = @event.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(UnoProjectBuilderExtensions));
			RemoveStale(TelemetryDestinationFile.Folder, DateTime.UtcNow, logger);
			RemoveStale(ServiceRelayFile.Folder, DateTime.UtcNow, logger, ServiceRelayFile.StaleAfter);
			var lease = new Timer(_ => RenewLease(head, logger), null, LeaseRenewal, LeaseRenewal);
			@event.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(() =>
			{
				lease.Dispose();
				Delete(head, logger);
			});
			return Task.CompletedTask;
		});

	/// <summary>
	/// Removes the destinations and half-written files in <paramref name="folder"/> not renewed for <see cref="StaleAfter"/>.
	/// </summary>
	internal static void RemoveStale(string folder, DateTime now, ILogger logger, TimeSpan? staleAfter = null)
	{
		if (!Directory.Exists(folder))
		{
			return;
		}

		foreach (var path in Directory.EnumerateFiles(folder))
		{
			try
			{
				if (now - File.GetLastWriteTimeUtc(path) > (staleAfter ?? StaleAfter))
				{
					File.Delete(path);
				}
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
			{
				logger.LogWarning("A dev server relay file left by a stopped AppHost could not be removed ({ErrorType}).", exception.GetType().Name);
			}
		}
	}

	/// <summary>
	/// Writes <paramref name="destination"/> to <paramref name="path"/> without ever leaving a half-written file, readable by the
	/// user only.
	/// </summary>
	internal static void Write(string path, TelemetryDestination destination) =>
		Write(path, destination, TelemetryDestinationJsonContext.Default.TelemetryDestination);

	/// <summary>
	/// Writes <paramref name="value"/> to <paramref name="path"/> without ever leaving a half-written file, readable by the
	/// user only.
	/// </summary>
	internal static void Write<T>(string path, T value, JsonTypeInfo<T> typeInfo)
	{
		var folder = Path.GetDirectoryName(path) ?? throw new ArgumentException("The path has no directory.", nameof(path));
		if (OperatingSystem.IsWindows())
		{
			Directory.CreateDirectory(folder);
		}
		else
		{
			Directory.CreateDirectory(folder, UserOnlyFolderMode);
		}

		var temporaryPath = $"{path}.{Path.GetRandomFileName()}{TemporarySuffix}";
		var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
		if (!OperatingSystem.IsWindows())
		{
			options.UnixCreateMode = UserOnlyFileMode;
		}

		using (var file = new FileStream(temporaryPath, options))
		{
			JsonSerializer.Serialize(file, value, typeInfo);
		}

		try
		{
			File.Move(temporaryPath, path, overwrite: true);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			File.Delete(temporaryPath);
			throw;
		}
	}

	internal static TelemetryProbeResource CreateProbe(IDistributedApplicationBuilder builder, UnoHeadResource head)
	{
		var probe = new TelemetryProbeResource($"{head.Name}-telemetry");
		builder.CreateResourceBuilder(probe).WithOtlpExporter();
		return probe;
	}

	/// <summary>
	/// Writes where the head's telemetry goes: the OTLP environment Aspire gives <paramref name="probe"/>. <c>false</c> when
	/// it cannot: telemetry is best effort, so the head starts without it.
	/// </summary>
	internal static async Task<bool> WriteAsync(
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
			logger.LogWarning(failure, "The telemetry endpoint of '{Head}' could not be resolved, so its telemetry reaches no dashboard.", head.Name);
			return false;
		}

		var environment = configuration.EnvironmentVariablesWithUnprocessed.ToDictionary(variable => variable.Key, variable => variable.Value.Item2, StringComparer.Ordinal);
		if (!environment.TryGetValue(EndpointVariable, out var endpoint) || string.IsNullOrWhiteSpace(endpoint))
		{
			logger.LogInformation("Aspire gave '{Head}' no OTLP endpoint, so its telemetry reaches no dashboard.", head.Name);
			return false;
		}

		var destination = new TelemetryDestination(
			endpoint,
			environment.GetValueOrDefault(ProtocolVariable) ?? DefaultProtocol,
			environment.GetValueOrDefault(HeadersVariable));
		return TryWrite(head, destination, logger);
	}

	internal static bool TryWrite(UnoHeadResource head, TelemetryDestination destination, ILogger logger)
	{
		try
		{
			Write(DestinationPath(head), destination);
			return true;
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			logger.LogWarning(exception, "The telemetry destination of '{Head}' could not be written to '{Path}', so its telemetry reaches no dashboard.", head.Name, DestinationPath(head));
			return false;
		}
	}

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

	/// <summary>
	/// For a head whose environment is written into the app, before its dev server is known: the relay id, which it has no other
	/// way to use, and the names under which the dashboard shows its telemetry, which Aspire leaves for the process launcher.
	/// </summary>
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

	private static void RenewLease(UnoHeadResource head, ILogger logger)
	{
		foreach (var path in RelayFiles(head))
		{
			try
			{
				if (File.Exists(path))
				{
					File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
				}
			}
			catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
			{
				// The next renewal tries again; the file counts as stale only after several failures in a row.
				logger.LogWarning("A dev server relay file for '{Head}' could not be renewed ({ErrorType}).", head.Name, exception.GetType().Name);
			}
		}
	}

	private static void Delete(UnoHeadResource head, ILogger logger)
	{
		foreach (var path in RelayFiles(head))
		{
			DeleteRelayFile(path, head.Name, logger);
		}
	}

	internal static void DeleteRelayFile(string path, string headName, ILogger logger)
	{
		try
		{
			File.Delete(path);
		}
		catch (DirectoryNotFoundException)
		{
			// Nothing was written for this relay, or its directory was already removed.
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			// The file name includes the relay id. Do not put it (or the exception text) in the log.
			logger.LogWarning("A dev server relay file for '{Head}' could not be removed ({ErrorType}).", headName, exception.GetType().Name);
		}
	}
}
