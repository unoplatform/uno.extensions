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

	// The connection takes one frame at a time.
	private readonly SemaphoreSlim _answering = new(1, 1);

	/// <param name="server">The connection of the app: its answers go back through it.</param>
	/// <param name="loggerFactory">The dev server's logging.</param>
	public HttpRelayProcessor(IRemoteControlServer server, ILoggerFactory loggerFactory)
		: this(server.SendFrame, loggerFactory.CreateLogger(LoggerName), HttpRelayForwarder.CreateHandler())
	{
	}

	internal HttpRelayProcessor(Func<IMessage, Task> answer, ILogger logger, HttpMessageHandler handler, TimeSpan? timeout = null)
	{
		_answer = answer;
		_logger = logger;
		_forwarder = new HttpRelayForwarder(logger, handler, timeout);
	}

	public string Scope => HttpRelayRequest.Scope;

	public Task ProcessFrame(Frame frame)
	{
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
		catch (JsonException exception)
		{
			_logger.LogWarning(exception, "Dropped a malformed {Frame} frame.", frame.Name);
		}

		return Task.CompletedTask;
	}

	public Task ProcessIdeMessage(IdeMessage message, CancellationToken ct) => Task.CompletedTask;

	public void Dispose()
	{
		_forwarder.Dispose();
		_answering.Dispose();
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
		if (await _forwarder.ForwardAsync(request).ConfigureAwait(false) is { } response)
		{
			await AnswerAsync(response).ConfigureAwait(false);
		}
	}

	// Never throws: nothing awaits it.
	private async Task AnswerAsync(HttpRelayResponse response)
	{
		try
		{
			await _answering.WaitAsync().ConfigureAwait(false);
			try
			{
				await _answer(response).ConfigureAwait(false);
			}
			finally
			{
				_answering.Release();
			}
		}
		catch (ObjectDisposedException)
		{
			// The connection closed while the request was on its way.
		}
		catch (Exception exception)
		{
			_logger.LogDebug(exception, "The answer to a request could not be sent: the app's connection closed.");
		}
	}
}
