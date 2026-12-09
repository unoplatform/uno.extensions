using System.Xml.Linq;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Eventing;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Uno.Extensions.Aspire.DevServer;

namespace Uno.Extensions.Aspire.Hosting.Tests;

[TestClass]
public class Given_DeviceHeads
{
	private const string AndroidSerial = "R58M123abcd";
	private const string IOSUdid = "00008110-001234AB0CDE001E";

	// No mobile SDK or device is involved: the real BeforeResourceStarted handler builds this project,
	// whose only target records the options forwarded by HeadBuild.
	private const string RecordsBuild = """
		<Target Name="Restore" />
		<Target Name="Build">
			<Error Condition="'$(ArtifactsPath)' == ''" Text="The device build needs an artifacts path." />
			<MakeDir Directories="$(ArtifactsPath)" />
			<WriteLinesToFile File="$(ArtifactsPath)/device-build.txt"
				Lines="Framework=$(TargetFramework);AdbTarget=$(AdbTarget);Device=$(Device);DeviceName=$(_DeviceName);Runtime=$(RuntimeIdentifier);Session=$(UnoAspireDeviceSession);Artifacts=$(ArtifactsPath)"
				Overwrite="true" />
		</Target>
		""";

	private readonly TestSolution _solution = new(RecordsBuild);
	private readonly List<UnoHeadResource> _heads = [];

	[TestCleanup]
	public void DeleteSolution()
	{
		foreach (var head in _heads)
		{
			foreach (var path in new[] { ServiceRelay.TargetsPath(head), TelemetryRelay.DestinationPath(head) }.Where(File.Exists))
			{
				File.Delete(path);
			}
		}
		_solution.Dispose();
	}

	private IResourceBuilder<UnoDeviceResource> AddDevice(IResourceBuilder<UnoProjectResource> project, bool ios, string? name = null, string? deviceId = null)
	{
		IResourceBuilder<UnoDeviceResource> head = ios
			? project.AddiOSDevice(name, deviceId)
			: project.AddAndroidDevice(name, deviceId);
		_heads.Add(head.Resource);
		return head;
	}

	private static Dictionary<string, string> ReadVariables(UnoHeadResource head) =>
		XElement.Load(BakedEnvironment.ValuesPath(head))
			.Descendants("_UnoAspireEnvironment")
			.ToDictionary(item => item.Attribute("Include")!.Value, item => Uri.UnescapeDataString(item.Attribute("Value")!.Value));

	private static async Task<string[]> ArgumentsAsync(IDistributedApplicationBuilder builder, UnoHeadResource head) =>
		(await ExecutionConfiguration.ResolveAsync(builder, head)).Arguments.Select(argument => argument.Value).ToArray();

	private static string ArtifactsPath(string[] arguments)
	{
		arguments.Should().ContainSingle(argument => argument == "--artifacts-path");
		var index = Array.IndexOf(arguments, "--artifacts-path");
		index.Should().BeLessThan(arguments.Length - 1);
		var path = arguments[index + 1];
		Path.IsPathRooted(path).Should().BeTrue();
		return path;
	}

	private static Task StartAsync(DistributedApplication app, UnoHeadResource head) =>
		app.Services.GetRequiredService<IDistributedApplicationEventing>()
			.PublishAsync(new BeforeResourceStartedEvent(head, app.Services));

