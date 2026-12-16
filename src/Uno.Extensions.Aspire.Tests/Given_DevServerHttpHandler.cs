using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Uno.Extensions.Aspire.Tests;

/// <summary>
/// The app's handler for calls to a placeholder address of the Aspire AppHost, with a stand-in for the dev server connection.
/// </summary>
[TestClass]
public class Given_DevServerHttpHandler
{
	private const string RelayId = "0123456789abcdef0123456789abcdef";
	private const string Placeholder = "https://api-https-0.uno-relay.invalid";

	private readonly FakeRelayConnection _devServer = new();
	private readonly StubHttpHandler _network = new(HttpStatusCode.OK);

	private HttpMessageInvoker CreateInvoker(TimeSpan? connectionWait = null) =>
		new(new DevServerHttpHandler(_devServer.Client, RelayId, connectionWait ?? TimeSpan.FromSeconds(10), TimeSpan.FromMilliseconds(5))
		{
			InnerHandler = _network,
		});

	[TestMethod]
	public async Task When_ARequestGoesToAPlaceholder_Then_ItIsSentOverTheDevServerAndAnswered()
	{
		_devServer.Answer = _ => FakeRelayConnection.Ok(201, """{"id":7}""", new()
		{
			["Content-Type"] = ["application/json; charset=utf-8"],
			["Set-Cookie"] = ["a=1", "b=2"],
			["Location"] = [Placeholder + "/items/7"],
		});
		using var invoker = CreateInvoker();
		using var request = new HttpRequestMessage(HttpMethod.Post, Placeholder + "/items?page=2")
		{
			Content = new StringContent("""{"name":"x"}""", Encoding.UTF8, "application/json"),
			Headers = { Authorization = new AuthenticationHeaderValue("Bearer", "token") },
		};

		using var response = await invoker.SendAsync(request, CancellationToken.None);

		_network.Attempts.Should().Be(0, "a relayed request opens no connection of its own");
		var sent = _devServer.Requests.Should().ContainSingle().Subject;
		sent.RelayId.Should().Be(RelayId);
		sent.Method.Should().Be("POST");
		sent.Url.Should().Be(Placeholder + "/items?page=2");
		sent.Headers["Authorization"].Should().Equal("Bearer token");
		sent.Headers["Content-Type"].Should().Equal("application/json; charset=utf-8");
		Encoding.UTF8.GetString(sent.Body!).Should().Be("""{"name":"x"}""");
		response.StatusCode.Should().Be(HttpStatusCode.Created);
		response.RequestMessage.Should().BeSameAs(request);
		response.Headers.Location.Should().Be(new Uri(Placeholder + "/items/7"));
		response.Headers.GetValues("Set-Cookie").Should().Equal("a=1", "b=2");
		response.Content.Headers.ContentType!.MediaType.Should().Be("application/json");
		(await response.Content.ReadAsStringAsync()).Should().Be("""{"id":7}""");
	}

	[TestMethod]
	public async Task When_ARequestGoesElsewhere_Then_ItReachesTheNetworkUntouched()
	{
		using var invoker = CreateInvoker();
		using var request = new HttpRequestMessage(HttpMethod.Get, "https://example.com/items");

		using var response = await invoker.SendAsync(request, CancellationToken.None);

		_network.RequestUris.Should().Equal(new Uri("https://example.com/items"));
		_devServer.Requests.Should().BeEmpty();
	}

	[TestMethod]
	public async Task When_TheDevServerCannotReachTheService_Then_TheRequestFailsWithItsReason()
	{
		_devServer.Answer = _ => FakeRelayConnection.Failed("Connection refused (localhost:7123)");
		using var invoker = CreateInvoker();
		using var request = new HttpRequestMessage(HttpMethod.Get, Placeholder + "/items");

		var sending = () => invoker.SendAsync(request, CancellationToken.None);

		(await sending.Should().ThrowAsync<HttpRequestException>())
			.WithMessage("*api-https-0.uno-relay.invalid*Connection refused*");
	}

