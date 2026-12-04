using System.Diagnostics;
using System.Text.Json;
using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Uno.Extensions.Aspire.Hosting.Tests;

/// <summary>
/// The start, reuse and watch of the dev server, with a stand-in for the uno.devserver CLI.
/// </summary>
[TestClass]
public class Given_UnoDevServerCli
{
	// Run by dotnet run, as dnx runs the CLI: start writes its process id and stays, disco prints disco.json, or fails as
	// the CLI does when it finds no solution.
	private const string FakeCli = """
		var command = args.Length > 0 ? args[0] : "";
		if (command == "start")
		{
			File.WriteAllText("cli.pid", Environment.ProcessId.ToString());
			// Stands in for the dev server the CLI starts, which outlives a CLI killed alone.
			var server = System.Diagnostics.Process.Start(OperatingSystem.IsWindows()
				? new System.Diagnostics.ProcessStartInfo("ping", "-n 120 127.0.0.1") { RedirectStandardOutput = true }
				: new System.Diagnostics.ProcessStartInfo("sleep", "120"));
			File.WriteAllText("server.pid", server!.Id.ToString());
			Console.WriteLine("starting the dev server");
			Thread.Sleep(TimeSpan.FromMinutes(2));
			return 0;
		}

		if (command == "disco")
		{
			if (File.Exists("disco.json"))
			{
				Console.WriteLine(File.ReadAllText("disco.json"));
				return 0;
			}

			Console.WriteLine("{ \"resolutionKind\": \"NoValidWorkspace\" }");
			return 1;
		}

		return 0;
		""";

	private const string CliProcessIdFile = "cli.pid";
	private const string ServerProcessIdFile = "server.pid";

	private static readonly TimeSpan ShortRegistrationTimeout = TimeSpan.FromSeconds(10);
	private static readonly TimeSpan ProcessWait = TimeSpan.FromSeconds(30);

	private static string _cliFolder = "";
	private string _root = "";

	private static string Cli => Path.Join(_cliFolder, "fake.cs");

	private string Solution => Path.Join(_root, "MyApp.sln");

	[ClassInitialize]
	public static async Task BuildTheCli(TestContext _)
	{
		_cliFolder = Path.Join(Path.GetTempPath(), $"uno-devserver-cli-{Guid.NewGuid():N}");
		Directory.CreateDirectory(_cliFolder);
		File.WriteAllText(Cli, FakeCli);

		// The first run builds it, so the runs of a test only start it.
		var exitCode = await DotnetCommand.RunAsync(["run", Cli], _cliFolder, TimeSpan.FromMinutes(3), _ => { }, _ => { }, CancellationToken.None);
		exitCode.Should().Be(0);
	}

	[ClassCleanup]
	public static void DeleteTheCli() => Directory.Delete(_cliFolder, recursive: true);

	[TestInitialize]
	public void CreateRoot()
	{
		_root = Path.Join(Path.GetTempPath(), $"uno-devserver-{Guid.NewGuid():N}");
		Directory.CreateDirectory(_root);
		File.WriteAllText(Solution, "");
	}

	[TestCleanup]
	public void DeleteRoot()
	{
		foreach (var file in new[] { CliProcessIdFile, ServerProcessIdFile })
		{
			if (ReadProcessId(file) is { } processId && TryGetProcess(processId) is { } process)
			{
				using (process)
				{
					process.Kill();
				}
			}
		}

		// dotnet run, which started the CLI from this folder, exits right after it.
		var waited = Stopwatch.StartNew();
		while (true)
		{
			try
			{
				Directory.Delete(_root, recursive: true);
				return;
			}
			catch (IOException) when (waited.Elapsed < ProcessWait)
			{
				Thread.Sleep(TimeSpan.FromMilliseconds(200));
			}
		}
	}

	[TestMethod]
	[Timeout(120_000)]
	public async Task When_ADevServerRegisters_Then_ItIsUsed()
	{
		var registered = new DevServerActiveServer(42, 5000, Environment.ProcessId, Solution);
		WriteDiscovery(Solution, registered);

		var (running, problem) = await StartOrReuseAsync(new ListLogger(), CancellationToken.None, TimeSpan.FromMinutes(1));

		problem.Should().BeNull();
		running.Should().Be(registered);

		// The CLI stays to relay the dev server's output: the cleanup stops it.
		await WaitForCliAsync();
	}

