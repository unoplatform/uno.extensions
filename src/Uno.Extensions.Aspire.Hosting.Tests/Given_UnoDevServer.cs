using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Eventing;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Uno.Extensions.Aspire.Hosting.Tests;

/// <summary>
/// The dev server the heads connect to for Hot Reload, without running the uno.devserver CLI.
/// </summary>
[TestClass]
public class Given_UnoDevServer
{
	private string _root = "";

	[TestInitialize]
	public void CreateRoot()
	{
		_root = Path.Join(Path.GetTempPath(), $"uno-devserver-{Guid.NewGuid():N}");
		Directory.CreateDirectory(_root);
	}

	[TestCleanup]
	public void DeleteRoot() => Directory.Delete(_root, recursive: true);

	[TestMethod]
	public void When_DiscoveryOutputRead_Then_TheSolutionAndTheRunningServersAreKept()
	{
		var output = """
			Tool package uno.devserver@7.0.29 will be downloaded {from nuget.org}.
			{
			  "selectedSolutionPath": "C:\\src\\MyApp.sln",
			  "hostPath": "C:\\packages\\host.exe",
			  "activeServers": [ { "processId": 42, "port": 5000, "parentProcessId": 7, "solutionPath": "C:\\src\\MyApp.sln" } ]
			}
			""";

		var discovery = UnoDevServer.ParseDiscovery(output);

		discovery.Should().NotBeNull();
		discovery!.SelectedSolutionPath.Should().Be(@"C:\src\MyApp.sln");
		discovery.ActiveServers.Should().ContainSingle().Which.Should().Be(
			new DevServerActiveServer(42, 5000, 7, @"C:\src\MyApp.sln"));
	}

	[TestMethod]
	public void When_DiscoveryOutputHasNoDocument_Then_NothingIsRead()
	{
		UnoDevServer.ParseDiscovery("error: the tool could not be downloaded").Should().BeNull();
	}

	[TestMethod]
	public void When_AServerRunsForTheSolution_Then_ItIsUsed()
	{
		var solution = Path.Join(_root, "MyApp.sln");
		var running = new DevServerActiveServer(42, 5000, 7, solution.ToUpperInvariant());
		var discovery = new DevServerDiscovery(solution, [new DevServerActiveServer(1, 4000, 7, Path.Join(_root, "Other.sln")), running]);

		UnoDevServer.FindRunning(discovery, _ => true).Should().Be(running);
	}

	[TestMethod]
	public void When_TheSolutionsServerHasNoPort_Then_NoneIsUsed()
	{
		var solution = Path.Join(_root, "MyApp.sln");
		var discovery = new DevServerDiscovery(solution, [new DevServerActiveServer(42, null, 7, solution)]);

		UnoDevServer.FindRunning(discovery, _ => true).Should().BeNull();
	}

	[TestMethod]
	public void When_NoSolutionWasSelected_Then_NoRunningServerIsUsed()
	{
		var discovery = new DevServerDiscovery(null, [new DevServerActiveServer(42, 5000, 7, Path.Join(_root, "MyApp.sln"))]);

		UnoDevServer.FindRunning(discovery, _ => true).Should().BeNull();
	}

	[TestMethod]
	public void When_TheCliRuns_Then_ItIsTheVersionOfTheAppsDevServer()
	{
		UnoDevServer.ToolArguments("7.0.29", "start", "--ppid", "7")
			.Should().Equal("dnx", "-y", "uno.devserver@7.0.29", "start", "--ppid", "7");
	}

	// As on a fresh clone: the restore puts the dev server package where the CLI looks for it.
	[TestMethod]
	[Timeout(120_000)]
	public async Task When_TheAppUsesTheUnoSdk_Then_ItIsRestoredAndItsUnoVersionIsUsed()
	{
		const string UsesTheUnoSdk = """
			<Project>
				<PropertyGroup>
					<UnoVersion>7.0.29</UnoVersion>
				</PropertyGroup>
				<Target Name="Restore">
					<WriteLinesToFile File="$(MSBuildProjectDirectory)/obj/restored.txt" Lines="restored" Overwrite="true" />
				</Target>
			</Project>
			""";
		var project = AddProject(null, "app", projectContent: UsesTheUnoSdk);

		var (version, problem) = await UnoDevServer.DevServerVersionAsync(project, new ListLogger(), CancellationToken.None);

		problem.Should().BeNull();
		version.Should().Be("7.0.29");
		File.Exists(Path.Join(project.ProjectDirectory, "obj", "restored.txt")).Should().BeTrue();
	}

