using System.Diagnostics;
using System.Globalization;
using System.Xml.Linq;
using Aspire.Hosting;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Uno.Extensions.Aspire.Hosting.Tests;

/// <summary>
/// Runs the build logic of Uno.Extensions.Aspire with MSBuild against the file the AppHost writes.
/// </summary>
[TestClass]
public class Given_AppBuildLogic
{
	private const string WebAssemblyTarget = "GenerateUnoWasmAssets";
	private const string PlatformTarget = "Build";

	// The feature switches the client package reads; keep in step with DevServerTelemetry and DevServerHttpRelay.
	private const string TelemetrySwitch = "Uno.Extensions.Aspire.DevServerTelemetry.IsSupported";
	private const string HttpRelaySwitch = "Uno.Extensions.Aspire.DevServerHttpRelay.IsSupported";

	private static readonly TimeSpan BuildTimeout = TimeSpan.FromMinutes(2);

	private readonly TestSolution _solution = new();

	[TestCleanup]
	public void DeleteSolution() => _solution.Dispose();

	// What the app's build hands to the WebAssembly bootstrapper, the Android environment file or the iOS bundler, one NAME=value per line, and the build's output.
	private async Task<(string[] Environment, string Log)> BuildAppAsync(string? property = null, string target = WebAssemblyTarget)
	{
		var output = Path.Join(_solution.AppFolder, "environment.txt");
		File.Delete(output);

		var start = new ProcessStartInfo(Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ?? "dotnet")
		{
			WorkingDirectory = _solution.AppFolder,
			RedirectStandardOutput = true,
			RedirectStandardError = true,
		};
		foreach (var argument in new[] { "msbuild", _solution.ProjectPath, $"-t:{target}", "-nologo", "-nodeReuse:false" })
		{
			start.ArgumentList.Add(argument);
		}

		if (property is not null)
		{
			start.ArgumentList.Add($"-p:{property}");
		}

		using var process = Process.Start(start)!;
		var standardOutput = process.StandardOutput.ReadToEndAsync();
		var standardError = process.StandardError.ReadToEndAsync();
		using (var timeout = new CancellationTokenSource(BuildTimeout))
		{
			try
			{
				await process.WaitForExitAsync(timeout.Token);
			}
			catch (OperationCanceledException)
			{
				process.Kill(entireProcessTree: true);
				throw;
			}
		}

		var log = await standardOutput + await standardError;
		process.ExitCode.Should().Be(0, log);
		return (File.Exists(output) ? File.ReadAllLines(output) : [], log);
	}

	[TestMethod]
	public async Task When_AppIsBuiltWhileTheHeadRuns_Then_TheBuildCarriesTheValues()
	{
		// A quote and a backslash are rejected on WebAssembly, see Given_WebAssemblyHead.
		const string value = "a;b$(c)%d'e&<>@f*?g";
		var builder = _solution.CreateBuilder();
		var api = TestSolution.AddApi(builder);
		var wasm = _solution.AddWebAssembly(builder)
			.WithReference(api.GetEndpoint("http"))
			.WithEnvironment("Name", value);
		await TestSolution.WriteClientEnvironmentAsync(builder, wasm.Resource);

		var (environment, log) = await BuildAppAsync();

		environment.Should().BeEquivalentTo(["API_HTTP=http://localhost:5171", $"Name={value}", "services__api__http__0=http://localhost:5171"]);
		log.Should().Contain("API_HTTP, Name, services__api__http__0").And.NotContain("a;b", "values may be secrets");
	}

	[TestMethod]
	[DataRow(-10, DisplayName = "Not renewed for 10 minutes")]
	[DataRow(10, DisplayName = "Dated in the future")]
	public async Task When_TheAppHostDidNotRenewTheValues_Then_TheBuildRemovesThemAndWarnsOnce(int minutesFromNow)
	{
		var builder = _solution.CreateBuilder();
		var api = TestSolution.AddApi(builder);
		var wasm = _solution.AddWebAssembly(builder).WithReference(api.GetEndpoint("http"));
		await TestSolution.WriteClientEnvironmentAsync(builder, wasm.Resource);
		File.SetLastWriteTimeUtc(_solution.ValuesPath, DateTime.UtcNow.AddMinutes(minutesFromNow));

		var (environment, log) = await BuildAppAsync();

		environment.Should().BeEmpty("a killed AppHost left addresses nobody serves");
		log.Should().Contain("warning UNOASPIRE103");
		File.Exists(_solution.ValuesPath).Should().BeFalse("a build that treats warnings as errors fails once, not every time");
	}

