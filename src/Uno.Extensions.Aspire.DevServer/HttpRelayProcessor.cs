using System.Text.Json;
using Microsoft.Extensions.Logging;
using Uno.Extensions.Aspire.DevServer;
using Uno.UI.RemoteControl;
using Uno.UI.RemoteControl.HotReload.Messages;
using Uno.UI.RemoteControl.Host;
using Uno.UI.RemoteControl.Messaging.IdeChannel;

[assembly: ServerProcessor(typeof(HttpRelayProcessor))]

namespace Uno.Extensions.Aspire.DevServer;

/// <summary>
/// Receives the HTTP requests an app started by an Aspire AppHost sends over its dev server connection, sends them to the
/// services of the AppHost, and answers over the same connection. See specs/027-aspire-support/spec.md, "API calls through
/// the dev server".
/// </summary>
/// <remarks>Created by the dev server for each app connection that asks for it.</remarks>
internal sealed class HttpRelayProcessor : IServerProcessor
{
	private const string LoggerName = "Uno.Extensions.Aspire.DevServer";

	private readonly Func<IMessage, Task> _answer;
	private readonly ILogger _logger;
	private readonly HttpRelayForwarder _forwarder;

	// Serialize only this processor's HTTP answers, not sends in other DevServer scopes.
	private readonly SemaphoreSlim _answering = new(1, 1);
	private readonly CancellationTokenSource _closed = new();
	private readonly CancellationToken _connectionClosed;
	private int _disposed;

	/// <param name="server">The connection of the app: its answers go back through it.</param>
	/// <param name="loggerFactory">The dev server's logging.</param>
	public HttpRelayProcessor(IRemoteControlServer server, ILoggerFactory loggerFactory)
		: this(server.SendFrame, loggerFactory.CreateLogger(LoggerName), HttpRelayForwarder.CreateHandler())
	{
	}

	internal HttpRelayProcessor(Func<IMessage, Task> answer, ILogger logger, HttpMessageHandler handler, TimeSpan? timeout = null)
	{
		_answer = answer;
		_connectionClosed = _closed.Token;
		_logger = logger;
		_forwarder = new HttpRelayForwarder(logger, handler, timeout);
	}

	public string Scope => HttpRelayRequest.FrameScope;

	public Task ProcessFrame(Frame frame)
	{
		if (_connectionClosed.IsCancellationRequested)
		{
			return Task.CompletedTask;
		}

		try
		{
			switch (frame.Name)
			{
				case HttpRelayRequest.FrameName:
					Forward(JsonSerializer.Deserialize(frame.Content, HttpRelayJsonContext.Default.HttpRelayRequest));
					break;
				case HttpRelayCancel.FrameName:
					if (JsonSerializer.Deserialize(frame.Content, HttpRelayJsonContext.Default.HttpRelayCancel) is { RequestId: { } requestId })
					{
						_forwarder.Cancel(requestId);
					}

					break;
			}
		}
		catch (JsonException)
		{
			_logger.LogDebug("Dropped a malformed HTTP relay frame.");
		}

		return Task.CompletedTask;
	}

	public Task ProcessIdeMessage(IdeMessage message, CancellationToken ct) => Task.CompletedTask;

	public void Dispose()
	{
		if (Interlocked.Exchange(ref _disposed, 1) == 0)
		{
			_closed.Cancel();
			_forwarder.Dispose();
			_closed.Dispose();
		}
	}

	private void Forward(HttpRelayRequest? request)
	{
		if (request is not { HasRequestId: true })
		{
			_logger.LogDebug("Dropped a request with no valid id: it cannot be answered.");
			return;
		}

		// Not awaited: the dev server handles the connection's frames one at a time, Hot Reload ones included.
		_ = request.IsWellFormed
			? ForwardAndAnswerAsync(request)
			: AnswerAsync(HttpRelayResponse.Failed(request.RequestId, "The dev server got a request with no valid relay id, method or address."));
	}

	private async Task ForwardAndAnswerAsync(HttpRelayRequest request)
	{
		var forwarding = _forwarder.ForwardAsync(request);
		await ((Task)forwarding).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
		if (_connectionClosed.IsCancellationRequested)
		{
			return;
		}

		if (!forwarding.IsCompletedSuccessfully)
		{
			// This runs outside the read loop. Observe unexpected faults and send a generic answer without private details.
			_logger.LogError("An unexpected error occurred while forwarding an HTTP relay request.");
			await AnswerAsync(HttpRelayResponse.Failed(request.RequestId, "The dev server failed to relay the request.")).ConfigureAwait(false);
		}
		else if (await forwarding.ConfigureAwait(false) is { } response)
		{
			await AnswerAsync(response).ConfigureAwait(false);
		}
	}

	private async Task AnswerAsync(HttpRelayResponse response)
	{
		var sending = SendAnswerAsync(response);
		await sending.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
		if (sending.IsFaulted && !_connectionClosed.IsCancellationRequested)
		{
			_logger.LogDebug("An HTTP relay answer could not be sent over the dev server connection.");
		}
	}

	private async Task SendAnswerAsync(HttpRelayResponse response)
	{
		await _answering.WaitAsync(_connectionClosed).ConfigureAwait(false);
		try
		{
			_connectionClosed.ThrowIfCancellationRequested();
			await _answer(response).ConfigureAwait(false);
		}
		finally
		{
			_answering.Release();
		}
	}
}
