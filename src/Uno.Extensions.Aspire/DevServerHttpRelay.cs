using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;

namespace Uno.Extensions;

/// <summary>
/// The dev server connection an app's calls to the services of its Aspire AppHost are sent over, for a head that cannot reach
/// the AppHost's machine otherwise.
/// </summary>
/// <remarks>
/// For the build logic of this package, which registers the connection in Debug builds of an app that uses the dev server.
/// See specs/027-aspire-support/spec.md, "API calls through the dev server".
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class DevServerHttpRelay
{
	internal const string IsSupportedSwitch = "Uno.Extensions.Aspire.DevServerHttpRelay.IsSupported";

	private const string ExperimentalId = "UNOASPIRE001";
	private static DevServerHttpRelayClient? _current;

	/// <summary>
	/// Only an Android or iOS head runs where the host's loopback is not its own. The build logic sets it off for every other
	/// app, and for every optimized build, so the linker drops the relay; an app the build logic did not set it for keeps it.
	/// </summary>
	[FeatureSwitchDefinition(IsSupportedSwitch)]
	internal static bool IsSupported => !AppContext.TryGetSwitch(IsSupportedSwitch, out var isSupported) || isSupported;

	internal static DevServerHttpRelayClient? Current
	{
		get => Volatile.Read(ref _current);
		set => Volatile.Write(ref _current, value);
	}

	/// <summary>
	/// Sets how a request and its cancellation are sent over the dev server connection. The first registration wins.
	/// </summary>
	/// <param name="sendRequest">
	/// Sends the relay id the Aspire AppHost gave the head, the id of the request, its method, the placeholder address it was
	/// made to, its headers by name and its body, if any. Returns <c>false</c> when the dev server is not connected, and
	/// <c>true</c> only once the request is written: <see cref="OnDisconnected"/> fails it from the moment this returns
	/// <c>true</c>.
	/// </param>
	/// <param name="sendCancel">Tells the dev server that the request with this id is no longer waited for.</param>
	[Experimental(ExperimentalId)]
	public static void Register(
		Func<string, string, string, string, IReadOnlyDictionary<string, string[]>, byte[]?, Task<bool>> sendRequest,
		Func<string, Task> sendCancel)
	{
		ArgumentNullException.ThrowIfNull(sendRequest);
		ArgumentNullException.ThrowIfNull(sendCancel);
		Interlocked.CompareExchange(ref _current, new DevServerHttpRelayClient(sendRequest, sendCancel), null);
	}

	/// <summary>
	/// Hands over the answer to a request, as the dev server sent it.
	/// </summary>
	/// <param name="content">The content of the response frame, in JSON.</param>
	[Experimental(ExperimentalId)]
	public static void OnResponse(string content) => Current?.Receive(content);

	/// <summary>
	/// Fails the requests that wait for an answer: the dev server connection that carried them is gone. A request whose
	/// send has not returned yet is not failed, so that a loss reported before the send connects does not fail the
	/// request it then writes. A connection lost later in that send is not seen: the request ends on its timeout.
	/// </summary>
	[Experimental(ExperimentalId)]
	public static void OnDisconnected() => Current?.Disconnected();
}