	[TestMethod]
	public void When_TheLeaseIsRead_Then_SeveralRenewalsFitInIt()
	{
		var targets = XDocument.Load(Path.Join(AppContext.BaseDirectory, "Uno.Extensions.Aspire.targets"));
		var leaseMinutes = int.Parse(targets.Descendants().Single(element => element.Name.LocalName == "_UnoAspireEnvironmentLeaseMinutes").Value, CultureInfo.InvariantCulture);

		TimeSpan.FromMinutes(leaseMinutes).Should().BeGreaterThanOrEqualTo(3 * BakedEnvironment.LeaseRenewal, "a late or failed renewal must not expire the file");
	}

	[TestMethod]
	public async Task When_AndroidAppIsBuiltWhileTheHeadRuns_Then_ItsEnvironmentFileCarriesTheValues()
	{
		var builder = _solution.CreateBuilder(withDevServer: true);
		var api = TestSolution.AddApi(builder);
		var android = _solution.AddAndroidEmulator(builder).WithReference(api.GetEndpoint("http"));
		await TestSolution.WriteClientEnvironmentAsync(builder, android.Resource);

		var (environment, _) = await BuildAppAsync($"TargetFramework={TestSolution.AndroidTargetFramework}", PlatformTarget);

		environment.Should().BeEquivalentTo(["API_HTTP=http://api-http-0.uno-relay.invalid", "SERVICES__API__HTTP__0=http://api-http-0.uno-relay.invalid", $"UNO_ASPIRE_HTTP_RELAY={android.Resource.TelemetryRelayId}"]);
	}

	[TestMethod]
	public async Task When_AndroidValueHasMSBuildCharacters_Then_ItsEnvironmentFileCarriesItUnchanged()
	{
		// A backslash included: MSBuild on macOS and Linux turns one in an item into a slash unless it is escaped.
		const string value = "a;b$(c)%d'e&<\">@f*?\\g";
		var builder = _solution.CreateBuilder(withDevServer: true);
		var android = _solution.AddAndroidEmulator(builder)
			.WithEnvironment("Name", value);
		await TestSolution.WriteClientEnvironmentAsync(builder, android.Resource);

		var (environment, _) = await BuildAppAsync($"TargetFramework={TestSolution.AndroidTargetFramework}", PlatformTarget);

		environment.Should().Equal($"NAME={value}");
	}

	[TestMethod]
	public async Task When_AndroidSdkIgnoresTheValues_Then_TheBuildWarns()
	{
		var builder = _solution.CreateBuilder(withDevServer: true);
		var api = TestSolution.AddApi(builder);
		var android = _solution.AddAndroidEmulator(builder).WithReference(api.GetEndpoint("http"));
		await TestSolution.WriteClientEnvironmentAsync(builder, android.Resource);

		var (_, log) = await BuildAppAsync($"TargetFramework={TestSolution.AndroidTargetFramework};SdkIgnoresRuntimeEnvironmentVariable=true", PlatformTarget);

		log.Should().Contain("warning").And.Contain("did not write the Aspire AppHost's environment into the app (API_HTTP, SERVICES__API__HTTP__0, UNO_ASPIRE_HTTP_RELAY)");
	}

	[TestMethod]
	public async Task When_AndroidAppIsBuiltOptimized_Then_ItsEnvironmentFileCarriesNothing()
	{
		var builder = _solution.CreateBuilder(withDevServer: true);
		var api = TestSolution.AddApi(builder);
		var android = _solution.AddAndroidEmulator(builder).WithReference(api.GetEndpoint("http"));
		await TestSolution.WriteClientEnvironmentAsync(builder, android.Resource);

		var (environment, log) = await BuildAppAsync($"TargetFramework={TestSolution.AndroidTargetFramework};Optimize=true", PlatformTarget);

		environment.Should().BeEmpty();
		log.Should().NotContain("warning");
	}

