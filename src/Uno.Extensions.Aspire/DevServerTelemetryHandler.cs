using System.Net;

namespace Uno.Extensions;

/// <summary>
/// The HTTP handler of the OTLP exporters when the dev server relays the telemetry: it sends each export over the dev server
/// connection instead of the network.
/// </summary>
/// <param name="relayId">The relay id the Aspire AppHost gave the head.</param>
/// <param name="send">See <see cref="DevServerTelemetry.Register"/>.</param>
internal sealed class DevServerTelemetryHandler(string relayId, Func<string, string, byte[], Task<bool>> send) : HttpMessageHandler
{
	protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
	{
		var payload = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
		var isSent = await send(relayId, SignalOf(request), payload).ConfigureAwait(false);
		return new HttpResponseMessage(isSent ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable);
	}

	// The exporters call it from their export thread, or from the logging call on WebAssembly, which must not wait: the send
	// runs on its own and the export counts as done.
	protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
	{
		var payload = ReadPayload(request, cancellationToken);
		_ = SendInBackgroundAsync(SignalOf(request), payload);
		return new HttpResponseMessage(HttpStatusCode.OK);
	}

	private static byte[] ReadPayload(HttpRequestMessage request, CancellationToken cancellationToken)
	{
		if (request.Content is null)
		{
			return [];
		}

		using var content = request.Content.ReadAsStream(cancellationToken);
		using var buffer = new MemoryStream();
		content.CopyTo(buffer);
		return buffer.ToArray();
	}

	// The exporters post to <endpoint>/v1/<signal>.
	private static string SignalOf(HttpRequestMessage request) =>
		request.RequestUri?.Segments is [.., var last] ? last.TrimEnd('/') : string.Empty;

	private async Task SendInBackgroundAsync(string signal, byte[] payload)
	{
		try
		{
			await send(relayId, signal, payload).ConfigureAwait(false);
		}
		catch (Exception)
		{
			// Telemetry is best effort, and logging the failure would export it again.
		}
	}
}
