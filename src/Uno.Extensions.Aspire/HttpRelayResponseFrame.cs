namespace Uno.Extensions;

/// <summary>
/// The answer of the dev server add-in to a relayed request, as the dev server serializes it.
/// </summary>
/// <remarks>
/// Shared with the DevServer add-in, whose response also implements its transport interface.
/// </remarks>
/// <param name="RequestId">The id of the request it answers.</param>
/// <param name="Status">The HTTP status code; 0 with an <paramref name="Error"/>.</param>
/// <param name="Headers">The response and content headers, by name.</param>
/// <param name="Body">The response body.</param>
/// <param name="Error">Why the request got no response from the service, or <c>null</c>.</param>
internal record HttpRelayResponseFrame(
	string? RequestId,
	int Status,
	Dictionary<string, string[]>? Headers,
	byte[]? Body,
	string? Error);
