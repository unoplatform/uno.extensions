using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Eventing;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Uno.Extensions.Aspire.DevServer;

namespace Uno.Extensions.Aspire.Hosting.Tests;

/// <summary>
/// The build that runs before a head starts, with a real <c>dotnet build</c> of a project that builds instantly.
/// </summary>
[TestClass]
public class Given_HeadBuild
{
	private static readonly TimeSpan WaitTimeout = TimeSpan.FromSeconds(30);

	private TestSolution? _solution;
	private UnoHeadResource? _headWithDevServer;

	[TestCleanup]
	public void DeleteSolution()
	{
		_solution?.Dispose();
		// Written in the user's profile, which a stop that the tests never reach would clear.
		if (_headWithDevServer is not null && File.Exists(TelemetryRelay.DestinationPath(_headWithDevServer)))
		{
			// No file and no folder when the head exported to the dashboard itself: File.Delete throws on a missing folder.
			File.Delete(TelemetryRelay.DestinationPath(_headWithDevServer));
		}
	}

	private (DistributedApplication App, UnoDesktopResource Head) CreateApp(string projectContent = TestSolution.BuildTargets)
	{
		_solution = new TestSolution(projectContent);
		var builder = _solution.CreateBuilder();
		// Aspire's own start subscribers check these paths; nothing is started.
		builder.Configuration["DcpPublisher:CliPath"] = "dcp";
		builder.Configuration["DcpPublisher:DashboardPath"] = "dashboard";
		var head = builder.AddUnoProject("app", _solution.ProjectPath).AddDesktop().Resource;
		return (builder.Build(), head);
	}

	private const string RecordsThePort = """
		<Target Name="Build">
			<WriteLinesToFile File="marker.txt" Lines="port=$(UnoRemoteControlPort)" Overwrite="true" />
		</Target>
		<Target Name="Restore" />
		""";

	// The dev server is added but not started: the test sets its port.
	private (DistributedApplication App, UnoDesktopResource Head) CreateAppWithDevServer(Action<IResourceBuilder<UnoDesktopResource>>? configure = null)
	{
		_solution = new TestSolution(RecordsThePort);
		var builder = _solution.CreateBuilder();
		builder.Configuration[UnoDevServer.EnabledSetting] = "true";
		builder.Configuration["DcpPublisher:CliPath"] = "dcp";
		builder.Configuration["DcpPublisher:DashboardPath"] = "dashboard";
		var head = builder.AddUnoProject("app", _solution.ProjectPath).AddDesktop();
		configure?.Invoke(head);
		_headWithDevServer = head.Resource;
		_builder = builder;
		return (builder.Build(), head.Resource);
	}

	private IDistributedApplicationBuilder? _builder;

	private string ReadMarker() => File.ReadAllText(Path.Join(_solution!.AppFolder, "marker.txt")).Trim();

	private static Task StartAsync(DistributedApplication app, UnoHeadResource head) =>
		app.Services.GetRequiredService<IDistributedApplicationEventing>().PublishAsync(new BeforeResourceStartedEvent(head, app.Services));

	private static string? State(DistributedApplication app, UnoHeadResource head) =>
		app.Services.GetRequiredService<ResourceNotificationService>().TryGetCurrentState(head.Name, out var current)
			? current.Snapshot.State?.Text
			: null;

	[TestMethod]
	public async Task When_HeadStarts_Then_ItIsBuiltAndTheLockIsFree()
	{
		var (app, head) = CreateApp();
		await using var _ = app;

		await StartAsync(app, head);

		State(app, head).Should().Be("Building");
		head.Project.BuildLock.CurrentCount.Should().Be(1);
	}

	[TestMethod]
	public async Task When_AnotherHeadOfTheAppBuilds_Then_ItIsQueuedUntilThatBuildEnds()
	{
		var (app, head) = CreateApp();
		await using var _ = app;
		await head.Project.BuildLock.WaitAsync();

		var start = StartAsync(app, head);
		using (var timeout = new CancellationTokenSource(WaitTimeout))
		{
			await app.Services.GetRequiredService<ResourceNotificationService>().WaitForResourceAsync(head.Name, "Queued", timeout.Token);
		}

		start.IsCompleted.Should().BeFalse();
		head.Project.BuildLock.Release();
		await start.WaitAsync(WaitTimeout);
		State(app, head).Should().Be("Building");
	}

	private const string RecordsTheBuild = """
		<Target Name="Build">
			<WriteLinesToFile File="built.txt" Lines="built" Overwrite="true" />
		</Target>
		<Target Name="Restore" />
		""";

