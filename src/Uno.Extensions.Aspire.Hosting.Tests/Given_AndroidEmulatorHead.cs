using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Uno.Extensions.Aspire.DevServer;

namespace Uno.Extensions.Aspire.Hosting.Tests;

[TestClass]
public class Given_AndroidEmulatorHead
{
	private readonly TestSolution _solution = new();

	[TestCleanup]
	public void DeleteSolution() => _solution.Dispose();

	private static IResourceBuilder<ExecutableResource> AddApiWithHttps(IDistributedApplicationBuilder builder) =>
		TestSolution.AddApi(builder)
			.WithHttpsEndpoint(name: "https")
			.WithEndpoint("https", endpoint => endpoint.AllocatedEndpoint = new AllocatedEndpoint(endpoint, "localhost", 7171));

	[TestMethod]
	public async Task When_Started_Then_ItDeploysTheAndroidFrameworkToTheEmulator()
	{
		var builder = _solution.CreateBuilder();

		var android = _solution.AddAndroidEmulator(builder);

		android.Resource.Name.Should().Be("app-android");
		var result = await ExecutionConfiguration.ResolveAsync(builder, android.Resource);
		result.Arguments.Select(argument => argument.Value).Should()
			.Equal("run", "--project", _solution.ProjectPath, "-f", TestSolution.AndroidTargetFramework, "--no-build", "--no-launch-profile", "-p:AdbTarget=-e");
		result.EnvironmentVariables.Should().NotContainKey("OTEL_EXPORTER_OTLP_ENDPOINT");
		android.Resource.Annotations.OfType<ExplicitStartupAnnotation>().Should().ContainSingle();
		android.Resource.Annotations.OfType<ManifestPublishingCallbackAnnotation>().Should().Equal(ManifestPublishingCallbackAnnotation.Ignore);
	}

	[TestMethod]
	public async Task When_TheDevServerHasAPort_Then_TheDeployKeepsIt()
	{
		var builder = _solution.CreateBuilder();
		builder.Configuration[UnoDevServer.EnabledSetting] = "true";
		var android = _solution.AddAndroidEmulator(builder);
		android.Resource.Project.DevServer!.SetPort(5000);

		var result = await ExecutionConfiguration.ResolveAsync(builder, android.Resource);

		result.Arguments.Select(argument => argument.Value).Should().Contain($"-p:{UnoDevServer.PortProperty}=5000");
	}