	// Under the resilience handler's attempt timeout: the failure says what is missing, instead of a timeout.
	[TestMethod]
	public async Task When_TheDevServerIsNotConnected_Then_TheRequestFailsNamingIt()
	{
		_devServer.DisconnectedSends = int.MaxValue;
		using var invoker = CreateInvoker(connectionWait: TimeSpan.FromMilliseconds(50));
		using var request = new HttpRequestMessage(HttpMethod.Get, Placeholder + "/items");

		var sending = () => invoker.SendAsync(request, CancellationToken.None);

		(await sending.Should().ThrowAsync<HttpRequestException>()).WithMessage("*dev server*is not connected*");
		_network.Attempts.Should().Be(0);
	}

	[TestMethod]
	public async Task When_TheDevServerConnectsWhileTheRequestWaits_Then_ItIsSent()
	{
		_devServer.DisconnectedSends = 3;
		using var invoker = CreateInvoker();
		using var request = new HttpRequestMessage(HttpMethod.Get, Placeholder + "/items");

		using var response = await invoker.SendAsync(request, CancellationToken.None);

		response.StatusCode.Should().Be(HttpStatusCode.OK);
		_devServer.Requests.Should().ContainSingle();
	}

	// A connection that closes during a send that sent nothing must not fail the attempt that follows on the next connection:
	// the service would run a request the app believes failed.
	[TestMethod]
	public async Task When_TheConnectionClosesDuringASendThatSentNothing_Then_TheNextAttemptIsAnswered()
	{
		_devServer.DisconnectedSends = 2;
		_devServer.DuringADisconnectedSend = _devServer.Client.Disconnected;
		_devServer.Answer = _ => FakeRelayConnection.Ok(201);
		using var invoker = CreateInvoker();
		using var request = new HttpRequestMessage(HttpMethod.Post, Placeholder + "/items") { Content = new StringContent("x") };

		using var response = await invoker.SendAsync(request, CancellationToken.None);

		response.StatusCode.Should().Be(HttpStatusCode.Created);
		_devServer.Requests.Should().ContainSingle();
	}

	// The send that finds the connection closed makes the client reconnect, and the client says so before it connects: that
	// notice is about the connection before, not the one the request goes out on. See unoplatform/uno.extensions#3348.
	[TestMethod]
	public async Task When_TheClientReconnectsDuringTheSend_Then_TheRequestIsAnswered()
	{
		_devServer.DuringASend = _devServer.Client.Disconnected;
		_devServer.Answer = _ => FakeRelayConnection.Ok(201);
		using var invoker = CreateInvoker();
		using var request = new HttpRequestMessage(HttpMethod.Post, Placeholder + "/items") { Content = new StringContent("x") };

		using var response = await invoker.SendAsync(request, CancellationToken.None);

		response.StatusCode.Should().Be(HttpStatusCode.Created);
		_devServer.Requests.Should().ContainSingle();
	}

	[TestMethod]
	public async Task When_TheClientReconnectsDuringTheSend_Then_AnAnswerThatComesLaterIsTaken()
	{
		_devServer.DuringASend = _devServer.Client.Disconnected;
		_devServer.Answer = null;
		using var invoker = CreateInvoker();
		using var request = new HttpRequestMessage(HttpMethod.Post, Placeholder + "/items") { Content = new StringContent("x") };

		var sending = invoker.SendAsync(request, CancellationToken.None);
		var sent = await _devServer.WaitForRequestAsync();
		_devServer.Respond(sent.RequestId, FakeRelayConnection.Ok(201));

		using var response = await sending;
		response.StatusCode.Should().Be(HttpStatusCode.Created);
	}