	[TestMethod]
	[DataRow(7, false, DisplayName = "Its parent is gone")]
	[DataRow(0, true, DisplayName = "It has no parent")]
	public void When_TheCliIsAboutToReplaceTheServer_Then_ItIsNotUsed(int parentProcessId, bool parentRuns)
	{
		var solution = Path.Join(_root, "MyApp.sln");
		var discovery = new DevServerDiscovery(solution, [new DevServerActiveServer(42, 5000, parentProcessId, solution)]);

		UnoDevServer.FindRunning(discovery, _ => parentRuns).Should().BeNull();
	}

	[TestMethod]
	[Timeout(60_000)]
	public async Task When_TheCliFails_Then_TheDevServerIsUnavailableWithoutWaitingForTheRegistration()
	{
		// dotnet fails at once on a project that does not exist, as a CLI that cannot start the dev server does.
		var (running, problem) = await UnoDevServer.StartOrReuseAsync("7.0.29", _root, new ListLogger(), CancellationToken.None, _ => ["msbuild", "missing.proj"]);

		running.Should().BeNull();
		problem.Should().Contain("could not start the dev server");
	}

	[TestMethod]
	public async Task When_NoHeadStarts_Then_TheDevServerDoesNotStart()
	{
		File.WriteAllText(Path.Join(_root, "MyApp.sln"), "");
		var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { Args = [], ProjectDirectory = _root });
		builder.Configuration["DcpPublisher:CliPath"] = "dcp";
		builder.Configuration["DcpPublisher:DashboardPath"] = "dashboard";
		var devServer = AddProject(builder, "app").DevServer!;
		await using var app = builder.Build();

