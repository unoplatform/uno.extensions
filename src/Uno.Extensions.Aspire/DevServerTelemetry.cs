using System.Diagnostics.CodeAnalysis;

namespace Uno.Extensions;

/// <summary>
/// The dev server connection an app's telemetry is sent over, so a head of any platform reaches the Aspire dashboard.
/// </summary>
/// <remarks>
/// The build logic of this package compiles a bridge into Debug builds of an app that uses the dev server, which sets the
/// send function. See specs/027-aspire-support/spec.md, "Telemetry".
/// </remarks>
internal static class DevServerTelemetry
{
	internal const string IsSupportedSwitch = "Uno.Extensions.Aspire.DevServerTelemetry.IsSupported";

	// Keep in step with buildTransitive/Uno.Extensions.Aspire.TelemetryBridge.cs.
	internal const string SendKey = "Uno.Extensions.Aspire.DevServerTelemetry.Send";

	/// <summary>
	/// Set by the build logic with the bridge; a release build sets it off, so the linker drops the telemetry of a WebAssembly app.
	/// </summary>
	[FeatureSwitchDefinition(IsSupportedSwitch)]
	internal static bool IsSupported => AppContext.TryGetSwitch(IsSupportedSwitch, out var isSupported) && isSupported;

	/// <summary>
	/// Sends the relay id the Aspire AppHost gave the head, the OTLP signal (<c>logs</c>, <c>traces</c> or <c>metrics</c>) and
	/// the export in protobuf. Returns <c>false</c> while the dev server is not connected, to be called again with the same export.
	/// </summary>
	internal static Func<string, string, byte[], Task<bool>>? Send => AppContext.GetData(SendKey) as Func<string, string, byte[], Task<bool>>;
}