	[TestMethod]
	public async Task When_TheClientReconnectsDuringTheSend_Then_TheRequestsSentBeforeFail()
	{
		_devServer.Answer = null;
		using var invoker = CreateInvoker();
		using var before = new HttpRequestMessage(HttpMethod.Post, Placeholder + "/before") { Content = new StringContent("x") };
		var sentBefore = invoker.SendAsync(before, CancellationToken.None);
		await _devServer.WaitForRequestAsync();
		_devServer.DuringASend = _devServer.Client.Disconnected;
		_devServer.Answer = _ => FakeRelayConnection.Ok(201);
		using var request = new HttpRequestMessage(HttpMethod.Post, Placeholder + "/items") { Content = new StringContent("x") };

		using var response = await invoker.SendAsync(request, CancellationToken.None);

		response.StatusCode.Should().Be(HttpStatusCode.Created);
		var waiting = () => sentBefore;
		(await waiting.Should().ThrowAsync<HttpRequestException>()).WithMessage("*connection*closed*");
	}

	// A continuation of the send queued behind a busy UI thread would delay the point from which a disconnect fails the request.
	[TestMethod]
	public async Task When_TheCallerHasASynchronizationContext_Then_TheSendDoesNotRunOnIt()
	{
		var callersContext = new SynchronizationContext();
		SynchronizationContext? duringTheSend = callersContext;
		_devServer.DuringASend = () => duringTheSend = SynchronizationContext.Current;
		using var invoker = CreateInvoker();
		using var request = new HttpRequestMessage(HttpMethod.Get, Placeholder);
		var before = SynchronizationContext.Current;
		SynchronizationContext.SetSynchronizationContext(callersContext);
		Task<HttpResponseMessage> sending;
		try
		{
			sending = invoker.SendAsync(request, CancellationToken.None);
			SynchronizationContext.Current.Should().BeSameAs(callersContext);
		}
		finally
		{
			SynchronizationContext.SetSynchronizationContext(before);
		}

		using var response = await sending;
		duringTheSend.Should().BeNull();
	}

