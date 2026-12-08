using System.Diagnostics;
using System.Net;

namespace Uno.Extensions;

/// <summary>
/// Sends a request made to a placeholder address of the Aspire AppHost over the dev server connection, instead of the network:
/// the dev server calls the service the placeholder stands for. Any other request goes on to the app's own handler.
/// See specs/027-aspire-support/spec.md, "API calls through the dev server".
/// </summary>
/// <remarks>
/// The innermost handler of a client, so the app's other handlers run for a relayed request as for any other. It stands in for
/// the primary handler, which a relayed request never reaches: it starts the client span and passes the trace context on.
/// </remarks>
/// <param name="relay">The dev server connection.</param>
/// <param name="relayId">The relay id the Aspire AppHost gave the head.</param>
/// <param name="connectionWait">How long a request waits for the dev server to connect.</param>
/// <param name="retryDelay">How long to wait between two attempts while it is not connected.</param>
internal sealed class DevServerHttpHandler(DevServerHttpRelayClient relay, string relayId, TimeSpan connectionWait, TimeSpan retryDelay) : DelegatingHandler
{
	/// <summary>
	/// What the host of every placeholder ends with. Uno.Extensions.Aspire.Hosting writes the same suffix: keep the two in step.
	/// </summary>
	internal const string PlaceholderSuffix = ".uno-relay.invalid";

	/// <summary>The source of the client span of a relayed request.</summary>
	internal const string ActivitySourceName = "Uno.Extensions.Aspire.Http";

	/// <summary>The largest request body the dev server relays; it refuses a larger one.</summary>
	internal const int MaxBodyBytes = 16 * 1024 * 1024;

	// Under the 10 seconds the resilience handler gives an attempt, so the failure names the dev server.
	internal static readonly TimeSpan DefaultConnectionWait = TimeSpan.FromSeconds(5);
	internal static readonly TimeSpan DefaultRetryDelay = TimeSpan.FromMilliseconds(250);

	private static readonly ActivitySource Source = new(ActivitySourceName);

	internal static bool IsPlaceholder(Uri? address) =>
		address is { IsAbsoluteUri: true } && address.Host.EndsWith(PlaceholderSuffix, StringComparison.OrdinalIgnoreCase);

	protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
		IsPlaceholder(request.RequestUri)
			? RelayAsync(request, request.RequestUri!, cancellationToken)
			: base.SendAsync(request, cancellationToken);

	protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken) =>
		IsPlaceholder(request.RequestUri)
			? throw new NotSupportedException($"A call to '{request.RequestUri!.Host}' goes through the dev server, which takes asynchronous requests only. Use the asynchronous method of HttpClient.")
			: base.Send(request, cancellationToken);

	private async Task<HttpResponseMessage> RelayAsync(HttpRequestMessage request, Uri address, CancellationToken cancellationToken)
	{
		using var activity = StartActivity(request, address);
		try
		{
			byte[]? body = null;
			if (request.Content is { } content)
			{
				if (content.Headers.ContentLength > MaxBodyBytes)
				{
					throw BodyTooLarge();
				}

				try
				{
					await content.LoadIntoBufferAsync(MaxBodyBytes, cancellationToken).ConfigureAwait(false);
				}
				catch (HttpRequestException exception) when (exception.HttpRequestError == HttpRequestError.ConfigurationLimitExceeded)
				{
					throw BodyTooLarge(exception);
				}

				body = await content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
				// LoadIntoBufferAsync skips the limit if another handler already buffered the content.
				if (body.Length > MaxBodyBytes)
				{
					throw BodyTooLarge();
				}
			}

			var answer = await relay.SendAsync(relayId, request.Method.Method, address.AbsoluteUri, HeadersOf(request), body, connectionWait, retryDelay, cancellationToken).ConfigureAwait(false);
			if (answer.Error is { } error)
			{
				throw new HttpRequestException($"The call to '{address.Host}' through the dev server failed: {error}");
			}

			var response = CreateResponse(request, answer);
			activity?.SetTag("http.response.status_code", answer.Status);
			if (answer.Status >= 400)
			{
				activity?.SetTag("error.type", answer.Status.ToString(System.Globalization.CultureInfo.InvariantCulture));
				activity?.SetStatus(ActivityStatusCode.Error);
			}

			return response;
		}
		catch (Exception exception) when (activity is not null)
		{
			activity.SetTag("error.type", exception.GetType().FullName);
			activity.SetStatus(ActivityStatusCode.Error);
			throw;
		}
	}

	private static HttpRequestException BodyTooLarge(HttpRequestException? inner = null) =>
		new($"The request body is larger than the {MaxBodyBytes / (1024 * 1024)} MB limit of the dev server relay.", inner);

	// As the primary handler does: a client span named after the method, and the trace context in the request headers. The
	// address is recorded without its query string, which may carry a credential.
	private static Activity? StartActivity(HttpRequestMessage request, Uri address)
	{
		var activity = Source.StartActivity(request.Method.Method, ActivityKind.Client);
		if (activity is not null)
		{
			activity.SetTag("http.request.method", request.Method.Method);
			activity.SetTag("server.address", address.Host);
			activity.SetTag("url.full", address.GetLeftPart(UriPartial.Path));
		}

		if ((activity ?? Activity.Current) is { } current)
		{
			DistributedContextPropagator.Current.Inject(current, request, static (carrier, name, value) =>
			{
				if (carrier is HttpRequestMessage message && !message.Headers.Contains(name))
				{
					message.Headers.TryAddWithoutValidation(name, value);
				}
			});
		}

		return activity;
	}

	private static Dictionary<string, string[]> HeadersOf(HttpRequestMessage request)
	{
		var headers = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
		foreach (var (name, values) in request.Headers.NonValidated)
		{
			headers[name] = [.. values];
		}

		if (request.Content is { } content)
		{
			foreach (var (name, values) in content.Headers.NonValidated)
			{
				headers[name] = [.. values];
			}
		}

		return headers;
	}

	private static HttpResponseMessage CreateResponse(HttpRequestMessage request, HttpRelayResponseFrame answer)
	{
		var response = new HttpResponseMessage((HttpStatusCode)answer.Status)
		{
			RequestMessage = request,
			Content = new ByteArrayContent(answer.Body ?? []),
		};

		foreach (var (name, values) in answer.Headers ?? [])
		{
			// A header the response does not take is a content header.
			if (values is not null && !response.Headers.TryAddWithoutValidation(name, values))
			{
				response.Content.Headers.TryAddWithoutValidation(name, values);
			}
		}

		return response;
	}
}
