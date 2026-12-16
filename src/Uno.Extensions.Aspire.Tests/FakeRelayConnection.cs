using System.Text.Json;

namespace Uno.Extensions.Aspire.Tests;

/// <summary>
/// Stands in for the dev server connection the bridge registers for an app's calls: records each request frame, and answers
/// as the dev server add-in would, in the JSON the dev server writes.
/// </summary>
internal sealed class FakeRelayConnection
{
	private readonly List<Sent> _requests = [];
	private readonly List<string> _cancelled = [];
	private readonly SemaphoreSlim _sent = new(0);
	private readonly SemaphoreSlim _cancellation = new(0);
	private int _sending;

	private Action<string> _receive;

	internal FakeRelayConnection()
	{
		Client = new DevServerHttpRelayClient(SendRequestAsync, SendCancelAsync);
		_receive = Client.Receive;
	}

	internal DevServerHttpRelayClient Client { get; }

	/// <summary>
	/// Registers this connection as the app's bridge does, so <c>UseAspire</c> finds it.
	/// </summary>
	internal void RegisterAsTheBridge()
	{
#pragma warning disable UNOASPIRE001 // The fake registers through the same experimental hook as the bridge.
		DevServerHttpRelay.Register(SendRequestAsync, SendCancelAsync);
		_receive = DevServerHttpRelay.OnResponse;
#pragma warning restore UNOASPIRE001
	}

	/// <summary>How many of the next sends find the dev server not connected.</summary>
	internal int DisconnectedSends { get; set; } = 0;

	/// <summary>What happens during a send that finds the dev server not connected.</summary>
	internal Action? DuringADisconnectedSend { get; set; }

	/// <summary>What happens during a send that goes out, before its frame does.</summary>
	internal Action? DuringASend { get; set; }

	/// <summary>The answer to a request, sent before the send returns; <c>null</c> leaves it unanswered.</summary>
	internal Func<Sent, object?>? Answer { get; set; } = _ => Ok();

	/// <summary>How long a send takes, to let sends overlap if nothing prevents it.</summary>
	internal TimeSpan SendDuration { get; set; }

	internal bool SendsOverlapped { get; private set; }

	internal IReadOnlyList<Sent> Requests
	{
		get
		{
			lock (_requests)
			{
				return [.. _requests];
			}
		}
	}

	internal IReadOnlyList<string> Cancelled
	{
		get
		{
			lock (_cancelled)
			{
				return [.. _cancelled];
			}
		}
	}

	internal static object Ok(int status = 200, string? body = null, Dictionary<string, string[]>? headers = null) =>
		new { Status = status, Headers = headers, Body = body is null ? null : System.Text.Encoding.UTF8.GetBytes(body), Error = (string?)null };

	internal static object Failed(string error) => new { Status = 0, Error = error };

	/// <summary>Answers a request as the dev server writes it: the frame's properties, with its scope and name.</summary>
	internal void Respond(string requestId, object answer)
	{
		var content = JsonSerializer.SerializeToNode(answer)!.AsObject();
		content["RequestId"] = requestId;
		content["Scope"] = "UnoAspireHttp";
		content["Name"] = "HttpRelayResponse";
		_receive(content.ToJsonString());
	}

	internal async Task<Sent> WaitForRequestAsync()
	{
		if (!await _sent.WaitAsync(TimeSpan.FromSeconds(10)))
		{
			throw new TimeoutException("No request was sent.");
		}

		return Requests[^1];
	}

	internal async Task WaitForCancellationAsync()
	{
		if (!await _cancellation.WaitAsync(TimeSpan.FromSeconds(10)))
		{
			throw new TimeoutException("No cancellation was sent.");
		}
	}

	private async Task<bool> SendRequestAsync(string relayId, string requestId, string method, string url, IReadOnlyDictionary<string, string[]> headers, byte[]? body)
	{
		if (DisconnectedSends > 0)
		{
			DisconnectedSends--;
			DuringADisconnectedSend?.Invoke();
			return false;
		}

		await TakeTheConnectionAsync();
		DuringASend?.Invoke();
		var sent = new Sent(relayId, requestId, method, url, headers, body);
		lock (_requests)
		{
			_requests.Add(sent);
		}

		_sent.Release();
		if (Answer?.Invoke(sent) is { } answer)
		{
			Respond(requestId, answer);
		}

		return true;
	}

	private async Task SendCancelAsync(string requestId)
	{
		await TakeTheConnectionAsync();
		lock (_cancelled)
		{
			_cancelled.Add(requestId);
		}

		_cancellation.Release();
	}

	private async Task TakeTheConnectionAsync()
	{
		SendsOverlapped |= Interlocked.Increment(ref _sending) > 1;
		if (SendDuration > TimeSpan.Zero)
		{
			await Task.Delay(SendDuration);
		}

		Interlocked.Decrement(ref _sending);
	}

	internal sealed record Sent(string RelayId, string RequestId, string Method, string Url, IReadOnlyDictionary<string, string[]> Headers, byte[]? Body);
}