		await app.Services.GetRequiredService<IDistributedApplicationEventing>()
			.PublishAsync(new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()));

		devServer.MarkStarted().Should().BeTrue("no head started it");
		devServer.Port.IsCompleted.Should().BeFalse();
	}

	[TestMethod]
	[DataRow("7.0.29", true)]
	[DataRow("7.1.0-dev.560", true)]
	[DataRow("7.0.29 --add-source http://evil", false)]
	[DataRow("../7.0.29", false)]
	[DataRow("", false)]
	public void When_AVersionIsRead_Then_OnlyAPackageVersionIsPassedToTheCli(string version, bool accepted)
	{
		UnoDevServer.IsPackageVersion(version).Should().Be(accepted);
	}

	[TestMethod]
	[DataRow(null, true)]
	[DataRow("true", true)]
	[DataRow("False", false)]
	public void When_TheSettingIsReadable_Then_ItTurnsTheDevServerOnOrOff(string? setting, bool enabled)
	{
		UnoDevServer.IsEnabled(setting).Should().Be(enabled);
	}

	[TestMethod]
	public void When_TheSettingIsNotABoolean_Then_TheAppHostSaysSo()
	{
		var read = () => UnoDevServer.IsEnabled("no");

		read.Should().Throw<DistributedApplicationException>().WithMessage($"*{UnoDevServer.EnabledSetting}*'no'*");
	}

	[TestMethod]
	public void When_DiscoveryOutputIsMalformed_Then_NothingIsReadAndTheWaitGoesOn()
	{
		UnoDevServer.ParseDiscovery("{ \"selectedSolutionPath\": }\nlater line with a }").Should().BeNull();
	}

	[TestMethod]
	public void When_AServerEntryHasNoPort_Then_TheCompleteOneIsUsed()
	{
		var output = """
			{
			  "selectedSolutionPath": "C:\\src\\MyApp.sln",
			  "activeServers": [
			    { "processId": 41, "solutionPath": "C:\\src\\MyApp.sln" },
			    { "processId": 42, "port": 5000, "parentProcessId": 7, "solutionPath": "C:\\src\\MyApp.sln" }
			  ]
			}
			""";

		var running = UnoDevServer.FindRunning(UnoDevServer.ParseDiscovery(output)!, _ => true);

		running.Should().NotBeNull();
		running!.ProcessId.Should().Be(42);
	}

	[TestMethod]
	public void When_TheSolutionIsAboveTheProject_Then_ItsFolderIsWhereTheCliRuns()
	{
		var project = Path.Join(_root, "src", "MyApp");
		Directory.CreateDirectory(project);
		File.WriteAllText(Path.Join(_root, "MyApp.slnx"), "<Solution />");

		UnoDevServer.FindSolutionDirectory(project).Should().Be(_root);
	}

	[TestMethod]
	[Timeout(120_000)]
	public async Task When_TheAppDoesNotUseTheUnoSdk_Then_ItIsUnavailableAndTheHeadsGetNoPort()
	{
		// Names no UnoVersion, so the CLI is never run.
		const string RestoresWithoutIt = """
			<Project>
				<Target Name="Restore" />
			</Project>
			""";
		File.WriteAllText(Path.Join(_root, "MyApp.sln"), "");
		var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { Args = [], ProjectDirectory = _root });
		builder.Configuration["DcpPublisher:CliPath"] = "dcp";
		builder.Configuration["DcpPublisher:DashboardPath"] = "dashboard";
		var devServer = AddProject(builder, "app", projectContent: RestoresWithoutIt).DevServer!;
		await using var app = builder.Build();

		UnoDevServer.EnsureStarted(devServer, app.Services);

		using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(90));
		var state = await app.Services.GetRequiredService<ResourceNotificationService>().WaitForResourceAsync(
			devServer.Name, resource => resource.Snapshot.State?.Text is "Unavailable" or "FailedToStart", timeout.Token);

		state.Snapshot.State?.Text.Should().Be("Unavailable");
		state.Snapshot.Properties.Should().Contain(property =>
			property.Name == "Reason" && ((string)property.Value!).Contains("does not use the Uno.Sdk"));
		(await devServer.Port.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeNull();
	}

	[TestMethod]
	public void When_TwoAppsShareASolution_Then_TheyShareOneDevServer()
	{
		var builder = DistributedApplication.CreateBuilder();
		File.WriteAllText(Path.Join(_root, "MyApp.sln"), "");

		var app = AddProject(builder, "app");
		var other = AddProject(builder, "other");

		builder.Resources.OfType<UnoDevServerResource>().Should().ContainSingle().Which.Name.Should().Be(UnoDevServer.ResourceName);
		other.DevServer.Should().BeSameAs(app.DevServer);
	}

	[TestMethod]
	public void When_AppsAreInTwoSolutions_Then_EachSolutionHasItsDevServer()
	{
		var builder = DistributedApplication.CreateBuilder();

		var first = AddProject(builder, "first", solution: "First");
		var second = AddProject(builder, "second", solution: "Second");

		builder.Resources.OfType<UnoDevServerResource>().Select(devServer => devServer.Name)
			.Should().BeEquivalentTo(UnoDevServer.ResourceName, $"{UnoDevServer.ResourceName}-2");
		second.DevServer.Should().NotBeSameAs(first.DevServer);
	}

	[TestMethod]
	public void When_TheDevServerIsTurnedOff_Then_NoneIsAdded()
	{
		var builder = DistributedApplication.CreateBuilder();
		builder.Configuration[UnoDevServer.EnabledSetting] = "false";

		var app = AddProject(builder, "app");

		builder.Resources.OfType<UnoDevServerResource>().Should().BeEmpty();
		app.DevServer.Should().BeNull();
	}

	[TestMethod]
	public void When_AnotherResourceHasTheDevServersName_Then_AddingTheAppSaysSo()
	{
		var builder = DistributedApplication.CreateBuilder();
		builder.AddParameter(UnoDevServer.ResourceName);

		var add = () => AddProject(builder, "app");

		add.Should().Throw<DistributedApplicationException>().WithMessage($"*'{UnoDevServer.ResourceName}'*{UnoDevServer.EnabledSetting}=false*");
	}

	[TestMethod]
	public void When_Publishing_Then_NoDevServerIsAdded()
	{
		var builder = DistributedApplication.CreateBuilder(["--publisher", "manifest", "--output-path", Path.Join(_root, "manifest")]);

		var app = AddProject(builder, "app");

		builder.Resources.OfType<UnoDevServerResource>().Should().BeEmpty();
		app.DevServer.Should().BeNull();
	}

	// A project under _root, in a solution folder of its own when one is named.
	private UnoProjectResource AddProject(IDistributedApplicationBuilder? builder, string name, string? solution = null, string projectContent = "<Project />")
	{
		var folder = solution is null ? _root : Path.Join(_root, solution);
		if (solution is not null)
		{
			Directory.CreateDirectory(folder);
			File.WriteAllText(Path.Join(folder, $"{solution}.sln"), "");
		}

		var projectPath = Path.Join(folder, name, $"{name}.csproj");
		Directory.CreateDirectory(Path.GetDirectoryName(projectPath)!);
		File.WriteAllText(projectPath, projectContent);

		builder ??= DistributedApplication.CreateBuilder();
		return builder.AddUnoProject(name, projectPath).Resource;
	}
}
