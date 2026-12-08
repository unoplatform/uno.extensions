using Uno.UI.RemoteControl;

namespace Uno.Extensions.Aspire.DevServer;

/// <summary>The HTTP response frame with the DevServer transport metadata.</summary>
internal sealed record HttpRelayResponse(
	string? RequestId,
	int Status,
	Dictionary<string, string[]>? Headers,
	byte[]? Body,
	string? Error) : HttpRelayResponseFrame(RequestId, Status, Headers, Body, Error), IMessage
{
	public string Scope => HttpRelayRequest.FrameScope;
	public string Name => HttpRelayRequest.ResponseName;

	internal static HttpRelayResponse Failed(string requestId, string error) => new(requestId, 0, null, null, error);
}