	[TestMethod]
	public async Task When_iOSAppIsBuiltWhileTheHeadRuns_Then_TheBundlerCompilesTheValuesIntoIt()
	{
		var builder = _solution.CreateBuilder();
		var api = TestSolution.AddApi(builder);
		var ios = _solution.AddiOSSimulator(builder).WithReference(api.GetEndpoint("http"));
		await TestSolution.WriteClientEnvironmentAsync(builder, ios.Resource);

		var (environment, log) = await BuildAppAsync($"TargetFramework={TestSolution.IOSTargetFramework}", PlatformTarget);

		environment.Should().Equal("MONO_COMPRESSED_INTERFACE_BITMAP=1|", "API_HTTP=http://localhost:5171|true", "services__api__http__0=http://localhost:5171|true");
		log.Should().NotContain("warning");
	}

	[TestMethod]
	public async Task When_iOSProjectSetsTheSameVariable_Then_TheAppHostValueReplacesIt()
	{
		var builder = _solution.CreateBuilder();
		var api = TestSolution.AddApi(builder);
		var ios = _solution.AddiOSSimulator(builder).WithReference(api.GetEndpoint("http"));
		await TestSolution.WriteClientEnvironmentAsync(builder, ios.Resource);

		var (environment, _) = await BuildAppAsync($"TargetFramework={TestSolution.IOSTargetFramework};ProjectSetenv=services__api__http__0", PlatformTarget);

		environment.Should().Equal("MONO_COMPRESSED_INTERFACE_BITMAP=1|", "API_HTTP=http://localhost:5171|true", "services__api__http__0=http://localhost:5171|true");
	}

	[TestMethod]
	public async Task When_iOSSdkIgnoresTheValues_Then_TheBuildWarns()
	{
		var builder = _solution.CreateBuilder();
		var api = TestSolution.AddApi(builder);
		var ios = _solution.AddiOSSimulator(builder).WithReference(api.GetEndpoint("http"));
		await TestSolution.WriteClientEnvironmentAsync(builder, ios.Resource);

		var (_, log) = await BuildAppAsync($"TargetFramework={TestSolution.IOSTargetFramework};SdkIgnoresBundlerEnvironment=true", PlatformTarget);

		log.Should().Contain("warning UNOASPIRE104").And.Contain("did not pass the Aspire AppHost's environment to the app's bundler (API_HTTP, services__api__http__0)");
	}

	[TestMethod]
	[DataRow("SdkWritesNoOverwrite=true", false, DisplayName = "The .NET 9 options format")]
	[DataRow("SdkWritesNoOptions=true", true, DisplayName = "No options file")]
	[DataRow("SdkWritesNoOptions=true;RuntimeIdentifiers=iossimulator-arm64;RuntimeIdentifier=iossimulator-arm64", true, DisplayName = "No options file in a build of one of several runtime identifiers")]
	public async Task When_iOSSdkWritesItsOptionsOtherwise_Then_TheBuildWarnsOnlyWhenTheValuesAreMissing(string property, bool warns)
	{
		var builder = _solution.CreateBuilder();
		var api = TestSolution.AddApi(builder);
		var ios = _solution.AddiOSSimulator(builder).WithReference(api.GetEndpoint("http"));
		await TestSolution.WriteClientEnvironmentAsync(builder, ios.Resource);

		var (_, log) = await BuildAppAsync($"TargetFramework={TestSolution.IOSTargetFramework};{property}", PlatformTarget);

		log.Contains("warning UNOASPIRE104", StringComparison.Ordinal).Should().Be(warns);
	}

	[TestMethod]
	public async Task When_iOSAppIsBuiltOptimized_Then_TheBundlerGetsNothingMore()
	{
		var builder = _solution.CreateBuilder();
		var api = TestSolution.AddApi(builder);
		var ios = _solution.AddiOSSimulator(builder).WithReference(api.GetEndpoint("http"));
		await TestSolution.WriteClientEnvironmentAsync(builder, ios.Resource);

		var (environment, _) = await BuildAppAsync($"TargetFramework={TestSolution.IOSTargetFramework};Optimize=true", PlatformTarget);

		environment.Should().Equal("MONO_COMPRESSED_INTERFACE_BITMAP=1|");
	}

	[TestMethod]
	public async Task When_iOSAppIsBuiltForADevice_Then_TheBundlerGetsNothingMore()
	{
		var builder = _solution.CreateBuilder();
		var api = TestSolution.AddApi(builder);
		var ios = _solution.AddiOSSimulator(builder).WithReference(api.GetEndpoint("http"));
		await TestSolution.WriteClientEnvironmentAsync(builder, ios.Resource);

		var (environment, log) = await BuildAppAsync($"TargetFramework={TestSolution.IOSTargetFramework};RuntimeIdentifier=ios-arm64", PlatformTarget);

		environment.Should().Equal(["MONO_COMPRESSED_INTERFACE_BITMAP=1|"], "on a device, localhost is the device itself");
		log.Should().NotContain("warning").And.NotContain("gets these values");
	}

