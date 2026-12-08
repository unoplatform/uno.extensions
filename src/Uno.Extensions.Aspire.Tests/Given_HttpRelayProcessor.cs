using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Uno.Extensions.Aspire.DevServer;
using Uno.UI.RemoteControl;
using Uno.UI.RemoteControl.HotReload.Messages;

namespace Uno.Extensions.Aspire.Tests;

/// <summary>
/// The dev server add-in's handling of the frames an app sends for its requests, as the dev server client serializes them:
/// property names as declared, the body in base64.
/// </summary>
[TestClass]
public class Given_HttpRelayProcessor
{
	private const string RequestId = "0123456789abcdef0123456789abcdef";
	private static readonly TimeSpan Wait = TimeSpan.FromSeconds(10);

	private readonly ServiceRelayFileFixture _file = new();
	private readonly RecordingLogger<Given_HttpRelayProcessor> _logger = new();
	private readonly FakeService _service = new();
	private readonly List<HttpRelayResponse> _answers = [];
	private readonly SemaphoreSlim _answered = new(0);

	[TestCleanup]
	public void DeleteFile() => _file.Dispose();

	private HttpRelayProcessor CreateProcessor(Func<IMessage, Task>? answer = null) =>
		new(answer ?? Record, _logger, _service);

	private Task Record(IMessage message)
	{
		lock (_answers)
		{
			_answers.Add((HttpRelayResponse)message);
		}

		_answered.Release();
		return Task.CompletedTask;
	}

	private async Task<IReadOnlyList<HttpRelayResponse>> WaitForAnswersAsync(int count)
	{
		for (var seen = 0; seen < count; seen++)
		{
			(await _answered.WaitAsync(Wait)).Should().BeTrue($"answer {seen + 1} of {count} should arrive");
		}

		lock (_answers)
		{
			return [.. _answers];
		}
	}

	private string RequestFrame(string requestId = RequestId, string? relayId = null, string url = "https://api-https-0.uno-relay.invalid/items") =>
		$$"""{"Scope":"UnoAspireHttp","Name":"HttpRelayRequest","RelayId":"{{relayId ?? _file.RelayId}}","RequestId":"{{requestId}}","Method":"POST","Url":"{{url}}","Headers":{"Accept":["application/json"],"Content-Type":["text/plain"]},"Body":"AQID"}""";

	private static Frame Frame(string name, string content) => new(1, HttpRelayRequest.FrameScope, name, content);

