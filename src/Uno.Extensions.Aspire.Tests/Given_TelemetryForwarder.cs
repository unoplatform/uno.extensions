using System.Net;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Uno.Extensions.Aspire.DevServer;

namespace Uno.Extensions.Aspire.Tests;

/// <summary>
/// The dev server add-in's delivery, with a destination file written where the AppHost writes it.
/// </summary>
[TestClass]
public class Given_TelemetryForwarder
{
	private readonly string _relayId = Guid.NewGuid().ToString("N");
	private readonly RecordingLogger<Given_TelemetryForwarder> _logger = new();
	private readonly StubHttpHandler _dashboard = new(HttpStatusCode.OK);

	private string DestinationPath => TelemetryDestinationFile.PathOf(_relayId);

	[TestCleanup]
	public void DeleteDestination() => File.Delete(DestinationPath);

	private void WriteDestination(TelemetryDestination destination)
	{
		Directory.CreateDirectory(TelemetryDestinationFile.Folder);
		File.WriteAllText(DestinationPath, JsonSerializer.Serialize(destination, TelemetryDestinationJsonContext.Default.TelemetryDestination));
	}

	[TestMethod]
	public async Task When_TheAppHostWroteTheDestination_Then_TheExportReachesTheDashboard()
	{
		WriteDestination(new TelemetryDestination("http://localhost:4318", "http/protobuf", "x-otlp-api-key=secret"));
		using var forwarder = new TelemetryForwarder(_logger, _dashboard);

		await forwarder.ForwardAsync(new TelemetryExport(_relayId, "metrics", [1]));

		_dashboard.RequestUris.Should().Equal(new Uri("http://localhost:4318/v1/metrics"));
		_logger.Messages.Should().BeEmpty();
	}

	[TestMethod]
	public async Task When_NoAppHostRunsTheHead_Then_NothingIsSentAndItSaysWhy()
	{
		using var forwarder = new TelemetryForwarder(_logger, _dashboard);

		await forwarder.ForwardAsync(new TelemetryExport(_relayId, "logs", [1]));

		_dashboard.Attempts.Should().Be(0);
		_logger.Messages.Should().ContainSingle().Which.Should().Contain(_relayId);
	}

	// The relay id is chosen by whoever connects to the dev server.
	[TestMethod]
	public async Task When_ManyUnknownRelayIdsSend_Then_ItWarnsOnce()
	{
		using var forwarder = new TelemetryForwarder(_logger, _dashboard);

		await forwarder.ForwardAsync(new TelemetryExport(Guid.NewGuid().ToString("N"), "logs", [1]));
		await forwarder.ForwardAsync(new TelemetryExport(Guid.NewGuid().ToString("N"), "logs", [1]));

		_logger.Warnings.Should().ContainSingle();
	}

	[TestMethod]
	public async Task When_TheRelayIdIsAPath_Then_NoFileIsRead()
	{
		using var forwarder = new TelemetryForwarder(_logger, _dashboard);

		await forwarder.ForwardAsync(new TelemetryExport(@"..\..\secrets", "logs", [1]));

		_dashboard.Attempts.Should().Be(0);
	}

	// As Uno.Extensions.Aspire.Hosting writes it: Given_TelemetryRelay asserts the same text.
	[TestMethod]
	public async Task When_TheAppHostWroteTheDestinationInItsFormat_Then_TheExportReachesTheDashboard()
	{
		Directory.CreateDirectory(TelemetryDestinationFile.Folder);
		File.WriteAllText(DestinationPath, """{"Endpoint":"http://localhost:4318","Protocol":"http/protobuf","Headers":"x-otlp-api-key=secret"}""");
		using var forwarder = new TelemetryForwarder(_logger, _dashboard);

		await forwarder.ForwardAsync(new TelemetryExport(_relayId, "logs", [1]));

		_dashboard.RequestUris.Should().Equal(new Uri("http://localhost:4318/v1/logs"));
	}

	[TestMethod]
	public async Task When_TheDashboardStalls_Then_ExportsPastTheLimitAreDroppedAndItSaysWhy()
	{
		WriteDestination(new TelemetryDestination("http://localhost:4318", "http/protobuf", null));
		var dashboard = new StalledHttpHandler();
		using var forwarder = new TelemetryForwarder(_logger, dashboard);

		var forwards = Enumerable.Range(0, TelemetryForwarder.MaxInFlight + 1)
			.Select(_ => forwarder.ForwardAsync(new TelemetryExport(_relayId, "logs", [1])))
			.ToList();

		forwards[^1].IsCompleted.Should().BeTrue();
		_logger.Warnings.Should().ContainSingle().Which.Should().Contain("not keeping up");
		dashboard.Release();
		await Task.WhenAll(forwards);
		dashboard.Attempts.Should().Be(TelemetryForwarder.MaxInFlight);
	}

	[TestMethod]
	public async Task When_AHeadFailsForAnotherReason_Then_ThatIsAWarningToo()
	{
		using var forwarder = new TelemetryForwarder(_logger, new StubHttpHandler(HttpStatusCode.Unauthorized));
		await forwarder.ForwardAsync(new TelemetryExport(_relayId, "logs", [1]));
		WriteDestination(new TelemetryDestination("http://localhost:4318", "http/protobuf", null));

		await forwarder.ForwardAsync(new TelemetryExport(_relayId, "logs", [1]));
		await forwarder.ForwardAsync(new TelemetryExport(_relayId, "logs", [1]));

		_logger.Warnings.Should().HaveCount(2);
		_logger.Warnings[1].Should().Contain("refused").And.Contain("401");
	}
}
