using System.Net;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Uno.Extensions.Aspire.Tests;

[TestClass]
public class Given_DevServerTelemetryHandler
{
	private readonly FakeDevServer _devServer = new();

	private HttpMessageInvoker CreateInvoker() =>
		new(new DevServerTelemetryHandler(new DevServerTelemetryQueue("relay", _devServer.SendAsync, TimeSpan.FromMilliseconds(10))));

	[TestMethod]
	public async Task When_AnExportIsPosted_Then_ItIsSentWithTheRelayIdAndSignal()
	{
		using var invoker = CreateInvoker();
		using var request = new HttpRequestMessage(HttpMethod.Post, "http://uno-devserver.invalid/v1/logs") { Content = new ByteArrayContent([1, 2, 3]) };

		using var response = await invoker.SendAsync(request, CancellationToken.None);

		response.StatusCode.Should().Be(HttpStatusCode.OK);
		(await _devServer.WaitForFramesAsync(1)).Should().ContainSingle().Which.Should().BeEquivalentTo(("relay", "logs", new byte[] { 1, 2, 3 }));
	}

	// On WebAssembly and Android the exporter blocks on the task: on WebAssembly's single thread a pending one fails every export.
	[TestMethod]
	public void When_TheDevServerDoesNotAnswer_Then_TheAsyncExportCompletesAtOnce()
	{
		_devServer.Answer = new TaskCompletionSource<bool>().Task;
		using var invoker = CreateInvoker();
		using var request = new HttpRequestMessage(HttpMethod.Post, "http://uno-devserver.invalid/v1/logs") { Content = new ByteArrayContent([1]) };

		var response = invoker.SendAsync(request, CancellationToken.None);

		response.IsCompletedSuccessfully.Should().BeTrue();
		response.Result.StatusCode.Should().Be(HttpStatusCode.OK);
	}

	[TestMethod]
	public async Task When_AnExportIsPostedSynchronously_Then_ItIsSentWithoutWaitingForTheDevServer()
	{
		_devServer.Answer = new TaskCompletionSource<bool>().Task;
		using var invoker = CreateInvoker();
		using var request = new HttpRequestMessage(HttpMethod.Post, "http://uno-devserver.invalid/v1/traces") { Content = new ByteArrayContent([4]) };

		using var response = invoker.Send(request, CancellationToken.None);

		response.StatusCode.Should().Be(HttpStatusCode.OK);
		(await _devServer.WaitForFramesAsync(1)).Should().ContainSingle().Which.Signal.Should().Be("traces");
	}
}
