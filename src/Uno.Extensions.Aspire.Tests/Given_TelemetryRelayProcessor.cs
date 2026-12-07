using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Uno.Extensions.Aspire.DevServer;
using Uno.UI.RemoteControl.HotReload.Messages;

namespace Uno.Extensions.Aspire.Tests;

/// <summary>
/// The frames the dev server add-in receives, which anyone on the network can send.
/// </summary>
[TestClass]
public class Given_TelemetryRelayProcessor
{
	private readonly RecordingLogger<TelemetryRelayProcessor> _logger = new();

	[TestMethod]
	public async Task When_AFrameIsLongerThanAnyExport_Then_ItIsDroppedUnreadWithoutAWarning()
	{
		using var processor = CreateProcessor();

		await processor.ProcessFrame(ExportFrame(new string('{', TelemetryExport.MaxContentLength + 1)));

		_logger.Messages.Should().ContainSingle().Which.Should().Contain("longer than");
		_logger.Warnings.Should().BeEmpty();
	}

	[TestMethod]
	public async Task When_AFrameIsMalformed_Then_ItIsDroppedWithoutAWarning()
	{
		using var processor = CreateProcessor();

		await processor.ProcessFrame(ExportFrame("{"));

		_logger.Messages.Should().ContainSingle().Which.Should().Contain("malformed");
		_logger.Warnings.Should().BeEmpty();
	}

	private TelemetryRelayProcessor CreateProcessor() => new(new SingleLoggerFactory(_logger));

	private static Frame ExportFrame(string content) => new(1, TelemetryExport.Scope, TelemetryExport.FrameName, content);

	private sealed class SingleLoggerFactory(ILogger logger) : ILoggerFactory
	{
		public ILogger CreateLogger(string categoryName) => logger;

		public void AddProvider(ILoggerProvider provider)
		{
		}

		public void Dispose()
		{
		}
	}
}