	[TestMethod]
	[DataRow(false, "app-android-device")]
	[DataRow(true, "app-ios-device")]
	public async Task When_Registered_Then_TheDeviceIsExplicitExcludedAndTargetsPhysicalHardware(bool ios, string expectedName)
	{
		var builder = _solution.CreateBuilder();
		var project = builder.AddUnoProject("app", _solution.ProjectPath);
		var head = AddDevice(project, ios, deviceId: ios ? IOSUdid : AndroidSerial).Resource;

		var arguments = await ArgumentsAsync(builder, head);

		builder.Resources.Should().Contain(head);
		head.Project.Should().BeSameAs(project.Resource);
		head.Name.Should().Be(expectedName);
		head.TargetFramework.Should().Be(ios ? TestSolution.IOSTargetFramework : TestSolution.AndroidTargetFramework);
		head.Annotations.OfType<ExplicitStartupAnnotation>().Should().ContainSingle();
		head.Annotations.OfType<ManifestPublishingCallbackAnnotation>().Should().Equal(ManifestPublishingCallbackAnnotation.Ignore);
		arguments.Should().ContainInOrder("run", "--project", _solution.ProjectPath, "-f", head.TargetFramework, "--no-build", "--no-launch-profile");
		arguments.Should().Contain($"-p:UnoAspireDeviceSession={head.TelemetryRelayId}");
		ArtifactsPath(arguments).Should().Be(head.ArtifactsPath);
		arguments.Should().NotContain(argument => argument.Contains("simulator", StringComparison.OrdinalIgnoreCase)
			|| argument.Contains(":v2:", StringComparison.Ordinal) || argument == "-p:AdbTarget=-e");
		if (ios)
		{
			arguments.Should().Contain($"-p:Device={IOSUdid}").And.Contain($"-p:_DeviceName={IOSUdid}");
			arguments.Should().ContainInOrder("-r", "ios-arm64");
			arguments.Should().NotContain(argument => argument.StartsWith("-p:AdbTarget=", StringComparison.Ordinal));
		}
		else
		{
			arguments.Should().Contain($"-p:AdbTarget=-s {AndroidSerial}");
			arguments.Should().NotContain(argument => argument.StartsWith("-p:_DeviceName=", StringComparison.Ordinal));
		}
	}

	[TestMethod]
	[DataRow(false, "zero")]
	[DataRow(true, "zero")]
	[DataRow(false, "name-only")]
	[DataRow(true, "name-only")]
	[DataRow(false, "named-id")]
	[DataRow(true, "named-id")]
	[DataRow(false, "positional-name-and-id")]
	[DataRow(true, "positional-name-and-id")]
	[DataRow(false, "explicit-null")]
	[DataRow(true, "explicit-null")]
	public async Task When_RegisteredWithNameFirstOptionalDeviceId_Then_IdentityAndHardwareSelectionMatch(bool ios, string call)
	{
		var builder = _solution.CreateBuilder();
		var project = builder.AddUnoProject("app", _solution.ProjectPath);
		var deviceId = ios ? IOSUdid : AndroidSerial;
		IResourceBuilder<UnoDeviceResource> registration = (ios, call) switch
		{
			(false, "zero") => project.AddAndroidDevice(),
			(true, "zero") => project.AddiOSDevice(),
			(false, "name-only") => project.AddAndroidDevice("phone"),
			(true, "name-only") => project.AddiOSDevice("phone"),
			(false, "named-id") => project.AddAndroidDevice(deviceId: deviceId),
			(true, "named-id") => project.AddiOSDevice(deviceId: deviceId),
			(false, "positional-name-and-id") => project.AddAndroidDevice("phone", deviceId),
			(true, "positional-name-and-id") => project.AddiOSDevice("phone", deviceId),
			(false, "explicit-null") => project.AddAndroidDevice(deviceId: null),
			(true, "explicit-null") => project.AddiOSDevice(deviceId: null),
			_ => throw new ArgumentOutOfRangeException(nameof(call)),
		};
		var head = registration.Resource;
		_heads.Add(head);
		var pinned = call is "named-id" or "positional-name-and-id";
		var expectedName = call is "name-only" or "positional-name-and-id"
			? "phone" : ios ? "app-ios-device" : "app-android-device";

		var arguments = await ArgumentsAsync(builder, head);

		head.Name.Should().Be(expectedName);
		head.DeviceId.Should().Be(pinned ? deviceId : null);
		head.Project.Should().BeSameAs(project.Resource);
		builder.Resources.Should().ContainSingle(resource => resource.Name == expectedName).Which.Should().BeSameAs(head);
		head.TargetFramework.Should().Be(ios ? TestSolution.IOSTargetFramework : TestSolution.AndroidTargetFramework);
		head.Annotations.OfType<ExplicitStartupAnnotation>().Should().ContainSingle();
		head.Annotations.OfType<ManifestPublishingCallbackAnnotation>().Should().Equal(ManifestPublishingCallbackAnnotation.Ignore);
		ArtifactsPath(arguments).Should().Be(head.ArtifactsPath);
		arguments.Should().Contain($"-p:UnoAspireDeviceSession={head.TelemetryRelayId}");
		arguments.Should().NotContain(argument => argument.Contains("simulator", StringComparison.OrdinalIgnoreCase)
			|| argument.Contains(":v2:", StringComparison.Ordinal) || argument == "-p:AdbTarget=-e");
		arguments.Where(argument => argument.StartsWith("-p:Device=", StringComparison.Ordinal))
			.Should().Equal(pinned ? [$"-p:Device={deviceId}"] : Array.Empty<string>());
		if (ios)
		{
			arguments.Should().ContainInOrder("-r", "ios-arm64");
			arguments.Where(argument => argument.StartsWith("-p:_DeviceName=", StringComparison.Ordinal))
				.Should().Equal(pinned ? [$"-p:_DeviceName={deviceId}"] : Array.Empty<string>());
			arguments.Should().NotContain(argument => argument.StartsWith("-p:AdbTarget=", StringComparison.Ordinal));
		}
		else
		{
			arguments.Where(argument => argument.StartsWith("-p:AdbTarget=", StringComparison.Ordinal))
				.Should().Equal(pinned ? [$"-p:AdbTarget=-s {deviceId}"] : ["-p:AdbTarget=-d"]);
			arguments.Should().NotContain(argument => argument.StartsWith("-p:_DeviceName=", StringComparison.Ordinal));
		}
	}

