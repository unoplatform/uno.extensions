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

	private string DestinationPath => Path.Combine(TelemetryDestinationFile.Folder, $"{_relayId}.{TelemetryDestinationFile.FormatVersion}.json");

	[TestCleanup]
	public void DeleteDestination() => File.Delete(DestinationPath);

	private void WriteDestination(TelemetryDestination destination)
	{
		Directory.CreateDirectory(TelemetryDestinationFile.Folder);
		File.WriteAllText(DestinationPath, JsonSerializer.Serialize(destination, TelemetryJsonContext.Default.TelemetryDestination));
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

	[TestMethod]
	public async Task When_TheRelayIdIsAPath_Then_NoFileIsRead()
	{
		using var forwarder = new TelemetryForwarder(_logger, _dashboard);

		await forwarder.ForwardAsync(new TelemetryExport(@"..\..\secrets", "logs", [1]));

		_dashboard.Attempts.Should().Be(0);
	}
}
