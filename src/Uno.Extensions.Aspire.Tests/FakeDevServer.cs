namespace Uno.Extensions.Aspire.Tests;

/// <summary>
/// Stands in for the dev server connection the telemetry bridge registers: records each frame and answers as told.
/// </summary>
internal sealed class FakeDevServer
{
	private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

	private readonly List<(string RelayId, string Signal, byte[] Payload)> _frames = [];
	private readonly SemaphoreSlim _received = new(0);
	private int _seen;

	/// <summary>What the next sends return; <c>false</c> means not connected.</summary>
	internal Task<bool> Answer { get; set; } = Task.FromResult(true);

	/// <summary>How many of the next sends answer <c>false</c> before <see cref="Answer"/> applies.</summary>
	internal int DisconnectedSends { get; set; }

	internal Task<bool> SendAsync(string relayId, string signal, byte[] payload)
	{
		lock (_frames)
		{
			if (DisconnectedSends > 0)
			{
				DisconnectedSends--;
				return Task.FromResult(false);
			}

			_frames.Add((relayId, signal, payload));
		}

		_received.Release();
		return Answer;
	}

	/// <summary>The frames once <paramref name="count"/> arrived in all.</summary>
	internal async Task<IReadOnlyList<(string RelayId, string Signal, byte[] Payload)>> WaitForFramesAsync(int count)
	{
		for (; _seen < count; _seen++)
		{
			if (!await _received.WaitAsync(Timeout))
			{
				throw new TimeoutException($"{_seen} of {count} frames arrived.");
			}
		}

		lock (_frames)
		{
			return [.. _frames];
		}
	}
}
