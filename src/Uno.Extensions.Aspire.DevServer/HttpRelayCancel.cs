namespace Uno.Extensions.Aspire.DevServer;

/// <summary>
/// Sent by the app when it stops waiting for a request it sent: the request is abandoned and not answered.
/// </summary>
/// <param name="RequestId">The id of the request.</param>
internal sealed record HttpRelayCancel(string RequestId)
{
	internal const string FrameName = "HttpRelayCancel";
}
