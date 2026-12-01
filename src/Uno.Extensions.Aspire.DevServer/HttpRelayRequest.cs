namespace Uno.Extensions.Aspire.DevServer;

/// <summary>
/// One HTTP request an app sends over the dev server connection, for a service on the AppHost's machine.
/// </summary>
/// <remarks>
/// The app's side is buildTransitive/Uno.Extensions.Aspire.TelemetryBridge.cs in Uno.Extensions.Aspire: keep the two in step.
/// </remarks>
/// <param name="RelayId">Which AppHost head the request comes from; names the file of targets the AppHost wrote.</param>
/// <param name="RequestId">Chosen by the app; the response and a cancellation carry it.</param>
/// <param name="Method">The HTTP method.</param>
/// <param name="Url">The placeholder address the app called, with the path and query of the request.</param>
/// <param name="Headers">The request and content headers, by name.</param>
/// <param name="Body">The request body, or <c>null</c> when it has none.</param>
internal sealed record HttpRelayRequest(
	string RelayId,
	string RequestId,
	string Method,
	string Url,
	Dictionary<string, string[]>? Headers,
	byte[]? Body)
{
	internal const string Scope = "UnoAspireHttp";

	internal const string FrameName = "HttpRelayRequest";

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