	private const string DeviceSession = "0123456789abcdef0123456789abcdef";
	private const string OtherDeviceSession = "fedcba9876543210fedcba9876543210";

	// Write the AppHost's wire format directly: these tests exercise the consumer's isolation,
	// independently of the device head that produces the file.
	private void WriteBuildEnvironment(string targetFramework, string value, string? session = null)
	{
		var folder = Path.Join(_solution.AppFolder, "obj", "uno-aspire");
		if (session is not null)
		{
			folder = Path.Join(folder, "devices", session);
		}

		Directory.CreateDirectory(folder);
		new XElement("Project",
			new XElement("ItemGroup", new XElement("_UnoAspireEnvironment", new XAttribute("Include", "SOURCE"), new XAttribute("Value", value))),
			new XElement("Target", new XAttribute("Name", "GetEnvironment"), new XAttribute("Returns", "@(_UnoAspireEnvironment)")))
			.Save(Path.Join(folder, $"{targetFramework}.v1.values.proj"));
	}

	[TestMethod]
	[DataRow("android", "android-arm64")]
	[DataRow("ios", "ios-arm64")]
	public async Task When_DeviceSessionIsQualified_Then_OnlyItsIsolatedFileIsRead(string platform, string runtimeIdentifier)
	{
		var framework = $"net{Environment.Version.Major}.0-{platform}";
		WriteBuildEnvironment(framework, "legacy");
		WriteBuildEnvironment(framework, "device", DeviceSession);
		WriteBuildEnvironment(framework, "another-device", OtherDeviceSession);

		var (environment, log) = await BuildAppAsync($"TargetFramework={framework};RuntimeIdentifier={runtimeIdentifier};UnoAspireDeviceSession={DeviceSession}", PlatformTarget);

		environment.Should().BeEquivalentTo(platform == "ios"
			? new[] { "MONO_COMPRESSED_INTERFACE_BITMAP=1|", "SOURCE=device|true" }
			: new[] { "SOURCE=device" });
		log.Should().NotContain("warning");
	}

	[TestMethod]
	[DataRow("android", "android-arm64")]
	[DataRow("ios", "ios-arm64")]
	public async Task When_DeviceSessionFileIsMissing_Then_NoLegacyOrOtherSessionIsRead(string platform, string runtimeIdentifier)
	{
		var framework = $"net{Environment.Version.Major}.0-{platform}";
		WriteBuildEnvironment(framework, "legacy");
		WriteBuildEnvironment(framework, "another-device", OtherDeviceSession);

		var (environment, log) = await BuildAppAsync($"TargetFramework={framework};RuntimeIdentifier={runtimeIdentifier};UnoAspireDeviceSession={DeviceSession}", PlatformTarget);

		environment.Should().BeEquivalentTo(platform == "ios" ? new[] { "MONO_COMPRESSED_INTERFACE_BITMAP=1|" } : Array.Empty<string>());
		log.Should().NotContain("gets these values").And.NotContain("warning");
	}

	[TestMethod]
	[DataRow("android", "android-arm64", "", "SOURCE=legacy")]
	[DataRow("ios", "iossimulator-arm64", "", "SOURCE=legacy|true")]
	[DataRow("ios", "ios-arm64", "", null)]
	[DataRow("ios", "iossimulator-arm64", DeviceSession, null)]
	[DataRow("ios", "", DeviceSession, null)]
	[DataRow("browserwasm", "", DeviceSession, null)]
	public async Task When_BuildIsNotAQualifiedDevice_Then_ItCannotReadDeviceValues(string platform, string runtimeIdentifier, string session, string? expected)
	{
		var framework = $"net{Environment.Version.Major}.0-{platform}";
		WriteBuildEnvironment(framework, "legacy");
		WriteBuildEnvironment(framework, "device", DeviceSession);

		var (environment, _) = await BuildAppAsync($"TargetFramework={framework};RuntimeIdentifier={runtimeIdentifier};UnoAspireDeviceSession={session}", PlatformTarget);

		var values = environment.Where(line => !line.StartsWith("MONO_COMPRESSED_INTERFACE_BITMAP=", StringComparison.Ordinal));
		values.Should().Equal(expected is null ? Array.Empty<string>() : new[] { expected });
	}

