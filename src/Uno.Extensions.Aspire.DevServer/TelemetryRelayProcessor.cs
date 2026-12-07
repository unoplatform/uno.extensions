using System.Text.Json;
using Microsoft.Extensions.Logging;
using Uno.Extensions.Aspire.DevServer;
using Uno.UI.RemoteControl.HotReload.Messages;
using Uno.UI.RemoteControl.Host;
using Uno.UI.RemoteControl.Messaging.IdeChannel;

[assembly: ServerProcessor(typeof(TelemetryRelayProcessor))]

namespace Uno.Extensions.Aspire.DevServer;

/// <summary>
/// Receives the telemetry an app started by an Aspire AppHost sends over its dev server connection, and forwards it to the
/// AppHost's dashboard. See specs/027-aspire-support/spec.md, "Telemetry".
/// </summary>
/// <remarks>Created by the dev server for each app connection that asks for it.</remarks>
internal sealed class TelemetryRelayProcessor(ILoggerFactory loggerFactory) : IServerProcessor
{
	private readonly ILogger _logger = loggerFactory.CreateLogger("Uno.Extensions.Aspire.DevServer");
	// The dashboard is local and the requests carry its API key: no proxy, no redirect.
	private readonly TelemetryForwarder _forwarder = new(
		loggerFactory.CreateLogger("Uno.Extensions.Aspire.DevServer"),
		new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });

	public string Scope => TelemetryExport.Scope;

	public Task ProcessFrame(Frame frame)
	{
		if (frame.Name != TelemetryExport.FrameName)
		{
			return Task.CompletedTask;
		}

		// The dev server listens on every interface, so anyone on the network can send frames: drop them quietly, and an
		// oversized one before it is read.
		if (frame.Content.Length > TelemetryExport.MaxContentLength)
		{
			_logger.LogDebug("Dropped a telemetry export longer than {MaxLength} characters.", TelemetryExport.MaxContentLength);
			return Task.CompletedTask;
		}

		TelemetryExport? export;
		try
		{
			export = JsonSerializer.Deserialize(frame.Content, TelemetryJsonContext.Default.TelemetryExport);
		}
		catch (JsonException exception)
		{
			_logger.LogDebug(exception, "Dropped a malformed telemetry export.");
			return Task.CompletedTask;
		}

		if (export is not { IsWellFormed: true })
		{
			_logger.LogDebug("Dropped a telemetry export with no valid relay id, signal or payload.");
			return Task.CompletedTask;
		}

		// Not awaited: the dev server handles the connection's frames one at a time, Hot Reload ones included.
		_ = _forwarder.ForwardAsync(export);
		return Task.CompletedTask;
	}

	public Task ProcessIdeMessage(IdeMessage message, CancellationToken ct) => Task.CompletedTask;

	public void Dispose() => _forwarder.Dispose();
}