	[TestMethod]
	public async Task When_TheBridgeSendsARequest_Then_ItIsForwardedAndAnsweredWithItsId()
	{
		_file.Write(("https://api-https-0.uno-relay.invalid", "https://localhost:7123"));
		_service.Answer = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Accepted) { Content = new StringContent("done") });
		using var processor = CreateProcessor();

		var request = new HttpRelayRequest(_file.RelayId, RequestId, "POST", "https://api-https-0.uno-relay.invalid/items",
			new Dictionary<string, string[]> { ["Accept"] = ["application/json"], ["Content-Type"] = ["text/plain"] }, [1, 2, 3]);
		await processor.ProcessFrame(global::Uno.UI.RemoteControl.HotReload.Messages.Frame.Create<IMessage>(1, request.Scope, request.Name, request));

		var answer = (await WaitForAnswersAsync(1)).Should().ContainSingle().Subject;
		answer.Should().BeEquivalentTo(new { RequestId, Status = 202, Scope = "UnoAspireHttp", Name = "HttpRelayResponse" });
		Encoding.UTF8.GetString(answer.Body!).Should().Be("done");
		var received = _service.Requests.Should().ContainSingle().Subject;
		received.Address.Should().Be(new Uri("https://localhost:7123/items"));
		received.Headers.Should().Contain("Accept", "application/json").And.Contain("Content-Type", "text/plain");
		received.Body.Should().Be("\u0001\u0002\u0003");
	}

	// The dev server awaits each frame before it reads the connection's next one, Hot Reload ones included.
	[TestMethod]
	public void When_TheServiceIsSlow_Then_TheFrameIsHandledWithoutWaitingForIt()
	{
		_file.Write(("https://api-https-0.uno-relay.invalid", "https://localhost:7123"));
		_service.Answer = (_, _) => new TaskCompletionSource<HttpResponseMessage>().Task;
		using var processor = CreateProcessor();

		var handled = processor.ProcessFrame(Frame(HttpRelayRequest.FrameName, RequestFrame()));

		handled.IsCompletedSuccessfully.Should().BeTrue();
	}

	[TestMethod]
	public async Task When_TheRelayIdIsAPath_Then_NoFileIsReadAndTheAppIsToldWhy()
	{
		using var processor = CreateProcessor();

		await processor.ProcessFrame(Frame(HttpRelayRequest.FrameName, RequestFrame(relayId: "../../secrets")));

		var answer = (await WaitForAnswersAsync(1)).Should().ContainSingle().Subject;
		answer.Status.Should().Be(0);
		answer.Error.Should().Contain("no valid relay id");
		_service.Requests.Should().BeEmpty();
	}

	[TestMethod]
	[DataRow("ftp://api-https-0.uno-relay.invalid/", DisplayName = "Not HTTP")]
	[DataRow("/items", DisplayName = "No host")]
	public async Task When_TheAddressIsNotAnHttpOne_Then_NothingIsSent(string url)
	{
		_file.Write(("https://api-https-0.uno-relay.invalid", "https://localhost:7123"));
		using var processor = CreateProcessor();

		await processor.ProcessFrame(Frame(HttpRelayRequest.FrameName, RequestFrame(url: url)));

		(await WaitForAnswersAsync(1)).Should().ContainSingle().Which.Error.Should().NotBeNull();
		_service.Requests.Should().BeEmpty();
	}

	[TestMethod]
	[DataRow("""{"RelayId":"0123456789abcdef0123456789abcdef","Method":"GET","Url":"https://api-https-0.uno-relay.invalid/"}""", DisplayName = "No request id")]
	[DataRow("""{"RequestId":"not-an-id","RelayId":"0123456789abcdef0123456789abcdef","Method":"GET","Url":"https://api-https-0.uno-relay.invalid/"}""", DisplayName = "A request id that is not one")]
	[DataRow("""{"RequestId":""", DisplayName = "Not JSON")]
	[DataRow("null", DisplayName = "Nothing")]
	public async Task When_TheRequestCannotBeAnswered_Then_ItIsDropped(string content)
	{
		using var processor = CreateProcessor();

		await processor.ProcessFrame(Frame(HttpRelayRequest.FrameName, content));

		(await _answered.WaitAsync(TimeSpan.FromMilliseconds(100))).Should().BeFalse();
		_service.Requests.Should().BeEmpty();
	}

	[TestMethod]
	public async Task When_TheAppCancels_Then_TheRequestIsNotAnswered()
	{
		_file.Write(("https://api-https-0.uno-relay.invalid", "https://localhost:7123"));
		var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var abandoned = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		_service.Answer = async (_, cancellationToken) =>
		{
			try
			{
				reached.TrySetResult();
				await Task.Delay(Timeout.Infinite, cancellationToken);
			}
			finally
			{
				abandoned.SetResult();
			}

			return new HttpResponseMessage(HttpStatusCode.OK);
		};
		using var processor = CreateProcessor();
		await processor.ProcessFrame(Frame(HttpRelayRequest.FrameName, RequestFrame()));

		await reached.Task.WaitAsync(Wait);
		await processor.ProcessFrame(Frame(HttpRelayCancel.FrameName, $$"""{"Scope":"UnoAspireHttp","Name":"HttpRelayCancel","RequestId":"{{RequestId}}"}"""));

		await abandoned.Task.WaitAsync(Wait);
		(await _answered.WaitAsync(TimeSpan.FromMilliseconds(100))).Should().BeFalse();
	}

	// The connection takes one frame at a time: answers of requests that end together must not overlap on it.
	[TestMethod]
	public async Task When_RequestsEndTogether_Then_TheirAnswersAreSentOneAtATime()
	{
		_file.Write(("https://api-https-0.uno-relay.invalid", "https://localhost:7123"));
		var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		_service.Answer = async (_, _) =>
		{
			await release.Task;
			return new HttpResponseMessage(HttpStatusCode.OK);
		};
		var sending = 0;
		var overlapped = false;
		using var processor = CreateProcessor(async message =>
		{
			overlapped |= Interlocked.Increment(ref sending) > 1;
			await Task.Delay(20);
			Interlocked.Decrement(ref sending);
			await Record(message);
		});
		var ids = Enumerable.Range(0, 8).Select(_ => Guid.NewGuid().ToString("N")).ToList();
		foreach (var id in ids)
		{
			await processor.ProcessFrame(Frame(HttpRelayRequest.FrameName, RequestFrame(id)));
		}

		release.SetResult(true);

		(await WaitForAnswersAsync(ids.Count)).Select(answer => answer.RequestId).Should().BeEquivalentTo(ids);
		overlapped.Should().BeFalse();
	}

	[TestMethod]
	public async Task When_ForwardingFailsUnexpectedly_Then_TheAppGetsASanitizedError()
	{
		_file.Write(("https://api-https-0.uno-relay.invalid", "https://localhost:7123"));
		_service.Answer = (_, _) => throw new InvalidOperationException("Private service details");
		using var processor = CreateProcessor();

		await processor.ProcessFrame(Frame(HttpRelayRequest.FrameName, RequestFrame()));

		var answer = (await WaitForAnswersAsync(1)).Should().ContainSingle().Subject;
		answer.Error.Should().Be("The dev server failed to relay the request.");
		_logger.Messages.Should().NotBeEmpty().And.NotContain(message => message.Contains("Private service details"));
	}

	[TestMethod]
	public async Task When_TheConnectionClosedMeanwhile_Then_TheAnswerIsDroppedQuietly()
	{
		_file.Write(("https://api-https-0.uno-relay.invalid", "https://localhost:7123"));
		var tried = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		using var processor = CreateProcessor(_ =>
		{
			tried.SetResult();
			throw new InvalidOperationException("WebSocket transport closed.");
		});

		await processor.ProcessFrame(Frame(HttpRelayRequest.FrameName, RequestFrame()));

		await tried.Task.WaitAsync(Wait);
		_logger.Warnings.Should().BeEmpty();
	}
}
