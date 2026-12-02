using System.Net;

namespace Uno.Extensions;

/// <summary>
/// The HTTP handler of the OTLP exporters when the dev server relays the telemetry: it hands each export to the queue that
/// sends it over the dev server connection, instead of the network.
/// </summary>
internal sealed class DevServerTelemetryHandler(DevServerTelemetryQueue queue) : HttpMessageHandler
{
	// On WebAssembly and Android the exporter blocks on this task, on WebAssembly from the logging call: it completes at once.
	protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
		Task.FromResult(Send(request, cancellationToken));

	protected override HttpResponseMessage Send(HttpRequestMessage request, CancellationToken cancellationToken)
	{
		queue.Enqueue(SignalOf(request), ReadPayload(request, cancellationToken));
		return new HttpResponseMessage(HttpStatusCode.OK);
	}

	// A copy: the exporter reuses its buffer for the next export.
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
}
