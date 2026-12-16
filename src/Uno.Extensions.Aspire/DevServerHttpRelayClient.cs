using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace Uno.Extensions;

/// <summary>
/// Sends requests over the dev server connection and matches each answer to its request.
/// </summary>
/// <param name="sendRequest">See <see cref="DevServerHttpRelay.Register"/>.</param>
/// <param name="sendCancel">See <see cref="DevServerHttpRelay.Register"/>.</param>
/// <param name="requestTimeout">Bounds how long to wait for the transport and its answer.</param>
internal sealed class DevServerHttpRelayClient(
	Func<string, string, string, string, IReadOnlyDictionary<string, string[]>, byte[]?, Task<bool>> sendRequest,
	Func<string, Task> sendCancel,
	TimeSpan? requestTimeout = null)
{
	private const string NotConnected =
		"The dev server that relays this app's calls to the services of its Aspire AppHost is not connected. Check that the AppHost and its dev server are running.";

	private const string ConnectionLost =
		"The dev server connection that carried the request closed before its answer arrived.";

	// Slightly longer than the add-in's 100-second forwarding timeout so its answer can arrive.
	private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(105);

	private readonly ConcurrentDictionary<string, Pending> _pending = new(StringComparer.Ordinal);

	// Serialize HTTP relay writes (including late cancels). Other DevServer scopes have their own send path.
	private readonly SemaphoreSlim _sending = new(1, 1);

	/// <summary>
	/// Sends a request and waits for its answer.
	/// </summary>
	/// <param name="relayId">The relay id the Aspire AppHost gave the head.</param>
	/// <param name="method">The HTTP method.</param>
	/// <param name="url">The placeholder address, with the path and query of the request.</param>
	/// <param name="headers">The request and content headers.</param>
	/// <param name="body">The request body, if any.</param>
	/// <param name="connectionWait">How long to wait for the dev server to connect before failing.</param>
	/// <param name="retryDelay">How long to wait between two attempts while it is not connected.</param>
	/// <param name="cancellationToken">Stops waiting, and tells the dev server so.</param>
	/// <exception cref="HttpRequestException">The dev server is not connected, or its connection closed meanwhile.</exception>
	internal async Task<HttpRelayResponseFrame> SendAsync(
		string relayId,
		string method,
		string url,
		IReadOnlyDictionary<string, string[]> headers,
		byte[]? body,
		TimeSpan connectionWait,
		TimeSpan retryDelay,
		CancellationToken cancellationToken)
	{
		using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
		deadline.CancelAfter(requestTimeout ?? DefaultRequestTimeout);
		var callToken = deadline.Token;
		var requestId = Guid.NewGuid().ToString("N");
		var pending = new Pending();
		_pending[requestId] = pending;
		Task<bool>? sending = null;
		try
		{
			var waited = Stopwatch.StartNew();
			while (true)
			{
				sending = SendFrameAsync(pending, () => sendRequest(relayId, requestId, method, url, headers, body), callToken);
				if (await sending.WaitAsync(callToken).ConfigureAwait(false))
				{
					break;
				}

				if (waited.Elapsed >= connectionWait)
				{
					throw new HttpRequestException(NotConnected);
				}

				await Task.Delay(retryDelay, callToken).ConfigureAwait(false);
			}

			return await pending.Answer.WaitAsync(callToken).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (callToken.IsCancellationRequested)
		{
			if (sending is not null)
			{
				_ = CancelIfSentAsync(requestId, sending);
			}

			cancellationToken.ThrowIfCancellationRequested();
			throw new HttpRequestException("Timed out waiting for the dev server HTTP relay to send or answer the request.");
		}
		finally
		{
			_pending.TryRemove(requestId, out _);
			pending.Stop();
		}
	}

	/// <summary>
	/// Completes the request <paramref name="content"/> answers. Called from the connection's receive loop: the request
	/// continues on another thread.
	/// </summary>
	internal void Receive(string content)
	{
		HttpRelayResponseFrame? response;
		try
		{
			response = JsonSerializer.Deserialize(content, HttpRelayJsonContext.Default.HttpRelayResponseFrame);
		}
		catch (JsonException)
		{
			// Not an answer this version reads: the request it was for fails on its own timeout.
			return;
		}

		if (response?.RequestId is { } requestId && _pending.TryGetValue(requestId, out var pending))
		{
			pending.Complete(response);
		}
	}

	/// <summary>
	/// Fails the requests already sent: their answers went with the connection.
	/// </summary>
	internal void Disconnected()
	{
		foreach (var pending in _pending.Values)
		{
			pending.FailIfSent(new HttpRequestException(ConnectionLost));
		}
	}

	// False when the dev server is not connected.
	private async Task<bool> SendFrameAsync(Pending pending, Func<Task<bool>> send, CancellationToken cancellationToken)
	{
		await _sending.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			cancellationToken.ThrowIfCancellationRequested();
			// Keep the gate until the write finishes, even if the caller has stopped waiting.
			if (!await OffTheCallersContext(send).ConfigureAwait(false))
			{
				return false;
			}

			// Only now: a disconnect reported during a send is taken as the loss of the connection before the one the
			// request went out on. See unoplatform/uno.extensions#3348.
			pending.MarkSent();
			return true;
		}
		finally
		{
			_sending.Release();
		}
	}

	// Until the send returns a disconnect does not fail the request: its continuations must not queue behind the caller's
	// context, such as a busy UI thread.
	private static Task<bool> OffTheCallersContext(Func<Task<bool>> send)
	{
		var callersContext = SynchronizationContext.Current;
		SynchronizationContext.SetSynchronizationContext(null);
		try
		{
			return send();
		}
		finally
		{
			SynchronizationContext.SetSynchronizationContext(callersContext);
		}
	}

	private async Task CancelIfSentAsync(string requestId, Task<bool> sending)
	{
		// The caller has already stopped waiting. Observe any late transport failure and cancel only a sent request.
		await ((Task)sending).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
		if (sending.IsCompletedSuccessfully && await sending.ConfigureAwait(false))
		{
			// Cancellation is best effort; a closed connection can't carry the frame.
			await SendCancelAsync(requestId).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
		}
	}

	private async Task SendCancelAsync(string requestId)
	{
		await _sending.WaitAsync().ConfigureAwait(false);
		try
		{
			await sendCancel(requestId).ConfigureAwait(false);
		}
		finally
		{
			_sending.Release();
		}
	}

	/// <summary>A request from its first attempt to send it until it is answered, fails or is cancelled.</summary>
	private sealed class Pending
	{
		private readonly object _gate = new();
		private readonly TaskCompletionSource<HttpRelayResponseFrame> _answer = NewAnswer();
		private bool _isSent;
		private bool _stopped;

		internal Task<HttpRelayResponseFrame> Answer => _answer.Task;

		internal void MarkSent()
		{
			lock (_gate)
			{
				_isSent = !_stopped;
			}
		}

		internal void Stop()
		{
			lock (_gate)
			{
				_stopped = true;
				_isSent = false;
				_ = _answer.Task.Exception;
			}
		}

		internal void Complete(HttpRelayResponseFrame response) => _answer.TrySetResult(response);

		internal void FailIfSent(Exception exception)
		{
			lock (_gate)
			{
				if (_isSent)
				{
					_answer.TrySetException(exception);
				}
			}
		}

		// The answer arrives on the connection's receive loop, which must not run the request's continuation.
		private static TaskCompletionSource<HttpRelayResponseFrame> NewAnswer() => new(TaskCreationOptions.RunContinuationsAsynchronously);
	}
}
