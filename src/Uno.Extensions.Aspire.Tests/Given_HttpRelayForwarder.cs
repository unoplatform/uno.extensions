using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Uno.Extensions.Aspire.DevServer;

namespace Uno.Extensions.Aspire.Tests;

/// <summary>
/// The dev server add-in's relay of an app's requests, with the file of services written where the AppHost writes it.
/// </summary>
[TestClass]
public class Given_HttpRelayForwarder
{
	private const string Placeholder = "https://api-https-0.uno-relay.invalid";
	private const string Target = "https://localhost:7123";

	private readonly ServiceRelayFileFixture _file = new();
	private readonly RecordingLogger<Given_HttpRelayForwarder> _logger = new();
	private readonly FakeService _service = new();

	[TestCleanup]
	public void DeleteFile() => _file.Dispose();

	private HttpRelayForwarder CreateForwarder(TimeSpan? timeout = null) => new(_logger, _service, timeout);

	private HttpRelayRequest Request(string method = "GET", string url = Placeholder + "/", Dictionary<string, string[]>? headers = null, byte[]? body = null) =>
		new(_file.RelayId, Guid.NewGuid().ToString("N"), method, url, headers, body);

	[TestMethod]
	public async Task When_ThePlaceholderIsListed_Then_TheRequestReachesItsService()
	{
		_file.Write((Placeholder, Target));
		_service.Answer = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Created)
		{
			Content = new StringContent("""{"id":7}""", Encoding.UTF8, "application/json"),
			Headers = { { "X-Trace", ["a", "b"] } },
		});
		using var forwarder = CreateForwarder();
		var request = Request(
			"POST",
			Placeholder + "/items?page=2",
			new() { ["Authorization"] = ["Bearer token"], ["Content-Type"] = ["application/json"] },
			Encoding.UTF8.GetBytes("""{"name":"x"}"""));

		var response = await forwarder.ForwardAsync(request);

		var received = _service.Requests.Should().ContainSingle().Subject;
		received.Method.Should().Be("POST");
		received.Address.Should().Be(new Uri("https://localhost:7123/items?page=2"));
		received.Headers["Authorization"].Should().Be("Bearer token");
		received.Headers["Content-Type"].Should().Be("application/json");
		received.Body.Should().Be("""{"name":"x"}""");
		response.Should().NotBeNull();
		response!.RequestId.Should().Be(request.RequestId);
		response.Status.Should().Be(201);
		response.Error.Should().BeNull();
		Encoding.UTF8.GetString(response.Body!).Should().Be("""{"id":7}""");
		response.Headers!["X-Trace"].Should().Equal("a", "b");
		response.Headers["Content-Type"].Should().Equal("application/json; charset=utf-8");
	}

	[TestMethod]
	public async Task When_TheServiceTransfersAResponse_Then_TheForwarderDisposesItsContent()
	{
		_file.Write((Placeholder, Target));
		var content = new DisposalRecordingContent();
		_service.Answer = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = content });
		using var forwarder = CreateForwarder();

		await forwarder.ForwardAsync(Request());

		content.WasDisposed.Should().BeTrue();
	}

	[TestMethod]
	public async Task When_ThePlaceholderIsNotListed_Then_NothingIsSentAndTheAppIsToldWhy()
	{
		_file.Write((Placeholder, Target));
		using var forwarder = CreateForwarder();

		var response = await forwarder.ForwardAsync(Request(url: "https://other.uno-relay.invalid/"));

		_service.Requests.Should().BeEmpty();
		response!.Status.Should().Be(0);
		response.Error.Should().Contain("does not list");
		_logger.Warnings.Should().ContainSingle();
	}

	// The app names a placeholder only: an address it sends is not one the AppHost listed.
	[TestMethod]
	public async Task When_TheAppNamesARealAddress_Then_NothingIsSent()
	{
		_file.Write((Placeholder, Target));
		using var forwarder = CreateForwarder();

		var response = await forwarder.ForwardAsync(Request(url: "https://localhost:7123/"));

		_service.Requests.Should().BeEmpty();
		response!.Error.Should().NotBeNull();
	}

	[TestMethod]
	public async Task When_NoAppHostRunsTheHead_Then_NothingIsSent()
	{
		using var forwarder = CreateForwarder();

		var response = await forwarder.ForwardAsync(Request());

		_service.Requests.Should().BeEmpty();
		response!.Error.Should().Contain("AppHost");
	}

	[TestMethod]
	[DataRow(false)]
	[DataRow(true)]
	public async Task When_TheRelayFileIsRemovedOrExpires_Then_APreviouslyListedServiceIsNotCalled(bool expired)
	{
		_file.Write((Placeholder, Target));
		using var forwarder = CreateForwarder();
		(await forwarder.ForwardAsync(Request()))!.Status.Should().Be(200);
		if (expired)
		{
			File.SetLastWriteTimeUtc(ServiceRelayFile.PathOf(_file.RelayId), DateTime.UtcNow.AddHours(-1));
		}
		else
		{
			File.Delete(ServiceRelayFile.PathOf(_file.RelayId));
		}

		var answer = await forwarder.ForwardAsync(Request());

		answer!.Error.Should().Contain("lease is missing or expired");
		_service.Requests.Should().ContainSingle();
	}

	[TestMethod]
	public async Task When_TheHeadReplacesAnExistingEndpoint_Then_TheNewAddressIsUsed()
	{
		_file.Write((Placeholder, Target));
		using var forwarder = CreateForwarder();
		await forwarder.ForwardAsync(Request());
		_file.Write((Placeholder, "https://localhost:7124"));

		var answer = await forwarder.ForwardAsync(Request());

		answer!.Status.Should().Be(200);
		_service.Requests[^1].Address.Should().Be(new Uri("https://localhost:7124/"));
	}

	[TestMethod]
	public async Task When_TheHeadIsStartedAgainWithAnotherEndpoint_Then_ItIsFound()
	{
		_file.Write((Placeholder, Target));
		using var forwarder = CreateForwarder();
		await forwarder.ForwardAsync(Request());
		_file.Write((Placeholder, Target), ("http://admin-http-0.uno-relay.invalid", "http://localhost:5001"));

		var response = await forwarder.ForwardAsync(Request(url: "http://admin-http-0.uno-relay.invalid/health"));

		response!.Status.Should().Be(200);
		_service.Requests[^1].Address.Should().Be(new Uri("http://localhost:5001/health"));
	}

	[TestMethod]
	public async Task When_HeadersOfTheConnectionAreSent_Then_TheyAreNotForwarded()
	{
		_file.Write((Placeholder, Target));
		using var forwarder = CreateForwarder();

		await forwarder.ForwardAsync(Request(headers: new()
		{
			["Host"] = ["api-https-0.uno-relay.invalid"],
			["Connection"] = ["keep-alive"],
			["Transfer-Encoding"] = ["chunked"],
			["Accept"] = ["application/json"],
		}));

		_service.Requests.Should().ContainSingle().Which.Headers.Keys.Should().Equal("Accept");
	}

	[TestMethod]
	[DataRow("line one\nline two")]
	[DataRow("line one\rline two")]
	public async Task When_AHeaderValueHasALineBreak_Then_TheInvalidRequestIsRejected(string value)
	{
		_file.Write((Placeholder, Target));
		using var forwarder = CreateForwarder();

		var answer = await forwarder.ForwardAsync(Request(headers: new() { ["X-Label"] = [value] }));

		answer!.Error.Should().Contain("invalid header");
		_service.Requests.Should().BeEmpty();
	}

	[TestMethod]
	public async Task When_HeadHasAContentLength_Then_ItDescribesTheRepresentation()
	{
		_file.Write((Placeholder, Target));
		_service.Answer = (_, _) =>
		{
			var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([]) };
			response.Content.Headers.ContentLength = 1234;
			return Task.FromResult(response);
		};
		using var forwarder = CreateForwarder();

		var answer = await forwarder.ForwardAsync(Request(method: "HEAD"));

		answer!.Headers.Should().ContainKey("Content-Length").WhoseValue.Should().Equal("1234");
		answer.Body.Should().BeEmpty();
	}

	[TestMethod]
	public async Task When_TheServiceRedirectsToAListedAddress_Then_TheLocationIsItsPlaceholder()
	{
		_file.Write(("http://api-http-0.uno-relay.invalid", "http://localhost:5123"), (Placeholder, Target));
		_service.Answer = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
		{
			Headers = { Location = new Uri("https://localhost:7123/items?page=2#top") },
		});
		using var forwarder = CreateForwarder();

		var response = await forwarder.ForwardAsync(Request(url: "http://api-http-0.uno-relay.invalid/items?page=2"));

		response!.Status.Should().Be(307);
		response.Headers!["Location"].Should().Equal(Placeholder + "/items?page=2#top");
	}

	[TestMethod]
	[DataRow("https://login.example.com/authorize", DisplayName = "Another host")]
	[DataRow("https://localhost:9999/", DisplayName = "Another port of this machine")]
	[DataRow("/relative", DisplayName = "A relative address")]
	public async Task When_TheServiceRedirectsElsewhere_Then_TheLocationIsUnchanged(string location)
	{
		_file.Write((Placeholder, Target));
		_service.Answer = (_, _) =>
		{
			var response = new HttpResponseMessage(HttpStatusCode.Found);
			response.Headers.TryAddWithoutValidation("Location", location);
			return Task.FromResult(response);
		};
		using var forwarder = CreateForwarder();

		var response = await forwarder.ForwardAsync(Request());

		response!.Headers!["Location"].Should().Equal(location);
	}

	[TestMethod]
	public async Task When_TheResponseIsLargerThanTheLimit_Then_TheAppGetsAnError()
	{
		_file.Write((Placeholder, Target));
		_service.Answer = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
		{
			Content = new ByteArrayContent(new byte[HttpRelayForwarder.MaxBodyBytes + 1]),
		});
		using var forwarder = CreateForwarder();

		var response = await forwarder.ForwardAsync(Request());

		response!.Status.Should().Be(0);
		response.Body.Should().BeNull();
		response.Error.Should().Contain("16 MB");
	}

	[TestMethod]
	public async Task When_TheRequestIsLargerThanTheLimit_Then_ItIsNotSent()
	{
		_file.Write((Placeholder, Target));
		using var forwarder = CreateForwarder();

		var response = await forwarder.ForwardAsync(Request("POST", body: new byte[HttpRelayForwarder.MaxBodyBytes + 1]));

		_service.Requests.Should().BeEmpty();
		response!.Error.Should().Contain("16 MB");
	}

	[TestMethod]
	public async Task When_TheAppCancels_Then_TheRequestIsAbandonedAndNotAnswered()
	{
		_file.Write((Placeholder, Target));
		var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		_service.Answer = async (_, cancellationToken) =>
		{
			reached.SetResult();
			await Task.Delay(Timeout.Infinite, cancellationToken);
			return new HttpResponseMessage(HttpStatusCode.OK);
		};
		using var forwarder = CreateForwarder();
		var request = Request();

		var forwarding = forwarder.ForwardAsync(request);
		await reached.Task;
		forwarder.Cancel(request.RequestId);

		(await forwarding).Should().BeNull();
		_logger.Warnings.Should().BeEmpty();
	}

	[TestMethod]
	public async Task When_TheServiceDoesNotAnswerInTime_Then_TheAppGetsAnError()
	{
		_file.Write((Placeholder, Target));
		_service.Answer = async (_, cancellationToken) =>
		{
			await Task.Delay(Timeout.Infinite, cancellationToken);
			return new HttpResponseMessage(HttpStatusCode.OK);
		};
		using var forwarder = CreateForwarder(TimeSpan.FromMilliseconds(50));

		var response = await forwarder.ForwardAsync(Request());

		response!.Error.Should().Contain("did not answer");
	}

	[TestMethod]
	public async Task When_TheServiceCannotBeReached_Then_TheErrorOmitsSensitiveDetails()
	{
		_file.Write((Placeholder, Target));
		_service.Answer = (_, _) => throw new HttpRequestException("Private endpoint details");
		using var forwarder = CreateForwarder();

		var response = await forwarder.ForwardAsync(Request());

		response!.Status.Should().Be(0);
		response.Error.Should().Contain("could not reach").And.NotContain("Private endpoint details");
		_logger.Messages.Should().NotBeEmpty().And.NotContain(message => message.Contains("Private endpoint details") || message.Contains(_file.RelayId));
	}

	[TestMethod]
	public async Task When_TooManyRequestsAreOnTheirWay_Then_TheNextIsRefused()
	{
		_file.Write((Placeholder, Target));
		var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var allReached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
		var reached = 0;
		_service.Answer = async (_, _) =>
		{
			if (Interlocked.Increment(ref reached) == HttpRelayForwarder.MaxInFlight)
			{
				allReached.SetResult();
			}

			await release.Task;
			return new HttpResponseMessage(HttpStatusCode.OK);
		};
		using var forwarder = CreateForwarder();
		var stalled = Enumerable.Range(0, HttpRelayForwarder.MaxInFlight).Select(_ => forwarder.ForwardAsync(Request())).ToList();

		var refused = await forwarder.ForwardAsync(Request());

		try
		{
			refused!.Error.Should().Contain("already relays");
			await allReached.Task.WaitAsync(TimeSpan.FromSeconds(5));
			_service.Requests.Should().HaveCount(HttpRelayForwarder.MaxInFlight);
		}
		finally
		{
			release.SetResult();
		}
		(await Task.WhenAll(stalled)).Should().OnlyContain(response => response!.Status == 200);
	}

	[TestMethod]
	public async Task When_TheMethodIsNotOne_Then_NothingIsSent()
	{
		_file.Write((Placeholder, Target));
		using var forwarder = CreateForwarder();

		var response = await forwarder.ForwardAsync(Request("NOT A METHOD"));

		_service.Requests.Should().BeEmpty();
		response!.Error.Should().Contain("not an HTTP method");
	}

	// The dev server's log is shown in the Aspire dashboard and kept by IDEs.
	[TestMethod]
	public async Task When_ARequestIsRelayed_Then_NoHeaderOrBodyIsLogged()
	{
		_file.Write((Placeholder, Target));
		_service.Answer = (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
		{
			Content = new StringContent("response-secret"),
			Headers = { { "Set-Cookie", "session=cookie-secret" } },
		});
		using var forwarder = CreateForwarder();

		await forwarder.ForwardAsync(Request(
			"POST",
			Placeholder + "/login?code=query-secret",
			new() { ["Authorization"] = ["Bearer header-secret"] },
			Encoding.UTF8.GetBytes("body-secret")));

		_logger.Messages.Should().NotBeEmpty().And.NotContain(message => message.Contains("secret"));
	}

	private sealed class DisposalRecordingContent() : ByteArrayContent([])
	{
		internal bool WasDisposed { get; private set; }

		protected override void Dispose(bool disposing)
		{
			WasDisposed |= disposing;
			base.Dispose(disposing);
		}
	}
}
