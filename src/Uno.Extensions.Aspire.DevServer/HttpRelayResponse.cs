using Uno.UI.RemoteControl;

namespace Uno.Extensions.Aspire.DevServer;

/// <summary>
/// The answer to an <see cref="HttpRelayRequest"/>, sent back over the dev server connection.
/// </summary>
/// <remarks>
/// The dev server serializes it by its public properties. The app's side is HttpRelayResponseFrame in Uno.Extensions.Aspire:
/// keep the two in step.
/// </remarks>
/// <param name="RequestId">The id of the request it answers.</param>
/// <param name="Status">The HTTP status code; 0 with an <paramref name="Error"/>.</param>
/// <param name="Headers">The response and content headers, by name.</param>
/// <param name="Body">The response body, decompressed.</param>
/// <param name="Error">Why the request got no response from the service, or <c>null</c>.</param>
internal sealed record HttpRelayResponse(
	string RequestId,
	int Status,
	Dictionary<string, string[]>? Headers,
	byte[]? Body,
	string? Error) : IMessage
{
	internal const string FrameName = "HttpRelayResponse";

	public string Scope => HttpRelayRequest.Scope;

	public string Name => FrameName;

	internal static HttpRelayResponse Failed(string requestId, string error) => new(requestId, 0, null, null, error);
}
