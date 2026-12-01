using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Uno.Extensions.Aspire.Hosting.Tests;

[TestClass]
public class Given_iOSSimulatorHead
{
	private const string Udid = "5A1D4F2E-0B6C-4E8A-9F3D-2C7B1E0A6D44";

	private readonly TestSolution _solution = new();

	[TestCleanup]
	public void DeleteSolution() => _solution.Dispose();

	[TestMethod]
	public async Task When_ADeviceIsNamed_Then_ItRunsTheiOSFrameworkOnIt()
	{
		var builder = _solution.CreateBuilder();

		var ios = _solution.AddiOSSimulator(builder).WithDevice(Udid);

		ios.Resource.Name.Should().Be("app-ios");
		var result = await ExecutionConfiguration.ResolveAsync(builder, ios.Resource);
		result.Arguments.Select(argument => argument.Value).Should()
			.Equal("run", "--project", _solution.ProjectPath, "-f", TestSolution.IOSTargetFramework, "--no-build", "--no-launch-profile", "--device", Udid);
		result.EnvironmentVariables.Should().NotContainKey("OTEL_EXPORTER_OTLP_ENDPOINT");
		ios.Resource.Annotations.OfType<ExplicitStartupAnnotation>().Should().ContainSingle();
		ios.Resource.Annotations.OfType<ManifestPublishingCallbackAnnotation>().Should().Equal(ManifestPublishingCallbackAnnotation.Ignore);
	}

	[TestMethod]
	public async Task When_ApiIsReferenced_Then_OnlyItsHttpAddressIsBakedUnchanged()
	{
		var builder = _solution.CreateBuilder();
		var api = TestSolution.AddApi(builder)
			.WithHttpsEndpoint(name: "https")
			.WithEndpoint("https", endpoint => endpoint.AllocatedEndpoint = new AllocatedEndpoint(endpoint, "localhost", 7171));
		var logger = new ListLogger();

		var ios = _solution.AddiOSSimulator(builder)
			.WithReference(api.GetEndpoint("http"))
			.WithReference(api.GetEndpoint("https"));
		await TestSolution.WriteClientEnvironmentAsync(builder, ios.Resource, logger);

		_solution.BakedVariables(TestSolution.IOSTargetFramework).Should()
			.Equal(new Dictionary<string, string>
			{
				["API_HTTP"] = "http://localhost:5171",
				["services__api__http__0"] = "http://localhost:5171",
			});
		logger.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
	}

	[TestMethod]
	public async Task When_ApiOffersOnlyHttps_Then_TheHeadWarnsItGetsNoAddress()
	{
		var builder = _solution.CreateBuilder();
		var api = builder.AddExecutable("api", "api", ".")
			.WithHttpsEndpoint(name: "https")
			.WithEndpoint("https", endpoint => endpoint.AllocatedEndpoint = new AllocatedEndpoint(endpoint, "localhost", 7171));
		var logger = new ListLogger();

		var ios = _solution.AddiOSSimulator(builder).WithReference(api.GetEndpoint("https"));
		await TestSolution.WriteClientEnvironmentAsync(builder, ios.Resource, logger);

		_solution.BakedVariables(TestSolution.IOSTargetFramework).Should().BeEmpty();
		logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning)
			.Which.Message.Should().Contain("no address for api");
	}

	[TestMethod]
	public void When_OneiOSSimulatorIsBooted_Then_ItIsSelected()
	{
		var json = $$"""
			{
			  "devices": {
			    "com.apple.CoreSimulator.SimRuntime.watchOS-26-0": [ { "udid": "WATCH", "name": "Apple Watch", "state": "Booted" } ],
			    "com.apple.CoreSimulator.SimRuntime.iOS-26-0": [ { "udid": "{{Udid}}", "name": "iPhone 17", "state": "Booted", "isAvailable": true } ]
			  }
			}
			""";

		IOSSimulators.SelectBooted(json, "app-ios").Should().Be(Udid);
	}

	[TestMethod]
	[DataRow("""{ "devices": {} }""", "no booted iOS simulator", DisplayName = "None booted")]
	[DataRow("""{ "devices": { "com.apple.CoreSimulator.SimRuntime.iOS-26-0": [ { "udid": "A", "name": "iPhone 17", "state": "Booted" }, { "udid": "B", "name": "iPad", "state": "Booted" } ] } }""", "several booted iOS simulators (iPhone 17 A, iPad B)", DisplayName = "Two booted")]
	[DataRow("not json", "could not be read", DisplayName = "Unreadable")]
	public void When_NoSingleiOSSimulatorIsBooted_Then_TheStartFails(string json, string message)
	{
		var select = () => IOSSimulators.SelectBooted(json, "app-ios");

		select.Should().Throw<DistributedApplicationException>().WithMessage($"*{message}*");
	}

	[TestMethod]
	[DataRow("http://localhost:5171", "http://localhost:5171")]
	[DataRow("http://127.0.0.1:5171/", "http://127.0.0.1:5171/")]
	[DataRow("https://api.example.devtunnels.ms", "https://api.example.devtunnels.ms", DisplayName = "A trusted https address stays")]
	public void When_ServiceAddressIsPlanned_Then_TheSimulatorKeepsTheHostLoopback(string address, string expected)
	{
		var plan = new BakePlan(new Dictionary<string, string> { ["services__api__http__0"] = address }, []);

		var planned = BakedEnvironment.ForIOSSimulator(plan);

		planned.Variables.Should().Equal(new Dictionary<string, string> { ["services__api__http__0"] = expected });
	}
}