	[TestMethod]
	[DataRow("android", "../escape")]
	[DataRow("ios", "../escape")]
	[DataRow("android", "0123456789ABCDEF0123456789ABCDEF")]
	[DataRow("ios", "0123456789abcdef0123456789abcdef0")]
	[DataRow("android", "0123456789abcdef0123456789abcde")]
	[DataRow("ios", "01234567-89ab-cdef-0123-456789abcdef")]
	public async Task When_DeviceSessionIsInvalid_Then_ItCannotReadAnyValues(string platform, string session)
	{
		var framework = $"net{Environment.Version.Major}.0-{platform}";
		WriteBuildEnvironment(framework, "legacy");
		// For ../escape this file sits outside devices, and would be read by unchecked path concatenation.
		WriteBuildEnvironment(framework, "invalid-session", session);

		var (environment, log) = await BuildAppAsync($"TargetFramework={framework};RuntimeIdentifier={platform}-arm64;UnoAspireDeviceSession={session}", PlatformTarget);

		environment.Should().BeEquivalentTo(platform == "ios" ? new[] { "MONO_COMPRESSED_INTERFACE_BITMAP=1|" } : Array.Empty<string>());
		log.Should().NotContain("gets these values");
	}

	[TestMethod]
	[DataRow("android", "Configuration=Release")]
	[DataRow("ios", "Configuration=Release")]
	[DataRow("android", "Optimize=true")]
	[DataRow("ios", "Optimize=true")]
	[DataRow("android", "_IsPublishing=true")]
	[DataRow("ios", "_IsPublishing=true")]
	public async Task When_DeviceBuildIsReleaseOptimizedOrPublished_Then_ItCannotReadValues(string platform, string property)
	{
		var framework = $"net{Environment.Version.Major}.0-{platform}";
		WriteBuildEnvironment(framework, "legacy");
		WriteBuildEnvironment(framework, "device", DeviceSession);

		var (environment, log) = await BuildAppAsync($"TargetFramework={framework};RuntimeIdentifier={platform}-arm64;UnoAspireDeviceSession={DeviceSession};{property}", PlatformTarget);

		environment.Should().BeEquivalentTo(platform == "ios" ? new[] { "MONO_COMPRESSED_INTERFACE_BITMAP=1|" } : Array.Empty<string>());
		log.Should().NotContain("gets these values").And.NotContain("warning");
	}

	[TestMethod]
	public async Task When_QualifiedIOSDeviceSdkIgnoresValues_Then_TheBuildWarns()
	{
		WriteBuildEnvironment(TestSolution.IOSTargetFramework, "device", DeviceSession);

		var (_, log) = await BuildAppAsync($"TargetFramework={TestSolution.IOSTargetFramework};RuntimeIdentifier=ios-arm64;UnoAspireDeviceSession={DeviceSession};SdkIgnoresBundlerEnvironment=true", PlatformTarget);

		log.Should().Contain("warning UNOASPIRE104").And.Contain("(SOURCE)");
	}

	[TestMethod]
	[DataRow("RuntimeIdentifiers=iossimulator-arm64", DisplayName = "The outer build of a multi-RID build")]
	[DataRow("BuildSessionId=paired", DisplayName = "A build paired to a Mac, which writes the options there")]
	[DataRow("_CanOutputAppBundle=false", DisplayName = "A build that makes no app bundle")]
	public async Task When_iOSBuildWritesNoOptionsHere_Then_TheBuildDoesNotWarn(string property)
	{
		var builder = _solution.CreateBuilder();
		var api = TestSolution.AddApi(builder);
		var ios = _solution.AddiOSSimulator(builder).WithReference(api.GetEndpoint("http"));
		await TestSolution.WriteClientEnvironmentAsync(builder, ios.Resource);

		var (_, log) = await BuildAppAsync($"TargetFramework={TestSolution.IOSTargetFramework};SdkWritesNoOptions=true;{property}", PlatformTarget);

		log.Should().NotContain("UNOASPIRE104");
	}

