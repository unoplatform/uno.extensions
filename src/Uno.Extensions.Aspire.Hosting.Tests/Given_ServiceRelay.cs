using Aspire.Hosting;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Uno.Extensions.Aspire.DevServer;

namespace Uno.Extensions.Aspire.Hosting.Tests;

/// <summary>
/// What a head that cannot reach the host's loopback gets, so the dev server relays its calls to the services.
/// </summary>
[TestClass]
public class Given_ServiceRelay
{
	private readonly string _folder = Path.Join(Path.GetTempPath(), Path.GetRandomFileName());

	[TestCleanup]
	public void DeleteFolder()
	{
		if (Directory.Exists(_folder))
		{
			Directory.Delete(_folder, recursive: true);
		}
	}

	private static BakePlan PlanOf(params (string Name, string Value)[] variables) =>
		new(variables.ToDictionary(variable => variable.Name, variable => variable.Value), [], [], [], []);

	// The dev server add-in reads this text: ServiceRelayFileFixture in Uno.Extensions.Aspire.Tests writes the same.
	[TestMethod]
	public void When_TheTargetsAreWritten_Then_ItIsTheJsonTheAddInReads()
	{
		var path = Path.Join(_folder, "relay.v1.json");
		var targets = new ServiceRelayTargets(new() { ["https://api-https-0.uno-relay.invalid"] = "https://localhost:7123" });

		TelemetryRelay.Write(path, targets, ServiceRelayTargetsJsonContext.Default.ServiceRelayTargets);

		File.ReadAllText(path).Should().Be("""{"Services":{"https://api-https-0.uno-relay.invalid":"https://localhost:7123"}}""");
		Directory.EnumerateFiles(_folder).Should().ContainSingle();
	}

	[TestMethod]
	[DataRow(null, false, DisplayName = "Not set: off until an emulator connects to its dev server quickly")]
	[DataRow("true", true, DisplayName = "On")]
	[DataRow("False", false, DisplayName = "Off")]
	public void When_TheSettingIsRead_Then_TheRelayIsOnOnlyWhenAsked(string? setting, bool expected) =>
		ServiceRelay.IsEnabled(setting).Should().Be(expected);

	[TestMethod]
	public void When_AnEndpointIsOnTheLoopback_Then_ItGetsAPlaceholderWithItsScheme()
	{
		var relay = BakedEnvironment.ForTheDevServer("app-android", PlanOf(
			("services__my_api__https__0", "https://localhost:7123"),
			("services__my_api__http__0", "http://127.0.0.1:5123/"),
			("Feature__Url", "http://localhost:1234")));

		relay.Variables.Should().Equal(new Dictionary<string, string>
		{
			["UNO_ASPIRE_RELAYED_SERVICES__MY_API__HTTPS__0"] = "https://my-api-https-0.uno-relay.invalid",
			["UNO_ASPIRE_RELAYED_SERVICES__MY_API__HTTP__0"] = "http://my-api-http-0.uno-relay.invalid",
		});
		relay.Targets.Should().Equal(new Dictionary<string, string>
		{
			["http://my-api-http-0.uno-relay.invalid"] = "http://127.0.0.1:5123",
			["https://my-api-https-0.uno-relay.invalid"] = "https://localhost:7123",
		});
	}

	// The placeholder is what the app's HttpClient parses and what the add-in looks up: it has to be a host name.
	[TestMethod]
	public void When_AnEndpointIsRelayed_Then_ItsPlaceholderIsAHostNameTheAddInFinds()
	{
		var relay = BakedEnvironment.ForTheDevServer("app-android", PlanOf(("services__my_api__https__0", "https://localhost:7123")));

		var placeholder = new Uri(relay.Variables.Values.Should().ContainSingle().Subject + "/items");

		placeholder.HostNameType.Should().Be(UriHostNameType.Dns);
		placeholder.Host.Should().EndWith(ServiceRelayFile.PlaceholderSuffix);
		relay.Targets.Should().ContainKey(ServiceRelayFile.OriginOf(placeholder));
	}

	[TestMethod]
	[DataRow("https://api.example.com", DisplayName = "Another machine")]
	[DataRow("https://localhost:7123/base", DisplayName = "An address with a path, which the relay would drop")]
	[DataRow("tcp://localhost:6379", DisplayName = "Not HTTP")]
	[DataRow("not an address", DisplayName = "Not an address")]
	public void When_AnEndpointCannotBeRelayed_Then_ItGetsNoPlaceholder(string address)
	{
		var relay = BakedEnvironment.ForTheDevServer("app-android", PlanOf(("services__api__https__0", address)));

		relay.Variables.Should().BeEmpty();
		relay.Targets.Should().BeEmpty();
	}

	[TestMethod]
	public void When_TwoEndpointsGetTheSamePlaceholder_Then_TheStartFails()
	{
		var plan = PlanOf(("services__api__http__0", "http://localhost:1"), ("services__API__http__0", "http://localhost:2"));

		var relaying = () => BakedEnvironment.ForTheDevServer("app-android", plan);

		relaying.Should().Throw<DistributedApplicationException>().WithMessage("*same placeholder*");
	}
}
