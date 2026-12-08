using Aspire.Hosting;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Uno.Extensions.Aspire.Hosting.Tests;

[TestClass]
public class Given_RelayFileCleanup
{
	[TestMethod]
	public void When_NoServicesDirectoryWasCreated_Then_CleanupDoesNotWarn()
	{
		var logger = new ListLogger();
		var path = Path.Combine(Path.GetTempPath(), Path.GetRandomFileName(), "services", "relay.v1.json");

		TelemetryRelay.DeleteRelayFile(path, "app-android", logger);

		logger.Entries.Should().BeEmpty();
	}
}
