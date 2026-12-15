using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Eventing;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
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
	public async Task When_ASimulatorIsSelected_Then_ItRunsTheiOSFrameworkOnIt()
	{
		var builder = _solution.CreateBuilder();
		var ios = _solution.AddiOSSimulator(builder);

		ios.Resource.SelectedDevice = Udid;

		ios.Resource.Name.Should().Be("app-ios");
		var result = await ExecutionConfiguration.ResolveAsync(builder, ios.Resource);
		string[] expected =
		[
			"run", "--project", _solution.ProjectPath, "-f", TestSolution.IOSTargetFramework, "--no-build", "--no-launch-profile",
			$"-p:Device={Udid}", $"-p:_DeviceName=:v2:udid={Udid}",
			.. AppOutputArguments,
		];
		result.Arguments.Select(argument => argument.Value).Should().Equal(expected);
		result.EnvironmentVariables.Should().NotContainKey("OTEL_EXPORTER_OTLP_ENDPOINT");
		ios.Resource.Annotations.OfType<ExplicitStartupAnnotation>().Should().ContainSingle();
		ios.Resource.Annotations.OfType<ManifestPublishingCallbackAnnotation>().Should().Equal(ManifestPublishingCallbackAnnotation.Ignore);
	}

	// Without them, mlaunch reads the app's output through simctl's console, where an entry over 8 KB freezes the app.
	private static readonly string[] AppOutputArguments =
	[
		"-p:_MlaunchStandardOutputPath=/dev/stdout",
		"-p:_MlaunchStandardErrorPath=/dev/stderr",
	];

	[TestMethod]
	public async Task When_NoSimulatorIsSelectedYet_Then_TheAppOutputPathsAreStillSet()
	{
		var builder = _solution.CreateBuilder();
		var ios = _solution.AddiOSSimulator(builder);

		var result = await ExecutionConfiguration.ResolveAsync(builder, ios.Resource);

		result.Arguments.Select(argument => argument.Value).Should().ContainInOrder(AppOutputArguments);
	}

	// From 27.2, the iOS SDK copies StandardOutputPath and StandardErrorPath, wherever the app or the AppHost sets them, over the
	// internal names inside its target, where they win over a -p: value. The head sets neither public name, so the user's
	// is the only one.
	[TestMethod]
	[DataRow("-p:StandardErrorPath=app.log")]
	[DataRow("-p:StandardOutputPath=app.log")]
	public async Task When_TheAppHostSetsAPublicOutputPath_Then_TheHeadSetsNoValueForIt(string userArgument)
	{
		var builder = _solution.CreateBuilder();
		var ios = _solution.AddiOSSimulator(builder).WithArgs(userArgument);
		ios.Resource.SelectedDevice = Udid;

		var arguments = (await ExecutionConfiguration.ResolveAsync(builder, ios.Resource)).Arguments.Select(argument => argument.Value).ToList();

		var userProperty = userArgument[..userArgument.IndexOf('=')];
		arguments.Where(argument => argument.StartsWith(userProperty + "=", StringComparison.Ordinal)).Should().Equal(userArgument);
	}

	// dotnet run keeps the last value given to a property.
	[TestMethod]
	[DataRow("-p:_MlaunchStandardErrorPath=app.log", "-p:_MlaunchStandardErrorPath=/dev/stderr")]
	[DataRow("-p:_MlaunchStandardOutputPath=app.log", "-p:_MlaunchStandardOutputPath=/dev/stdout")]
	public async Task When_TheAppHostSetsAnInternalOutputPath_Then_ItComesAfterTheHeadsDefault(string userArgument, string headDefault)
	{
		var builder = _solution.CreateBuilder();
		var ios = _solution.AddiOSSimulator(builder).WithArgs(userArgument);
		ios.Resource.SelectedDevice = Udid;

		// Resolved at each start of the head.
		await ExecutionConfiguration.ResolveAsync(builder, ios.Resource);
		var arguments = (await ExecutionConfiguration.ResolveAsync(builder, ios.Resource)).Arguments.Select(argument => argument.Value).ToList();

		var userProperty = userArgument[..userArgument.IndexOf('=')];
		arguments.Where(argument => argument.StartsWith(userProperty + "=", StringComparison.Ordinal)).Should().Equal(headDefault, userArgument);
	}

	private const string OtherUdid = "0B6C4E8A-5A1D-4F2E-9F3D-2C7B1E0A6D45";

	// iPhone 17 on two runtimes, one of them booted.
	private const string Simulators = $$"""
		{
		  "devices": {
		    "com.apple.CoreSimulator.SimRuntime.iOS-26-0": [ { "udid": "{{OtherUdid}}", "name": "iPhone 17", "state": "Shutdown" } ],
		    "com.apple.CoreSimulator.SimRuntime.iOS-27-1": [ { "udid": "{{Udid}}", "name": "iPhone 17", "state": "Booted" }, { "udid": "{{OtherUdid}}0", "name": "iPad", "state": "Shutdown" } ]
		  }
		}
		""";

	[TestMethod]
	public void When_ASimulatorIsBooted_Then_ThePickerListsItFirst()
	{
		// The fixture lists a shutdown simulator before the booted one.
		var options = IOSSimulators.Options(Simulators, "app-ios");

		options.Select(option => option.Key).Should().Equal(Udid, OtherUdid);
	}

	[TestMethod]
	[DataRow("iPhone 17", Udid, DisplayName = "By name, the booted one")]
	[DataRow("0b6c4e8a-5a1d-4f2e-9f3d-2c7b1e0a6d45", OtherUdid, DisplayName = "By UDID, in upper case")]
	public void When_ASimulatorIsNamed_Then_ItsUdidIsUsed(string device, string udid)
	{
		IOSSimulators.Select(Simulators, "app-ios", device).Should().Be(udid);
	}

	[TestMethod]
	[DataRow("iPhone 99", "no iOS simulator 'iPhone 99' on this Mac", DisplayName = "Not on this Mac")]
	[DataRow("iPad", "is not one", DisplayName = "A UDID that is not one")]
	public void When_TheNamedSimulatorCannotBeUsed_Then_TheStartFailsBeforeTheBuild(string device, string message)
	{
		var select = () => IOSSimulators.Select(Simulators, "app-ios", device);

		select.Should().Throw<DistributedApplicationException>().WithMessage($"*{message}*");
	}

	[TestMethod]
	[OSCondition(ConditionMode.Exclude, OperatingSystems.OSX)]
	[DataRow(false, DisplayName = "The booted simulator")]
	[DataRow(true, DisplayName = "A named simulator")]
	public async Task When_TheAppHostIsNotOnMacOS_Then_TheStartFailsBeforeTheBuild(bool namesDevice)
	{
		var builder = _solution.CreateBuilder();
		// Aspire's own start subscribers check these paths; nothing is started.
		builder.Configuration["DcpPublisher:CliPath"] = "dcp";
		builder.Configuration["DcpPublisher:DashboardPath"] = "dashboard";
		var ios = _solution.AddiOSSimulator(builder);
		if (namesDevice)
		{
			ios.WithDevice(Udid);
		}

		await using var app = builder.Build();

		var start = () => app.Services.GetRequiredService<IDistributedApplicationEventing>()
			.PublishAsync(new BeforeResourceStartedEvent(ios.Resource, app.Services));

		await start.Should().ThrowAsync<DistributedApplicationException>().WithMessage("*needs the AppHost to run on macOS*");
		File.Exists(Path.Join(_solution.AppFolder, "compiled.txt")).Should().BeFalse("the start fails before the build");
		ios.Resource.SelectedDevice.Should().BeNull();
	}

	[TestMethod]
	public void When_AValueHasABackslash_Then_ItIsNotWrittenIntoTheApp()
	{
		var plan = new BakePlan(new Dictionary<string, string> { ["Path"] = @"C:\data", ["Other"] = "value" }, []);

		var planned = BakedEnvironment.WithoutUnwritable("app-ios", BakedEnvironment.ForIOSSimulator(plan));

		planned.Variables.Should().Equal(new Dictionary<string, string> { ["Other"] = "value" });
		planned.LeftOutUnwritable.Should().ContainSingle().Which.Should().Contain("Path");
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

		IOSSimulators.Options(json, "app-ios").Should().ContainSingle().Which.Key.Should().Be(Udid);
	}

	[TestMethod]
	public void When_NoEligibleSimulatorExists_Then_ThePickerGetsNoOptions() =>
		IOSSimulators.Options("""{ "devices": {} }""", "app-ios").Should().BeEmpty();

	[TestMethod]
	public void When_SimulatorsOnDifferentRuntimesAreAvailable_Then_BothCanBeChosen()
	{
		var options = IOSSimulators.Options(Simulators, "app-ios");
		options.Select(option => option.Key).Should().BeEquivalentTo([Udid, OtherUdid]);
		options.Single(option => option.Key == OtherUdid).Value.Should().Contain("26.0").And.Contain("Shutdown");
		options.Single(option => option.Key == Udid).Value.Should().Contain("27.1").And.Contain("Booted");
	}

	[TestMethod]
	public void When_SimulatorDiscoveryIsUnreadable_Then_TheStartFails()
	{
		var select = () => IOSSimulators.Options("not json", "app-ios");
		select.Should().Throw<DistributedApplicationException>().WithMessage("*could not be read*");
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

	[TestMethod]
	public void When_ASimulatorIsUnavailable_Then_ItIsLeftOut()
	{
		// Left by a runtime Xcode no longer has: the build would succeed and the launch fail.
		var json = $$"""
			{
			  "devices": {
			    "com.apple.CoreSimulator.SimRuntime.iOS-26-5": [ { "udid": "{{OtherUdid}}", "name": "iPhone 17 Pro", "state": "Shutdown", "isAvailable": false } ],
			    "com.apple.CoreSimulator.SimRuntime.iOS-27-1": [ { "udid": "{{Udid}}", "name": "iPhone 17 Pro", "state": "Shutdown", "isAvailable": true } ]
			  }
			}
			""";

		IOSSimulators.Select(json, "app-ios", "iPhone 17 Pro").Should().Be(Udid);
		var selectTheUnavailable = () => IOSSimulators.Select(json, "app-ios", OtherUdid);
		selectTheUnavailable.Should().Throw<DistributedApplicationException>().WithMessage("*no iOS simulator*");
	}

	private const string RecordsABuild = """
		<Target Name="Build">
			<WriteLinesToFile File="built.txt" Lines="built" Overwrite="true" />
		</Target>
		""";

	[TestMethod]
	[Timeout(120_000)]
	[DataRow("<ApplicationId>com.example.app</ApplicationId>", "com.example.app", DisplayName = "Set")]
	[DataRow("<ApplicationId Condition=\"'$(Configuration)' == 'Release'\">com.example.release</ApplicationId>", "com.example.release", DisplayName = "Set for the configuration the head is built in")]
	[DataRow("", null, DisplayName = "Not set")]
	[DataRow("<ApplicationId>com.example.app;rm</ApplicationId>", null, DisplayName = "Not a bundle identifier")]
	public async Task When_TheAppIsBuilt_Then_ItsBundleIdentifierIsReadToCloseItLater(string property, string? expected)
	{
		using var solution = new TestSolution($"<PropertyGroup><TargetFrameworks>{TestSolution.IOSTargetFramework}</TargetFrameworks>{property}</PropertyGroup>{RecordsABuild}");
		var ios = solution.AddiOSSimulator(solution.CreateBuilder());
		var logger = new ListLogger();

		var applicationId = await IOSSimulators.ApplicationIdAsync(ios.Resource, ["-c", "Release"], logger, CancellationToken.None);

		applicationId.Should().Be(expected);
		logger.Entries.Count(entry => entry.Level == LogLevel.Warning).Should().Be(expected is null ? 1 : 0);
		File.Exists(Path.Join(solution.AppFolder, "built.txt")).Should().BeFalse("the project is only evaluated");
	}

	[TestMethod]
	[OSCondition(ConditionMode.Exclude, OperatingSystems.OSX)]
	public async Task When_TheAppIsClosed_Then_ALaterStopDoesNotCloseItAgain()
	{
		// Off macOS there is no xcrun: each attempt to close the app logs a warning.
		var ios = _solution.AddiOSSimulator(_solution.CreateBuilder()).Resource;
		ios.SetLaunchedApp(new(Udid, "com.example.app"));
		var logger = new ListLogger();

		await IOSSimulators.TerminateAsync(ios, logger, CancellationToken.None);
		await IOSSimulators.TerminateAsync(ios, logger, CancellationToken.None);

		logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning, "an app started since, from an IDE for example, is not the head's to close");
	}

	[TestMethod]
	[OSCondition(ConditionMode.Exclude, OperatingSystems.OSX)]
	public async Task When_NoAppWasLaunched_Then_TheStopClosesNothing()
	{
		// A head whose build failed launched nothing.
		var ios = _solution.AddiOSSimulator(_solution.CreateBuilder()).Resource;
		var logger = new ListLogger();

		await IOSSimulators.TerminateAsync(ios, logger, CancellationToken.None);

		logger.Entries.Should().BeEmpty();
	}
}
