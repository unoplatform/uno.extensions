using System.Collections.Concurrent;
using Aspire.Hosting;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Uno.Extensions.Aspire.Hosting.Tests;

[TestClass]
public class Given_AndroidEmulators
{
	[TestMethod]
	public async Task When_InstalledAndRunning_Then_ThePickerCombinesTargetsWithoutDuplicatesOrPhones()
	{
		var tools = new FakeTools { Devices = "phone device\nemulator-5554 device\nemulator-5556 offline", Avds = "Pixel_API\nOther_API\nPixel_API\nINFO | diagnostics" };
		tools.Names["emulator-5554"] = "Pixel_API";
		tools.Names["emulator-5556"] = "Other_API";

		var serial = await AndroidEmulators.SelectAsync(tools, (targets, _) =>
		{
			targets.Select(target => target.Key).Should().Equal("emulator-5554", "avd:Other_API");
			targets[0].Value.Should().Contain("running");
			return Task.FromResult("emulator-5554");
		}, CancellationToken.None);

		serial.Should().Be("emulator-5554");
		tools.Started.Should().BeNull();
		tools.Commands.Should().Contain("-s|emulator-5554|shell|getprop|sys.boot_completed");
	}

	[TestMethod]
	public async Task When_StoppedAvdSelected_Then_ItStartsAndWaitsForItsOwnSerialAndBoot()
	{
		var tools = new FakeTools { Avds = "Pixel_API", Boot = "0" };
		tools.OnDelay = () => tools.Boot = "1";

		var serial = await AndroidEmulators.SelectAsync(tools, First, CancellationToken.None);

		serial.Should().Be("emulator-5560");
		tools.Started.Should().Be("Pixel_API");
		tools.Delays.Should().Be(1);
		tools.Launched.Disposed.Should().BeTrue();
	}

	[TestMethod]
	public async Task When_AnotherResourceStartsTheSelectedAvd_Then_ItIsReused()
	{
		var tools = new FakeTools { Avds = "Pixel_API" };

		var serial = await AndroidEmulators.SelectAsync(tools, (targets, token) =>
		{
			tools.Devices = "emulator-5558 device";
			tools.Names["emulator-5558"] = "Pixel_API";
			return First(targets, token);
		}, CancellationToken.None);

		serial.Should().Be("emulator-5558");
		tools.Started.Should().BeNull();
	}

	[TestMethod]
	public async Task When_EmulatorToolIsUnavailable_Then_RunningSerialsRemainSelectable()
	{
		var tools = new FakeTools { SupportsLaunch = false, Devices = "emulator-5554 device" };

		(await AndroidEmulators.SelectAsync(tools, First, CancellationToken.None)).Should().Be("emulator-5554");

		tools.Commands.Should().NotContain("-list-avds");
		tools.Started.Should().BeNull();
	}

	[TestMethod]
	public async Task When_NoEmulatorsExist_Then_TheSharedPickerReceivesNoTargets()
	{
		var tools = new FakeTools();
		var action = () => AndroidEmulators.SelectAsync(tools, (targets, _) =>
		{
			targets.Should().BeEmpty();
			throw new DistributedApplicationException("No eligible Android emulator found.");
		}, CancellationToken.None);

		await action.Should().ThrowAsync<DistributedApplicationException>().WithMessage("No eligible*");
		tools.Started.Should().BeNull();
	}

	[TestMethod]
	public async Task When_PickerReturnsAnUnknownTarget_Then_NothingStarts()
	{
		var tools = new FakeTools { Avds = "Pixel_API" };
		var action = () => AndroidEmulators.SelectAsync(tools, (_, _) => Task.FromResult("avd:unexpected"), CancellationToken.None);

		await action.Should().ThrowAsync<DistributedApplicationException>().WithMessage("*not offered*");
		tools.Started.Should().BeNull();
	}

	[TestMethod]
	public async Task When_CanceledBeforeDiscovery_Then_NoToolsRun()
	{
		var tools = new FakeTools();
		using var cancellation = new CancellationTokenSource();
		cancellation.Cancel();
		var action = () => AndroidEmulators.SelectAsync(tools, First, cancellation.Token);

		await action.Should().ThrowAsync<OperationCanceledException>();
		tools.Commands.Should().BeEmpty();
	}

	[TestMethod]
	public async Task When_PickerCancels_Then_NoEmulatorStarts()
	{
		var tools = new FakeTools { Avds = "Pixel_API" };
		using var cancellation = new CancellationTokenSource();
		var action = () => AndroidEmulators.SelectAsync(tools, (targets, token) =>
		{
			cancellation.Cancel();
			return First(targets, token);
		}, cancellation.Token);

		await action.Should().ThrowAsync<OperationCanceledException>();
		tools.Started.Should().BeNull();
	}

