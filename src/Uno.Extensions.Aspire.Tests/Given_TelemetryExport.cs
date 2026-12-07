using System.Text.Json;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Uno.Extensions.Aspire.DevServer;

namespace Uno.Extensions.Aspire.Tests;

/// <summary>
/// The frame the app's telemetry bridge sends, as the dev server client serializes it: property names as declared, the
/// payload in base64.
/// </summary>
[TestClass]
public class Given_TelemetryExport
{
	private const string RelayId = "0123456789abcdef0123456789abcdef";

	[TestMethod]
	public void When_TheBridgeSendsAnExport_Then_TheAddInReadsIt()
	{
		var frame = $$"""{"Scope":"UnoAspireTelemetry","Name":"TelemetryExport","RelayId":"{{RelayId}}","Signal":"logs","Payload":"AQID"}""";

		var export = JsonSerializer.Deserialize(frame, TelemetryJsonContext.Default.TelemetryExport);

		export.Should().NotBeNull();
		export!.IsWellFormed.Should().BeTrue();
		export.Should().BeEquivalentTo(new { RelayId, Signal = "logs", Payload = new byte[] { 1, 2, 3 } });
	}

	[TestMethod]
	[DataRow("""{"RelayId":"../../secrets","Signal":"logs","Payload":"AQ=="}""", DisplayName = "A relay id that is a path")]
	[DataRow("""{"RelayId":"0123456789abcdef0123456789abcdef","Signal":"profiles","Payload":"AQ=="}""", DisplayName = "An unknown signal")]
	[DataRow("""{"RelayId":"0123456789abcdef0123456789abcdef","Signal":"logs"}""", DisplayName = "No payload")]
	[DataRow("""{"Signal":"logs","Payload":"AQ=="}""", DisplayName = "No relay id")]
	public void When_TheExportIsMalformed_Then_ItIsNotForwarded(string frame)
	{
		var export = JsonSerializer.Deserialize(frame, TelemetryJsonContext.Default.TelemetryExport);

		(export?.IsWellFormed ?? false).Should().BeFalse();
	}

	[TestMethod]
	public void When_ThePayloadIsLargerThanTheAppQueues_Then_ItIsNotForwarded()
	{
		new TelemetryExport(RelayId, "logs", new byte[TelemetryExport.MaxPayloadBytes + 1]).IsWellFormed.Should().BeFalse();
	}
}