	[TestMethod]
	[Timeout(120_000)]
	public async Task When_NoDevServerRegisters_Then_TheWaitEndsAndTheCliIsStopped()
	{
		WriteDiscovery(Solution);

		var (running, problem) = await StartOrReuseAsync(new ListLogger(), CancellationToken.None, ShortRegistrationTimeout);

		running.Should().BeNull();
		problem.Should().Contain("No dev server registered");
		await ShouldExitAsync(ReadCliProcessId());
	}

	[TestMethod]
	[Timeout(120_000)]
	public async Task When_TheCliOutputIsNotRecognized_Then_TheProblemSaysSo()
	{
		File.WriteAllText(Path.Join(_root, "disco.json"), "{}");

		var (running, problem) = await StartOrReuseAsync(new ListLogger(), CancellationToken.None, ShortRegistrationTimeout);

		running.Should().BeNull();
		problem.Should().Contain("was not recognized");
	}

	[TestMethod]
	[Timeout(120_000)]
	public async Task When_TheRegistrationCheckFails_Then_ItsOutputIsLogged()
	{
		var logger = new ListLogger();

		var (running, _) = await StartOrReuseAsync(logger, CancellationToken.None, ShortRegistrationTimeout);

		running.Should().BeNull();
		logger.Entries.Should().Contain(entry =>
			entry.Level == LogLevel.Warning && entry.Message.Contains("exited with code 1") && entry.Message.Contains("NoValidWorkspace"));
	}

	[TestMethod]
	[Timeout(120_000)]
	public async Task When_TheAppHostStopsBeforeTheRegistration_Then_TheCliIsStopped()
	{
		WriteDiscovery(Solution);
		using var stopping = new CancellationTokenSource();

		var start = StartOrReuseAsync(new ListLogger(), stopping.Token, TimeSpan.FromMinutes(1));
		var processId = await WaitForCliAsync();
		await WaitForProcessIdAsync(ServerProcessIdFile);
		stopping.Cancel();

		await start.Invoking(task => task).Should().ThrowAsync<OperationCanceledException>();
		await ShouldExitAsync(processId);
		await ShouldExitAsync(ReadProcessId(ServerProcessIdFile));
	}

	[TestMethod]
	[Timeout(120_000)]
	public async Task When_TheDevServerStops_Then_ItIsReportedExited()
	{
		await using var app = BuildApp(out var devServer);
		var notifications = app.Services.GetRequiredService<ResourceNotificationService>();
		using var process = StartLongRunningProcess();

		var watch = UnoDevServer.WatchAsync(devServer, new DevServerActiveServer(process.Id, 5000, Environment.ProcessId, Solution), notifications, new ListLogger(), CancellationToken.None);
		process.Kill();
		await watch.WaitAsync(ProcessWait);

		using var timeout = new CancellationTokenSource(ProcessWait);
		var state = await notifications.WaitForResourceAsync(devServer.Name, resource => resource.Snapshot.State?.Text == KnownResourceStates.Exited, timeout.Token);
		state.Snapshot.State?.Text.Should().Be(KnownResourceStates.Exited);
	}

	[TestMethod]
	[Timeout(60_000)]
	public async Task When_TheStartFailsBeforeThePort_Then_TheDevServerFailedToStart()
	{
		await using var app = BuildApp(out var devServer);
		var notifications = app.Services.GetRequiredService<ResourceNotificationService>();

		await UnoDevServer.PublishFailureAsync(devServer, new InvalidOperationException("The CLI broke."), notifications, new ListLogger());

		using var timeout = new CancellationTokenSource(ProcessWait);
		var state = await notifications.WaitForResourceAsync(devServer.Name, resource => resource.Snapshot.State?.Text == KnownResourceStates.FailedToStart, timeout.Token);
		state.Snapshot.Properties.Should().Contain(property =>
			property.Name == "Reason" && ((string)property.Value!).Contains("The CLI broke.") && ((string)property.Value!).Contains("Uno__DevServer__Enabled=false"));
	}