	[TestMethod]
	public async Task When_CanceledDuringBoot_Then_TheHandleIsReleasedWithoutStoppingTheEmulator()
	{
		using var cancellation = new CancellationTokenSource();
		var tools = new FakeTools { Avds = "Pixel_API", Boot = "0", OnDelay = cancellation.Cancel };
		var action = () => AndroidEmulators.SelectAsync(tools, First, cancellation.Token);

		await action.Should().ThrowAsync<OperationCanceledException>();
		tools.Launched.Disposed.Should().BeTrue();
		tools.Commands.Should().NotContain(command => command.Contains("kill", StringComparison.Ordinal));
	}

	[TestMethod]
	public async Task When_AnOfflineEmulatorHasNoName_Then_ASecondInstanceIsNotLaunched()
	{
		var tools = new FakeTools { Avds = "Pixel_API", Devices = "emulator-5554 offline" };
		var action = () => AndroidEmulators.SelectAsync(tools, First, CancellationToken.None);

		await action.Should().ThrowAsync<DistributedApplicationException>().WithMessage("*offline emulator*");
		tools.Started.Should().BeNull();
	}

	[TestMethod]
	public async Task When_TheEmulatorExits_Then_TheFailureIsActionable()
	{
		var tools = new FakeTools { Avds = "Pixel_API" };
		tools.Launched.Code = 7;
		var action = () => AndroidEmulators.SelectAsync(tools, First, CancellationToken.None);

		await action.Should().ThrowAsync<DistributedApplicationException>().WithMessage("*exit code 7*Device Manager*");
		tools.Launched.Disposed.Should().BeTrue();
	}

	[TestMethod]
	public async Task When_BootNeverCompletes_Then_PollingIsBounded()
	{
		var tools = new FakeTools { Avds = "Pixel_API", Boot = "0" };
		var action = () => AndroidEmulators.SelectAsync(tools, First, CancellationToken.None);

		await action.Should().ThrowAsync<DistributedApplicationException>().WithMessage("Timed out*booting*");
		tools.Delays.Should().Be(90);
		tools.Launched.Disposed.Should().BeTrue();
	}

	[TestMethod]
	public async Task When_AdbFails_Then_DiscoveryDoesNotOfferAnArbitraryTarget()
	{
		var tools = new FakeTools { DeviceExitCode = 1 };
		var action = () => AndroidEmulators.SelectAsync(tools, (_, _) => throw new AssertFailedException("Picker must not run"), CancellationToken.None);

		await action.Should().ThrowAsync<DistributedApplicationException>().WithMessage("*list running emulators*ANDROID_HOME*");
	}

	[TestMethod]
	public void When_AvdListingFails_Then_ItReportsToolingGuidance()
	{
		var action = () => AndroidEmulators.ParseAvds(new(null, ""));

		action.Should().Throw<DistributedApplicationException>().WithMessage("*timeout*Device Manager*");
	}

	[TestMethod]
	public void When_StartingAnAvd_Then_ArgumentsArePassedWithoutShellInterpretation()
	{
		var start = AndroidEmulatorsTools.CreateStartInfo("/sdk with spaces/emulator", "AVD name;$(command)");

		start.FileName.Should().Be("/sdk with spaces/emulator");
		start.UseShellExecute.Should().BeFalse();
		start.Arguments.Should().BeEmpty();
		start.ArgumentList.Should().Equal("-avd", "AVD name;$(command)");
		start.RedirectStandardOutput.Should().BeFalse();
		start.RedirectStandardError.Should().BeFalse();
	}

	[TestMethod]
	public async Task When_AKnownAvdIsAlreadyStarting_Then_ItWaitsWithoutLaunchingAgain()
	{
		var tools = new FakeTools { Avds = "Pixel_API", Devices = "emulator-5554 offline" };
		tools.Names["emulator-5554"] = "Pixel_API";
		tools.OnDelay = () => tools.Devices = "emulator-5554 device";

		(await AndroidEmulators.SelectAsync(tools, First, CancellationToken.None)).Should().Be("emulator-5554");

		tools.Started.Should().BeNull();
		tools.Delays.Should().Be(1);
	}

