using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;

namespace Uno.Extensions;

/// <summary>
/// The dev server connection an app's telemetry is sent over, so a head of any platform reaches the Aspire dashboard.
/// </summary>
/// <remarks>
/// For the build logic of this package, which registers the connection in Debug builds of an app that uses the dev server.
/// See specs/027-aspire-support/spec.md, "Telemetry".
/// </remarks>
[EditorBrowsable(EditorBrowsableState.Never)]
public static class DevServerTelemetry
{
	// For the build logic of this package only: the bridge it compiles into the app suppresses it.
	internal const string ExperimentalId = "UNOASPIRE001";

	internal const string IsSupportedSwitch = "Uno.Extensions.Aspire.DevServerTelemetry.IsSupported";

	private static Func<string, string, byte[], Task<bool>>? _send;

	/// <summary>
	/// Set by the build logic with the bridge; a release build sets it off, so the linker drops the telemetry of a WebAssembly app.
	/// </summary>
	[FeatureSwitchDefinition(IsSupportedSwitch)]
	internal static bool IsSupported => AppContext.TryGetSwitch(IsSupportedSwitch, out var isSupported) && isSupported;

	internal static Func<string, string, byte[], Task<bool>>? Send => Volatile.Read(ref _send);

	/// <summary>
	/// Sets how an OTLP export is sent over the dev server connection.
	/// </summary>
	/// <param name="send">
	/// Sends the relay id the Aspire AppHost gave the head, the OTLP signal (<c>logs</c>, <c>traces</c> or <c>metrics</c>) and
	/// the export in protobuf. Returns <c>false</c> when the dev server is not connected.
	/// </param>
	[Experimental(ExperimentalId)]
	public static void Register(Func<string, string, byte[], Task<bool>> send)
	{
		ArgumentNullException.ThrowIfNull(send);
		Volatile.Write(ref _send, send);
	}
}