	[TestMethod]
	[DataRow(false, "emulator-5554")]
	[DataRow(false, "EMULATOR-5556")]
	[DataRow(true, "AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE")]
	[DataRow(true, "iPhone-16")]
	[DataRow(true, ":v2:udid=AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE")]
	public void When_AnEmulatorOrSimulatorIdentifierIsProvided_Then_RegistrationRejectsIt(bool ios, string identifier)
	{
		var builder = _solution.CreateBuilder();
		var project = builder.AddUnoProject("app", _solution.ProjectPath);
		var before = builder.Resources.ToArray();

		Action register = () => AddDevice(project, ios, deviceId: identifier);

		register.Should().Throw<ArgumentException>();
		builder.Resources.Should().Equal(before, "invalid identifiers must not register partial heads");
	}

	[TestMethod]
	[DataRow("", DisplayName = "Empty identifier")]
	[DataRow(" ", DisplayName = "Whitespace identifier")]
	[DataRow("device id", DisplayName = "Embedded space")]
	[DataRow("device\tother", DisplayName = "Embedded tab")]
	[DataRow("device\nother", DisplayName = "Embedded newline")]
	[DataRow("device\0other", DisplayName = "Embedded null character")]
	[DataRow("-p:Injected=true", DisplayName = "Leading option")]
	[DataRow("device;Injected=true", DisplayName = "MSBuild property separator")]
	[DataRow("device\"other", DisplayName = "Double quote")]
	[DataRow("$(Injected)", DisplayName = "MSBuild expression")]
	public void When_AnIdentifierIsUnsafe_Then_RegistrationRejectsIt(string identifier)
	{
		var builder = _solution.CreateBuilder();
		var project = builder.AddUnoProject("app", _solution.ProjectPath);
		var before = builder.Resources.ToArray();

		Action android = () => project.AddAndroidDevice(deviceId: identifier);
		Action ios = () => project.AddiOSDevice(deviceId: identifier);

		android.Should().Throw<ArgumentException>();
		ios.Should().Throw<ArgumentException>();
		builder.Resources.Should().Equal(before, "invalid identifiers must not register partial heads");
	}