	[TestMethod]
	[Timeout(60_000)]
	public async Task When_TheWatchFailsAfterThePort_Then_TheDevServerKeepsItsState()
	{
		await using var app = BuildApp(out var devServer);
		var notifications = app.Services.GetRequiredService<ResourceNotificationService>();
		var logger = new ListLogger();
		devServer.SetPort(5000);

		await UnoDevServer.PublishFailureAsync(devServer, new InvalidOperationException("The watch broke."), notifications, logger);

		logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning).Which.Message.Should().Contain("no longer watched");
		if (notifications.TryGetCurrentState(devServer.Name, out var current))
		{
			current.Snapshot.State?.Text.Should().NotBe(KnownResourceStates.FailedToStart);
		}
	}

	private Task<(DevServerActiveServer? Running, string? Problem)> StartOrReuseAsync(ILogger logger, CancellationToken stopping, TimeSpan registrationTimeout) =>
		UnoDevServer.StartOrReuseAsync("7.0.29", _root, logger, stopping, command => ["run", Cli, "--", .. command], registrationTimeout);

	private void WriteDiscovery(string selectedSolution, params DevServerActiveServer[] servers) =>
		File.WriteAllText(
			Path.Join(_root, "disco.json"),
			JsonSerializer.Serialize(new { selectedSolutionPath = selectedSolution, activeServers = servers }, new JsonSerializerOptions(JsonSerializerDefaults.Web)));

	private int? ReadCliProcessId() => ReadProcessId(CliProcessIdFile);

	private int? ReadProcessId(string file)
	{
		var path = Path.Join(_root, file);
		return File.Exists(path) && int.TryParse(File.ReadAllText(path), out var processId) ? processId : null;
	}

	private Task<int> WaitForCliAsync() => WaitForProcessIdAsync(CliProcessIdFile);

	private async Task<int> WaitForProcessIdAsync(string file)
	{
		var waited = Stopwatch.StartNew();
		while (waited.Elapsed < ProcessWait)
		{
			if (ReadProcessId(file) is { } processId)
			{
				return processId;
			}

			await Task.Delay(TimeSpan.FromMilliseconds(200));
		}

		throw new AssertFailedException($"No process wrote {file}.");
	}

	private static async Task ShouldExitAsync(int? processId)
	{
		processId.Should().NotBeNull("the CLI started");
		var waited = Stopwatch.StartNew();
		while (TryGetProcess(processId!.Value) is { } process)
		{
			using (process)
			{
				if (process.HasExited)
				{
					return;
				}
			}

			waited.Elapsed.Should().BeLessThan(ProcessWait, "the CLI is stopped");
			await Task.Delay(TimeSpan.FromMilliseconds(200));
		}
	}

	private static Process? TryGetProcess(int processId)
	{
		try
		{
			return Process.GetProcessById(processId);
		}
		catch (ArgumentException)
		{
			return null;
		}
	}

	private static Process StartLongRunningProcess()
	{
		var start = OperatingSystem.IsWindows()
			? new ProcessStartInfo("ping", "-n 120 127.0.0.1")
			: new ProcessStartInfo("sleep", "120");
		start.UseShellExecute = false;
		start.RedirectStandardOutput = true;
		return Process.Start(start)!;
	}

	private DistributedApplication BuildApp(out UnoDevServerResource devServer)
	{
		var builder = DistributedApplication.CreateBuilder(new DistributedApplicationOptions { Args = [], ProjectDirectory = _root });
		builder.Configuration["DcpPublisher:CliPath"] = "dcp";
		builder.Configuration["DcpPublisher:DashboardPath"] = "dashboard";

		var projectPath = Path.Join(_root, "app", "app.csproj");
		Directory.CreateDirectory(Path.GetDirectoryName(projectPath)!);
		File.WriteAllText(projectPath, "<Project />");
		devServer = builder.AddUnoProject("app", projectPath).Resource.DevServer!;
		return builder.Build();
	}
}