	[TestMethod]
	[DataRow("", true, "true", DisplayName = "An app")]
	[DataRow(";OutputType=Library;AndroidApplication=true", true, "true", DisplayName = "An Android app, which .NET for Android builds as a library")]
	[DataRow(";OutputType=Library", false, null, DisplayName = "A library")]
	[DataRow(";Optimize=true", false, "false", DisplayName = "An optimized build, whose linker then drops the telemetry of a WebAssembly app")]
	public async Task When_AppUsesTheDevServer_Then_OnlyItsDebugBuildCompilesTheTelemetryBridge(string properties, bool compiled, string? isSupported)
	{
		// As a package restore does: the add-in ships next to the build logic.
		await BuildAppAsync($"TargetFramework={TestSolution.AndroidTargetFramework};_UnoAspireTelemetryProcessorPath=processor.dll{properties}", PlatformTarget);

		File.ReadAllLines(Path.Join(_solution.AppFolder, "compiled.txt")).Contains("Uno.Extensions.Aspire.TelemetryBridge").Should().Be(compiled);
		var switches = File.ReadAllLines(Path.Join(_solution.AppFolder, "switches.txt"))
			.Where(line => line.StartsWith(TelemetrySwitch + "=", StringComparison.Ordinal));
		if (isSupported is null)
		{
			switches.Should().BeEmpty();
		}
		else
		{
			switches.Should().Equal($"{TelemetrySwitch}={isSupported}");
		}
	}

	// Only a head that cannot reach the host's loopback calls its services through the dev server, and only an Android or
	// iOS app runs as one: any other app neither compiles the relay into its bridge nor keeps it after the linker.
	[TestMethod]
	[DataRow("-android", "", true, null, DisplayName = "An Android app")]
	[DataRow("-ios", "", true, null, DisplayName = "An iOS app")]
	[DataRow("-browserwasm", "", false, "false", DisplayName = "A WebAssembly app")]
	[DataRow("-desktop", ";TargetPlatformIdentifier=desktop", false, "false", DisplayName = "A desktop app")]
	[DataRow("-android", ";Optimize=true", false, "false", DisplayName = "An optimized Android build")]
	public async Task When_AppUsesTheDevServer_Then_OnlyItsAndroidAndIosDebugBuildsCompileTheHttpRelay(string platform, string properties, bool compiled, string? isSupported)
	{
		await BuildAppAsync($"TargetFramework=net{Environment.Version.Major}.0{platform};_UnoAspireTelemetryProcessorPath=processor.dll{properties}", PlatformTarget);

		File.ReadAllLines(Path.Join(_solution.AppFolder, "compiled.txt")).Contains("Uno.Extensions.Aspire.HttpRelayBridge").Should().Be(compiled);
		var switches = File.ReadAllLines(Path.Join(_solution.AppFolder, "switches.txt"))
			.Where(line => line.StartsWith(HttpRelaySwitch + "=", StringComparison.Ordinal));
		if (isSupported is null)
		{
			switches.Should().BeEmpty();
		}
		else
		{
			switches.Should().Equal($"{HttpRelaySwitch}={isSupported}");
		}
	}

	[TestMethod]
	[DataRow("Configuration=Staging", DisplayName = "Another configuration")]
	[DataRow("Optimize=true", DisplayName = "Optimized build")]
	[DataRow("_IsPublishing=true", DisplayName = "Publish")]
	[DataRow("TargetFramework=another-framework", DisplayName = "Another target framework")]
	public async Task When_BuildMustNotCarryTheValues_Then_ItDoesNot(string property)
	{
		var builder = _solution.CreateBuilder();
		var wasm = _solution.AddWebAssembly(builder).WithEnvironment("Name", "value");
		await TestSolution.WriteClientEnvironmentAsync(builder, wasm.Resource);

		var (environment, _) = await BuildAppAsync(property);

		environment.Should().BeEmpty();
	}

	[TestMethod]
	public async Task When_AppHostWroteNothing_Then_TheBuildCarriesNothing()
	{
		var (environment, log) = await BuildAppAsync();

		environment.Should().BeEmpty();
		log.Should().NotContain("Uno.Extensions.Aspire:");
	}

	[TestMethod]
	public async Task When_AppHostWroteAnotherFormat_Then_TheBuildWarnsAndCarriesNothing()
	{
		var otherFormat = _solution.ValuesPath.Replace(".v1.", ".v0.", StringComparison.Ordinal);
		Directory.CreateDirectory(Path.GetDirectoryName(otherFormat)!);
		File.WriteAllText(otherFormat, "<Project />");

		var (environment, log) = await BuildAppAsync();

		environment.Should().BeEmpty();
		log.Should().Contain("warning").And.Contain("same version of Uno.Extensions.Aspire and Uno.Extensions.Aspire.Hosting");
	}
}