	[TestMethod]
	[DataRow(false)]
	[DataRow(true)]
	public async Task When_LocalServicesAreReferenced_Then_PlaceholdersAndRelayIdAreBakedWithPlatformCasing(bool ios)
	{
		var builder = _solution.CreateBuilder(withDevServer: true);
		var api = TestSolution.AddApi(builder)
			.WithHttpsEndpoint(name: "https")
			.WithEndpoint("https", endpoint => endpoint.AllocatedEndpoint = new AllocatedEndpoint(endpoint, "localhost", 7171));
		var head = AddDevice(builder.AddUnoProject("app", _solution.ProjectPath), ios)
			.WithReference(api.GetEndpoint("http"))
			.WithReference(api.GetEndpoint("https"))
			.WithEnvironment("MixedCase__Setting", "Value").Resource;

		await TestSolution.WriteClientEnvironmentAsync(builder, head);

		ReadVariables(head).Should().Equal(new Dictionary<string, string>
		{
			[ios ? "services__api__http__0" : "SERVICES__API__HTTP__0"] = "http://api-http-0.uno-relay.invalid",
			[ios ? "services__api__https__0" : "SERVICES__API__HTTPS__0"] = "https://api-https-0.uno-relay.invalid",
			["API_HTTP"] = "http://api-http-0.uno-relay.invalid",
			["API_HTTPS"] = "https://api-https-0.uno-relay.invalid",
			[ios ? "MixedCase__Setting" : "MIXEDCASE__SETTING"] = "Value",
			[ServiceRelay.RelayIdVariable] = head.TelemetryRelayId,
		});
		var relay = await ServiceRelayFile.ReadAsync(head.TelemetryRelayId, CancellationToken.None);
		relay.Should().NotBeNull();
		relay!.Services.Should().Equal(new Dictionary<string, string>
		{
			["http://api-http-0.uno-relay.invalid"] = "http://localhost:5171",
			["https://api-https-0.uno-relay.invalid"] = "https://localhost:7171",
		});
	}

	[TestMethod]
	[DataRow(false)]
	[DataRow(true)]
	public async Task When_AnExternalServiceIsReferenced_Then_ItsAddressIsDirectWithoutADevServer(bool ios)
	{
		var builder = _solution.CreateBuilder();
		var api = builder.AddExecutable("api", "api", ".")
			.WithHttpsEndpoint(name: "https")
			.WithEndpoint("https", endpoint => endpoint.AllocatedEndpoint = new AllocatedEndpoint(endpoint, "api.example.com", 443));
		var head = AddDevice(builder.AddUnoProject("app", _solution.ProjectPath), ios)
			.WithReference(api.GetEndpoint("https")).Resource;
		var address = (await ExecutionConfiguration.ResolveAsync(builder, head)).EnvironmentVariables.Single(pair => pair.Key == "API_HTTPS").Value;

		await TestSolution.WriteClientEnvironmentAsync(builder, head);

		address.Should().StartWith("https://api.example.com");
		ReadVariables(head).Should().Equal(new Dictionary<string, string>
		{
			[ios ? "services__api__https__0" : "SERVICES__API__HTTPS__0"] = address,
			["API_HTTPS"] = address,
		});
		File.Exists(ServiceRelay.TargetsPath(head)).Should().BeFalse();
	}

	[TestMethod]
	[DataRow(false)]
	[DataRow(true)]
	public async Task When_AutomaticSelectionHasResolved_Then_TheSDKReceivesTheSelectedPhone(bool ios)
	{
		var builder = _solution.CreateBuilder();
		var head = AddDevice(builder.AddUnoProject("app", _solution.ProjectPath), ios).Resource;
		var id = ios ? IOSUdid : AndroidSerial;
		await head.ResolveTargetAsync(ct => head.SelectDeviceAsync((isIOS, _) =>
		{
			isIOS.Should().Be(ios);
			return Task.FromResult(id);
		}, ct), CancellationToken.None);

		var arguments = await ArgumentsAsync(builder, head);

		head.DeviceId.Should().BeNull("the next start must rediscover the phone");
		arguments.Should().Contain($"-p:Device={id}");
		arguments.Should().Contain(ios ? $"-p:_DeviceName={id}" : $"-p:AdbTarget=-s {id}");
	}

	[TestMethod]
	[DataRow(false)]
	[DataRow(true)]
	public void When_TheHeadsValuesAreRemoved_Then_ItsSessionFolderIsRemovedToo(bool ios)
	{
		var builder = _solution.CreateBuilder();
		var head = AddDevice(builder.AddUnoProject("app", _solution.ProjectPath), ios, deviceId: ios ? IOSUdid : AndroidSerial).Resource;
		var path = BakedEnvironment.ValuesPath(head);
		Directory.CreateDirectory(Path.GetDirectoryName(path)!);
		File.WriteAllText(path, "<Project />");

		BakedEnvironment.Delete(head, NullLogger.Instance);

		Directory.Exists(Path.GetDirectoryName(path)).Should().BeFalse("each AppHost run has its own session folder, which no later run reuses");
	}

