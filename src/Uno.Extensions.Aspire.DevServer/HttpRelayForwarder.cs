using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Uno.Extensions.Aspire.DevServer;

/// <summary>
/// Sends the requests of an app's heads to the services the AppHost listed for them, and builds the answers.
/// See specs/027-aspire-support/spec.md, "API calls through the dev server".
/// </summary>
/// <remarks>
/// A request names a placeholder, never an address: only an address the AppHost wrote for the head is called. No header or
/// body is logged.
/// </remarks>
internal sealed class HttpRelayForwarder : IDisposable
{
	/// <summary>The largest request or response body carried: a frame holds it whole.</summary>
	internal const int MaxBodyBytes = 16 * 1024 * 1024;

	/// <summary>A stalled service holds each request until the timeout: past this many, requests are refused instead of piling up.</summary>
	internal const int MaxInFlight = 32;

	// As HttpClient's default: longer than any timeout the app's resilience handler applies.
	private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(100);

	private const int ReadChunkBytes = 81920;
	private const string LocationHeader = "Location";

	// The client of this add-in sets these for the address it calls.
	private static readonly HashSet<string> NotForwarded = new(StringComparer.OrdinalIgnoreCase)
	{
		"Host", "Connection", "Keep-Alive", "Proxy-Connection", "Proxy-Authenticate", "Proxy-Authorization", "TE", "Trailer",
		"Transfer-Encoding", "Upgrade", "Content-Length",
	};

	// The body is carried whole and decompressed: the app's content states its own length.
	private static readonly HashSet<string> NotReturned = new(StringComparer.OrdinalIgnoreCase)
	{
		"Connection", "Keep-Alive", "Transfer-Encoding", "Content-Length",
	};

	private readonly ILogger _logger;
	private readonly HttpClient _client;
	private readonly TimeSpan _timeout;
	private readonly ConcurrentDictionary<string, Dictionary<string, string>> _targets = new(StringComparer.Ordinal);
	private readonly ConcurrentDictionary<string, Pending> _pending = new(StringComparer.Ordinal);

	// One warning per head and reason: a failing service fails every request.
	private readonly ConcurrentDictionary<(string RelayId, string Message), bool> _warned = new();

	private int _inFlight;

	internal HttpRelayForwarder(ILogger logger, HttpMessageHandler handler, TimeSpan? timeout = null)
	{
		_logger = logger;
		_client = new HttpClient(handler) { Timeout = System.Threading.Timeout.InfiniteTimeSpan };
		_timeout = timeout ?? DefaultTimeout;
	}

	/// <summary>
	/// The handler that reaches the services: it stands in for the primary handler of the app, which a relayed request never
	/// reaches. It validates certificates as any client on this machine does.
	/// </summary>
	internal static HttpMessageHandler CreateHandler() => new SocketsHttpHandler
	{
		// The app follows a redirect itself, through the relay: see RewriteLocation.
		AllowAutoRedirect = false,
		// Cookies belong to the app: they pass as headers.
		UseCookies = false,
		AutomaticDecompression = DecompressionMethods.All,
		// The services are on this machine.
		UseProxy = false,
	};

