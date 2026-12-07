namespace Uno.Extensions.Aspire.DevServer;

/// <summary>
/// One OTLP export an app sends over the dev server connection.
/// </summary>
/// <remarks>
/// The app's side is buildTransitive/Uno.Extensions.Aspire.TelemetryBridge.cs in Uno.Extensions.Aspire: keep the two in step.
/// </remarks>
/// <param name="RelayId">Which AppHost head the export comes from; names the destination file the AppHost wrote.</param>
/// <param name="Signal">The OTLP signal: <c>logs</c>, <c>traces</c> or <c>metrics</c>.</param>
/// <param name="Payload">The OTLP export request, in protobuf.</param>
internal sealed record TelemetryExport(string RelayId, string Signal, byte[] Payload)
{
	internal const string Scope = "UnoAspireTelemetry";

	internal const string FrameName = "TelemetryExport";

	// As much as the app queues while the dev server is not connected.
	internal const int MaxPayloadBytes = 4 * 1024 * 1024;

	// The longest frame a well-formed export makes: the payload in base64, and room for the relay id and the signal.
	internal const int MaxContentLength = (MaxPayloadBytes + 2) / 3 * 4 + 1024;

	/// <summary>
	/// Whether the export can be forwarded: it comes from the app, so its relay id becomes part of a path only as a bare GUID.
	/// </summary>
	internal bool IsWellFormed =>
		Guid.TryParseExact(RelayId, "N", out _)
		&& OtlpRequest.IsSignal(Signal)
		&& Payload is { Length: <= MaxPayloadBytes };
}
