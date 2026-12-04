using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using Aspire.Hosting.Eventing;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Uno.Extensions.Aspire.Hosting.Tests;

[TestClass]
public class Given_WebAssemblyHead
{
	private readonly TestSolution _solution = new();

	[TestCleanup]
	public void DeleteSolution() => _solution.Dispose();

	[TestMethod]
	public async Task When_Started_Then_ItRunsTheBrowserFrameworkOnTheAppHostPort()
	{
		var builder = _solution.CreateBuilder();

		var wasm = _solution.AddWebAssembly(builder);

		wasm.Resource.Name.Should().Be("app-wasm");
		var result = await ExecutionConfiguration.ResolveAsync(builder, wasm.Resource);
		result.Arguments.Select(argument => argument.Value).Should()
			.Equal("run", "--project", _solution.ProjectPath, "-f", TestSolution.WebAssemblyTargetFramework, "--no-build", "--no-launch-profile");
		result.EnvironmentVariables.Should().Contain("ASPNETCORE_URLS", "http://localhost:5377");
		result.EnvironmentVariables.Should().NotContainKey("OTEL_EXPORTER_OTLP_ENDPOINT");
	}

	[TestMethod]
	public void When_Added_Then_ItIsStartedByHandIsHealthCheckedAndStaysOutOfTheManifest()
	{
		var builder = _solution.CreateBuilder();

		var wasm = _solution.AddWebAssembly(builder);

		wasm.Resource.Annotations.OfType<ExplicitStartupAnnotation>().Should().ContainSingle();
		wasm.Resource.Annotations.OfType<HealthCheckAnnotation>().Should().ContainSingle();
		wasm.Resource.Annotations.OfType<ManifestPublishingCallbackAnnotation>().Should().Equal(ManifestPublishingCallbackAnnotation.Ignore);
	}