	private bool IsBuilt => File.Exists(Path.Join(_solution!.AppFolder, "built.txt"));

	// The start of a head that waits for "api", up to the point where it waits.
	private async Task<(DistributedApplication App, T Head, IResource Api, Task Start)> StartWaitingAsync<T>(
		Func<IDistributedApplicationBuilder, IResourceBuilder<T>> addHead,
		Func<IResourceBuilder<T>, IResourceBuilder<ContainerResource>, IResourceBuilder<T>> wait,
		bool withDevServer = false)
		where T : UnoHeadResource
	{
		_solution = new TestSolution(RecordsTheBuild);
		var builder = _solution.CreateBuilder(withDevServer);
		builder.Configuration["DcpPublisher:CliPath"] = "dcp";
		builder.Configuration["DcpPublisher:DashboardPath"] = "dashboard";
		var api = builder.AddContainer("api", "image");
		var head = wait(addHead(builder), api).Resource;
		var app = builder.Build();
		var start = StartAsync(app, head);
		using var timeout = new CancellationTokenSource(WaitTimeout);
		await app.Services.GetRequiredService<ResourceNotificationService>().WaitForResourceAsync(head.Name, KnownResourceStates.Waiting, timeout.Token);
		return (app, head, api.Resource, start);
	}

	private IResourceBuilder<UnoDesktopResource> AddDesktop(IDistributedApplicationBuilder builder) =>
		builder.AddUnoProject("app", _solution!.ProjectPath).AddDesktop();

	private static Task PublishStateAsync(DistributedApplication app, IResource resource, string state) =>
		app.Services.GetRequiredService<ResourceNotificationService>().PublishUpdateAsync(resource, snapshot => snapshot with { State = state });

	// Aspire builds the head's dependencies itself, and they can share a project with the app.
	[TestMethod]
	public async Task When_HeadWaitsForAResource_Then_ItBuildsOnlyOnceThatResourceRuns()
	{
		var (app, head, api, start) = await StartWaitingAsync(AddDesktop, (head, api) => head.WaitForStart(api));
		await using var _ = app;

		start.IsCompleted.Should().BeFalse();
		IsBuilt.Should().BeFalse();
		await PublishStateAsync(app, api, KnownResourceStates.Running);
		await start.WaitAsync(WaitTimeout);
		State(app, head).Should().Be("Building");
		IsBuilt.Should().BeTrue();
	}

	// The dev server restores the app when it starts, which writes into the projects the app references.
	[TestMethod]
	public async Task When_HeadWaitsForAResource_Then_TheDevServerIsNotStartedYet()
	{
		var (app, head, _, _) = await StartWaitingAsync(AddDesktop, (head, api) => head.WaitForStart(api), withDevServer: true);
		await using var _ = app;

		// True for the first to start it: this also keeps the head from starting the real one.
		head.Project.DevServer!.MarkStarted().Should().BeTrue();
	}

	[TestMethod]
	public async Task When_HeadWaitsForAResource_Then_ItsEnvironmentIsReadOnlyOnceThatResourceRuns()
	{
		var read = 0;
		var (app, _, api, start) = await StartWaitingAsync(
			builder => _solution!.AddWebAssembly(builder).WithEnvironment(_ => read++),
			(head, api) => head.WaitForStart(api));
		await using var _ = app;

		read.Should().Be(0);
		await PublishStateAsync(app, api, KnownResourceStates.Running);
		await start.WaitAsync(WaitTimeout);
		read.Should().BeGreaterThan(0);
	}

	[TestMethod]
	public async Task When_TheResourceAHeadWaitsForFailsToStart_Then_TheStartFailsWithoutABuild()
	{
		var (app, head, api, start) = await StartWaitingAsync(AddDesktop, (head, api) => head.WaitFor(api, WaitBehavior.StopOnResourceUnavailable));
		await using var _ = app;

		await PublishStateAsync(app, api, KnownResourceStates.FailedToStart);

		var waiting = () => start.WaitAsync(WaitTimeout);
		await waiting.Should().ThrowAsync<DistributedApplicationException>();
		IsBuilt.Should().BeFalse();
		head.Project.BuildLock.CurrentCount.Should().Be(1);
	}

	// The Start command of the dashboard, on a head that waits.
	[TestMethod]
	public async Task When_AWaitingHeadIsStarted_Then_ItBuildsWithoutItsDependencies()
	{
		var (app, head, _, start) = await StartWaitingAsync(AddDesktop, (head, api) => head.WaitForStart(api));
		await using var _ = app;

		await PublishStateAsync(app, head, KnownResourceStates.Starting);

		await start.WaitAsync(WaitTimeout);
		IsBuilt.Should().BeTrue();
	}

