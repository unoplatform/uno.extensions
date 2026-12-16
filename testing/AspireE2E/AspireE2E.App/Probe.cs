using System.Collections;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using AspireE2E.Contracts;
using static AspireE2E.Contracts.Payloads;
using Microsoft.Kiota.Abstractions;
using Refit;

namespace AspireE2E.App.Client
{
	public partial class WeatherServiceClient
	{
		internal IRequestAdapter Adapter => RequestAdapter;
	}
}

namespace AspireE2E.App
{
	public interface ITypedApi
	{
		HttpClient Client { get; }
	}

	public sealed class TypedApi(HttpClient client) : ITypedApi
	{
		public HttpClient Client => client;
	}

	// What Refit reads of an echo. Not Contracts.Echo: the Refit interface is public, so are the types it returns, and the
	// records the app and the API share are internal to both.
	public sealed class EchoDto
	{
		[JsonPropertyName("method")] public string? Method { get; set; }
		[JsonPropertyName("scheme")] public string? Scheme { get; set; }
		[JsonPropertyName("host")] public string? Host { get; set; }
		[JsonPropertyName("bodyText")] public string? BodyText { get; set; }
		[JsonPropertyName("bodyLength")] public int BodyLength { get; set; }
	}

	public sealed class PostDto
	{
		[JsonPropertyName("name")] public string? Name { get; set; }
	}

	public interface IProbeRefitApi
	{
		[Get("/e2e/echo/{name}")]
		Task<EchoDto> EchoAsync(string name, CancellationToken cancellationToken);

		[Post("/e2e/echo/refit-post")]
		Task<EchoDto> PostAsync([Body] PostDto body, CancellationToken cancellationToken);
	}

	// Tags each request with the head and the test that made it, so the API can count hits per test.
	internal sealed class E2EHeaderHandler : DelegatingHandler
	{
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			if (!request.Headers.Contains("X-E2E-Head"))
			{
				request.Headers.TryAddWithoutValidation("X-E2E-Head", Probe.Head);
			}

			if (!request.Headers.Contains("X-E2E-Process"))
			{
				request.Headers.TryAddWithoutValidation("X-E2E-Process", Probe.ProcessId);
			}

			if (Probe.CurrentTest.Value is { } test && !request.Headers.Contains("X-E2E-Test"))
			{
				request.Headers.TryAddWithoutValidation("X-E2E-Test", test);
			}

