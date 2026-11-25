using System.Net;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Uno.Extensions.Aspire.Tests;

[TestClass]
public class Given_DevServerTelemetryHandler
{
	private const string LogsEndpoint = "http://uno-devserver.invalid/v1/logs";

	private readonly List<(string RelayId, string Signal, byte[] Payload)> _sent = [];

	private Func<string, string, byte[], Task<bool>> SendReturning(Task<bool> result) => (relayId, signal, payload) =>
	{
		lock (_sent)
		{
			_sent.Add((relayId, signal, payload));
		}

		return result;
	};

	[TestMethod]
	public async Task When_AnExportIsPosted_Then_ItIsSentWithTheRelayIdAndSignal()
	{
		using var client = new HttpClient(new DevServerTelemetryHandler("relay", SendReturning(Task.FromResult(true))));

		using var response = await client.PostAsync(LogsEndpoint, new ByteArrayContent([1, 2, 3]));

		response.StatusCode.Should().Be(HttpStatusCode.OK);
		_sent.Should().ContainSingle().Which.Should().BeEquivalentTo(("relay", "logs", new byte[] { 1, 2, 3 }));
	}

	[TestMethod]
	public async Task When_TheDevServerIsNotConnected_Then_TheExportFails()
	{
		using var client = new HttpClient(new DevServerTelemetryHandler("relay", SendReturning(Task.FromResult(false))));

		using var response = await client.PostAsync(LogsEndpoint, new ByteArrayContent([1]));

		response.StatusCode.Should().Be(HttpStatusCode.ServiceUnavailable);
	}

	[TestMethod]
	public void When_AnExportIsPostedSynchronously_Then_ItIsSentWithoutWaitingForTheDevServer()
	{
		var neverSent = new TaskCompletionSource<bool>();
		using var client = new HttpClient(new DevServerTelemetryHandler("relay", SendReturning(neverSent.Task)));
		using var request = new HttpRequestMessage(HttpMethod.Post, "http://uno-devserver.invalid/v1/traces") { Content = new ByteArrayContent([4]) };

		using var response = client.Send(request);

		response.StatusCode.Should().Be(HttpStatusCode.OK);
		_sent.Should().ContainSingle().Which.Signal.Should().Be("traces");
	}
}