	[TestMethod]
	public async Task When_BuildFails_Then_TheStartFailsAndTheLockIsFree()
	{
		var (app, head) = CreateApp();
		await using var _ = app;
		File.WriteAllText(Path.Join(_solution!.AppFolder, "fail.txt"), string.Empty);

		var start = () => StartAsync(app, head);

		await start.Should().ThrowAsync<DistributedApplicationException>().WithMessage("*'app-desktop' failed*");
		head.Project.BuildLock.CurrentCount.Should().Be(1);
	}

	[TestMethod]
	public async Task When_HeadIsGivenAProperty_Then_TheBuildGetsItToo()
	{
		const string RecordsTheProperty = """
			<Target Name="Build">
				<WriteLinesToFile File="marker.txt" Lines="$(Marker)" Overwrite="true" />
			</Target>
			<Target Name="Restore" />
			""";
		_solution = new TestSolution(RecordsTheProperty);
		var builder = _solution.CreateBuilder();
		builder.Configuration["DcpPublisher:CliPath"] = "dcp";
		builder.Configuration["DcpPublisher:DashboardPath"] = "dashboard";
		var head = builder.AddUnoProject("app", _solution.ProjectPath).AddDesktop().WithArgs("-p:Marker=forwarded").Resource;
		await using var app = builder.Build();

		await StartAsync(app, head);

		File.ReadAllText(Path.Join(_solution.AppFolder, "marker.txt")).Trim().Should().Be("forwarded");
	}

	[TestMethod]
	[DataRow(new[] { "run", "-p:A=1", "--no-build" }, new[] { "-p:A=1" })]
	[DataRow(new[] { "--property:A=1", "/p:B=2" }, new[] { "--property:A=1", "/p:B=2" })]
	[DataRow(new[] { "-c", "Release", "--launch-profile", "Desktop" }, new[] { "-c", "Release" })]
	[DataRow(new[] { "-p", "A=1", "--property", "B=2" }, new[] { "-p", "A=1", "--property", "B=2" })]
	[DataRow(new[] { "--configuration=Release", "-c:Debug", "-p=A=1" }, new[] { "--configuration=Release", "-c:Debug", "-p=A=1" })]
	[DataRow(new[] { "--project", "-path/app.csproj", "-cx" }, new string[0])]
	[DataRow(new[] { "-r", "win-x64", "--os=linux" }, new[] { "-r", "win-x64", "--os=linux" })]
	[DataRow(new[] { "-p:A=1", "--", "-c", "Release" }, new[] { "-p:A=1" })]
	[DataRow(new[] { "--configuration" }, new string[0])]
	public void When_RunArgumentsAreGiven_Then_OnlyPropertiesAndConfigurationReachTheBuild(string[] run, string[] expected) =>
		HeadBuild.SelectBuildArguments(run).Should().Equal(expected);

	[TestMethod]
	public async Task When_TheBuildRestoresWithoutTheClientPackage_Then_TheStartWarns()
	{
		// The restore before the start still had the package; the head's own build restores it away.
		const string RestoreDropsIt = """
			<Target Name="Build" />
			<Target Name="Restore">
				<WriteLinesToFile File="obj/project.assets.json" Lines="{ &quot;version&quot;: 3, &quot;libraries&quot;: { &quot;Other.Package/1.0.0&quot;: { &quot;type&quot;: &quot;package&quot; } } }" Overwrite="true" />
			</Target>
			""";
		_solution = new TestSolution(RestoreDropsIt);
		Directory.CreateDirectory(Path.Join(_solution.AppFolder, "obj"));
		File.WriteAllText(
			Path.Join(_solution.AppFolder, "obj", "project.assets.json"),
			"""{ "version": 3, "libraries": { "Uno.Extensions.Aspire/1.0.0": { "type": "package" } } }""");
		var builder = _solution.CreateBuilder();
		builder.Configuration["DcpPublisher:CliPath"] = "dcp";
		builder.Configuration["DcpPublisher:DashboardPath"] = "dashboard";
		var head = _solution.AddWebAssembly(builder).Resource;
		await using var app = builder.Build();
		var warned = WatchForLog(app, head, "does not reference Uno.Extensions.Aspire");

		await StartAsync(app, head);

		(await warned).Should().BeTrue("the check reads the restore the head's build made");
	}