	// The price of the rule above: a connection really lost during the send is not seen, and the request ends on a timeout.
	[TestMethod]
	public async Task When_TheConnectionIsLostDuringTheSend_Then_TheRequestEndsOnTheDeadline()
	{
		DevServerHttpRelayClient? relay = null;
		relay = new DevServerHttpRelayClient(
			(_, _, _, _, _, _) =>
			{
				relay!.Disconnected();
				return Task.FromResult(true);
			},
			_ => Task.CompletedTask,
			requestTimeout: TimeSpan.FromMilliseconds(50));
		using var invoker = new HttpMessageInvoker(new DevServerHttpHandler(relay, RelayId, TimeSpan.FromSeconds(1), TimeSpan.Zero) { InnerHandler = _network });
		using var request = new HttpRequestMessage(HttpMethod.Get, Placeholder);

		var sending = () => invoker.SendAsync(request, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

		(await sending.Should().ThrowAsync<HttpRequestException>()).WithMessage("*Timed out*dev server HTTP relay*");
	}

	[TestMethod]
	public async Task When_TheRequestIsCancelled_Then_TheDevServerIsTold()
	{
		_devServer.Answer = null;
		using var invoker = CreateInvoker();
		using var request = new HttpRequestMessage(HttpMethod.Get, Placeholder + "/items");
		using var cancellation = new CancellationTokenSource();

		var sending = invoker.SendAsync(request, cancellation.Token);
		var sent = await _devServer.WaitForRequestAsync();
		cancellation.Cancel();

		await FluentActions.Awaiting(() => sending).Should().ThrowAsync<OperationCanceledException>();
		await _devServer.WaitForCancellationAsync();
		_devServer.Cancelled.Should().Equal(sent.RequestId);
	}

	[TestMethod]
	public async Task When_TheSendIsStalled_Then_TheCallerCancelsBeforeTheTransportReleases()
	{
		var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		var abandoned = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
		string? sentId = null;
		var relay = new DevServerHttpRelayClient((_, id, _, _, _, _) =>
		{
			sentId = id;
			entered.TrySetResult();
			return release.Task;
		}, id =>
		{
			abandoned.TrySetResult(id);
			return Task.CompletedTask;
		});
		using var invoker = new HttpMessageInvoker(new DevServerHttpHandler(relay, RelayId, TimeSpan.FromSeconds(1), TimeSpan.Zero) { InnerHandler = _network });
		using var request = new HttpRequestMessage(HttpMethod.Get, Placeholder);
		using var cancellation = new CancellationTokenSource();
		var sending = invoker.SendAsync(request, cancellation.Token);
		try
		{
			await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
			cancellation.Cancel();

			await FluentActions.Awaiting(() => sending.WaitAsync(TimeSpan.FromSeconds(2))).Should().ThrowAsync<OperationCanceledException>();
			abandoned.Task.IsCompleted.Should().BeFalse("the cancel frame cannot overtake the request write");
		}
		finally
		{
			release.TrySetResult(true);
		}

		(await abandoned.Task.WaitAsync(TimeSpan.FromSeconds(5))).Should().Be(sentId);
	}

	[TestMethod]
	public async Task When_NoAnswerArrives_Then_TheRelayHasItsOwnDeadline()
	{
		var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var relay = new DevServerHttpRelayClient((_, _, _, _, _, _) => Task.FromResult(true), _ =>
		{
			cancelled.TrySetResult();
			return Task.CompletedTask;
		}, requestTimeout: TimeSpan.FromMilliseconds(50));
		using var invoker = new HttpMessageInvoker(new DevServerHttpHandler(relay, RelayId, TimeSpan.FromSeconds(1), TimeSpan.Zero) { InnerHandler = _network });
		using var request = new HttpRequestMessage(HttpMethod.Get, Placeholder);

		var sending = () => invoker.SendAsync(request, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

		(await sending.Should().ThrowAsync<HttpRequestException>()).WithMessage("*Timed out*dev server HTTP relay*");
		await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
	}

	[TestMethod]
	public async Task When_TheConnectionClosesBeforeTheAnswer_Then_TheRequestFails()
	{
		_devServer.Answer = null;
		using var invoker = CreateInvoker();
		using var request = new HttpRequestMessage(HttpMethod.Get, Placeholder + "/items");

		var sending = invoker.SendAsync(request, CancellationToken.None);
		await _devServer.WaitForRequestAsync();
		_devServer.Client.Disconnected();

		(await FluentActions.Awaiting(() => sending).Should().ThrowAsync<HttpRequestException>()).WithMessage("*connection*closed before its answer arrived*");
	}

	// The answer of one request must never complete another, and the connection takes one frame at a time.
	[TestMethod]
	public async Task When_RequestsOverlap_Then_EachGetsItsOwnAnswerAndTheyAreSentOneAtATime()
	{
		_devServer.SendDuration = TimeSpan.FromMilliseconds(5);
		_devServer.Answer = sent => FakeRelayConnection.Ok(body: new Uri(sent.Url).AbsolutePath);
		using var invoker = CreateInvoker();

		var bodies = await Task.WhenAll(Enumerable.Range(0, 20).Select(async index =>
		{
			using var request = new HttpRequestMessage(HttpMethod.Get, $"{Placeholder}/items/{index}");
			using var response = await invoker.SendAsync(request, CancellationToken.None);
			return (Expected: $"/items/{index}", Actual: await response.Content.ReadAsStringAsync());
		}));

		bodies.Should().OnlyContain(body => body.Expected == body.Actual);
		_devServer.SendsOverlapped.Should().BeFalse();
	}

	[TestMethod]
	public async Task When_AnAnswerIsForNoRequestOrIsNotOne_Then_ItIsIgnored()
	{
		_devServer.Answer = sent =>
		{
			_devServer.Client.Receive("not json");
			_devServer.Client.Receive("null");
			_devServer.Respond("ffffffffffffffffffffffffffffffff", FakeRelayConnection.Ok(500));
			return FakeRelayConnection.Ok(204);
		};
		using var invoker = CreateInvoker();
		using var request = new HttpRequestMessage(HttpMethod.Get, Placeholder + "/items");

		using var response = await invoker.SendAsync(request, CancellationToken.None);

		response.StatusCode.Should().Be(HttpStatusCode.NoContent);
	}

	[TestMethod]
	public void When_ARequestToAPlaceholderIsSynchronous_Then_ItSaysTheRelayIsAsynchronous()
	{
		using var invoker = CreateInvoker();
		using var request = new HttpRequestMessage(HttpMethod.Get, Placeholder + "/items");

		var sending = () => invoker.Send(request, CancellationToken.None);

		sending.Should().Throw<NotSupportedException>().WithMessage("*asynchronous*");
		_devServer.Requests.Should().BeEmpty();
	}

	[TestMethod]
	public async Task When_TheBodyIsLargerThanTheRelayCarries_Then_ItIsNotSent()
	{
		using var invoker = CreateInvoker();
		using var request = new HttpRequestMessage(HttpMethod.Put, Placeholder + "/upload")
		{
			Content = new ByteArrayContent(new byte[DevServerHttpHandler.MaxBodyBytes + 1]),
		};

		var sending = () => invoker.SendAsync(request, CancellationToken.None);

		(await sending.Should().ThrowAsync<HttpRequestException>()).WithMessage("*16 MB*");
		_devServer.Requests.Should().BeEmpty();
	}

	[TestMethod]
	public async Task When_TheBodyLengthIsUnknown_Then_BufferingStopsBeforeReadingTheWholeBody()
	{
		using var invoker = CreateInvoker();
		var body = new RepeatedContent();
		using var request = new HttpRequestMessage(HttpMethod.Put, Placeholder + "/upload") { Content = body };

		var sending = () => invoker.SendAsync(request, CancellationToken.None);

		(await sending.Should().ThrowAsync<HttpRequestException>()).WithMessage("*16 MB*");
		body.BytesWritten.Should().Be(DevServerHttpHandler.MaxBodyBytes);
		_devServer.Requests.Should().BeEmpty();
	}

	private sealed class RepeatedContent : HttpContent
	{
		internal int BytesWritten { get; private set; }

		protected override bool TryComputeLength(out long length)
		{
			length = 0;
			return false;
		}

		protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
			SerializeToStreamAsync(stream, context, CancellationToken.None);

		protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
		{
			var chunk = new byte[64 * 1024];
			while (BytesWritten <= DevServerHttpHandler.MaxBodyBytes + chunk.Length)
			{
				await stream.WriteAsync(chunk, cancellationToken);
				BytesWritten += chunk.Length;
			}
		}
	}

	// The primary handler, which a relayed request never reaches, is what starts the client span and passes the trace on.
	[TestMethod]
	public async Task When_ARequestIsRelayed_Then_ItHasAClientSpanAndCarriesTheTraceContext()
	{
		var spans = new List<Activity>();
		using var listener = new ActivityListener
		{
			ShouldListenTo = source => source.Name == DevServerHttpHandler.ActivitySourceName,
			Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
			ActivityStopped = spans.Add,
		};
		ActivitySource.AddActivityListener(listener);
		_devServer.Answer = _ => FakeRelayConnection.Ok(404);
		using var invoker = CreateInvoker();
		using var request = new HttpRequestMessage(HttpMethod.Get, Placeholder + "/items?code=secret");

		using var response = await invoker.SendAsync(request, CancellationToken.None);

		var span = spans.Should().ContainSingle().Subject;
		span.Kind.Should().Be(ActivityKind.Client);
		span.DisplayName.Should().Be("GET");
		span.GetTagItem("server.address").Should().Be("api-https-0.uno-relay.invalid");
		span.GetTagItem("url.full").Should().Be(Placeholder + "/items", "a query string may carry a credential");
		span.GetTagItem("http.response.status_code").Should().Be(404);
		span.Status.Should().Be(ActivityStatusCode.Error);
		_devServer.Requests.Should().ContainSingle().Which.Headers["traceparent"].Should().ContainSingle().Which.Should().Contain(span.TraceId.ToString());
	}
}
