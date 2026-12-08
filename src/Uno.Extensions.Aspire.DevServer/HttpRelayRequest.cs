namespace Uno.Extensions.Aspire.DevServer;

internal sealed partial record HttpRelayRequest
{
	/// <summary>
	/// Whether the response can be matched to a request: without it the app is never answered.
	/// </summary>
	internal bool HasRequestId => Guid.TryParseExact(RequestId, "N", out _);

	/// <summary>
	/// Whether the request can be forwarded: it comes from the app, so its relay id becomes part of a path only as a bare GUID.
	/// </summary>
	internal bool IsWellFormed =>
		HasRequestId
		&& Guid.TryParseExact(RelayId, "N", out _)
		&& !string.IsNullOrEmpty(Method)
		&& Uri.TryCreate(Url, UriKind.Absolute, out var url)
		&& (url.Scheme == Uri.UriSchemeHttp || url.Scheme == Uri.UriSchemeHttps);
}
