using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Uno.Extensions.Aspire.DevServer;

namespace Uno.Extensions.Aspire.Hosting.Tests;

/// <summary>
/// What a head whose environment is written into the app gets, so its telemetry goes through the dev server.
/// </summary>
[TestClass]
public class Given_TelemetryRelay
{
	private static readonly UnoWebAssemblyResource Head = new("app-wasm", new UnoProjectResource("app", "app.csproj", ["net10.0-browserwasm"]));

	private readonly string _folder = Path.Join(Path.GetTempPath(), Path.GetRandomFileName());

	[TestCleanup]
	public void DeleteFolder()
	{
		if (Directory.Exists(_folder))
		{
			Directory.Delete(_folder, recursive: true);
		}
	}

	// The dev server add-in reads this text: Given_TelemetryForwarder in Uno.Extensions.Aspire.Tests writes the same.
	[TestMethod]
	public void When_TheDestinationIsWritten_Then_ItIsTheJsonTheAddInReads()
	{
		var path = Path.Join(_folder, "relay.v1.json");

		TelemetryRelay.Write(path, new TelemetryDestination("http://localhost:4318", "http/protobuf", "x-otlp-api-key=secret"));

		File.ReadAllText(path).Should().Be("""{"Endpoint":"http://localhost:4318","Protocol":"http/protobuf","Headers":"x-otlp-api-key=secret"}""");
		Directory.EnumerateFiles(_folder).Should().ContainSingle();
	}

	[TestMethod]
	public void When_TheDestinationCannotBeWritten_Then_ItSaysSoAndTheHeadStartsWithoutTelemetry()
	{
		var head = new UnoWebAssemblyResource("app-wasm", new UnoProjectResource("app", "app.csproj", ["net10.0-browserwasm"]));
		var path = TelemetryRelay.DestinationPath(head);
		// A folder in its place: the write fails as on a locked or read-only profile.
		Directory.CreateDirectory(path);
		try
		{
			var logger = new ListLogger();

			var written = TelemetryRelay.TryWrite(head, new TelemetryDestination("http://localhost:4318", "http/protobuf", null), logger);

			written.Should().BeFalse();
			logger.Entries.Should().ContainSingle().Which.Level.Should().Be(Microsoft.Extensions.Logging.LogLevel.Warning);
			Directory.EnumerateFiles(Path.GetDirectoryName(path)!, $"{Path.GetFileName(path)}*").Should().BeEmpty("the half-written file is removed");
		}
		finally
		{
			Directory.Delete(path);
		}
	}

	[TestMethod]
	public void When_AKilledAppHostLeftFiles_Then_TheNextRunRemovesOnlyThose()
	{
		Directory.CreateDirectory(_folder);
		var now = DateTime.UtcNow;
		var left = Path.Join(_folder, "left.v1.json");
		var leftHalfWritten = Path.Join(_folder, "left.v1.json.abc.tmp");
		var running = Path.Join(_folder, "running.v1.json");
		foreach (var path in new[] { left, leftHalfWritten, running })
		{
			File.WriteAllText(path, "{}");
		}

		File.SetLastWriteTimeUtc(left, now - TelemetryRelay.StaleAfter - TimeSpan.FromMinutes(1));
		File.SetLastWriteTimeUtc(leftHalfWritten, now - TelemetryRelay.StaleAfter - TimeSpan.FromMinutes(1));

		TelemetryRelay.RemoveStale(_folder, now, NullLogger.Instance);

		Directory.EnumerateFiles(_folder).Should().Equal(running);
	}

	[TestMethod]
	public void When_TheDashboardKnowsTheHead_Then_TheAppNamesItselfAsThatResource() =>
		TelemetryRelay.ClientVariables(Head, "app-wasm-hfkzcfrs").Should().BeEquivalentTo(new Dictionary<string, string>
		{
			[TelemetryRelay.RelayIdVariable] = Head.TelemetryRelayId,
			[TelemetryRelay.ServiceNameVariable] = "app-wasm",
			[TelemetryRelay.ResourceAttributesVariable] = "service.instance.id=hfkzcfrs",
		});

	[TestMethod]
	public void When_TheHeadHasNoInstanceYet_Then_TheAppNamesItselfByTheHeadAlone() =>
		TelemetryRelay.ClientVariables(Head, "app-wasm").Select(variable => variable.Key)
			.Should().Equal(TelemetryRelay.RelayIdVariable, TelemetryRelay.ServiceNameVariable);
}
