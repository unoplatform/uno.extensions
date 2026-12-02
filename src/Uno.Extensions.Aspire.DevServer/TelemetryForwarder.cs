using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Uno.Extensions.Aspire.DevServer;

/// <summary>
/// Sends the exports of an app's heads to the dashboard of the AppHost that runs them.
/// </summary>
internal sealed class TelemetryForwarder(ILogger logger, HttpMessageHandler handler) : IDisposable
{
	// An export is small and the dashboard local: a slow one is a stopped one.
	private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

	// A stopped dashboard holds each request until the timeout: past this many, exports are dropped instead of piling up.
	internal const int MaxInFlight = 16;

	private readonly HttpClient _client = new(handler) { Timeout = Timeout };
	private readonly ConcurrentDictionary<string, TelemetryDestination> _destinations = new(StringComparer.Ordinal);

	// One warning per head and reason: an export fails again every few seconds while the dashboard is gone, and an early
	// failure must not hide a later one of another kind.
	private readonly ConcurrentDictionary<(string RelayId, string Message), bool> _warned = new();

	private int _inFlight;

	/// <summary>
	/// Delivers <paramref name="export"/>. Never throws: telemetry is best effort, and a failure is logged.
	/// </summary>
	internal async Task ForwardAsync(TelemetryExport export)
	{
		if (Interlocked.Increment(ref _inFlight) > MaxInFlight)
		{
			Interlocked.Decrement(ref _inFlight);
			Warn(export.RelayId, "The Aspire dashboard is not keeping up with telemetry relay {RelayId}: its {Signal} is dropped.", export.RelayId, export.Signal);
			return;
		}

		try
		{
			if (FindDestination(export.RelayId) is not { } destination)
			{
				Warn(export.RelayId, "No Aspire AppHost runs the head with telemetry relay {RelayId}: its telemetry is dropped. Start the head from the AppHost again.", export.RelayId);
				return;
			}

			using var request = OtlpRequest.Create(destination, export.Signal, export.Payload);
			if (request is null)
			{
				Warn(export.RelayId, "Dropped telemetry of the unknown OTLP signal {Signal}.", export.Signal);
				return;
			}

			using var response = await _client.SendAsync(request).ConfigureAwait(false);
			// The gRPC status is in the trailers, which follow the content.
			await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
			if (!OtlpRequest.IsAccepted(response))
			{
				Warn(export.RelayId, "The Aspire dashboard refused the {Signal} of telemetry relay {RelayId}: HTTP {Status}.", export.Signal, export.RelayId, (int)response.StatusCode);
			}
		}
		catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException or IOException or JsonException)
		{
			Warn(export.RelayId, "The {Signal} of telemetry relay {RelayId} could not reach the Aspire dashboard: {Reason}", export.Signal, export.RelayId, exception.Message);
		}
		catch (ObjectDisposedException)
		{
			// The connection closed while the export was on its way.
		}
		catch (Exception exception)
		{
			logger.LogError(exception, "Forwarding the {Signal} of telemetry relay {RelayId} failed.", export.Signal, export.RelayId);
		}
		finally
		{
			Interlocked.Decrement(ref _inFlight);
		}
	}

	public void Dispose() => _client.Dispose();

	// Only a found destination is kept: the AppHost may write the file after the app's first export.
	private TelemetryDestination? FindDestination(string relayId)
	{
		if (_destinations.TryGetValue(relayId, out var known))
		{
			return known;
		}

		return TelemetryDestinationFile.Read(relayId) is { } read ? _destinations.GetOrAdd(relayId, read) : null;
	}

	private void Warn(string relayId, string message, params object?[] arguments)
	{
		var level = _warned.TryAdd((relayId, message), true) ? LogLevel.Warning : LogLevel.Debug;
		if (logger.IsEnabled(level))
		{
#pragma warning disable CA2254 // The template is one of the constants above.
			logger.Log(level, message, arguments);
#pragma warning restore CA2254
		}
	}
}