			return base.SendAsync(request, cancellationToken);
		}
	}

	internal sealed class CheckFailedException(string message) : Exception(message);

	// What the page shows: the progress of the battery, or the last heartbeat. The one that did not change is null.
	internal sealed class ProbeStatusEventArgs(string? battery, string? heartbeat) : EventArgs
	{
		public string? Battery { get; } = battery;

		public string? Heartbeat { get; } = heartbeat;
	}

	// Test-only: runs a battery of calls to the API through every kind of client the app has, reports what happened to the
	// API (POST /e2e/report) and to the console, then keeps a heartbeat going so the test run can see the app alive.
	internal static class Probe
	{
		private const int Megabyte = 1024 * 1024;

		// Longer together than the 5 s a circuit breaker stays open.
		private const int ReportAttempts = 5;
		private static readonly TimeSpan ReportRetryDelay = TimeSpan.FromSeconds(6);

		// How long T00 waits for a first call to get through: a direct head starts after its API runs, a relayed head may wait
		// for an emulator's first connection to its dev server, which took minutes in manual runs.
		private static readonly TimeSpan DirectFirstCallBudget = TimeSpan.FromSeconds(90);
		private static readonly TimeSpan RelayedFirstCallBudget = TimeSpan.FromMinutes(8);

		public static readonly AsyncLocal<string?> CurrentTest = new();

		// The name the test script knows the head by: the Android emulator head, or the desktop head.
		public static string Head { get; } = OperatingSystem.IsAndroid() ? "android" : "desktop";

		// The app's process, which the test script checks is gone once its head stops.
		public static string ProcessId { get; } = Environment.ProcessId.ToString(CultureInfo.InvariantCulture);

		// Test-only: the id of a check to fail on purpose, which proves that a failed check fails the test run.
		private static string? FailCheck { get; } = Environment.GetEnvironmentVariable("E2E_FAIL_CHECK");

		// Test-only: the checks too slow for every pull request (T45, 100 s), which a nightly run sets to "true". Any other value,
		// "false" or "0" among them, leaves them out.
		private static bool SlowChecks { get; } = Environment.GetEnvironmentVariable("E2E_SLOW_CHECKS") is { } slow
			&& (slow == "1" || string.Equals(slow, "true", StringComparison.OrdinalIgnoreCase));

		// The variables the report carries: the ones build/test-scripts/aspire-e2e.py compares with what the AppHost set.
		private static readonly string[] ReportedVariables =
		[
			"services__api__http__0",
			"services__api__https__0",
			"API_HTTP",
			"API_HTTPS",
			"E2E_LOOPBACK",
			"E2E_EXTERNAL",
			"E2E_ALIAS",
			"E2E_FAIL_CHECK",
			"OTEL_SERVICE_NAME",
			"OTEL_EXPORTER_OTLP_ENDPOINT",
			"UNO_ASPIRE_HTTP_RELAY",
			"UNO_ASPIRE_TELEMETRY_RELAY",
			"DOTNET_ENVIRONMENT",
		];

		public static event EventHandler<ProbeStatusEventArgs>? StatusChanged;

		// The AppHost gives the relay id only to a head whose local services are placeholders.
		private static bool Relayed => !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("UNO_ASPIRE_HTTP_RELAY"));

		// Every head calls the API's https address: directly, or through the relay.
		private const string ExpectedScheme = "https";

		// How many calls of one app the dev server relays at once, and what it answers past them: HttpRelayForwarder.MaxInFlight
		// and its message in Uno.Extensions.Aspire.DevServer.
		private const int RelaySlots = 32;
		private const string RelayFullMessage = "already relays 32";

		// The addresses of the host a relayed app must never be given.
		private static readonly string[] HostAddresses = ["localhost", "127.0.0.1", "[::1]", "10.0.2.2"];

		// What each heartbeat carries as its label, and the page shows.
		private const string HeartbeatLabel = "heartbeat";

		public static async Task RunForeverAsync(IHost host)
		{
			try
			{
				var typed = host.Services.GetRequiredService<ITypedApi>().Client;
				await RunBatteryAsync(host, 1);

				var n = 0;
				var failures = new List<HeartbeatFailure>();
				while (true)
				{
					await Task.Delay(3000);
					n++;
					var watch = Stopwatch.StartNew();
					try
					{
						CurrentTest.Value = "HB";
						using var content = new StringContent(JsonSerializer.Serialize(new Heartbeat(failures, HeartbeatLabel), E2EJson.Default.Heartbeat), Encoding.UTF8, "application/json");
						// POST: never retried, so a failure is one attempt and its duration is the relay's own.
						using var response = await typed.PostAsync($"/e2e/heartbeat?head={Head}&n={n}", content);
						response.EnsureSuccessStatusCode();
						if (failures.Count > 0)
						{
							Console.WriteLine($"E2E-HB|RECOVERED|n={n}|after {failures.Count} failed beats");
						}

						failures.Clear();
						Status(heartbeat: $"{HeartbeatLabel} {n} ok in {watch.Elapsed.TotalSeconds:F2}s");
					}
					catch (Exception exception)
					{
						var failure = new HeartbeatFailure(
							n,
							DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
							Math.Round(watch.Elapsed.TotalSeconds, 2),
							exception.GetType().Name,
							Truncate(Flatten(exception), 300));
						if (failures.Count < 200)
						{
							failures.Add(failure);
						}

						// Invariant: the test script parses the seconds, whatever the culture of the device.
						Console.WriteLine(FormattableString.Invariant($"E2E-HB|FAIL|n={n}|{failure.Seconds}s|{failure.Type}|{failure.Message}"));
						Status(heartbeat: $"heartbeat {n} FAILED in {watch.Elapsed.TotalSeconds:F2}s: {failure.Type}");
					}
					finally
					{
						CurrentTest.Value = null;
					}
				}
			}
			catch (Exception exception)
			{
				Console.WriteLine($"E2E|PROBE|FAIL|{exception}");
			}
		}

		private static async Task RunBatteryAsync(IHost host, int runId)
		{
			var results = new List<CheckResult>();
			var started = DateTime.UtcNow;
			var total = Stopwatch.StartNew();
			var typed = host.Services.GetRequiredService<ITypedApi>().Client;
			var factory = host.Services.GetRequiredService<IHttpClientFactory>();
			var raw = factory.CreateClient("raw");
			var rawHttp = factory.CreateClient("raw-http");
			var slow = factory.CreateClient("slow");
			var kiota = host.Services.GetRequiredService<WeatherServiceClient>();
			var refit = host.Services.GetRequiredService<IProbeRefitApi>();
			var environment = host.Services.GetRequiredService<IHostEnvironment>().EnvironmentName;

			Console.WriteLine($"E2E|START|run={runId}|head={Head}|relayed={Relayed}|environment={environment}|typedBase={typed.BaseAddress}");
			Status(battery: $"run {runId}: waiting for the API");

			Task Run(string id, string name, Func<Task<string>> test) => RunTestAsync(results, runId, id, name, test);

			// T00: the battery starts once a call gets through. A relayed head waits for its dev server connection, which an
			// emulator can take minutes to open; a head that calls the API directly starts after the API, so it is given little.
			await Run("T00", "first call gets through", async () =>
			{
				var budget = Relayed ? RelayedFirstCallBudget : DirectFirstCallBudget;
				var watch = Stopwatch.StartNew();
				var attempts = 0;
				string? firstError = null;
				while (true)
				{
					attempts++;
					try
					{
						using var content = new StringContent("ready");
						using var response = await typed.PostAsync("/e2e/echo/ready", content);
						response.EnsureSuccessStatusCode();
						return $"succeeded after {watch.Elapsed.TotalSeconds:F1}s and {attempts - 1} failed attempts; first error: {firstError ?? "(none)"}";
					}
					catch (Exception exception) when (watch.Elapsed < budget)
					{
						var error = Truncate($"{exception.GetType().Name}: {Flatten(exception)}", 250);
						firstError ??= error;
						if (attempts % 10 == 1)
						{
							Console.WriteLine($"E2E|T00|RETRY|{attempts}|{error}");
						}

						await Task.Delay(1000);
					}
				}
			});

			await Run("T01", "GET echo: scheme, host, response headers", async () =>
			{
				using var response = await typed.GetAsync("/e2e/echo/hello");
				Check(response.StatusCode == HttpStatusCode.OK, $"status {(int)response.StatusCode}");
				var echo = await EchoAsync(response);
				var scheme = echo.Scheme;
				var hostName = echo.Host ?? "";
				Check(scheme == ExpectedScheme, $"the API saw scheme '{scheme}', expected {ExpectedScheme}");
				Check(hostName.StartsWith("localhost:", StringComparison.Ordinal), $"the API saw host '{hostName}'");
				Check(response.Headers.TryGetValues("X-Reply", out var reply) && reply.Single() == "one", "X-Reply missing");
				var multi = response.Headers.TryGetValues("X-Reply-Multi", out var values) ? string.Join(",", values).Replace(" ", "") : "";
				Check(multi == "a,b", $"X-Reply-Multi is '{multi}'");
				Check(response.RequestMessage?.RequestUri is not null, "no request message on the response");
				return $"scheme={scheme} host={hostName} protocol={echo.Protocol} requestUri={response.RequestMessage!.RequestUri} version={response.Version}";
			});

			await Run("T02", "POST JSON with non-ASCII text", async () =>
			{
				const string body = "{\"name\":\"héllo wörld ✓ 日本\",\"n\":42}";
				using var content = new StringContent(body, Encoding.UTF8, "application/json");
				using var response = await typed.PostAsync("/e2e/echo/post", content);
				var echo = await EchoAsync(response);
				Check(echo.Method == "POST", "method");
				Check(echo.BodyText == body, $"body came back as '{echo.BodyText}'");
				Check((echo.ContentType ?? "").StartsWith("application/json", StringComparison.Ordinal), "content type");
				return $"bodyLength={echo.BodyLength} contentType={echo.ContentType}";
			});

			await Run("T03", "PUT, PATCH, DELETE", async () =>
			{
				foreach (var method in new[] { HttpMethod.Put, HttpMethod.Patch, HttpMethod.Delete })
				{
					using var request = new HttpRequestMessage(method, "/e2e/echo/method") { Content = new StringContent($"body of {method}", Encoding.UTF8, "text/plain") };
					using var response = await typed.SendAsync(request);
					var echo = await EchoAsync(response);
					Check(echo.Method == method.Method, $"{method} arrived as {echo.Method}");
					Check(echo.BodyText == $"body of {method}", $"{method} body");
				}

				return "all three echoed with their bodies";
			});

			await Run("T04", "HEAD keeps Content-Length, no body", async () =>
			{
				using var request = new HttpRequestMessage(HttpMethod.Head, "/e2e/echo/head");
				using var response = await typed.SendAsync(request);
				Check(response.StatusCode == HttpStatusCode.OK, $"status {(int)response.StatusCode}");
				var body = await response.Content.ReadAsByteArrayAsync();
				Check(body.Length == 0, $"body of {body.Length} bytes");
				var length = response.Content.Headers.ContentLength;
				// The API states 4321 bytes it does not send: neither the handlers of the app nor the relay may drop or fix it.
				Check(length == 4321, $"Content-Length is {length?.ToString() ?? "(none)"}");
				return $"contentLength={length?.ToString() ?? "(none)"}";
			});

			await Run("T05", "escaped path and query arrive unchanged", async () =>
			{
				const string target = "/e2e/echo/a%20b/c%2Fd?x=1&y=%C3%A9&z=a+b&empty=&q=%3F%26%3D";
				using var response = await typed.GetAsync(target);
				var echo = await EchoAsync(response);
				var seen = echo.RawTarget;
				Check(seen == target, $"the API saw '{seen}'");
				return seen!;
			});

			await Run("T06", "request headers reach the API", async () =>
			{
				using var request = new HttpRequestMessage(HttpMethod.Get, "/e2e/echo/headers");
				request.Headers.TryAddWithoutValidation("X-E2E-Custom", "v1");
				request.Headers.TryAddWithoutValidation("X-E2E-Multi", new[] { "m1", "m2" });
				request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "e2e-token-123");
				request.Headers.AcceptLanguage.ParseAdd("fr-CA");
				using var response = await typed.SendAsync(request);
				var echo = await EchoAsync(response);
				string Header(string name) => RequestHeader(echo, name) ?? "(none)";
				Check(Header("X-E2E-Custom") == "v1", $"X-E2E-Custom={Header("X-E2E-Custom")}");
				Check(Header("X-E2E-Multi") == "m1,m2", $"X-E2E-Multi={Header("X-E2E-Multi")}");
				Check(Header("Authorization") == "Bearere2e-token-123", $"Authorization={Header("Authorization")}");
				Check(Header("Accept-Language") == "fr-CA", $"Accept-Language={Header("Accept-Language")}");
				return $"traceparent={Header("traceparent")} userAgent={Header("User-Agent")} acceptEncoding={Header("Accept-Encoding")}";
			});

			await Run("T07", "status codes 204, 404, 418, 500", async () =>
			{
				var seen = new List<string>();
				foreach (var (method, code) in new[] { (HttpMethod.Get, 204), (HttpMethod.Get, 404), (HttpMethod.Get, 418), (HttpMethod.Post, 500), (HttpMethod.Post, 201) })
				{
					using var request = new HttpRequestMessage(method, $"/e2e/status/{code}");
					using var response = await typed.SendAsync(request);
					var text = await response.Content.ReadAsStringAsync();
					Check((int)response.StatusCode == code, $"asked for {code}, got {(int)response.StatusCode}");
					Check(code == 204 ? text.Length == 0 : text == $"status {code}", $"body of {code} is '{text}'");
					seen.Add(code.ToString());
				}

				return string.Join(",", seen);
			});

			await Run("T08", "retries: GET 503 is sent 4 times, POST once", async () =>
			{
				using (var get = await typed.GetAsync("/e2e/flaky"))
				{
					Check((int)get.StatusCode == 503, $"GET status {(int)get.StatusCode}");
				}

				using var content = new StringContent("x");
				using (var post = await typed.PostAsync("/e2e/flaky", content))
				{
					Check((int)post.StatusCode == 503, $"POST status {(int)post.StatusCode}");
				}

				var state = await StateAsync(typed);
				var gets = Hits(state, "T08", "GET");
				var posts = Hits(state, "T08", "POST");
				Check(gets == 4 && posts == 1, $"the API saw {gets} GET and {posts} POST");
				return $"GET x{gets}, POST x{posts}";
			});

			await Run("T09", "redirect to the same service", async () =>
			{
				using var response = await typed.GetAsync("/e2e/redirect?to=/e2e/echo/redirected");
				if (!Relayed)
				{
					var target = await EchoAsync(response);
					Check(response.StatusCode == HttpStatusCode.OK && target.Path == "/e2e/echo/redirected", $"status {(int)response.StatusCode}, path {target.Path}");
					return "followed by the platform handler to /e2e/echo/redirected: 200";
				}

				// The relay does not follow: the app gets the 3xx with the Location written back as the placeholder.
				Check((int)response.StatusCode == 302, $"status {(int)response.StatusCode}");
				var location = response.Headers.Location;
				Check(location is { IsAbsoluteUri: true } && location.Host.EndsWith(".uno-relay.invalid", StringComparison.Ordinal), $"Location is '{location}'");
				Check(location!.AbsolutePath == "/e2e/echo/redirected", $"Location path is '{location.AbsolutePath}'");
				using var followed = await typed.GetAsync(location);
				var echo = await EchoAsync(followed);
				Check(followed.StatusCode == HttpStatusCode.OK && echo.Path == "/e2e/echo/redirected", "following the placeholder failed");
				return $"302 Location={location}; followed by hand: 200";
			});

			await Run("T10", "relative and foreign redirects", async () =>
			{
				if (!Relayed)
				{
					// A foreign Location is the platform handler's to follow, off this test's API: only the relayed heads, which
					// pass it to the app as it is, check it.
					using var followed = await typed.GetAsync("/e2e/redirect?kind=relative&to=/e2e/echo/rel");
					var target = await EchoAsync(followed);
					Check(followed.StatusCode == HttpStatusCode.OK && target.Path == "/e2e/echo/rel", $"status {(int)followed.StatusCode}, path {target.Path}");
					return "relative Location followed by the platform handler to /e2e/echo/rel: 200";
				}

				using var relative = await typed.GetAsync("/e2e/redirect?kind=relative&to=/e2e/echo/rel");
				Check((int)relative.StatusCode == 302 && relative.Headers.Location?.OriginalString == "/e2e/echo/rel", $"relative: {(int)relative.StatusCode} '{relative.Headers.Location}'");
				using var foreign = await typed.GetAsync("/e2e/redirect?kind=external&code=307&to=https://example.invalid/elsewhere?x=1");
				Check((int)foreign.StatusCode == 307 && foreign.Headers.Location?.OriginalString == "https://example.invalid/elsewhere?x=1", $"foreign: {(int)foreign.StatusCode} '{foreign.Headers.Location}'");
				return "relative Location and foreign Location passed as they are";
			});

			await Run("T11", "Kiota client: typed GET", async () =>
			{
				var forecast = await kiota.Api.Weatherforecast.GetAsync();
				Check(forecast is { Count: 5 }, $"got {forecast?.Count.ToString() ?? "null"} items");
				return $"5 items, baseUrl={kiota.Adapter.BaseUrl}";
			});

			await Run("T12", "Kiota client follows a redirect through the same route", async () =>
			{
				var adapter = kiota.Adapter;
				var info = new RequestInformation(Method.GET, "{+baseurl}/e2e/redirect?to=/e2e/status/204", new Dictionary<string, object> { ["baseurl"] = adapter.BaseUrl! });
				await adapter.SendNoContentAsync(info);
				var state = await StateAsync(typed);
				var hits = Hits(state, "T12", "GET");
				Check(hits == 2, $"the API saw {hits} GET, expected the redirect and its target");
				return "redirect and target both reached the API";
			});

			await Run("T13", "Refit client: GET and POST", async () =>
			{
				var echo = await refit.EchoAsync("refit", CancellationToken.None);
				Check(echo.Method == "GET" && echo.Scheme == ExpectedScheme, $"GET: {echo.Method} {echo.Scheme}");
				var posted = await refit.PostAsync(new PostDto { Name = "refit-body" }, CancellationToken.None);
				Check(posted.Method == "POST" && (posted.BodyText ?? "").Contains("refit-body", StringComparison.Ordinal), $"POST: {posted.Method} '{posted.BodyText}'");
				return $"host={echo.Host}";
			});

			await Run("T14", "plain IHttpClientFactory client", async () =>
			{
				using var response = await raw.GetAsync("/e2e/echo/raw");
				var echo = await EchoAsync(response);
				Check(echo.Scheme == ExpectedScheme, $"scheme {echo.Scheme}");
				return $"host={echo.Host}";
			});

			await Run("T15", "http-only logical address (http://api)", async () =>
			{
				using var response = await rawHttp.GetAsync("/e2e/echo/http-only");
				var echo = await EchoAsync(response);
				Check(echo.Scheme == "http", $"scheme {echo.Scheme}");
				return $"host={echo.Host} requestUri={response.RequestMessage?.RequestUri}";
			});

			await Run("T16", "1 MB download", () => DownloadAsync(typed, Megabyte, HttpMethod.Get));
			await Run("T17", "1 MB upload", () => UploadAsync(typed, Megabyte));
			await Run("T18", "15 MB download", () => DownloadAsync(typed, 15 * Megabyte, HttpMethod.Get));
			await Run("T19", "15 MB upload", () => UploadAsync(typed, 15 * Megabyte));

			await Run("T20", "17 MB upload: over the relay's limit", async () =>
			{
				if (!Relayed)
				{
					return await UploadAsync(typed, 17 * Megabyte);
				}

				try
				{
					await UploadAsync(typed, 17 * Megabyte);
				}
				catch (HttpRequestException exception) when (exception.Message.Contains("16 MB", StringComparison.Ordinal))
				{
					var state = await StateAsync(typed);
					Check(Hits(state, "T20", "POST") == 0, "the API was called although the body was over the limit");
					return $"refused in the app, the API was not called: {exception.Message}";
				}

				throw new CheckFailedException("a 17 MB body was relayed");
			});

			await Run("T21", "17 MB download: over the relay's limit", async () =>
			{
				if (!Relayed)
				{
					return await DownloadAsync(typed, 17 * Megabyte, HttpMethod.Post);
				}

				try
				{
					await DownloadAsync(typed, 17 * Megabyte, HttpMethod.Post);
				}
				catch (HttpRequestException exception) when (exception.Message.Contains("16 MB", StringComparison.Ordinal))
				{
					return $"answered with an error: {exception.Message}";
				}

				throw new CheckFailedException("a 17 MB response was relayed");
			});

			await Run("T22", "gzip response is decompressed", async () =>
			{
				using var response = await typed.GetAsync("/e2e/gzip?size=90000");
				var body = await response.Content.ReadAsByteArrayAsync();
				var expected = response.Headers.TryGetValues("X-Uncompressed-Sha", out var values) ? values.Single() : "(header missing)";
				if (!Relayed && response.Content.Headers.ContentEncoding.Contains("gzip"))
				{
					// The API compresses without being asked, and a direct handler that did not ask leaves the body as it came:
					// it must be the API's text, intact, once decompressed here.
					using var gzip = new GZipStream(new MemoryStream(body), CompressionMode.Decompress);
					using var text = new MemoryStream();
					await gzip.CopyToAsync(text);
					Check(Sha(text.ToArray()) == expected, $"{body.Length} bytes labelled gzip, which decompress to another text than the API's ({expected})");
					return $"{body.Length} bytes left compressed by the handler, labelled gzip; decompressed here: the API's {text.Length} bytes";
				}

				Check(Sha(body) == expected, $"{body.Length} bytes, sha differs from the uncompressed text ({expected})");
				return $"{body.Length} bytes; Content-Encoding seen by the app: {string.Join(",", response.Content.Headers.ContentEncoding)}";
			});

			await Run("T23", "response without Content-Length, sent in chunks over a second", async () =>
			{
				using var response = await typed.GetAsync("/e2e/chunked?n=5&ms=200");
				var text = await response.Content.ReadAsStringAsync();
				var chunks = text.Split("data: ", StringSplitOptions.RemoveEmptyEntries).Length;
				Check(chunks == 5 && text.Contains("chunk 4", StringComparison.Ordinal), $"got {chunks} chunks");
				return $"5 chunks, contentType={response.Content.Headers.ContentType}";
			});

			await Run("T24", "request body from a stream of unknown length", async () =>
			{
				var bytes = Pattern(200_000, 11);
				using var content = new StreamContent(new ForwardOnlyStream(bytes));
				content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
				using var response = await typed.PostAsync("/e2e/hash", content);
				var hashed = await JsonAsync(response, E2EJson.Default.Hashed);
				Check(hashed.Sha256 == Sha(bytes), $"the API got {hashed.Length} bytes with another hash");
				return $"length={hashed.Length} apiSawContentLength={hashed.HasContentLength}";
			});

			await Run("T25", "empty POST bodies", async () =>
			{
				using var none = await typed.PostAsync("/e2e/echo/empty", null);
				var first = await EchoAsync(none);
				Check(first.BodyLength == 0 && first.Method == "POST", "no content");
				using var content = new StringContent("", Encoding.UTF8, "text/plain");
				using var empty = await typed.PostAsync("/e2e/echo/empty", content);
				var second = await EchoAsync(empty);
				Check(second.BodyLength == 0, "empty content");
				return $"contentType of the empty content at the API: {second.ContentType ?? "(none)"}";
			});

			await Run("T26", "content headers, binary body and 304", async () =>
			{
				using var response = await typed.GetAsync("/e2e/etag");
				var body = await response.Content.ReadAsByteArrayAsync();
				Check(response.StatusCode == HttpStatusCode.OK && Sha(body) == Sha(Pattern(256, 1)), $"status {(int)response.StatusCode}, {body.Length} bytes");
				Check(response.Content.Headers.ContentType?.MediaType == "image/png", $"Content-Type {response.Content.Headers.ContentType}");
				Check(response.Headers.ETag?.Tag == "\"v1\"", $"ETag {response.Headers.ETag}");
				Check(response.Content.Headers.ContentDisposition?.FileName?.Trim('"') == "e2e.bin", $"Content-Disposition {response.Content.Headers.ContentDisposition}");
				using var request = new HttpRequestMessage(HttpMethod.Get, "/e2e/etag");
				request.Headers.IfNoneMatch.Add(new EntityTagHeaderValue("\"v1\""));
				using var notModified = await typed.SendAsync(request);
				var empty = await notModified.Content.ReadAsByteArrayAsync();
				Check((int)notModified.StatusCode == 304 && empty.Length == 0, $"conditional: {(int)notModified.StatusCode}, {empty.Length} bytes");
				return $"lastModified={response.Content.Headers.LastModified:O} cacheControl={response.Headers.CacheControl}";
			});

			await Run("T27", "cookies pass as headers", async () =>
			{
				using var set = await typed.GetAsync("/e2e/cookie/set");
				var setCookies = set.Headers.TryGetValues("Set-Cookie", out var values) ? values.ToArray() : [];
				using var request = new HttpRequestMessage(HttpMethod.Get, "/e2e/cookie/get");
				request.Headers.TryAddWithoutValidation("Cookie", "manual=1");
				using var explicitCookie = await typed.SendAsync(request);
				var seenExplicit = await explicitCookie.Content.ReadAsStringAsync();
				using var implicitCookie = await typed.GetAsync("/e2e/cookie/get");
				var seenImplicit = await implicitCookie.Content.ReadAsStringAsync();
				Check(setCookies.Length == 2, $"{setCookies.Length} Set-Cookie headers reached the app");
				Check(seenExplicit.Contains("manual=1", StringComparison.Ordinal), $"the API saw Cookie '{seenExplicit}'");
				if (!Relayed)
				{
					// The platform handler of a direct head keeps cookies: the two the API set come back on a call with none.
					Check(seenImplicit.Contains("e2e-a=1", StringComparison.Ordinal) && seenImplicit.Contains("e2e-b=2", StringComparison.Ordinal), $"with no Cookie header, the API saw '{seenImplicit}'");
				}

				return $"setCookie={setCookies.Length}; explicit seen by the API: '{seenExplicit}'; with no header (container): '{seenImplicit}'";
			});

			await Run("T28", "20 calls at once", async () =>
			{
				var watch = Stopwatch.StartNew();
				var ids = Enumerable.Range(0, 20).Select(index => $"c20-{runId}-{index}").ToArray();
				var answers = await Task.WhenAll(ids.Select(async id =>
				{
					using var response = await typed.GetAsync($"/e2e/delay?ms=600&id={id}");
					return (await JsonAsync(response, E2EJson.Default.Delayed)).Id;
				}));
				Check(answers.SequenceEqual(ids), "an answer went to the wrong request");
				Check(watch.Elapsed < TimeSpan.FromSeconds(8), $"took {watch.Elapsed.TotalSeconds:F1}s: not in parallel");
				return $"all matched in {watch.Elapsed.TotalSeconds:F1}s (20 x 0.6s in series would be 12s)";
			});

			await Run("T29", "a call cancelled by the app is abandoned at the API", async () =>
			{
				var id = $"cancel-{Guid.NewGuid():N}";
				using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
				var watch = Stopwatch.StartNew();
				try
				{
					using var response = await typed.GetAsync($"/e2e/delay?ms=20000&id={id}", cancellation.Token);
					throw new CheckFailedException("the call was answered");
				}
				catch (OperationCanceledException)
				{
				}

				var released = watch.Elapsed.TotalSeconds;
				Check(released < 4, $"the caller was released after {released:F1}s");
				var aborted = await WaitForAbortAsync(typed, id, TimeSpan.FromSeconds(8));
				Check(aborted is not null, "the API kept running the request: it never saw it aborted");
				return $"caller released after {released:F1}s; the API saw the abort {aborted:F1}s after that";
			});

			await Run("T30", "the 10 s attempt timeout of the resilience handler", async () =>
			{
				var id = $"timeout-{Guid.NewGuid():N}";
				var watch = Stopwatch.StartNew();
				try
				{
					using var content = new StringContent("x");
					using var response = await typed.PostAsync($"/e2e/delay?ms=16000&id={id}", content);
					throw new CheckFailedException($"answered with {(int)response.StatusCode}");
				}
				catch (Exception exception) when (exception is not CheckFailedException)
				{
					var seconds = watch.Elapsed.TotalSeconds;
					Check(exception.GetType().Name.Contains("TimeoutRejected", StringComparison.Ordinal), $"{exception.GetType().Name}: {Flatten(exception)}");
					Check(seconds is > 9 and < 13, $"timed out after {seconds:F1}s");
					var aborted = await WaitForAbortAsync(typed, id, TimeSpan.FromSeconds(5));
					Check(aborted is not null, "the API kept running the request after the timeout");
					return $"{exception.GetType().Name} after {seconds:F1}s; the API saw the abort";
				}
			});

			// T31 proves the dev server's limit of 32 calls at once with a barrier at the API, which holds the calls until 32 are
			// held at once. See specs/027-aspire-support/spec.md, "T31 and the relay's slots".
			await Run("T31", "40 slow calls at once (the relay carries 32)", async () =>
			{
				// A group of its own for each run of the check: a later battery must not meet a barrier an earlier one released.
				var group = $"T31-{Head}-{runId}-{Guid.NewGuid():N}";
				var watch = Stopwatch.StartNew();
				var calls = await Task.WhenAll(Enumerable.Range(0, 40).Select(async index =>
				{
					var call = Stopwatch.StartNew();
					try
					{
						using var content = new StringContent("x");
						using var response = await typed.PostAsync($"/e2e/barrier?group={group}&count={RelaySlots}&id=c40-{runId}-{index}", content);
						if (!response.IsSuccessStatusCode)
						{
							return (Outcome: $"status {(int)response.StatusCode}", Answer: (BarrierPassed?)null, Seconds: call.Elapsed.TotalSeconds);
						}

						return (Outcome: "ok", Answer: await JsonAsync(response, E2EJson.Default.BarrierPassed), Seconds: call.Elapsed.TotalSeconds);
					}
					catch (Exception exception)
					{
						return (Outcome: Truncate($"{exception.GetType().Name}: {Flatten(exception)}", 160), Answer: null, Seconds: call.Elapsed.TotalSeconds);
					}
				}));
				var elapsed = watch.Elapsed.TotalSeconds;
				var answers = calls.Select(call => call.Answer).OfType<BarrierPassed>().ToArray();
				var held = answers.Where(answer => answer.Held).ToArray();
				var passed = answers.Length - held.Length;
				var atOnce = held.Select(answer => answer.AtOnce).DefaultIfEmpty(0).Max();
				var reached = held.Length > 0 && held.All(answer => answer.Reached);
				var refused = calls.Where(call => call.Outcome.Contains(RelayFullMessage, StringComparison.Ordinal)).Select(call => call.Outcome).ToArray();
				var others = calls.Select(call => call.Outcome).Where(outcome => outcome != "ok" && !outcome.Contains(RelayFullMessage, StringComparison.Ordinal)).Distinct().ToArray();
				// The time of an answered call beyond the API's hold: what the relay, or the network, took.
				var beyond = calls.Where(call => call.Answer is not null).Select(call => call.Seconds - (call.Answer?.HeldMs ?? 0) / 1000.0).DefaultIfEmpty(0).Max();
				// Invariant: build/test-scripts/aspire-e2e.py reads the seconds beyond the hold.
				var counts = FormattableString.Invariant(
					$"{answers.Length} answered ({held.Length} held at the barrier, {passed} past it), {refused.Length} refused, others: {(others.Length == 0 ? "none" : string.Join(" / ", others))}; {atOnce} held at once; in {elapsed:F1}s, at most {beyond:F1}s beyond the hold");
				// The floor: a relay that lets fewer than 32 through never fills the barrier.
				Check(reached, FormattableString.Invariant($"the API never held {RelaySlots} at once within its {BarrierTiming.HoldTimeout.TotalSeconds:0} s hold: {counts}"));
				if (Relayed)
				{
					// The ceiling: with the relay's 32 slots held at the barrier, the other 8 are refused with its message.
					Check(answers.Length == RelaySlots && passed == 0 && refused.Length == 40 - RelaySlots && others.Length == 0, counts);
					return $"{counts}; refused with: {refused[0]}";
				}

				// No relay: the 32 fill the barrier, the other 8 go straight through, none is refused.
				Check(answers.Length == 40 && held.Length == RelaySlots && passed == 40 - RelaySlots && others.Length == 0, counts);
				return counts;
			});

			await Run("T32", "the service addresses the app was given", () =>
			{
				var interesting = Variables();
				var listing = string.Join("; ", interesting.Select(pair => $"{pair.Key}={pair.Value}"));
				var services = interesting.Where(pair => pair.Key.StartsWith("services__api__", StringComparison.OrdinalIgnoreCase)).ToArray();
				Check(services.Length >= 1, $"no services__api__ variable: {listing}");
				if (Relayed)
				{
					Check(services.All(pair => new Uri(pair.Value).Host.EndsWith(".uno-relay.invalid", StringComparison.Ordinal)), $"a service address is not a placeholder: {listing}");
					// Every variable that may carry an address, not only the reported ones; their names only, as the values may hold a credential.
					var leaks = AddressVariableNames().Where(name => Environment.GetEnvironmentVariable(name) is { } value
						&& HostAddresses.Any(address => value.Contains(address, StringComparison.OrdinalIgnoreCase))).ToArray();
					Check(leaks.Length == 0, $"an address of the host reached the app, in: {string.Join(", ", leaks)}");
					Check(Guid.TryParseExact(Environment.GetEnvironmentVariable("UNO_ASPIRE_HTTP_RELAY"), "N", out _), "the relay id is not a bare GUID");
				}
				else
				{
					Check(services.All(pair => new Uri(pair.Value).IsLoopback), $"a service address is not on the loopback: {listing}");
				}

				return Task.FromResult(listing);
			});

			await Run("T33", "trace context", async () =>
			{
				using var response = await typed.GetAsync("/e2e/echo/trace");
				var traceParent = RequestHeader(await EchoAsync(response), "traceparent") ?? "";
				var parts = traceParent.Split('-');
				Check(parts.Length == 4 && parts[1].Length == 32, $"the API saw traceparent '{traceParent}'");
				return $"traceId={parts[1]} spanId={parts[2]} flags={parts[3]}";
			});

			if (Relayed)
			{
				var httpsPlaceholder = FindServiceAddress("https") ?? FindServiceAddress("http")!;

				// On a fast relayed head the checks above make more than 100 calls in 30 s, over a tenth of them
				// failures provoked on purpose (T07, T08, T20, T21, T30, T31), so the typed client's standard circuit
				// breaker opens on the refusals below. Let its 30 s sampling window empty, then close it with one good
				// call. A head that calls the API directly provokes 7 failures (T07, T08, T30), under the tenth of the
				// 100 calls the breaker needs before it opens.
				await Task.Delay(TimeSpan.FromSeconds(31));
				for (var attempt = 0; attempt < 3; attempt++)
				{
					try
					{
						using var settled = await typed.GetAsync("/e2e/echo/settled");
						break;
					}
					catch (Exception)
					{
						await Task.Delay(TimeSpan.FromSeconds(6));
					}
				}

				await Run("T40", "a placeholder the AppHost did not list is refused", async () =>
				{
					try
					{
						using var content = new StringContent("x");
						using var response = await typed.PostAsync("https://nope-https-0.uno-relay.invalid/e2e/echo/unlisted", content);
						throw new CheckFailedException($"answered with {(int)response.StatusCode}");
					}
					catch (HttpRequestException exception) when (exception.Message.Contains("does not list", StringComparison.Ordinal))
					{
						var state = await StateAsync(typed);
						Check(Hits(state, "T40", "POST") == 0, "the API was called");
						return exception.Message;
					}
				});

				await Run("T41", "a listed host under the other scheme is refused", async () =>
				{
					var listed = new Uri(httpsPlaceholder);
					var otherScheme = listed.Scheme == "https" ? "http" : "https";
					try
					{
						using var content = new StringContent("x");
						using var response = await typed.PostAsync($"{otherScheme}://{listed.Host}/e2e/echo/scheme-swap", content);
						throw new CheckFailedException($"answered with {(int)response.StatusCode}");
					}
					catch (HttpRequestException exception) when (exception.Message.Contains("does not list", StringComparison.Ordinal))
					{
						return $"{otherScheme}://{listed.Host} refused: {exception.Message}";
					}
				});

				await Run("T42", "a Host header set by the app is not forwarded", async () =>
				{
					using var request = new HttpRequestMessage(HttpMethod.Get, "/e2e/echo/host");
					request.Headers.Host = "evil.example";
					using var response = await typed.SendAsync(request);
					var seen = (await EchoAsync(response)).Host ?? "";
					Check(seen.StartsWith("localhost:", StringComparison.Ordinal), $"the API saw Host '{seen}'");
					return $"the API saw Host '{seen}'";
				});

				await Run("T43", "synchronous Send to a placeholder", async () =>
				{
					try
					{
						await Task.Run(() =>
						{
							using var request = new HttpRequestMessage(HttpMethod.Get, $"{httpsPlaceholder}/e2e/echo/sync");
							using var response = raw.Send(request);
						});
						throw new CheckFailedException("a synchronous call was answered");
					}
					catch (NotSupportedException exception)
					{
						return exception.Message;
					}
				});

				await Run("T44", "a client outside the factory cannot resolve a placeholder", async () =>
				{
					var watch = Stopwatch.StartNew();
					using var outside = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
					try
					{
						using var response = await outside.GetAsync($"{httpsPlaceholder}/e2e/echo/outside");
						throw new CheckFailedException($"answered with {(int)response.StatusCode}");
					}
					catch (Exception exception) when (exception is not CheckFailedException)
					{
						return $"failed in {watch.Elapsed.TotalSeconds:F1}s with {exception.GetType().Name}: {Truncate(Flatten(exception), 200)}";
					}
				});
			}

			if (Relayed)
			{
				await Run("T46", "bodies of exactly 16 MB pass, one byte more does not", async () =>
				{
					var up = await UploadAsync(typed, 16 * Megabyte);
					var down = await DownloadAsync(typed, 16 * Megabyte, HttpMethod.Post);
					var refused = new List<string>();
					foreach (var attempt in new Func<Task<string>>[] { () => UploadAsync(typed, 16 * Megabyte + 1), () => DownloadAsync(typed, 16 * Megabyte + 1, HttpMethod.Post) })
					{
						try
						{
							await attempt();
							throw new CheckFailedException("16 MB + 1 byte was relayed");
						}
						catch (HttpRequestException exception) when (exception.Message.Contains("16 MB", StringComparison.Ordinal))
						{
							refused.Add("refused");
						}
					}

					return $"up: {up}; down: {down}; one byte more: {string.Join(", ", refused)}";
				});
			}

			if (Relayed && SlowChecks)
			{
				await Run("T45", "a service that takes 130 s: the dev server gives up at 100 s", async () =>
				{
					var id = $"slow-{Guid.NewGuid():N}";
					var watch = Stopwatch.StartNew();
					try
					{
						// No resilience handler and no HttpClient timeout on this client: only the relay's own limits apply.
						using var content = new StringContent("x");
						using var response = await slow.PostAsync($"/e2e/delay?ms=130000&id={id}", content);
						throw new CheckFailedException($"answered with {(int)response.StatusCode} after {watch.Elapsed.TotalSeconds:F0}s");
					}
					catch (HttpRequestException exception)
					{
						var seconds = watch.Elapsed.TotalSeconds;
						Check(seconds is > 98 and < 106, $"failed after {seconds:F1}s: {exception.Message}");
						var aborted = await WaitForAbortAsync(typed, id, TimeSpan.FromSeconds(5));
						Check(aborted is not null, "the API kept running the request after the dev server gave up");
						return $"after {seconds:F1}s: {exception.Message}; the API saw the abort";
					}
				});
			}

			var passed = results.Count(result => result.Outcome == "PASS");
			var failed = results.Where(result => result.Outcome == "FAIL").Select(result => result.Id).ToArray();
			var summary = $"run {runId} on {Head}: {passed} passed, {failed.Length} failed{(failed.Length > 0 ? $" ({string.Join(",", failed)})" : "")}, {results.Count(result => result.Outcome == "NA")} n/a in {total.Elapsed.TotalSeconds:F0}s";
			Console.WriteLine($"E2E|SUMMARY|{summary}");
			Status(battery: summary);

			try
			{
				CurrentTest.Value = "REPORT";
				var report = new ProbeReport(
					Head,
					runId,
					Relayed,
					environment,
					started.ToString("O", CultureInfo.InvariantCulture),
					Math.Round(total.Elapsed.TotalSeconds, 1),
					passed,
					failed,
					RuntimeInformation.FrameworkDescription,
					RuntimeInformation.OSDescription,
					Environment.ProcessId,
					Variables(),
					[.. results]);
				var json = JsonSerializer.Serialize(report, E2EJson.Default.ProbeReport);

				// A POST is not retried by the client, and a circuit breaker the battery opened closes again in seconds:
				// the report is what the test run reads, so it is sent again rather than lost.
				for (var attempt = 1; ; attempt++)
				{
					try
					{
						using var content = new StringContent(json, Encoding.UTF8, "application/json");
						using var response = await typed.PostAsync($"/e2e/report?head={Head}", content);
						response.EnsureSuccessStatusCode();
						Console.WriteLine($"E2E|REPORT|{(int)response.StatusCode}");
						break;
					}
					catch (Exception exception) when (attempt < ReportAttempts)
					{
						Console.WriteLine($"E2E|REPORT|RETRY|{attempt}|{exception.GetType().Name}: {Flatten(exception)}");
						await Task.Delay(ReportRetryDelay);
					}
				}
			}
			catch (Exception exception)
			{
				Console.WriteLine($"E2E|REPORT|FAIL|{exception.GetType().Name}: {Flatten(exception)}");
			}
			finally
			{
				CurrentTest.Value = null;
			}
		}

		private static async Task RunTestAsync(List<CheckResult> results, int runId, string id, string name, Func<Task<string>> test)
		{
			var watch = Stopwatch.StartNew();
			CurrentTest.Value = id;
			// The test script names the check that began and did not end when the battery hangs.
			Console.WriteLine($"E2E|{id}|BEGIN|{name}");
			string outcome;
			string detail;
			try
			{
				detail = id == FailCheck ? throw new CheckFailedException("failed on purpose: E2E_FAIL_CHECK names this check") : await test();
				outcome = detail.StartsWith("N/A", StringComparison.Ordinal) ? "NA" : "PASS";
			}
			catch (Exception exception)
			{
				outcome = "FAIL";
				detail = $"{exception.GetType().Name}: {Flatten(exception)}";
			}
			finally
			{
				CurrentTest.Value = null;
			}

			var result = new CheckResult(id, name, outcome, Math.Round(watch.Elapsed.TotalSeconds, 2), Truncate(detail, 700));
			results.Add(result);
			Console.WriteLine($"E2E|{id}|{outcome}|{result.Seconds}s|{name}|{result.Detail}");
			Status(battery: $"run {runId}: {results.Count} done, {results.Count(item => item.Outcome == "FAIL")} failed (last {id})");
		}

		private static async Task<string> DownloadAsync(HttpClient client, int size, HttpMethod method)
		{
			var watch = Stopwatch.StartNew();
			using var request = new HttpRequestMessage(method, $"/e2e/bytes?size={size}&seed=3");
			using var response = await client.SendAsync(request);
			response.EnsureSuccessStatusCode();
			var body = await response.Content.ReadAsByteArrayAsync();
			Check(body.Length == size, $"got {body.Length} bytes of {size}");
			Check(Sha(body) == Sha(Pattern(size, 3)), "the bytes differ");
			// Invariant: build/test-scripts/aspire-e2e.py reads the seconds.
			return FormattableString.Invariant($"{size} bytes identical in {watch.Elapsed.TotalSeconds:F1}s");
		}

		private static async Task<string> UploadAsync(HttpClient client, int size)
		{
			var watch = Stopwatch.StartNew();
			var bytes = Pattern(size, 5);
			using var content = new ByteArrayContent(bytes);
			content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
			using var response = await client.PostAsync("/e2e/hash", content);
			response.EnsureSuccessStatusCode();
			var hashed = await JsonAsync(response, E2EJson.Default.Hashed);
			Check(hashed.Length == size, $"the API got {hashed.Length} bytes of {size}");
			Check(hashed.Sha256 == Sha(bytes), "the bytes differ at the API");
			// Invariant: build/test-scripts/aspire-e2e.py reads the seconds.
			return FormattableString.Invariant($"{size} bytes identical at the API in {watch.Elapsed.TotalSeconds:F1}s");
		}

		// Seconds until the API reports the request aborted, or null when it does not within the wait.
		private static async Task<double?> WaitForAbortAsync(HttpClient client, string id, TimeSpan wait)
		{
			var watch = Stopwatch.StartNew();
			while (watch.Elapsed < wait)
			{
				var state = await StateAsync(client);
				if (state.Aborted.Contains(id))
				{
					return watch.Elapsed.TotalSeconds;
				}

				await Task.Delay(300);
			}

			return null;
		}

		// What the AppHost gave the app that the test script compares, by name: the report is printed, logged and published, so
		// nothing else of the environment is in it. The relay ids are shortened. A name matches whatever its case: the AppHost
		// writes an Android head's names in upper case (SERVICES__API__HTTPS__0), and Android's environment is case-sensitive.
		private static SortedDictionary<string, string> Variables()
		{
			var reported = new SortedDictionary<string, string>(StringComparer.Ordinal);
			foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
			{
				if (entry.Key is string name && entry.Value is string value && ReportedVariables.Contains(name, StringComparer.OrdinalIgnoreCase))
				{
					var shortened = name.StartsWith("UNO_ASPIRE", StringComparison.OrdinalIgnoreCase) && value.Length > 8;
					reported[name] = shortened ? $"{value[..4]}...({value.Length} chars)" : value;
				}
			}

			return reported;
		}

		// The names of every variable that may carry an address the AppHost gave: what T32 searches for an address of the host.
		private static IEnumerable<string> AddressVariableNames() =>
			Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(name =>
				name.StartsWith("services__", StringComparison.OrdinalIgnoreCase)
				|| name.StartsWith("API_", StringComparison.OrdinalIgnoreCase)
				|| name.StartsWith("E2E_", StringComparison.OrdinalIgnoreCase)
				|| name.StartsWith("UNO_ASPIRE", StringComparison.OrdinalIgnoreCase)
				|| name.StartsWith("OTEL_", StringComparison.OrdinalIgnoreCase));

		private static string? FindServiceAddress(string scheme)
		{
			foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
			{
				if (string.Equals((string)entry.Key, $"services__api__{scheme}__0", StringComparison.OrdinalIgnoreCase))
				{
					return entry.Value as string;
				}
			}

			return null;
		}

		private static async Task<ApiState> StateAsync(HttpClient client)
		{
			using var response = await client.GetAsync($"/e2e/state?head={Head}");
			return await JsonAsync(response, E2EJson.Default.ApiState);
		}

		private static int Hits(ApiState state, string test, string method)
		{
			var prefix = HitKey.Prefix(Head, test, method);
			return state.HitCounts.Where(entry => entry.Key.StartsWith(prefix, StringComparison.Ordinal)).Sum(entry => entry.Value);
		}

		private static Task<Echo> EchoAsync(HttpResponseMessage response) => JsonAsync(response, E2EJson.Default.Echo);

		private static async Task<T> JsonAsync<T>(HttpResponseMessage response, JsonTypeInfo<T> type)
			where T : class
		{
			var text = await response.Content.ReadAsStringAsync();
			try
			{
				return JsonSerializer.Deserialize(text, type) ?? throw new JsonException("the body is the JSON null");
			}
			catch (JsonException)
			{
				throw new CheckFailedException($"status {(int)response.StatusCode} with a body that is not the expected JSON: '{Truncate(text, 200)}'");
			}
		}

		// A request header as the API saw it, its values joined; null when it did not arrive.
		private static string? RequestHeader(Echo echo, string name) =>
			echo.Headers
				.Where(header => string.Equals(header.Key, name, StringComparison.OrdinalIgnoreCase))
				.Select(header => string.Join(",", header.Value).Replace(" ", "", StringComparison.Ordinal))
				.FirstOrDefault();

		private static void Status(string? battery = null, string? heartbeat = null) =>
			StatusChanged?.Invoke(null, new ProbeStatusEventArgs(battery, heartbeat));

		private static void Check(bool condition, string message)
		{
			if (!condition)
			{
				throw new CheckFailedException(message);
			}
		}

		private static string Flatten(Exception exception)
		{
			var text = new StringBuilder(exception.Message.ReplaceLineEndings(" "));
			for (var inner = exception.InnerException; inner is not null; inner = inner.InnerException)
			{
				text.Append(" <- ").Append(inner.GetType().Name).Append(": ").Append(inner.Message.ReplaceLineEndings(" "));
			}

			return text.ToString();
		}

		private static string Truncate(string text, int length) => text.Length <= length ? text : text[..length] + "...";

		// No Length and no Seek: the content cannot state a Content-Length.
		private sealed class ForwardOnlyStream(byte[] bytes) : Stream
		{
			private int _position;

			public override bool CanRead => true;

			public override bool CanSeek => false;

			public override bool CanWrite => false;

			public override long Length => throw new NotSupportedException();

			public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

			public override int Read(byte[] buffer, int offset, int count)
			{
				var read = Math.Min(Math.Min(count, 8192), bytes.Length - _position);
				Array.Copy(bytes, _position, buffer, offset, read);
				_position += read;
				return read;
			}

			public override void Flush()
			{
			}

			public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

			public override void SetLength(long value) => throw new NotSupportedException();

			public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
		}
	}
}
