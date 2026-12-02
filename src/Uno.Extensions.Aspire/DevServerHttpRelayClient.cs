using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;

namespace Uno.Extensions;

/// <summary>
/// Sends requests over the dev server connection and matches each answer to its request.
/// </summary>
/// <param name="sendRequest">See <see cref="DevServerHttpRelay.Register"/>.</param>
/// <param name="sendCancel">See <see cref="DevServerHttpRelay.Register"/>.</param>
internal sealed class DevServerHttpRelayClient(
	Func<string, string, string, string, IReadOnlyDictionary<string, string[]>, byte[]?, Task<bool>> sendRequest,
	Func<string, Task> sendCancel)
{
	private const string NotConnected =
		"The dev server that relays this app's calls to the services of its Aspire AppHost is not connected. Check that the AppHost and its dev server are running.";

	private const string ConnectionLost =
		"The dev server connection that carried the request closed before its answer arrived.";

	private readonly ConcurrentDictionary<string, Pending> _pending = new(StringComparer.Ordinal);

	// The connection takes one frame at a time.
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
		var requestId = Guid.NewGuid().ToString("N");
		var pending = new Pending();
		_pending[requestId] = pending;
		try
		{
			var waited = Stopwatch.StartNew();
			while (!await TrySendAsync(pending, () => sendRequest(relayId, requestId, method, url, headers, body), cancellationToken).ConfigureAwait(false))
			{
				if (waited.Elapsed >= connectionWait)
				{
					throw new HttpRequestException(NotConnected);
				}

				await Task.Delay(retryDelay, cancellationToken).ConfigureAwait(false);
			}

			return await pending.Answer.WaitAsync(cancellationToken).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (pending.IsSent)
		{
			_ = CancelAsync(requestId);
			throw;
		}
		finally
		{
			_pending.TryRemove(requestId, out _);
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
	private async Task<bool> TrySendAsync(Pending pending, Func<Task<bool>> send, CancellationToken cancellationToken)
	{
		await _sending.WaitAsync(cancellationToken).ConfigureAwait(false);
		try
		{
			// Before the send: the answer, or the end of the connection, may arrive before the send returns.
			pending.MarkSent();
			if (await send().ConfigureAwait(false))
			{
				return true;
			}

			// Nothing was sent: a connection that closed during the attempt must not fail the next one.
			pending.MarkNotSent();
			return false;
		}
		finally
		{
			_sending.Release();
		}
	}

	// Never throws: nothing awaits it.
	private async Task CancelAsync(string requestId)
	{
		try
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
		catch (Exception)
		{
			// The connection closed: the dev server abandoned the request with it.
		}
	}

	/// <summary>A request from its first attempt to send it until it is answered, fails or is cancelled.</summary>
	private sealed class Pending
	{
		private readonly object _gate = new();
		private TaskCompletionSource<HttpRelayResponseFrame> _answer = NewAnswer();
		private bool _isSent;

		internal bool IsSent
		{
			get
			{
				lock (_gate)
				{
					return _isSent;
				}
			}
		}

		internal Task<HttpRelayResponseFrame> Answer
		{
			get
			{
				lock (_gate)
				{
					return _answer.Task;
				}
			}
		}

		internal void MarkSent()
		{
			lock (_gate)
			{
				_isSent = true;
			}
		}

		// An attempt that sent nothing leaves nothing to wait for: whatever ended it is not the answer of the next attempt.
		internal void MarkNotSent()
		{
			lock (_gate)
			{
				_isSent = false;
				if (_answer.Task.IsCompleted)
				{
					_answer = NewAnswer();
				}
			}
		}

		internal void Complete(HttpRelayResponseFrame response)
		{
			lock (_gate)
			{
				_answer.TrySetResult(response);
			}
		}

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
