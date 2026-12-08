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
		var builder = _solution.CreateBuilder(withDevServer: true);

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
	public async Task When_AnEmulatorIsPinned_Then_TheSdkAndAdbUseTheSameSerial()
	{
		var builder = _solution.CreateBuilder();
		var head = _solution.AddAndroidEmulator(builder).WithDevice("emulator-5556");
		var result = await ExecutionConfiguration.ResolveAsync(builder, head.Resource);
		result.Arguments.Select(argument => argument.Value).Should().Contain("-p:Device=emulator-5556")
			.And.Contain("-p:AdbTarget=-s emulator-5556").And.NotContain("-p:AdbTarget=-e");
	}

	[TestMethod]
	[DataRow("5554")]
	[DataRow("emulator-0")]
	[DataRow("emulator-5554;foo")]
	public void When_ThePinIsNotAnEmulatorSerial_Then_RegistrationFails(string device)
	{
		var head = _solution.AddAndroidEmulator(_solution.CreateBuilder());
		Action configure = () => head.WithDevice(device);
		configure.Should().Throw<ArgumentException>();
	}

	[TestMethod]
	public async Task When_TheDevServerHasAPort_Then_TheDeployKeepsIt()
	{
		var builder = _solution.CreateBuilder(withDevServer: true);
		builder.Configuration[UnoDevServer.EnabledSetting] = "true";
		var android = _solution.AddAndroidEmulator(builder);
		android.Resource.Project.DevServer!.SetPort(5000);

		var result = await ExecutionConfiguration.ResolveAsync(builder, android.Resource);

		result.Arguments.Select(argument => argument.Value).Should().Contain($"-p:{UnoDevServer.PortProperty}=5000");
	}

	[TestMethod]
	public async Task When_LocalServicesAreReferenced_Then_OnlyPlaceholdersAreBakedByDefault()
	{
		var builder = _solution.CreateBuilder(withDevServer: true);
		var api = AddApiWithHttps(builder);
		var logger = new ListLogger();
		var android = _solution.AddAndroidEmulator(builder)
			.WithReference(api.GetEndpoint("http"))
			.WithReference(api.GetEndpoint("https"));
		try
		{
			await TestSolution.WriteClientEnvironmentAsync(builder, android.Resource, logger);

			_solution.BakedVariables(TestSolution.AndroidTargetFramework).Should().Equal(new Dictionary<string, string>
			{
				["SERVICES__API__HTTP__0"] = "http://api-http-0.uno-relay.invalid",
				["API_HTTP"] = "http://api-http-0.uno-relay.invalid",
				[ServiceRelay.RelayIdVariable] = android.Resource.TelemetryRelayId,
				["SERVICES__API__HTTPS__0"] = "https://api-https-0.uno-relay.invalid",
				["API_HTTPS"] = "https://api-https-0.uno-relay.invalid",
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
		var builder = _solution.CreateBuilder(withDevServer: true);
		var api = builder.AddExecutable("api", "api", ".")
			.WithHttpsEndpoint(name: "https")
			.WithEndpoint("https", endpoint => endpoint.AllocatedEndpoint = new AllocatedEndpoint(endpoint, "localhost", 7171));
		var logger = new ListLogger();
		var android = _solution.AddAndroidEmulator(builder).WithReference(api.GetEndpoint("https"));
		try
		{
			await TestSolution.WriteClientEnvironmentAsync(builder, android.Resource, logger);

			_solution.BakedVariables(TestSolution.AndroidTargetFramework).Should().Equal(new Dictionary<string, string>
			{
				[ServiceRelay.RelayIdVariable] = android.Resource.TelemetryRelayId,
				["API_HTTPS"] = "https://api-https-0.uno-relay.invalid",
				["SERVICES__API__HTTPS__0"] = "https://api-https-0.uno-relay.invalid",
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
		var builder = _solution.CreateBuilder(withDevServer: true);
		var android = _solution.AddAndroidEmulator(builder)
			.WithEnvironment("services__tunnel__https__0", "https://example.devtunnels.ms");
		try
		{
			await TestSolution.WriteClientEnvironmentAsync(builder, android.Resource);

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
	public async Task When_DevServerIsDisabled_Then_LocalServicesFailWithAnActionableError()
	{
		var builder = _solution.CreateBuilder();
		var api = AddApiWithHttps(builder);
		var android = _solution.AddAndroidEmulator(builder).WithReference(api.GetEndpoint("https"));

		var start = () => TestSolution.WriteClientEnvironmentAsync(builder, android.Resource);

		await start.Should().ThrowAsync<DistributedApplicationException>().WithMessage("*Uno:DevServer:Enabled*");
		File.Exists(_solution.ValuesPathFor(TestSolution.AndroidTargetFramework)).Should().BeFalse();
	}

	[TestMethod]
	public async Task When_ServiceVariableIsSet_Then_ItIsTreatedAsAServiceAddress()
	{
		var builder = _solution.CreateBuilder(withDevServer: true);

		var android = _solution.AddAndroidEmulator(builder)
			.WithEnvironment("services__legacy__http__0", "http://localhost:6000");
		await TestSolution.WriteClientEnvironmentAsync(builder, android.Resource);

		_solution.BakedVariables(TestSolution.AndroidTargetFramework).Should()
			.Contain("SERVICES__LEGACY__HTTP__0", "http://legacy-http-0.uno-relay.invalid");
	}

	[TestMethod]
	public async Task When_AnUnreferencedLoopbackUrlIsConfigured_Then_ItDoesNotAuthorizeADestination()
	{
		var builder = _solution.CreateBuilder(withDevServer: true);

		var android = _solution.AddAndroidEmulator(builder)
			.WithEnvironment("Feature__Url", "http://localhost:1234/");
		await TestSolution.WriteClientEnvironmentAsync(builder, android.Resource);

		_solution.BakedVariables(TestSolution.AndroidTargetFramework).Should()
			.BeEmpty();
	}

	[TestMethod]
	public async Task When_AVariableHoldsAnHttpsLoopbackAddress_Then_ItIsLeftOutWithAWarning()
	{
		var builder = _solution.CreateBuilder(withDevServer: true);
		var logger = new ListLogger();

		var android = _solution.AddAndroidEmulator(builder).WithEnvironment("Auth__Authority", "https://localhost:5001");
		await TestSolution.WriteClientEnvironmentAsync(builder, android.Resource, logger);

		_solution.BakedVariables(TestSolution.AndroidTargetFramework).Should().BeEmpty();
		logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning).Which.Message.Should().Contain("Auth__Authority");
	}

	[TestMethod]
	public void When_AnAliasReferencesAService_Then_ItsPathAndQueryStayOnThePlaceholder()
	{
		var plan = new BakePlan(new Dictionary<string, string>
		{
			["services__api__https__0"] = "https://localhost:5000",
			["Feature__Url"] = "https://localhost:5000/a%20b?q=abc",
		}, []);

		BakedEnvironment.ForAndroid(plan).Variables["FEATURE__URL"].Should().Be("https://api-https-0.uno-relay.invalid/a%20b?q=abc");
	}

	[TestMethod]
	public async Task When_DevServerIsDisabled_Then_ExternalServicesStillWorkWithoutRelayConfiguration()
	{
		var builder = _solution.CreateBuilder();
		var android = _solution.AddAndroidEmulator(builder).WithEnvironment("services__api__https__0", "https://api.example.com");

		await TestSolution.WriteClientEnvironmentAsync(builder, android.Resource);

		_solution.BakedVariables(TestSolution.AndroidTargetFramework).Should().Equal(new Dictionary<string, string> { ["SERVICES__API__HTTPS__0"] = "https://api.example.com" });
	}

	[TestMethod]
	public async Task When_TwoNamesDifferOnlyByCase_Then_TheStartFails()
	{
		var builder = _solution.CreateBuilder(withDevServer: true);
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
	[DataRow("http://localhost:5171", "http://api-http-0.uno-relay.invalid")]
	[DataRow("http://127.0.0.1:5171/", "http://api-http-0.uno-relay.invalid/")]
	[DataRow("http://[::1]:5171", "http://api-http-0.uno-relay.invalid")]
	[DataRow("http://api.internal:5171", "http://api.internal:5171")]
	[DataRow("https://api.example.devtunnels.ms", "https://api.example.devtunnels.ms", DisplayName = "A trusted https address stays")]
	[DataRow(@"C:\data", @"C:\data", DisplayName = "A path stays")]
	[DataRow("localhost:6379", "localhost:6379", DisplayName = "A host and port without a scheme stays")]
	[DataRow("urn:app:1", "urn:app:1", DisplayName = "A URI without a host stays")]
	public void When_AValueIsPlanned_Then_OnlyLoopbackHttpServicesAreReplaced(string value, string expected)
	{
		var plan = new BakePlan(new Dictionary<string, string> { ["services__api__http__0"] = value }, []);

		var planned = BakedEnvironment.ForAndroid(plan);

		planned.Variables.Should().Equal(new Dictionary<string, string> { ["SERVICES__API__HTTP__0"] = expected });
	}
}
