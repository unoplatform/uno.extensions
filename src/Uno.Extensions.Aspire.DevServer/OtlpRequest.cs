using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;

namespace Uno.Extensions.Aspire.DevServer;

/// <summary>
/// Builds the request that delivers an OTLP export to its destination, over gRPC or HTTP, as the destination asks.
/// </summary>
/// <remarks>
/// The protobuf message is the same for both protocols: gRPC only frames it. See https://opentelemetry.io/docs/specs/otlp/.
/// </remarks>
internal static class OtlpRequest
{
	private const string GrpcProtocol = "grpc";
	private const string GrpcStatusHeader = "grpc-status";
	private const int GrpcFrameHeaderLength = 5;

	private static readonly MediaTypeHeaderValue GrpcContentType = new("application/grpc");
	private static readonly MediaTypeHeaderValue ProtobufContentType = new("application/x-protobuf");

	/// <summary>
	/// The request, or <c>null</c> for a signal OTLP does not define.
	/// </summary>
	internal static HttpRequestMessage? Create(TelemetryDestination destination, string signal, byte[] payload)
	{
		var isGrpc = string.Equals(destination.Protocol, GrpcProtocol, StringComparison.OrdinalIgnoreCase);
		if (PathOf(signal, isGrpc) is not { } path)
		{
			return null;
		}

		var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(destination.Endpoint.TrimEnd('/') + "/"), path));
		if (isGrpc)
		{
			request.Version = HttpVersion.Version20;
			request.VersionPolicy = HttpVersionPolicy.RequestVersionExact;
			request.Headers.TE.Add(new TransferCodingWithQualityHeaderValue("trailers"));
			request.Content = new ByteArrayContent(GrpcFrame(payload));
			request.Content.Headers.ContentType = GrpcContentType;
		}
		else
		{
			request.Content = new ByteArrayContent(payload);
			request.Content.Headers.ContentType = ProtobufContentType;
		}

		foreach (var (name, value) in ParseHeaders(destination.Headers))
		{
			request.Headers.TryAddWithoutValidation(name, value);
		}

		return request;
	}

	internal static bool IsSignal(string? signal) => signal is not null && PathOf(signal, isGrpc: false) is not null;

	/// <summary>
	/// Whether the destination accepted the export. A gRPC call answers 200 even when it fails: its status is in a header.
	/// </summary>
	/// <remarks>Read the content first: the gRPC status comes in the trailers.</remarks>
	internal static bool IsAccepted(HttpResponseMessage response) =>
		response.IsSuccessStatusCode && GrpcStatus(response) is null or "0";

	// OTEL_EXPORTER_OTLP_HEADERS: comma-separated name=value pairs, the values percent-encoded.
	internal static IEnumerable<(string Name, string Value)> ParseHeaders(string? headers)
	{
		if (string.IsNullOrWhiteSpace(headers))
		{
			yield break;
		}

		foreach (var pair in headers.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
		{
			var separator = pair.IndexOf('=');
			if (separator > 0)
			{
				yield return (Uri.UnescapeDataString(pair[..separator].Trim()), Uri.UnescapeDataString(pair[(separator + 1)..].Trim()));
			}
		}
	}

	private static string? PathOf(string signal, bool isGrpc) => signal switch
	{
		"logs" => isGrpc ? "opentelemetry.proto.collector.logs.v1.LogsService/Export" : "v1/logs",
		"traces" => isGrpc ? "opentelemetry.proto.collector.trace.v1.TraceService/Export" : "v1/traces",
		"metrics" => isGrpc ? "opentelemetry.proto.collector.metrics.v1.MetricsService/Export" : "v1/metrics",
		_ => null,
	};

	// A gRPC message: not compressed (0), its length as 4 big-endian bytes, then the message.
	private static byte[] GrpcFrame(byte[] payload)
	{
		var frame = new byte[GrpcFrameHeaderLength + payload.Length];
		BinaryPrimitives.WriteUInt32BigEndian(frame.AsSpan(1), (uint)payload.Length);
		payload.CopyTo(frame, GrpcFrameHeaderLength);
		return frame;
	}

	// In the trailers, or in the headers of a trailers-only response.
	private static string? GrpcStatus(HttpResponseMessage response) =>
		response.TrailingHeaders.TryGetValues(GrpcStatusHeader, out var trailing) ? trailing.FirstOrDefault()
		: response.Headers.TryGetValues(GrpcStatusHeader, out var leading) ? leading.FirstOrDefault()
		: null;
}
