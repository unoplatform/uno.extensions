using Aspire.Hosting;
using System.Reflection;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Uno.Extensions.Aspire.Hosting.Tests;

// Exercise the experimental Aspire dashboard interaction contract.
#pragma warning disable ASPIREINTERACTION001
[TestClass]
public class Given_PhysicalDeviceSelector
{
	private const string HardwareId = "00008110-001234567890001E";
	private const string Phone = """
		{"identifier":"00008110-001234567890001E","available":true,"simulator":false,"platform":"com.apple.platform.iphoneos","name":"My iPhone"}
		""";

	[TestMethod]
	public void When_AdbReturnsOnePhysicalSerial_Then_ItIsPreserved() =>
		PhysicalDeviceSelector.SelectFromOutput(false, 0, ["ABC123456 device usb:1 model:Pixel_9"]).Should().Be("ABC123456");

	[TestMethod]
	public void When_AdbStartsItsDaemon_Then_OnlyTheSerialIsUsed() =>
		PhysicalDeviceSelector.SelectFromOutput(false, 0, ["* daemon not running; starting now at tcp:5037", "* daemon started successfully", "ABC123456 device usb:1 model:Pixel_9"])
			.Should().Be("ABC123456");

	[TestMethod]
	[DataRow(1)]
	[DataRow(null)]
	public void When_DiscoveryFailsOrTimesOut_Then_OutputIsNotAccepted(int? exitCode)
	{
		Action select = () => PhysicalDeviceSelector.SelectFromOutput(false, exitCode, ["ABC123456 device usb:1 model:Pixel_9"]);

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
		Action multiple = () => PhysicalDeviceSelector.SelectFromOutput(false, 0, ["ABC123456 device usb:1", "DEF123456 device usb:2"]);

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
		Func<Task> select = () => PhysicalDeviceSelector.SelectAsync(false, DispatchProxy.Create<IInteractionService, PickerInteraction>(), cancellation.Token);

		await select.Should().ThrowAsync<OperationCanceledException>();
	}
	[TestMethod]
	public async Task When_AndroidDiscoveryListsMixedTransports_Then_OnlyAuthorizedUsbPhonesAreChoices()
	{
		var targets = await PhysicalDeviceSelector.DiscoverAndroidAsync([
			"List of devices attached", "ABC123 device usb:1 model:Pixel_9", "DEF456 device usb:2 model:Pixel_9",
			"ABC123 device usb:1 model:Pixel_9", "emulator-5554 device model:Pixel_9",
			"192.168.1.2:5555 device", "adb-ABC._adb-tls-connect._tcp device",
			"LOCKED unauthorized usb:3", "OFFLINE offline usb:4"],
			(_, _) => throw new AssertFailedException("Excluded transports must not be probed."), false, default);

		targets.Should().Equal(new KeyValuePair<string, string>("ABC123", "Pixel 9 (ABC123)"),
			new KeyValuePair<string, string>("DEF456", "Pixel 9 (DEF456)"));
		var interactions = DispatchProxy.Create<IInteractionService, PickerInteraction>();
		var fake = (PickerInteraction)interactions;
		fake.Available = true;
		fake.Selection = "DEF456";

		(await MobileTargetPicker.SelectAsync(targets, "Android phone", "Pass deviceId.", interactions, default)).Should().Be("DEF456");
		fake.Options.Should().Equal(targets);
	}

	[TestMethod]
	[DataRow(false, "usb:1-2", true)]
	[DataRow(true, "unknown", true)]
	[DataRow(false, "unknown", false)]
	[DataRow(true, "local", false)]
	[DataRow(true, null, false)]
	public async Task When_UsbFieldIsMissing_Then_DevicePathAndWindowsBackendDetermineEligibility(bool windows, string? path, bool eligible)
	{
		using var cancellation = new CancellationTokenSource();
		var calls = 0;
		var targets = await PhysicalDeviceSelector.DiscoverAndroidAsync(["ABC123 device model:Pixel_9 transport_id:4"],
			(serial, token) =>
			{
				serial.Should().Be("ABC123");
				token.Should().Be(cancellation.Token);
				calls++;
				return Task.FromResult(path);
			}, windows, cancellation.Token);

		calls.Should().Be(1);
		targets.Should().HaveCount(eligible ? 1 : 0);
	}

	[TestMethod]
	public async Task When_TwoNamedIOSPhonesExist_Then_ChoicesRetainDistinctHardwareIds()
	{
		var secondId = "00008110-001234567890001F";
		var second = Phone.Replace(HardwareId, secondId, StringComparison.Ordinal);
		var targets = PhysicalDeviceSelector.DiscoverIOS([$"[{Phone},{second},{Phone}]"]);
		targets.Should().Equal(new KeyValuePair<string, string>(HardwareId, $"My iPhone ({HardwareId})"),
			new KeyValuePair<string, string>(secondId, $"My iPhone ({secondId})"));
		var interactions = DispatchProxy.Create<IInteractionService, PickerInteraction>();
		var fake = (PickerInteraction)interactions;
		fake.Available = true;
		fake.Selection = secondId;
		(await MobileTargetPicker.SelectAsync(targets, "iOS phone", "Pass deviceId.", interactions, default)).Should().Be(secondId);
	}

	[TestMethod]
	public async Task When_MultiplePhysicalPhonesAreFoundHeadlessly_Then_PinningGuidanceIsReported()
	{
		var targets = PhysicalDeviceSelector.DiscoverIOS([$"[{Phone},{Phone.Replace(HardwareId, "00008110-001234567890001F", StringComparison.Ordinal)}]"]);
		var interactions = DispatchProxy.Create<IInteractionService, PickerInteraction>();
		Func<Task> select = () => MobileTargetPicker.SelectAsync(targets, "iOS phone", "Pass deviceId.", interactions, default);

		await select.Should().ThrowAsync<DistributedApplicationException>().WithMessage("*deviceId*");
	}

	public class PickerInteraction : DispatchProxy
	{
		public bool Available { get; set; }
		public string? Selection { get; set; }
		public IReadOnlyList<KeyValuePair<string, string>>? Options { get; private set; }

		protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
		{
			if (targetMethod?.Name == "get_IsAvailable")
			{
				return Available;
			}

			if (targetMethod?.Name == "PromptInputAsync" && args?[2] is InteractionInput input)
			{
				Options = input.Options;
				input.Value = Selection;
				return Task.FromResult(InteractionResult.Ok(input));
			}

			throw new AssertFailedException("Unexpected interaction.");
		}
	}

}

#pragma warning restore ASPIREINTERACTION001
