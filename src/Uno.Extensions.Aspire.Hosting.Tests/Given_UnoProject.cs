using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Uno.Extensions.Aspire.Hosting.Tests;

[TestClass]
public class Given_UnoProject
{
	private static readonly string ProjectPath = Path.Join(AppContext.BaseDirectory, "MyApp", "MyApp.csproj");

	[ClassInitialize]
	public static void CreateProjectFile(TestContext _)
	{
		Directory.CreateDirectory(Path.GetDirectoryName(ProjectPath)!);
		File.WriteAllText(ProjectPath, "<Project />");
	}

	[TestMethod]
	public void When_AppAdded_Then_ItsHeadsAreInTheModelButNotTheApp()
	{
		var builder = DistributedApplication.CreateBuilder();

		var app = builder.AddUnoProject("app", ProjectPath);
		app.AddDesktop();

		var names = builder.Resources.Select(resource => resource.Name).ToList();
		names.Should().Equal(UnoDevServer.ResourceName, "app-desktop");
	}

	[TestMethod]
	public void When_ProjectNamesItsFrameworks_Then_EachHeadUsesItsOwn()
	{
		using var solution = new TestSolution("<PropertyGroup><TargetFrameworks>net9.0-android;net9.0-browserwasm;net9.0-desktop</TargetFrameworks></PropertyGroup>");
		var builder = solution.CreateBuilder();

		var app = builder.AddUnoProject("app", solution.ProjectPath);

		app.AddDesktop().Resource.TargetFramework.Should().Be("net9.0-desktop");
		app.AddWebAssembly().Resource.TargetFramework.Should().Be("net9.0-browserwasm");
		app.AddAndroidEmulator().Resource.TargetFramework.Should().Be("net9.0-android");
	}

	[TestMethod]
	public void When_TheFrameworkCarriesAPlatformVersion_Then_TheHeadStillUsesIt()
	{
		using var solution = new TestSolution("<PropertyGroup><TargetFrameworks>net10.0-android36.0;net10.0-desktop</TargetFrameworks></PropertyGroup>");
		var builder = solution.CreateBuilder();

		var android = builder.AddUnoProject("app", solution.ProjectPath).AddAndroidEmulator();

		android.Resource.TargetFramework.Should().Be("net10.0-android36.0");
	}

	[TestMethod]
	public void When_AGroupAppendsToTheList_Then_ItsFrameworksAreKept()
	{
		using var solution = new TestSolution("""
			<PropertyGroup><TargetFrameworks>net9.0-desktop</TargetFrameworks></PropertyGroup>
			<PropertyGroup Condition="'$(OS)' == 'Windows_NT'"><TargetFrameworks>$(TargetFrameworks);net9.0-android</TargetFrameworks></PropertyGroup>
			""");
		var builder = solution.CreateBuilder();

		var app = builder.AddUnoProject("app", solution.ProjectPath);

		app.Resource.TargetFrameworks.Should().Equal("net9.0-desktop", "net9.0-android");
	}

	[TestMethod]
	public void When_ProjectComputesItsFrameworks_Then_HeadsUseTheAppHostVersion()
	{
		using var solution = new TestSolution("<PropertyGroup><TargetFrameworks>$(DotNetVersion)-desktop</TargetFrameworks></PropertyGroup>");
		var builder = solution.CreateBuilder();

		var desktop = builder.AddUnoProject("app", solution.ProjectPath).AddDesktop();

		desktop.Resource.TargetFramework.Should().Be($"net{Environment.Version.Major}.0-desktop");
	}

	[TestMethod]
	public void When_ProjectFileIsMissing_Then_AddUnoProjectThrows()
	{
		var builder = DistributedApplication.CreateBuilder();
		var missingPath = Path.Join(AppContext.BaseDirectory, "missing", "Missing.csproj");

		var add = () => builder.AddUnoProject("app", missingPath);

		add.Should().Throw<DistributedApplicationException>().WithMessage($"*{missingPath}*");
	}

	[TestMethod]
	public void When_ProjectFileIsMissingInPublishMode_Then_AddUnoProjectDoesNotThrow()
	{
		var builder = DistributedApplication.CreateBuilder(["--publisher", "manifest", "--output-path", Path.Join(AppContext.BaseDirectory, "manifest")]);

		var add = () => builder.AddUnoProject("app", Path.Join(AppContext.BaseDirectory, "missing", "Missing.csproj"));

		add.Should().NotThrow();
	}