	private static async Task<bool> WatchForLog(DistributedApplication app, UnoHeadResource head, string text)
	{
		using var timeout = new CancellationTokenSource(WaitTimeout);
		try
		{
			await foreach (var batch in app.Services.GetRequiredService<ResourceLoggerService>().WatchAsync(head.Name).WithCancellation(timeout.Token))
			{
				if (batch.Any(line => line.Content.Contains(text, StringComparison.Ordinal)))
				{
					return true;
				}
			}
		}
		catch (OperationCanceledException)
		{
			// Timed out: the log never appeared.
		}

		return false;
	}

	[TestMethod]
	public async Task When_ProjectDoesNotTargetTheFramework_Then_TheStartFailsBeforeBuilding()
	{
		var (app, head) = CreateApp("<PropertyGroup><TargetFrameworks>net9.0-android</TargetFrameworks></PropertyGroup>" + TestSolution.BuildTargets);
		await using var _ = app;

		var start = () => StartAsync(app, head);

		await start.Should().ThrowAsync<DistributedApplicationException>().WithMessage("*does not target (net9.0-android)*WithTargetFramework*");
		State(app, head).Should().NotBe("Building");
	}

	[TestMethod]
	public async Task When_TheDevServerHasAPort_Then_TheBuildGetsIt()
	{
		var (app, head) = CreateAppWithDevServer();
		await using var _ = app;
		// Keeps the head from starting the real one.
		head.Project.DevServer!.MarkStarted();
		head.Project.DevServer.SetPort(5000);

		await StartAsync(app, head);

		ReadMarker().Should().Be("port=5000");
	}

	[TestMethod]
	public async Task When_AWebAssemblyHeadStartsWithADevServer_Then_TheDevServerCanFindTheDashboard()
	{
		_solution = new TestSolution(RecordsThePort);
		var builder = _solution.CreateBuilder();
		builder.Configuration[UnoDevServer.EnabledSetting] = "true";
		builder.Configuration["DcpPublisher:CliPath"] = "dcp";
		builder.Configuration["DcpPublisher:DashboardPath"] = "dashboard";
		var head = _solution.AddWebAssembly(builder).Resource;
		_headWithDevServer = head;
		await using var app = builder.Build();
		head.Project.DevServer!.MarkStarted();
		head.Project.DevServer.SetPort(5000);

		await StartAsync(app, head);

		var destination = JsonSerializer.Deserialize(File.ReadAllText(TelemetryRelay.DestinationPath(head)), TelemetryDestinationJsonContext.Default.TelemetryDestination);
		destination!.Endpoint.Should().StartWith("http");
		destination.Headers.Should().StartWith("x-otlp-api-key=");
	}

	[TestMethod]
	public async Task When_TheDesktopHeadStartsWithADevServer_Then_ItExportsToTheDashboardItself()
	{
		var (app, head) = CreateAppWithDevServer();
		await using var _ = app;
		head.Project.DevServer!.MarkStarted();
		head.Project.DevServer.SetPort(5000);

		await StartAsync(app, head);
		var result = await ExecutionConfiguration.ResolveAsync(_builder!, head);

		File.Exists(TelemetryRelay.DestinationPath(head)).Should().BeFalse();
		result.EnvironmentVariables.Should().NotContain(variable => variable.Key == TelemetryRelay.RelayIdVariable);
	}

	[TestMethod]
	public async Task When_TheDevServerIsStillStarting_Then_TheHeadWaitsSaysSoAndBuildsWithoutAPortWhenNoneComes()
	{
		var (app, head) = CreateAppWithDevServer();
		await using var _ = app;
		// Keeps the head from starting the real one.
		head.Project.DevServer!.MarkStarted();

		var start = StartAsync(app, head);
		using (var timeout = new CancellationTokenSource(WaitTimeout))
		{
			await app.Services.GetRequiredService<ResourceNotificationService>().WaitForResourceAsync(head.Name, HeadBuild.WaitingForDevServerState, timeout.Token);
		}

		start.IsCompleted.Should().BeFalse();
		head.Project.DevServer.SetPort(null);
		await start.WaitAsync(WaitTimeout);
		ReadMarker().Should().Be("port=");
	}

	[TestMethod]
	public async Task When_TheHeadIsGivenAPort_Then_ItWinsOverTheDevServers()
	{
		var (app, head) = CreateAppWithDevServer(head => head.WithArgs("-p:UnoRemoteControlPort=6000"));
		await using var _ = app;
		head.Project.DevServer!.MarkStarted();
		head.Project.DevServer.SetPort(5000);

		await StartAsync(app, head);

		ReadMarker().Should().Be("port=6000");
	}
}
