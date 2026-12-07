namespace Uno.Extensions;

/// <summary>
/// Holds a head's OTLP exports until the dev server connection takes them, and sends them one at a time, in order.
/// </summary>
/// <remarks>
/// The exporter never waits: on WebAssembly it exports from the logging call itself. Exports wait here while the dev server
/// is not connected yet, up to <see cref="MaxQueuedBytes"/>; past that the oldest are dropped.
/// </remarks>
/// <param name="relayId">The relay id the Aspire AppHost gave the head.</param>
/// <param name="send">See <see cref="DevServerTelemetry.Send"/>.</param>
/// <param name="retryDelay">How long to wait before first trying again while the dev server is not connected.</param>
internal sealed class DevServerTelemetryQueue(string relayId, Func<string, string, byte[], Task<bool>> send, TimeSpan retryDelay)
{
	internal const int MaxQueuedBytes = 4 * 1024 * 1024;

	// Each try while the dev server is gone makes its client log an error: wait longer each time, up to this.
	internal static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(30);

	// OTLP export requests of one signal concatenate into one request: a WebAssembly app's per-log exports go as one frame.
	internal const int MaxFrameBytes = 256 * 1024;

	private readonly Queue<(string Signal, byte[] Payload)> _queue = new();
	private int _queuedBytes;
	private bool _isSending;

	internal void Enqueue(string signal, byte[] payload)
	{
		lock (_queue)
		{
			_queue.Enqueue((signal, payload));
			_queuedBytes += payload.Length;
			while (_queuedBytes > MaxQueuedBytes && _queue.Count > 1)
			{
				_queuedBytes -= _queue.Dequeue().Payload.Length;
			}

			if (_isSending)
			{
				return;
			}

			_isSending = true;
		}

		// The sender inherits the exporter's SuppressInstrumentationScope through the ExecutionContext, so what the send logs
		// (the dev server client logs every send) is not exported again. Never start it with the flow suppressed.
		_ = Task.Run(SendAllAsync);
	}

	private async Task SendAllAsync()
	{
		try
		{
			while (TakeFrame() is { } frame)
			{
				var delay = retryDelay;
				while (!await TrySendAsync(frame.Signal, frame.Payload).ConfigureAwait(false))
				{
					await Task.Delay(delay).ConfigureAwait(false);
					delay = TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, MaxRetryDelay.Ticks));
				}
			}
		}
		catch (Exception)
		{
			// Telemetry is best effort, and logging the failure would export it again. The next export starts a new sender.
			lock (_queue)
			{
				_isSending = false;
			}
		}
	}

	// False only when the dev server is not connected: an export that fails otherwise is dropped.
	private async Task<bool> TrySendAsync(string signal, byte[] payload)
	{
		try
		{
			return await send(relayId, signal, payload).ConfigureAwait(false);
		}
		catch (Exception)
		{
			return true;
		}
	}

	// The next exports of one signal, joined up to MaxFrameBytes; null when there are none, and the sender stops.
	private (string Signal, byte[] Payload)? TakeFrame()
	{
		lock (_queue)
		{
			if (!_queue.TryDequeue(out var first))
			{
				_isSending = false;
				return null;
			}

			_queuedBytes -= first.Payload.Length;
			if (!_queue.TryPeek(out var next) || next.Signal != first.Signal)
			{
				return first;
			}

			using var frame = new MemoryStream();
			frame.Write(first.Payload);
			while (_queue.TryPeek(out next) && next.Signal == first.Signal && frame.Length + next.Payload.Length <= MaxFrameBytes)
			{
				frame.Write(_queue.Dequeue().Payload);
				_queuedBytes -= next.Payload.Length;
			}

			return (first.Signal, frame.ToArray());
		}
	}
}
