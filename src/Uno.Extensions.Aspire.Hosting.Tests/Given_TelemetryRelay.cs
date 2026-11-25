using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Uno.Extensions.Aspire.Hosting.Tests;

/// <summary>
/// What a head whose environment is written into the app gets, so its telemetry goes through the dev server.
/// </summary>
[TestClass]
public class Given_TelemetryRelay
{
	private static readonly UnoWebAssemblyResource Head = new("app-wasm", new UnoProjectResource("app", "app.csproj", ["net10.0-browserwasm"]));

	[TestMethod]
	public void When_TheDashboardKnowsTheHead_Then_TheAppNamesItselfAsThatResource() =>
		TelemetryRelay.ClientVariables(Head, "app-wasm-hfkzcfrs").Should().BeEquivalentTo(new Dictionary<string, string>
		{
			[TelemetryRelay.RelayIdVariable] = Head.TelemetryRelayId,
			[TelemetryRelay.ServiceNameVariable] = "app-wasm",
			[TelemetryRelay.ResourceAttributesVariable] = "service.instance.id=hfkzcfrs",
		});

	[TestMethod]
	public void When_TheHeadHasNoInstanceYet_Then_TheAppNamesItselfByTheHeadAlone() =>
		TelemetryRelay.ClientVariables(Head, "app-wasm").Select(variable => variable.Key)
			.Should().Equal(TelemetryRelay.RelayIdVariable, TelemetryRelay.ServiceNameVariable);
}