	[TestMethod]
	public void When_ResolvingTools_Then_AbsoluteSdkRootsPrecedePathAndRelativeEntriesAreIgnored()
	{
		var root = Path.GetPathRoot(Environment.CurrentDirectory)!;
		var sdk = Path.Join(root, "sdk");
		var bin = Path.Join(root, "bin");
		var visited = new List<string>();
		bool Exists(string path) { visited.Add(path); return true; }

		AndroidSdk.FindTool("emulator", "emulator", ["relative", sdk], bin, Exists)
			.Should().Be(Path.Join(sdk, "emulator", "emulator"));
		visited.Should().Equal(Path.Join(sdk, "emulator", "emulator"));
		AndroidSdk.FindTool("emulator", "emulator", [], "relative" + Path.PathSeparator + bin, Exists)
			.Should().Be(Path.Join(bin, "emulator"));
	}

	[TestMethod]
	public async Task When_SelectedSerialIsReusedWhilePicking_Then_TheReplacementIsNotLaunched()
	{
		var tools = new FakeTools { Devices = "emulator-5554 device" };
		tools.Names["emulator-5554"] = "Original";
		var action = () => AndroidEmulators.SelectAsync(tools, (targets, token) =>
		{
			tools.Names["emulator-5554"] = "Replacement";
			return First(targets, token);
		}, CancellationToken.None);
		await action.Should().ThrowAsync<DistributedApplicationException>().WithMessage("*changed*");
	}

	[TestMethod]
	public async Task When_TheAvdNameIsTransientlyUnavailable_Then_TheSelectedEmulatorIsStillUsed()
	{
		var tools = new FakeTools { Devices = "emulator-5554 device" };
		tools.Names["emulator-5554"] = "Pixel_API";

		var serial = await AndroidEmulators.SelectAsync(tools, (targets, token) =>
		{
			// The console query fails once the choice is made; the serial still names the same emulator.
			tools.Names.Remove("emulator-5554");
			return First(targets, token);
		}, CancellationToken.None);

		serial.Should().Be("emulator-5554");
	}

	[TestMethod]
	public async Task When_TwoHeadsChooseTheSameStoppedAvd_Then_OnlyOneLaunchIsNeeded()
	{
		var tools = new FakeTools { Avds = "Shared" };
		var confirmed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
		var gates = new ConcurrentDictionary<string, SemaphoreSlim>();
		var first = AndroidEmulators.SelectAsync(tools, (_, _) => confirmed.Task, default, gates);
		var second = AndroidEmulators.SelectAsync(tools, First, default, gates);
		(await second).Should().Be("emulator-5560");
		confirmed.SetResult("avd:Shared");
		(await first).Should().Be("emulator-5560");
		tools.LaunchCount.Should().Be(1);
	}

	private static Task<string> First(IReadOnlyList<KeyValuePair<string, string>> targets, CancellationToken _) => Task.FromResult(targets[0].Key);

	private sealed class FakeTools : AndroidEmulatorsTools
	{
		internal string Devices = "";
		internal string Avds = "";
		internal string Boot = "1";
		internal int DeviceExitCode;
		internal bool SupportsLaunch = true;
		internal string? Started;
		internal int LaunchCount;
		internal int Delays;
		internal Action? OnDelay;
		internal Dictionary<string, string> Names { get; } = [];
		internal List<string> Commands { get; } = [];
		internal FakeLaunch Launched { get; } = new();
		internal override bool CanLaunch => SupportsLaunch;

		internal override Task<Result> RunAsync(bool emulator, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
		{
			cancellationToken.ThrowIfCancellationRequested();
			Commands.Add(string.Join('|', arguments));
			return Task.FromResult(arguments[0] switch
			{
				"devices" => new Result(DeviceExitCode, Devices),
				"-list-avds" => new Result(0, Avds),
				_ when arguments[2] == "emu" => Names.TryGetValue(arguments[1], out var name) ? new Result(0, name + "\nOK\n") : new Result(1, ""),
				_ => new Result(0, Boot),
			});
		}

		internal override Launch Start(string avd)
		{
			Started = avd;
			LaunchCount++;
			Devices = "emulator-5560 device";
			Names["emulator-5560"] = avd;
			return Launched;
		}

		internal override Task DelayAsync(CancellationToken cancellationToken)
		{
			Delays++;
			OnDelay?.Invoke();
			cancellationToken.ThrowIfCancellationRequested();
			return Task.CompletedTask;
		}
	}

	private sealed class FakeLaunch : AndroidEmulatorsTools.Launch
	{
		internal int? Code;
		internal bool Disposed;
		internal override int? ExitCode => Code;
		public override void Dispose() => Disposed = true;
	}
}