	[TestMethod]
	public async Task When_VariablesAreSet_Then_EveryOneIsBakedAndSecretsWarn()
	{
		var builder = _solution.CreateBuilder();
		var api = TestSolution.AddApi(builder);
		var secret = builder.AddParameter("secret", "s3cret", secret: true);
		var database = builder.AddConnectionString("db", ReferenceExpression.Create($"Host=localhost;Password={secret.Resource}"));
		var logger = new ListLogger();

		var wasm = _solution.AddWebAssembly(builder)
			.WithReference(api.GetEndpoint("http"))
			.WithReference(database)
			.WithEnvironment("ApiKey", secret)
			.WithEnvironment("Literal", "value");
		await TestSolution.WriteClientEnvironmentAsync(builder, wasm.Resource, logger);

		_solution.BakedVariables().Should().Equal(new Dictionary<string, string>
		{
			["API_HTTP"] = "http://localhost:5171",
			["ApiKey"] = "s3cret",
			["ConnectionStrings__db"] = "Host=localhost;Password=s3cret",
			["Literal"] = "value",
			["services__api__http__0"] = "http://localhost:5171",
		});
		var warning = logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning).Which.Message;
		warning.Should().Contain("ApiKey").And.Contain("ConnectionStrings__db").And.NotContain("Literal");
		string.Concat(logger.Entries.Select(entry => entry.Message)).Should().NotContain("s3cret");
	}

	[TestMethod]
	[DataRow("OTEL_EXPORTER_OTLP_HEADERS")]
	[DataRow("otel_exporter_otlp_traces_headers")]
	public async Task When_TheHeadHasTheDashboardKey_Then_ItIsNotBaked(string name)
	{
		var builder = _solution.CreateBuilder();

		var wasm = _solution.AddWebAssembly(builder)
			.WithEnvironment(name, "x-otlp-api-key=key")
			.WithEnvironment("OTEL_EXPORTER_OTLP_ENDPOINT", "http://localhost:4317");
		await TestSolution.WriteClientEnvironmentAsync(builder, wasm.Resource);

		_solution.BakedVariables().Should().Equal(new Dictionary<string, string> { ["OTEL_EXPORTER_OTLP_ENDPOINT"] = "http://localhost:4317" });
	}

	[TestMethod]
	public async Task When_ServiceNameHasAHyphen_Then_ItsAddressIsBaked()
	{
		var builder = _solution.CreateBuilder();
		var api = builder.AddExecutable("todo-api", "api", ".")
			.WithHttpEndpoint(name: "http")
			.WithEndpoint("http", endpoint => endpoint.AllocatedEndpoint = new AllocatedEndpoint(endpoint, "localhost", 5171));

		var wasm = _solution.AddWebAssembly(builder).WithReference(api.GetEndpoint("http"));
		await TestSolution.WriteClientEnvironmentAsync(builder, wasm.Resource);

		_solution.BakedVariables().Should().Equal(new Dictionary<string, string>
		{
			["services__todo-api__http__0"] = "http://localhost:5171",
			["TODO_API_HTTP"] = "http://localhost:5171",
		});
	}

	[TestMethod]
	public async Task When_ProjectReferenced_Then_ItsAddressIsBakedWithoutWarning()
	{
		var builder = _solution.CreateBuilder();
#pragma warning disable CS0618 // Moved to Aspire.Hosting.Dotnet in Aspire 17; the package supports 13.6.5, where it is here.
		var api = builder.AddProject("api", _solution.ProjectPath, launchProfileName: null)
#pragma warning restore CS0618
			.WithHttpEndpoint(name: "http")
			.WithEndpoint("http", endpoint => endpoint.AllocatedEndpoint = new AllocatedEndpoint(endpoint, "localhost", 5171));
		var logger = new ListLogger();

		var wasm = _solution.AddWebAssembly(builder).WithReference(api);
		await TestSolution.WriteClientEnvironmentAsync(builder, wasm.Resource, logger);

		_solution.BakedVariables().Should().Equal(new Dictionary<string, string>
		{
			["API_HTTP"] = "http://localhost:5171",
			["services__api__http__0"] = "http://localhost:5171",
		});
		logger.Entries.Should().NotContain(entry => entry.Level >= LogLevel.Warning);
	}

	[TestMethod]
	public async Task When_ValuesChangeBetweenRuns_Then_TheFileHoldsTheLatest()
	{
		async Task RunAsync(string value)
		{
			var builder = _solution.CreateBuilder();
			var wasm = _solution.AddWebAssembly(builder).WithEnvironment("Value", value);
			await TestSolution.WriteClientEnvironmentAsync(builder, wasm.Resource);
		}

		await RunAsync("one");
		await RunAsync("two");
		_solution.BakedVariables().Should().Contain("Value", "two");
		Directory.GetFiles(Path.GetDirectoryName(_solution.ValuesPath)!).Should().ContainSingle("no temporary file is left behind");
	}

	[TestMethod]
	[DataRow("Name", "line\nbreak")]
	[DataRow("has space", "value")]
	[DataRow("1Name", "value")]
	[DataRow("Greeting", "say \"hi\"", DisplayName = "A quote, which an older bootstrapper does not escape")]
	[DataRow("Folder", "C:\\temp\\new", DisplayName = "A backslash, which an older bootstrapper does not escape")]
	public async Task When_VariableCannotBeWrittenSafely_Then_ItIsLeftOutWithAWarning(string name, string value)
	{
		var builder = _solution.CreateBuilder();
		var logger = new ListLogger();
		var wasm = _solution.AddWebAssembly(builder).WithEnvironment(name, value).WithEnvironment("Other", "value");

		await TestSolution.WriteClientEnvironmentAsync(builder, wasm.Resource, logger);

		_solution.BakedVariables().Should().Equal(new Dictionary<string, string> { ["Other"] = "value" });
		logger.Entries.Should().ContainSingle(entry => entry.Level == LogLevel.Warning).Which.Message.Should().Contain(name);
	}

	[TestMethod]
	public async Task When_AServiceAddressCannotBeWritten_Then_TheStartFails()
	{
		var builder = _solution.CreateBuilder();
		var wasm = _solution.AddWebAssembly(builder).WithEnvironment("services__api__http__0", "http://localhost:5171/\"");

		var start = async () =>
		{
			await TestSolution.WriteClientEnvironmentAsync(builder, wasm.Resource);
		};

		await start.Should().ThrowAsync<DistributedApplicationException>().WithMessage("*'services__api__http__0'*'app-wasm'*");
	}

	[TestMethod]
	public async Task When_AppHostStartsAndStops_Then_TheValuesAndTemporaryFilesAreRemoved()
	{
		Directory.CreateDirectory(Path.GetDirectoryName(_solution.ValuesPath)!);
		File.WriteAllText(_solution.ValuesPath, "<Project />");
		File.WriteAllText($"{_solution.ValuesPath}.abc.tmp", "<Project />");
		var builder = _solution.CreateBuilder();
		// Aspire's own start subscribers check these paths; nothing is started.
		builder.Configuration["DcpPublisher:CliPath"] = "dcp";
		builder.Configuration["DcpPublisher:DashboardPath"] = "dashboard";
		var wasm = _solution.AddWebAssembly(builder);
		await using var app = builder.Build();

		await app.Services.GetRequiredService<IDistributedApplicationEventing>()
			.PublishAsync(new BeforeStartEvent(app.Services, app.Services.GetRequiredService<DistributedApplicationModel>()));

		Directory.GetFiles(Path.GetDirectoryName(_solution.ValuesPath)!).Should().BeEmpty("a file left by an AppHost that was killed holds a dead address");
		await TestSolution.WriteClientEnvironmentAsync(builder, wasm.Resource);

		app.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();

		File.Exists(_solution.ValuesPath).Should().BeFalse();
	}

	[TestMethod]
	[DataRow("Uno.Extensions.Aspire/1.0.0", false, DisplayName = "The app references the client package")]
	[DataRow("Uno.Extensions.Aspire.Hosting/1.0.0", true, DisplayName = "The app references another package only")]
	public void When_AppWasRestored_Then_AMissingClientPackageWarns(string library, bool warns)
	{
		// The decoy under "targets" must not count: only "libraries" lists what was restored.
		Directory.CreateDirectory(Path.Join(_solution.AppFolder, "obj"));
		File.WriteAllText(Path.Join(_solution.AppFolder, "obj", "project.assets.json"), $$"""
			{
			  "version": 3,
			  "targets": { "{{TestSolution.WebAssemblyTargetFramework}}": { "Uno.Extensions.Aspire/0.0.0": {} } },
			  "libraries": { "Other.Package/1.0.0": { "type": "package" }, "{{library}}": { "type": "package" } }
			}
			""");
		var builder = _solution.CreateBuilder();
		var logger = new ListLogger();

		var wasm = _solution.AddWebAssembly(builder);
		ClientEnvironment.WarnIfTheAppDoesNotReadIt(logger, wasm.Resource);

		var warnings = logger.Entries.Where(entry => entry.Level == LogLevel.Warning).Select(entry => entry.Message);
		if (warns)
		{
			warnings.Should().ContainSingle().Which.Should().Contain("does not reference Uno.Extensions.Aspire");
		}
		else
		{
			warnings.Should().BeEmpty();
		}
	}

	[TestMethod]
	public async Task When_TheEnvironmentFailsToResolve_Then_TheLastValuesStay()
	{
		var first = _solution.CreateBuilder();
		var wasm = _solution.AddWebAssembly(first).WithEnvironment("Value", "one");
		await TestSolution.WriteClientEnvironmentAsync(first, wasm.Resource);
		var written = File.ReadAllText(_solution.ValuesPath);
		var second = _solution.CreateBuilder();
		var unset = second.AddParameter("unset");
		var failing = _solution.AddWebAssembly(second)
			.WithEnvironment("Value", unset);

		var start = () => TestSolution.WriteClientEnvironmentAsync(second, failing.Resource);

		await start.Should().ThrowAsync<DistributedApplicationException>().WithMessage("*'app-wasm'*nothing was written*");
		File.ReadAllText(_solution.ValuesPath).Should().Be(written);
	}

	[TestMethod]
	public async Task When_HeadStarts_Then_ItsBuildCarriesTheValues()
	{
		var builder = _solution.CreateBuilder();
		// Aspire's own start subscribers check these paths; nothing is started.
		builder.Configuration["DcpPublisher:CliPath"] = "dcp";
		builder.Configuration["DcpPublisher:DashboardPath"] = "dashboard";
		var api = TestSolution.AddApi(builder);
		var wasm = _solution.AddWebAssembly(builder).WithReference(api.GetEndpoint("http"));
		await using var app = builder.Build();

		await app.Services.GetRequiredService<IDistributedApplicationEventing>()
			.PublishAsync(new BeforeResourceStartedEvent(wasm.Resource, app.Services));

		File.ReadAllLines(Path.Join(_solution.AppFolder, "environment.txt")).Should().Equal("API_HTTP=http://localhost:5171", "services__api__http__0=http://localhost:5171");
	}

	[TestMethod]
	public async Task When_AnotherHeadOfTheAppBuilds_Then_TheValuesAreWrittenOnlyOnceItEnds()
	{
		var builder = _solution.CreateBuilder();
		// Aspire's own start subscribers check these paths; nothing is started.
		builder.Configuration["DcpPublisher:CliPath"] = "dcp";
		builder.Configuration["DcpPublisher:DashboardPath"] = "dashboard";
		var wasm = _solution.AddWebAssembly(builder).WithEnvironment("Value", "mine");
		await using var app = builder.Build();
		await wasm.Resource.Project.BuildLock.WaitAsync();

		var start = app.Services.GetRequiredService<IDistributedApplicationEventing>()
			.PublishAsync(new BeforeResourceStartedEvent(wasm.Resource, app.Services));
		using (var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30)))
		{
			await app.Services.GetRequiredService<ResourceNotificationService>().WaitForResourceAsync(wasm.Resource.Name, "Queued", timeout.Token);
		}

		File.Exists(_solution.ValuesPath).Should().BeFalse("the other head's build reads the file");
		wasm.Resource.Project.BuildLock.Release();
		await start.WaitAsync(TimeSpan.FromSeconds(30));
		_solution.BakedVariables().Should().Contain("Value", "mine");
	}

	[TestMethod]
	public async Task When_ABuildRemovedTheValuesDuringTheRun_Then_TheRenewalWritesThemAgain()
	{
		var builder = _solution.CreateBuilder();
		var wasm = _solution.AddWebAssembly(builder).WithEnvironment("Value", "one");
		await TestSolution.WriteClientEnvironmentAsync(builder, wasm.Resource);
		var written = File.ReadAllText(_solution.ValuesPath);
		File.Delete(_solution.ValuesPath);

		BakedEnvironment.RenewLease(wasm.Resource, new ListLogger());

		File.ReadAllText(_solution.ValuesPath).Should().Be(written);
	}

	[TestMethod]
	public async Task When_TheLeaseIsRenewed_Then_TheValuesCountAsCurrentAgain()
	{
		var builder = _solution.CreateBuilder();
		var wasm = _solution.AddWebAssembly(builder).WithEnvironment("Value", "one");
		await TestSolution.WriteClientEnvironmentAsync(builder, wasm.Resource);
		File.SetLastWriteTimeUtc(_solution.ValuesPath, DateTime.UtcNow.AddMinutes(-10));

		BakedEnvironment.RenewLease(wasm.Resource, new ListLogger());

		File.GetLastWriteTimeUtc(_solution.ValuesPath).Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));
	}

	[TestMethod]
	public void When_NothingWasWritten_Then_RemovingIsSilent()
	{
		var builder = _solution.CreateBuilder();
		var wasm = _solution.AddWebAssembly(builder);
		var logger = new ListLogger();

		BakedEnvironment.Delete(wasm.Resource, logger);

		logger.Entries.Should().BeEmpty("a first run has no obj/uno-aspire folder yet");
	}
}
