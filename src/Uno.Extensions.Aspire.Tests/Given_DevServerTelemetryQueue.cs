using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Uno.Extensions.Aspire.Tests;

[TestClass]
public class Given_DevServerTelemetryQueue
{
	private readonly FakeDevServer _devServer = new();

	private DevServerTelemetryQueue CreateQueue() => new("relay", _devServer.SendAsync, TimeSpan.FromMilliseconds(10));

	[TestMethod]
	public async Task When_TheDevServerIsNotConnectedYet_Then_TheExportsWaitAndGoInOrder()
	{
		_devServer.DisconnectedSends = 3;
		var queue = CreateQueue();

		queue.Enqueue("logs", [1]);
		queue.Enqueue("traces", [2]);

		var frames = await _devServer.WaitForFramesAsync(2);
		frames.Select(frame => frame.Payload[0]).Should().Equal(1, 2);
	}

	[TestMethod]
	public async Task When_ASendFails_Then_ItsExportIsDroppedAndTheNextOneGoes()
	{
		_devServer.Answer = Task.FromException<bool>(new InvalidOperationException("The send broke."));
		var queue = CreateQueue();
		queue.Enqueue("logs", [1]);
		await _devServer.WaitForFramesAsync(1);

		_devServer.Answer = Task.FromResult(true);
		queue.Enqueue("logs", [2]);

		var frames = await _devServer.WaitForFramesAsync(2);
		frames.Select(frame => frame.Payload[0]).Should().Equal(1, 2);
	}

	[TestMethod]
	public async Task When_ExportsOfOneSignalWait_Then_TheyGoAsOneFrame()
	{
		var release = new TaskCompletionSource<bool>();
		_devServer.Answer = release.Task;
		var queue = CreateQueue();
		queue.Enqueue("logs", [1]);
		await _devServer.WaitForFramesAsync(1);

		queue.Enqueue("logs", [2]);
		queue.Enqueue("logs", [3]);
		queue.Enqueue("metrics", [4]);
		release.SetResult(true);

		var frames = await _devServer.WaitForFramesAsync(3);
		frames.Select(frame => (frame.Signal, frame.Payload)).Should().BeEquivalentTo(
			new[] { ("logs", new byte[] { 1 }), ("logs", new byte[] { 2, 3 }), ("metrics", new byte[] { 4 }) },
			options => options.WithStrictOrdering());
	}

	[TestMethod]
	public async Task When_MoreWaitsThanTheQueueHolds_Then_TheOldestAreDropped()
	{
		var release = new TaskCompletionSource<bool>();
		_devServer.Answer = release.Task;
		var queue = CreateQueue();
		var exportSize = DevServerTelemetryQueue.MaxQueuedBytes / 4;
		queue.Enqueue("logs", Export(0, exportSize));
		await _devServer.WaitForFramesAsync(1);

		for (byte marker = 1; marker <= 5; marker++)
		{
			queue.Enqueue("logs", Export(marker, exportSize));
		}

		release.SetResult(true);

		var frames = await _devServer.WaitForFramesAsync(5);
		frames.Select(frame => frame.Payload[0]).Should().Equal(0, 2, 3, 4, 5);
	}

	private static byte[] Export(byte marker, int size)
	{
		var export = new byte[size];
		export[0] = marker;
		return export;
	}
}
