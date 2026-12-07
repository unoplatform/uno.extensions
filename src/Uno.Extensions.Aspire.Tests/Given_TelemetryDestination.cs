using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Uno.Extensions.Aspire.DevServer;

namespace Uno.Extensions.Aspire.Tests;

[TestClass]
public class Given_TelemetryDestination
{
	[TestMethod]
	public void When_ItIsPrinted_Then_TheDashboardKeyIsLeftOut()
	{
		var destination = new TelemetryDestination("http://localhost:4318", "http/protobuf", "x-otlp-api-key=secret");

		destination.ToString().Should().Be("TelemetryDestination { Endpoint = http://localhost:4318, Protocol = http/protobuf }");
	}
}