	/// <summary>
	/// Sends <paramref name="request"/> to the service its placeholder stands for. Never throws.
	/// </summary>
	/// <returns>The answer for the app, or <c>null</c> when the app cancelled the request.</returns>
	internal async Task<HttpRelayResponse?> ForwardAsync(HttpRelayRequest request)
	{
		if (Interlocked.Increment(ref _inFlight) > MaxInFlight)
		{
			Interlocked.Decrement(ref _inFlight);
			Warn(request.RelayId, "The services of relay {RelayId} are not keeping up: a request is refused.", request.RelayId);
			return HttpRelayResponse.Failed(request.RequestId, $"The dev server already relays {MaxInFlight} requests of this app.");
		}

		using var pending = new Pending();
		if (!_pending.TryAdd(request.RequestId, pending))
		{
			Interlocked.Decrement(ref _inFlight);
			return HttpRelayResponse.Failed(request.RequestId, "The dev server already relays a request with this id.");
		}

		try
		{
			return await SendAsync(request, pending.Cancellation).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (pending.IsAbandoned)
		{
			return null;
		}
		catch (OperationCanceledException)
		{
			Warn(request.RelayId, "A service of relay {RelayId} did not answer in {Timeout}.", request.RelayId, _timeout);
			return HttpRelayResponse.Failed(request.RequestId, $"The service did not answer the dev server in {_timeout.TotalSeconds:0} seconds.");
		}
		catch (Exception exception) when (exception is HttpRequestException or IOException or UnauthorizedAccessException or JsonException or UriFormatException)
		{
			Warn(request.RelayId, "A request of relay {RelayId} could not reach its service: {Reason}", request.RelayId, exception.Message);
			return HttpRelayResponse.Failed(request.RequestId, $"The dev server could not reach the service: {exception.Message}");
		}
		catch (ObjectDisposedException)
		{
			// The connection closed while the request was on its way.
			return null;
		}
		catch (Exception exception)
		{
			_logger.LogError(exception, "Relaying a request of relay {RelayId} failed.", request.RelayId);
			return HttpRelayResponse.Failed(request.RequestId, $"The dev server failed to relay the request: {exception.Message}");
		}
		finally
		{
			_pending.TryRemove(request.RequestId, out _);
			Interlocked.Decrement(ref _inFlight);
		}
	}

	/// <summary>
	/// Abandons the request the app stopped waiting for: it gets no answer.
	/// </summary>
	internal void Cancel(string requestId)
	{
		if (_pending.TryGetValue(requestId, out var pending))
		{
			pending.Abandon();
		}
	}

	public void Dispose()
	{
		foreach (var pending in _pending.Values)
		{
			pending.Abandon();
		}

		_client.Dispose();
	}

	private async Task<HttpRelayResponse> SendAsync(HttpRelayRequest request, CancellationTokenSource cancellation)
	{
		if (request.Body is { Length: > MaxBodyBytes })
		{
			return HttpRelayResponse.Failed(request.RequestId, $"The request body is larger than the {MaxBodyBytes / (1024 * 1024)} MB the dev server relays.");
		}

		var placeholder = new Uri(request.Url);
		if (FindTargets(request.RelayId, placeholder) is not var (target, targets))
		{
			Warn(
				request.RelayId,
				"No Aspire AppHost lists '{Service}' for the head with relay {RelayId}: its requests are refused. Start the head from the AppHost again.",
				placeholder.Host,
				request.RelayId);
			return HttpRelayResponse.Failed(request.RequestId, $"The dev server has no service '{placeholder.Host}' for this app. Start the head from the Aspire AppHost again.");
		}

		using var message = CreateMessage(request, target, placeholder);
		if (message is null)
		{
			return HttpRelayResponse.Failed(request.RequestId, $"'{request.Method}' is not an HTTP method.");
		}

		cancellation.CancelAfter(_timeout);
		using var response = await _client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellation.Token).ConfigureAwait(false);
		var body = await ReadBodyAsync(response.Content, cancellation.Token).ConfigureAwait(false);
		if (_logger.IsEnabled(LogLevel.Debug))
		{
			_logger.LogDebug("Relayed {Method} to {Service}: {Status}.", request.Method, placeholder.Host, (int)response.StatusCode);
		}

		return body is null
			? HttpRelayResponse.Failed(request.RequestId, $"The response body is larger than the {MaxBodyBytes / (1024 * 1024)} MB the dev server relays.")
			: new HttpRelayResponse(request.RequestId, (int)response.StatusCode, HeadersOf(response, targets), body, null);
	}

	// Only a listed placeholder has a target. The file is read again for an unknown one: the head may have been started again
	// with other endpoints, or the AppHost may write the file after the app's first request.
	private (string Target, Dictionary<string, string> Targets)? FindTargets(string relayId, Uri placeholder)
	{
		var origin = ServiceRelayFile.OriginOf(placeholder);
		if (_targets.TryGetValue(relayId, out var known) && known.TryGetValue(origin, out var target))
		{
			return (target, known);
		}

		if (ServiceRelayFile.Read(relayId) is not { Services: { } services })
		{
			return null;
		}

		var read = new Dictionary<string, string>(services, StringComparer.OrdinalIgnoreCase);
		_targets[relayId] = read;
		return read.TryGetValue(origin, out target) ? (target, read) : null;
	}

