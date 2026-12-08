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
	private readonly ConcurrentDictionary<string, Pending> _pending = new(StringComparer.Ordinal);

	// One warning per reason per connection; untrusted input cannot grow this set.
	private readonly ConcurrentDictionary<string, byte> _warned = new(StringComparer.Ordinal);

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
	/// Sends <paramref name="request"/> to the service its placeholder stands for.
	/// </summary>
	/// <returns>The answer for the app, or <c>null</c> when the app cancelled the request.</returns>
	internal async Task<HttpRelayResponse?> ForwardAsync(HttpRelayRequest request)
	{
		if (Interlocked.Increment(ref _inFlight) > MaxInFlight)
		{
			Interlocked.Decrement(ref _inFlight);
			Warn("The HTTP relay is not keeping up: a request is refused.");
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
			pending.Cancellation.CancelAfter(_timeout);
			return await SendAsync(request, pending.Cancellation.Token).ConfigureAwait(false);
		}
		catch (OperationCanceledException) when (pending.IsAbandoned)
		{
			return null;
		}
		catch (OperationCanceledException)
		{
			Warn("An HTTP relay service did not answer in {Timeout}.", _timeout);
			return HttpRelayResponse.Failed(request.RequestId, $"The service did not answer the dev server in {_timeout.TotalSeconds:0} seconds.");
		}
		catch (Exception exception) when (exception is HttpRequestException or IOException or UnauthorizedAccessException or JsonException or UriFormatException)
		{
			// An exception may include a profile path, endpoint or other private data.
			Warn("The dev server could not reach an HTTP relay service ({ErrorType}).", exception.GetType().Name);
			return HttpRelayResponse.Failed(request.RequestId, "The dev server could not reach the service. Check that the Aspire AppHost and the service are running.");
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

	private async Task<HttpRelayResponse> SendAsync(HttpRelayRequest request, CancellationToken cancellationToken)
	{
		if (request.Body is { Length: > MaxBodyBytes })
		{
			return HttpRelayResponse.Failed(request.RequestId, $"The request body is larger than the {MaxBodyBytes / (1024 * 1024)} MB the dev server relays.");
		}

		// Re-read the leased allow-list so revocation and replacement take effect on an open connection.
		if (await ServiceRelayFile.ReadAsync(request.RelayId, cancellationToken).ConfigureAwait(false) is not { Services: { } services })
		{
			Warn("The HTTP relay has no current Aspire AppHost lease.");
			return HttpRelayResponse.Failed(request.RequestId, "The Aspire AppHost HTTP relay lease is missing or expired. Start the head from the Aspire AppHost again.");
		}

		var placeholder = new Uri(request.Url);
		var targets = new Dictionary<string, string>(services, StringComparer.OrdinalIgnoreCase);
		if (!targets.TryGetValue(ServiceRelayFile.OriginOf(placeholder), out var target))
		{
			Warn("The Aspire AppHost does not list the requested HTTP relay service.");
			return HttpRelayResponse.Failed(request.RequestId, "The Aspire AppHost does not list the requested service. Start the head from the Aspire AppHost again.");
		}

		if (request.Headers is { } headers && headers.Values.Any(values =>
			values is not null && values.Any(value => value is not null && (value.Contains('\r') || value.Contains('\n')))))
		{
			return HttpRelayResponse.Failed(request.RequestId, "The request contains an invalid header value.");
		}

		using var message = CreateMessage(request, target, placeholder);
		if (message is null)
		{
			return HttpRelayResponse.Failed(request.RequestId, "The request method is not an HTTP method.");
		}

		using var response = await _client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
		var body = await ReadBodyAsync(response.Content, cancellationToken).ConfigureAwait(false);
		if (_logger.IsEnabled(LogLevel.Debug))
		{
			_logger.LogDebug("Relayed an HTTP request: {Status}.", (int)response.StatusCode);
		}

		return body is null
			? HttpRelayResponse.Failed(request.RequestId, $"The response body is larger than the {MaxBodyBytes / (1024 * 1024)} MB the dev server relays.")
			: new HttpRelayResponse(request.RequestId, (int)response.StatusCode, HeadersOf(response, targets, message.Method == HttpMethod.Head), body, null);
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

		if (request.Headers is null)
		{
			return message;
		}

		foreach (var (name, values) in request.Headers)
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

	private static Dictionary<string, string[]> HeadersOf(HttpResponseMessage response, Dictionary<string, string> targets, bool isHead)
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
			if (!NotReturned.Contains(name) || (isHead && name.Equals("Content-Length", StringComparison.OrdinalIgnoreCase)))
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

	private void Warn(string message, params object?[] arguments)
	{
		var level = _warned.TryAdd(message, 0) ? LogLevel.Warning : LogLevel.Debug;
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
