using System.Net;

namespace Uno.Extensions.Aspire.Tests;

/// <summary>
/// Terminal handler that holds every request until <see cref="Release"/>, as a stopped server does until the client times out.
/// </summary>
internal sealed class StalledHttpHandler : HttpMessageHandler
{
	private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
	private int _attempts;

	public int Attempts => Volatile.Read(ref _attempts);

	public void Release() => _released.TrySetResult();

	protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
	{
		Interlocked.Increment(ref _attempts);
		await _released.Task.WaitAsync(cancellationToken);
		return new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request };
	}
}