	[TestMethod]
	public async Task When_Restarting_Then_OnlyAnImplicitIdIsRediscoveredAndFailureClearsStaleSelection()
	{
		var project = _solution.CreateBuilder().AddUnoProject("app", _solution.ProjectPath);
		var implicitHead = AddDevice(project, false, "auto").Resource;
		var pinnedHead = AddDevice(project, false, "pinned", AndroidSerial).Resource;
		await implicitHead.ResolveTargetAsync(ct => implicitHead.SelectDeviceAsync((_, _) => Task.FromResult(AndroidSerial), ct), CancellationToken.None);
		Task<string> NoPhone(bool _, CancellationToken ct) => throw new DistributedApplicationException("No phone");

		await pinnedHead.ResolveTargetAsync(ct => pinnedHead.SelectDeviceAsync(NoPhone, ct), CancellationToken.None);
		Func<Task> restart = () => implicitHead.ResolveTargetAsync(ct => implicitHead.SelectDeviceAsync(NoPhone, ct), CancellationToken.None);
		await restart.Should().ThrowAsync<DistributedApplicationException>();

		pinnedHead.SelectedDevice.Should().Be(AndroidSerial);
		implicitHead.SelectedDevice.Should().BeNull();
	}

	[TestMethod]
	public Task When_AndroidHeadsStart_Then_BuildsAndEnvironmentsRemainIsolated() => VerifyIsolatedStartsAsync(ios: false);

	[TestMethod]
	[OSCondition(ConditionMode.Include, OperatingSystems.OSX)]
	public Task When_IOSHeadsStart_Then_BuildsAndEnvironmentsRemainIsolated() => VerifyIsolatedStartsAsync(ios: true);

	private async Task VerifyIsolatedStartsAsync(bool ios)
	{
		var builder = _solution.CreateBuilder();
		builder.Configuration["DcpPublisher:CliPath"] = "dcp";
		builder.Configuration["DcpPublisher:DashboardPath"] = "dashboard";
		var project = builder.AddUnoProject("app", _solution.ProjectPath);
		var first = AddDevice(project, ios, "first-phone", ios ? IOSUdid : AndroidSerial).WithEnvironment("HeadMarker", "first").Resource;
		var second = AddDevice(project, ios, "second-phone", ios ? "00008110-001234AB0CDE001F" : "R58M567efgh")
			.WithEnvironment("HeadMarker", "second").Resource;
		var firstPath = ArtifactsPath(await ArgumentsAsync(builder, first));
		var secondPath = ArtifactsPath(await ArgumentsAsync(builder, second));
		first.TargetFramework.Should().Be(second.TargetFramework);
		first.TelemetryRelayId.Should().NotBe(second.TelemetryRelayId);
		firstPath.Should().NotBe(secondPath);
		BakedEnvironment.ValuesPath(first).Should().NotBe(BakedEnvironment.ValuesPath(second));
		await using var app = builder.Build();

		await StartAsync(app, first);
		var firstBuild = File.ReadAllLines(Path.Join(firstPath, "device-build.txt"));
		var firstEnvironment = File.ReadAllText(BakedEnvironment.ValuesPath(first));
		await StartAsync(app, second);

		File.ReadAllLines(Path.Join(firstPath, "device-build.txt")).Should().Equal(firstBuild);
		File.ReadAllText(BakedEnvironment.ValuesPath(first)).Should().Be(firstEnvironment);
		ReadVariables(first).Should().Equal(new Dictionary<string, string> { [ios ? "HeadMarker" : "HEADMARKER"] = "first" });
		ReadVariables(second).Should().Equal(new Dictionary<string, string> { [ios ? "HeadMarker" : "HEADMARKER"] = "second" });
		foreach (var (head, path) in new[] { (first, firstPath), (second, secondPath) })
		{
			File.ReadAllLines(Path.Join(path, "device-build.txt")).Should().Equal(
				$"Framework={head.TargetFramework}",
				$"AdbTarget={(ios ? string.Empty : "-s " + head.DeviceId)}",
				$"Device={head.DeviceId}",
				$"DeviceName={(ios ? head.DeviceId : string.Empty)}",
				$"Runtime={(ios ? "ios-arm64" : string.Empty)}",
				$"Session={head.TelemetryRelayId}",
				$"Artifacts={path}");
		}
		project.Resource.BuildLock.CurrentCount.Should().Be(1);
	}
}
