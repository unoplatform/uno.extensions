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
}