	[TestMethod]
	public async Task When_ApiIsReferenced_Then_OnlyItsHttpAddressIsBakedForTheEmulator()
	{
		var builder = _solution.CreateBuilder();
		var api = AddApiWithHttps(builder);
		var logger = new ListLogger();

		var android = _solution.AddAndroidEmulator(builder)
			.WithReference(api.GetEndpoint("http"))
			.WithReference(api.GetEndpoint("https"));
		await TestSolution.WriteClientEnvironmentAsync(builder, android.Resource, logger);

		_solution.BakedVariables(TestSolution.AndroidTargetFramework).Should()
			.Equal(new Dictionary<string, string>
			{
				["API_HTTP"] = "http://10.0.2.2:5171",
				["SERVICES__API__HTTP__0"] = "http://10.0.2.2:5171",
			});
		logger.Entries.Should().Contain(entry => entry.Level == LogLevel.Information
			&& entry.Message.Contains("services__api__https__0") && entry.Message.Contains("API_HTTPS"));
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

		var android = _solution.AddAndroidEmulator(builder).WithReference(api.GetEndpoint("https"));
		await TestSolution.WriteClientEnvironmentAsync(builder, android.Resource, logger);

		_solution.BakedVariables(TestSolution.AndroidTargetFramework).Should().BeEmpty();
		logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning)
			.Which.Message.Should().Contain("no address for api");
	}

	// The app picks: the placeholders when its build has the relay, the direct address otherwise.
	[TestMethod]
	public async Task When_TheDevServerRelaysServices_Then_PlaceholdersAreBakedBesideTheDirectAddress()
	{
		var builder = _solution.CreateBuilder();
		var api = AddApiWithHttps(builder);
		var logger = new ListLogger();
		var android = _solution.AddAndroidEmulator(builder)
			.WithReference(api.GetEndpoint("http"))
			.WithReference(api.GetEndpoint("https"));
		try
		{
			await TestSolution.WriteClientEnvironmentAsync(builder, android.Resource, logger, relayServices: true);

			_solution.BakedVariables(TestSolution.AndroidTargetFramework).Should().Equal(new Dictionary<string, string>
			{
				["SERVICES__API__HTTP__0"] = "http://10.0.2.2:5171",
				["API_HTTP"] = "http://10.0.2.2:5171",
				[ServiceRelay.RelayIdVariable] = android.Resource.TelemetryRelayId,
				["UNO_ASPIRE_RELAYED_SERVICES__API__HTTPS__0"] = "https://api-https-0.uno-relay.invalid",
				["UNO_ASPIRE_RELAYED_SERVICES__API__HTTP__0"] = "http://api-http-0.uno-relay.invalid",
			});
			(await ServiceRelayFile.ReadAsync(android.Resource.TelemetryRelayId, CancellationToken.None))!.Services.Should().Equal(new Dictionary<string, string>
			{
				["http://api-http-0.uno-relay.invalid"] = "http://localhost:5171",
				["https://api-https-0.uno-relay.invalid"] = "https://localhost:7171",
			});
			logger.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
		}
		finally
		{
			File.Delete(ServiceRelay.TargetsPath(android.Resource));
		}
	}

	[TestMethod]
	public async Task When_ApiOffersOnlyHttpsAndTheDevServerRelays_Then_TheHeadDoesNotWarn()
	{
		var builder = _solution.CreateBuilder();
		var api = builder.AddExecutable("api", "api", ".")
			.WithHttpsEndpoint(name: "https")
			.WithEndpoint("https", endpoint => endpoint.AllocatedEndpoint = new AllocatedEndpoint(endpoint, "localhost", 7171));
		var logger = new ListLogger();
		var android = _solution.AddAndroidEmulator(builder).WithReference(api.GetEndpoint("https"));
		try
		{
			await TestSolution.WriteClientEnvironmentAsync(builder, android.Resource, logger, relayServices: true);

			_solution.BakedVariables(TestSolution.AndroidTargetFramework).Should().Equal(new Dictionary<string, string>
			{
				[ServiceRelay.RelayIdVariable] = android.Resource.TelemetryRelayId,
				["UNO_ASPIRE_RELAYED_SERVICES__API__HTTPS__0"] = "https://api-https-0.uno-relay.invalid",
			});
			logger.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
			logger.Entries.Should().Contain(entry => entry.Message.Contains("through the dev server"));
		}
		finally
		{
			File.Delete(ServiceRelay.TargetsPath(android.Resource));
		}
	}

	// The emulator reaches an address that is not on the host's loopback by itself.
	[TestMethod]
	public async Task When_AServiceIsNotOnTheLoopback_Then_ItIsNotRelayed()
	{
		var builder = _solution.CreateBuilder();
		var android = _solution.AddAndroidEmulator(builder)
			.WithEnvironment("services__tunnel__https__0", "https://example.devtunnels.ms");
		try
		{
			await TestSolution.WriteClientEnvironmentAsync(builder, android.Resource, relayServices: true);

			_solution.BakedVariables(TestSolution.AndroidTargetFramework).Should()
				.Equal(new Dictionary<string, string> { ["SERVICES__TUNNEL__HTTPS__0"] = "https://example.devtunnels.ms" });
			(await ServiceRelayFile.ReadAsync(android.Resource.TelemetryRelayId, CancellationToken.None))!.Services.Should().BeEmpty();
		}
		finally
		{
			File.Delete(ServiceRelay.TargetsPath(android.Resource));
		}
	}

	[TestMethod]
	[DataRow("true", "true", true, DisplayName = "Asked for, with a dev server")]
	[DataRow("true", "false", false, DisplayName = "Asked for, but the dev server is off: nothing could relay")]
	[DataRow(null, "true", false, DisplayName = "Not asked for: off by default")]
	public void When_TheHeadIsAdded_Then_ItIsRelayedOnlyWhenAskedForAndPossible(string? relaySetting, string devServerSetting, bool expected)
	{
		var builder = _solution.CreateBuilder();
		builder.Configuration[UnoDevServer.EnabledSetting] = devServerSetting;
		var android = _solution.AddAndroidEmulator(builder);

		ServiceRelay.AppliesTo(relaySetting, android.Resource, cannotReachTheHost: true).Should().Be(expected);
		ServiceRelay.AppliesTo(relaySetting, android.Resource, cannotReachTheHost: false).Should().BeFalse("a head on the host calls its loopback itself");
	}

	[TestMethod]
	public void When_TheRelaySettingIsNotTrueOrFalse_Then_TheAppHostStops()
	{
		var builder = _solution.CreateBuilder();
		builder.Configuration[ServiceRelay.EnabledSetting] = "maybe";

		var adding = () => _solution.AddAndroidEmulator(builder);

		adding.Should().Throw<DistributedApplicationException>().WithMessage($"*{ServiceRelay.EnabledSetting}*true or false*");
	}

	[TestMethod]
	public async Task When_ServiceVariableIsSet_Then_ItIsTreatedAsAServiceAddress()
	{
		var builder = _solution.CreateBuilder();

		var android = _solution.AddAndroidEmulator(builder)
			.WithEnvironment("services__legacy__http__0", "http://localhost:6000");
		await TestSolution.WriteClientEnvironmentAsync(builder, android.Resource);

		_solution.BakedVariables(TestSolution.AndroidTargetFramework).Should()
			.Equal(new Dictionary<string, string> { ["SERVICES__LEGACY__HTTP__0"] = "http://10.0.2.2:6000" });
	}

	[TestMethod]
	public async Task When_AnyVariableHoldsALoopbackAddress_Then_ItGetsTheEmulatorHostAndIsUppercased()
	{
		var builder = _solution.CreateBuilder();

		var android = _solution.AddAndroidEmulator(builder)
			.WithEnvironment("Feature__Url", "http://localhost:1234/");
		await TestSolution.WriteClientEnvironmentAsync(builder, android.Resource);

		_solution.BakedVariables(TestSolution.AndroidTargetFramework).Should()
			.Equal(new Dictionary<string, string> { ["FEATURE__URL"] = "http://10.0.2.2:1234/" });
	}

	[TestMethod]
	public async Task When_AVariableHoldsAnHttpsLoopbackAddress_Then_ItIsLeftOutWithAWarning()
	{
		var builder = _solution.CreateBuilder();
		var logger = new ListLogger();

		var android = _solution.AddAndroidEmulator(builder).WithEnvironment("Auth__Authority", "https://localhost:5001");
		await TestSolution.WriteClientEnvironmentAsync(builder, android.Resource, logger);

		_solution.BakedVariables(TestSolution.AndroidTargetFramework).Should().BeEmpty();
		logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning).Which.Message.Should().Contain("Auth__Authority");
	}

	[TestMethod]
	public async Task When_TwoNamesDifferOnlyByCase_Then_TheStartFails()
	{
		var builder = _solution.CreateBuilder();
		var android = _solution.AddAndroidEmulator(builder)
			.WithEnvironment("Name", "one")
			.WithEnvironment("NAME", "two");

		var start = async () =>
		{
			await TestSolution.WriteClientEnvironmentAsync(builder, android.Resource);
		};

		await start.Should().ThrowAsync<DistributedApplicationException>().WithMessage("*only by case*");
	}

	[TestMethod]
	[DataRow("http://localhost:5171", "http://10.0.2.2:5171")]
	[DataRow("http://127.0.0.1:5171/", "http://10.0.2.2:5171/")]
	[DataRow("http://[::1]:5171", "http://10.0.2.2:5171")]
	[DataRow("http://api.internal:5171", "http://api.internal:5171")]
	[DataRow("https://api.example.devtunnels.ms", "https://api.example.devtunnels.ms", DisplayName = "A trusted https address stays")]
	[DataRow("http://localhost:5171/a%20b", "http://10.0.2.2:5171/a%20b", DisplayName = "An encoded path stays encoded")]
	[DataRow(@"C:\data", @"C:\data", DisplayName = "A path stays")]
	[DataRow("localhost:6379", "localhost:6379", DisplayName = "A host and port without a scheme stays")]
	[DataRow("urn:app:1", "urn:app:1", DisplayName = "A URI without a host stays")]
	public void When_AValueIsPlanned_Then_OnlyALoopbackHttpAddressBecomesTheEmulatorHost(string value, string expected)
	{
		var plan = new BakePlan(new Dictionary<string, string> { ["services__api__http__0"] = value }, []);

		var planned = BakedEnvironment.ForAndroidEmulator(plan);

		planned.Variables.Should().Equal(new Dictionary<string, string> { ["SERVICES__API__HTTP__0"] = expected });
	}
}