	[TestMethod]
	public void When_ProjectPathIsRelative_Then_ItResolvesFromTheAppHostFolder()
	{
		var builder = DistributedApplication.CreateBuilder();
		var relativePath = Path.GetRelativePath(builder.AppHostDirectory, ProjectPath);
		Path.IsPathRooted(relativePath).Should().BeFalse();

		var app = builder.AddUnoProject("app", relativePath);

		app.Resource.ProjectPath.Should().Be(ProjectPath);
	}

	[TestMethod]
	public async Task When_DesktopAdded_Then_ItRunsTheDesktopFrameworkWithoutALaunchProfile()
	{
		var builder = DistributedApplication.CreateBuilder();

		var desktop = builder.AddUnoProject("app", ProjectPath).AddDesktop();

		desktop.Resource.Command.Should().Be("dotnet");
		desktop.Resource.WorkingDirectory.Should().Be(Path.GetDirectoryName(ProjectPath));
		var args = (await ExecutionConfiguration.ResolveAsync(builder, desktop.Resource)).Arguments.Select(argument => argument.Value);
		args.Should().Equal("run", "--project", ProjectPath, "-f", $"net{Environment.Version.Major}.0-desktop", "--no-build", "--no-launch-profile");
	}

	[TestMethod]
	public async Task When_FrameworkAndProfileSet_Then_TheRunArgumentsUseThem()
	{
		var builder = DistributedApplication.CreateBuilder();

		var desktop = builder.AddUnoProject("app", ProjectPath)
			.AddDesktop("ui")
			.WithTargetFramework("net9.0-desktop")
			.WithLaunchProfile("MyApp (Desktop)");

		desktop.Resource.Name.Should().Be("ui");
		var args = (await ExecutionConfiguration.ResolveAsync(builder, desktop.Resource)).Arguments.Select(argument => argument.Value);
		args.Should().Equal("run", "--project", ProjectPath, "-f", "net9.0-desktop", "--no-build", "--launch-profile", "MyApp (Desktop)");
	}

	[TestMethod]
	public async Task When_DesktopAdded_Then_ItsEnvironmentAllowsHotReloadAndExportsTelemetry()
	{
		var builder = DistributedApplication.CreateBuilder();

		var desktop = builder.AddUnoProject("app", ProjectPath).AddDesktop();

		var environment = (await ExecutionConfiguration.ResolveAsync(builder, desktop.Resource)).EnvironmentVariables;
		environment.Should().Contain("DOTNET_MODIFIABLE_ASSEMBLIES", "debug");
		environment.Should().Contain("DOTNET_ENVIRONMENT", "Development");
		environment.Should().ContainKey("OTEL_EXPORTER_OTLP_ENDPOINT");
		environment.Should().ContainKey("OTEL_SERVICE_NAME");
	}

	[TestMethod]
	public async Task When_DesktopReferencesAnEndpoint_Then_ItsEnvironmentCarriesTheAddress()
	{
		var builder = DistributedApplication.CreateBuilder();
		var api = builder.AddExecutable("api", "api", ".")
			.WithHttpEndpoint(name: "http")
			.WithEndpoint("http", endpoint => endpoint.AllocatedEndpoint = new AllocatedEndpoint(endpoint, "localhost", 5171));

		var desktop = builder.AddUnoProject("app", ProjectPath).AddDesktop().WithReference(api.GetEndpoint("http"));

		var environment = (await ExecutionConfiguration.ResolveAsync(builder, desktop.Resource)).EnvironmentVariables;
		environment.Should().Contain("services__api__http__0", "http://localhost:5171");
	}

	[TestMethod]
	public void When_DesktopAdded_Then_ItStartsWithTheAppHostAndStaysOutOfTheManifest()
	{
		var builder = DistributedApplication.CreateBuilder();

		var desktop = builder.AddUnoProject("app", ProjectPath).AddDesktop();

		desktop.Resource.Annotations.OfType<ExplicitStartupAnnotation>().Should().BeEmpty();
		desktop.Resource.Annotations.OfType<ManifestPublishingCallbackAnnotation>().Should().Equal(ManifestPublishingCallbackAnnotation.Ignore);
	}

	[TestMethod]
	public void When_ExtensionMethodsInspected_Then_EachIsExperimental()
	{
		// A call to an extension method does not report the attribute of its class.
		var methods = typeof(UnoProjectBuilderExtensions).GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.DeclaredOnly);

		methods.Should().NotBeEmpty();
		methods.Where(method => method.GetCustomAttribute<ExperimentalAttribute>()?.DiagnosticId != "UNOASPIRE001")
			.Select(method => method.Name)
			.Should().BeEmpty();
	}
}
