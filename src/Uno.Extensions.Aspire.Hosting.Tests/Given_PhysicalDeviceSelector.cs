using Aspire.Hosting;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Uno.Extensions.Aspire.Hosting.Tests;

[TestClass]
public class Given_PhysicalDeviceSelector
{
	private const string HardwareId = "00008110-001234567890001E";
	private const string Phone = """
		{"identifier":"00008110-001234567890001E","available":true,"simulator":false,"platform":"com.apple.platform.iphoneos"}
		""";

	[TestMethod]
	public void When_AdbReturnsOnePhysicalSerial_Then_ItIsPreserved() =>
		PhysicalDeviceSelector.SelectFromOutput(false, 0, ["ABC123456"]).Should().Be("ABC123456");

	[TestMethod]
	public void When_AdbStartsItsDaemon_Then_OnlyTheSerialIsUsed() =>
		PhysicalDeviceSelector.SelectFromOutput(false, 0, ["* daemon not running; starting now at tcp:5037", "* daemon started successfully", "ABC123456"])
			.Should().Be("ABC123456");

	[TestMethod]
	[DataRow(1)]
	[DataRow(null)]
	public void When_DiscoveryFailsOrTimesOut_Then_OutputIsNotAccepted(int? exitCode)
	{
		Action select = () => PhysicalDeviceSelector.SelectFromOutput(false, exitCode, ["ABC123456"]);

		select.Should().Throw<DistributedApplicationException>().WithMessage("*deviceId*");
	}

	[TestMethod]
	[DataRow("")]
	[DataRow("unknown")]
	[DataRow("emulator-5554")]
	[DataRow("-p:Injected=true")]
	[DataRow("ABC;Injected=true")]
	[DataRow("ABC\nDEF")]
	[DataRow(" ABC123456 ")]
	public void When_AdbReturnsUnsafeOutput_Then_ItIsRejected(string output)
	{
		Action select = () => PhysicalDeviceSelector.SelectFromOutput(false, 0, [output]);

		select.Should().Throw<DistributedApplicationException>().WithMessage("*authorize*USB*deviceId*");
	}

	[TestMethod]
	public void When_AdbReturnsNoDevicesOrMultipleLines_Then_SelectionFails()
	{
		Action none = () => PhysicalDeviceSelector.SelectFromOutput(false, 0, []);
		Action multiple = () => PhysicalDeviceSelector.SelectFromOutput(false, 0, ["ABC123456", "DEF123456"]);

		none.Should().Throw<DistributedApplicationException>().WithMessage("*deviceId*");
		multiple.Should().Throw<DistributedApplicationException>().WithMessage("*deviceId*");
	}

	[TestMethod]
	public void When_OnlyOneAvailablePhysicalIOSDeviceExists_Then_OtherPlatformsAndSimulatorsAreExcluded()
	{
		var json = $$"""
			[
			  {{Phone}},
			  {"identifier":"simulator","available":true,"simulator":true,"platform":"com.apple.platform.iphoneos"},
			  {"identifier":"watch","available":true,"simulator":false,"platform":"com.apple.platform.watchos"},
			  {"identifier":"offline","available":false,"simulator":false,"platform":"com.apple.platform.iphoneos"},
			  {"identifier":"missing-simulator-flag","available":true,"platform":"com.apple.platform.iphoneos"}
			]
			""";

		PhysicalDeviceSelector.SelectFromOutput(true, 0, [json]).Should().Be(HardwareId);
	}

	[TestMethod]
	public void When_XcodeRepeatsTheSameHardwareId_Then_ItIsOneDevice() =>
		PhysicalDeviceSelector.SelectFromOutput(true, 0, [$"[{Phone},{Phone}]"]).Should().Be(HardwareId);

	[TestMethod]
	public void When_TwoPhysicalIOSDevicesExist_Then_AnExplicitIdIsRequired()
	{
		var second = Phone.Replace(HardwareId, "00008110-001234567890001F", StringComparison.Ordinal);
		Action select = () => PhysicalDeviceSelector.SelectFromOutput(true, 0, [$"[{Phone},{second}]"]);

		select.Should().Throw<DistributedApplicationException>().WithMessage("*deviceId*");
	}

	[TestMethod]
	[DataRow("[]")]
	[DataRow("null")]
	[DataRow("[null]")]
	[DataRow("[{}]")]
	[DataRow("not json")]
	[DataRow("[{\"identifier\":\"secret;Injected=true\",\"available\":true,\"simulator\":false,\"platform\":\"com.apple.platform.iphoneos\"}]")]
	[DataRow("[{\"identifier\":\"AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE\",\"available\":true,\"simulator\":false,\"platform\":\"com.apple.platform.iphoneos\"}]")]
	public void When_XcodeReturnsNoEligibleDeviceOrUnsafeOutput_Then_ItFailsWithoutEchoingOutput(string json)
	{
		Action select = () => PhysicalDeviceSelector.SelectFromOutput(true, 0, [json]);

		var exception = select.Should().Throw<DistributedApplicationException>().WithMessage("*deviceId*").Which;
		exception.Message.Should().NotContain(json);
		exception.InnerException.Should().BeNull();
	}

	[TestMethod]
	public void When_AdbSearchPathsAreRelative_Then_TheWorkingDirectoryIsNotSearched()
	{
		Action find = () => PhysicalDeviceSelector.FindAdb(".", "relative-sdk", $"{Path.PathSeparator}.{Path.PathSeparator}relative-tools");

		find.Should().Throw<DistributedApplicationException>().WithMessage("*ANDROID_HOME*PATH*");
	}

	[TestMethod]
	public async Task When_CancelledBeforeDiscovery_Then_NoToolIsStarted()
	{
		using var cancellation = new CancellationTokenSource();
		cancellation.Cancel();
		Func<Task> select = () => PhysicalDeviceSelector.SelectAsync(false, cancellation.Token);

		await select.Should().ThrowAsync<OperationCanceledException>();
	}
}