	private static HttpRequestMessage? CreateMessage(HttpRelayRequest request, string target, Uri placeholder)
	{
		HttpMethod method;
		try
		{
			method = new HttpMethod(request.Method);
		}
		catch (FormatException)
		{
			return null;
		}

		var message = new HttpRequestMessage(method, new Uri(target.TrimEnd('/') + placeholder.PathAndQuery));
		if (request.Body is { } body)
		{
			message.Content = new ByteArrayContent(body);
		}

		foreach (var (name, values) in request.Headers ?? [])
		{
			if (NotForwarded.Contains(name) || values is null)
			{
				continue;
			}

			// A header the request does not take is a content header.
			if (!message.Headers.TryAddWithoutValidation(name, values))
			{
				message.Content ??= new ByteArrayContent([]);
				message.Content.Headers.TryAddWithoutValidation(name, values);
			}
		}

		return message;
	}

	private static Dictionary<string, string[]> HeadersOf(HttpResponseMessage response, Dictionary<string, string> targets)
	{
		var headers = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
		foreach (var (name, values) in response.Headers.NonValidated)
		{
			if (!NotReturned.Contains(name))
			{
				headers[name] = [.. values];
			}
		}

		foreach (var (name, values) in response.Content.Headers.NonValidated)
		{
			if (!NotReturned.Contains(name))
			{
				headers[name] = [.. values];
			}
		}

		if (headers.TryGetValue(LocationHeader, out var location) && location is [var address])
		{
			headers[LocationHeader] = [RewriteLocation(address, targets)];
		}

		return headers;
	}

	// A redirect to a listed address is written as its placeholder, so the app follows it through the relay. Any other address
	// is left as it is, and the app follows it on its own network.
	private static string RewriteLocation(string location, Dictionary<string, string> targets)
	{
		if (!Uri.TryCreate(location, UriKind.Absolute, out var address))
		{
			return location;
		}

		foreach (var (placeholder, target) in targets)
		{
			if (Uri.TryCreate(target, UriKind.Absolute, out var listed)
				&& listed.Scheme == address.Scheme
				&& listed.Port == address.Port
				&& string.Equals(listed.Host, address.Host, StringComparison.OrdinalIgnoreCase))
			{
				return placeholder.TrimEnd('/') + address.PathAndQuery + address.Fragment;
			}
		}

		return location;
	}

	// Null when the body is larger than MaxBodyBytes.
	private static async Task<byte[]?> ReadBodyAsync(HttpContent content, CancellationToken cancellationToken)
	{
		var stream = await content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
		await using (stream.ConfigureAwait(false))
		{
			using var body = new MemoryStream();
			var chunk = ArrayPool<byte>.Shared.Rent(ReadChunkBytes);
			try
			{
				int read;
				while ((read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false)) > 0)
				{
					if (body.Length + read > MaxBodyBytes)
					{
						return null;
					}

					body.Write(chunk, 0, read);
				}
			}
			finally
			{
				ArrayPool<byte>.Shared.Return(chunk);
			}

			return body.ToArray();
		}
	}

	private void Warn(string relayId, string message, params object?[] arguments)
	{
		var level = _warned.TryAdd((relayId, message), true) ? LogLevel.Warning : LogLevel.Debug;
		if (_logger.IsEnabled(level))
		{
#pragma warning disable CA2254 // The template is one of the constants above.
			_logger.Log(level, message, arguments);
#pragma warning restore CA2254
		}
	}

	/// <summary>A request on its way, until it is answered, times out or the app abandons it.</summary>
	private sealed class Pending : IDisposable
	{
		private int _isAbandoned;

		internal CancellationTokenSource Cancellation { get; } = new();

		internal bool IsAbandoned => Volatile.Read(ref _isAbandoned) == 1;

		internal void Abandon()
		{
			Interlocked.Exchange(ref _isAbandoned, 1);
			try
			{
				Cancellation.Cancel();
			}
			catch (ObjectDisposedException)
			{
				// Answered meanwhile.
			}
		}

		public void Dispose() => Cancellation.Dispose();
	}
}
