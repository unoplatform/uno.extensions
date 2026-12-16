using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using AspireE2E.Contracts;
using static AspireE2E.Contracts.Payloads;
using Microsoft.AspNetCore.Http.Features;

namespace AspireE2E.Api;

// Test-only endpoints for the end-to-end test of Uno.Extensions.Aspire: every hit is recorded with what the API saw.
internal static class E2EApi
{
	private static int _seq;
	private static readonly ConcurrentQueue<Hit> Hits = new();
	private static readonly ConcurrentDictionary<string, ProbeReport> Reports = new();
	private static readonly ConcurrentDictionary<string, HeartbeatState> Heartbeats = new();
	private static readonly ConcurrentQueue<string> Aborted = new();
	private static readonly ConcurrentQueue<string> Completed = new();

	// The process of each head, as its last request named it: the test script checks that it ends with its head.
	private static readonly ConcurrentDictionary<string, int> Processes = new();

	// T31's barriers, by the group the probe makes up for each run of the check (BarrierTiming).
	private static readonly ConcurrentDictionary<string, HoldBarrier> Barriers = new();

	// More than any check asks for, so a wrong count cannot hold calls by the thousand.
	private const int MaxBarrierCount = 100;

	internal static WebApplication MapE2E(this WebApplication app)
	{
		app.Use(async (context, next) =>
		{
			var request = context.Request;
			if (request.Path.StartsWithSegments("/e2e") && !request.Path.StartsWithSegments("/e2e/state"))
			{
				if (request.Headers["X-E2E-Head"].ToString() is { Length: > 0 } head
					&& int.TryParse(request.Headers["X-E2E-Process"].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var processId))
				{
					Processes[head] = processId;
				}

				Hits.Enqueue(new Hit(
					Interlocked.Increment(ref _seq),
					DateTime.UtcNow,
					request.Headers["X-E2E-Head"].ToString(),
					request.Headers["X-E2E-Process"].ToString(),
					request.Headers["X-E2E-Test"].ToString(),
					request.Method,
					request.Scheme,
					request.Host.Value ?? "",
					request.Protocol,
					context.Features.Get<IHttpRequestFeature>()?.RawTarget ?? request.Path,
					request.QueryString.Value ?? "",
					request.Headers.ContainsKey("traceparent"),
					request.Headers["traceparent"].ToString()));
			}

			await next();
		});

		app.MapMethods("/e2e/echo/{**rest}", ["GET", "POST", "PUT", "PATCH", "DELETE", "HEAD", "OPTIONS"], async (HttpContext context) =>
		{
			var request = context.Request;
			context.Response.Headers["X-Reply"] = "one";
			context.Response.Headers.Append("X-Reply-Multi", "a");
			context.Response.Headers.Append("X-Reply-Multi", "b");

			if (HttpMethods.IsHead(request.Method))
			{
				context.Response.ContentType = "application/json";
				context.Response.ContentLength = 4321;
				return;
			}

			using var buffer = new MemoryStream();
			await request.Body.CopyToAsync(buffer, context.RequestAborted);
			var body = buffer.ToArray();
			var isText = (request.ContentType ?? "").Contains("json") || (request.ContentType ?? "").Contains("text");
			var echo = new Echo(
				request.Method,
				request.Scheme,
				request.Host.Value,
				request.Protocol,
				context.Features.Get<IHttpRequestFeature>()?.RawTarget,
				request.Path.Value,
				request.QueryString.Value,
				request.Headers.ToDictionary(header => header.Key, header => header.Value.Select(value => value ?? "").ToArray()),
				body.Length,
				Sha(body),
				isText && body.Length < 8192 ? Encoding.UTF8.GetString(body) : null,
				request.ContentType,
				request.ContentLength is not null,
				request.Headers.TransferEncoding.ToString());
			await context.Response.WriteAsJsonAsync(echo, E2EJson.Default.Echo, cancellationToken: context.RequestAborted);
		});

		app.MapMethods("/e2e/status/{code:int}", ["GET", "POST", "PUT", "DELETE"], async (int code, HttpContext context) =>
		{
			context.Response.StatusCode = code;
			if (code is not (204 or 304) && code >= 200)
			{
				await context.Response.WriteAsync($"status {code}");
			}
		});

		app.MapMethods("/e2e/flaky", ["GET", "POST"], () => Results.StatusCode(503));

		// An absolute Location to this API (which the relay writes back as a placeholder), a relative one, or any other address.
		app.MapGet("/e2e/redirect", (HttpContext context, string to, int? code, string? kind) =>
		{
			var location = kind switch
			{
				"relative" => to,
				"external" => to,
				_ => $"{context.Request.Scheme}://{context.Request.Host}{to}",
			};
			context.Response.StatusCode = code ?? 302;
			context.Response.Headers.Location = location;
		});

		app.MapMethods("/e2e/bytes", ["GET", "POST"], (int size, int? seed) => Results.Bytes(Pattern(size, seed ?? 7), "application/octet-stream"));

		app.MapPost("/e2e/hash", async (HttpContext context) =>
		{
			using var buffer = new MemoryStream();
			await context.Request.Body.CopyToAsync(buffer, context.RequestAborted);
			var body = buffer.ToArray();
			return Results.Json(new Hashed(body.Length, Sha(body), context.Request.ContentType, context.Request.ContentLength is not null), E2EJson.Default.Hashed);
		});

		// Always gzip, whatever Accept-Encoding says: whoever makes the call has to decompress it.
		app.MapGet("/e2e/gzip", async (HttpContext context, int? size) =>
		{
			var text = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("the quick brown fox jumps over the lazy dog. ", (size ?? 45000) / 45)));
			using var compressed = new MemoryStream();
			await using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
			{
				await gzip.WriteAsync(text);
			}

			context.Response.Headers.ContentEncoding = "gzip";
			context.Response.Headers["X-Uncompressed-Sha"] = Sha(text);
			context.Response.ContentType = "text/plain; charset=utf-8";
			await context.Response.Body.WriteAsync(compressed.ToArray());
		});

		app.MapMethods("/e2e/delay", ["GET", "POST"], async (HttpContext context, int ms, string? id) =>
		{
			try
			{
				await Task.Delay(ms, context.RequestAborted);
			}
			catch (OperationCanceledException)
			{
				Aborted.Enqueue(id ?? "?");
				throw;
			}

			Completed.Enqueue(id ?? "?");
			return Results.Json(new Delayed(id, ms), E2EJson.Default.Delayed);
		});

		// T31: holds the calls of a group until `count` of them are held at once (BarrierTiming).
		app.MapPost("/e2e/barrier", async (HttpContext context, string group, int count, string? id) =>
		{
			if (count is < 1 or > MaxBarrierCount)
			{
				return Results.BadRequest($"count must be between 1 and {MaxBarrierCount}");
			}

			var barrier = Barriers.GetOrAdd(group, _ => new HoldBarrier(count));
			var held = Stopwatch.StartNew();
			var (wasHeld, reached, atOnce) = await barrier.PassAsync(context.RequestAborted);
			return Results.Json(new BarrierPassed(id, wasHeld, reached, atOnce, (int)held.ElapsedMilliseconds), E2EJson.Default.BarrierPassed);
		});

		// No Content-Length: chunks sent over time, then the end.
		app.MapGet("/e2e/chunked", async (HttpContext context, int? n, int? ms) =>
		{
			context.Response.ContentType = "text/event-stream";
			for (var i = 0; i < (n ?? 5); i++)
			{
				await context.Response.WriteAsync($"data: chunk {i}\n\n", context.RequestAborted);
				await context.Response.Body.FlushAsync(context.RequestAborted);
				await Task.Delay(ms ?? 200, context.RequestAborted);
			}
		});

		app.MapGet("/e2e/cookie/set", (HttpContext context) =>
		{
			context.Response.Headers.Append("Set-Cookie", "e2e-a=1; Path=/");
			context.Response.Headers.Append("Set-Cookie", "e2e-b=2; Path=/; HttpOnly");
			return Results.Text("set");
		});

		app.MapGet("/e2e/cookie/get", (HttpContext context) =>
		{
			var cookie = context.Request.Headers.Cookie.ToString();
			context.Response.Headers["X-E2E-Seen-Cookie"] = cookie.Length == 0 ? "(none)" : cookie;
			return Results.Text(cookie.Length == 0 ? "(none)" : cookie);
		});

		app.MapGet("/e2e/etag", (HttpContext context) =>
		{
			context.Response.Headers.ETag = "\"v1\"";
			context.Response.Headers.CacheControl = "max-age=60";
			context.Response.Headers.ContentDisposition = "attachment; filename=\"e2e.bin\"";
			context.Response.Headers.LastModified = "Wed, 09 Dec 2026 00:00:00 GMT";
			if (context.Request.Headers.IfNoneMatch.ToString() == "\"v1\"")
			{
				return Results.StatusCode(304);
			}

			return Results.Bytes(Pattern(256, 1), "image/png");
		});

		app.MapGet("/api/weatherforecast", () => Enumerable.Range(1, 5).Select(index => new
		{
			date = DateOnly.FromDateTime(DateTime.Now.AddDays(index)),
			temperatureC = 20 + index,
			summary = "Mild",
		}));

		app.MapPost("/e2e/report", async (HttpContext context, string head) =>
		{
			if (await context.Request.ReadFromJsonAsync(E2EJson.Default.ProbeReport, context.RequestAborted) is not { } report)
			{
				return Results.BadRequest("no report in the body");
			}

			Reports[head] = report;
			return Results.NoContent();
		});

		// The app's heartbeat: carries the failures since its last success.
		app.MapPost("/e2e/heartbeat", async (HttpContext context, string head, int n) =>
		{
			if (await context.Request.ReadFromJsonAsync(E2EJson.Default.Heartbeat, context.RequestAborted) is not { } beat)
			{
				return Results.BadRequest("no heartbeat in the body");
			}

			var utc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
			Heartbeats.AddOrUpdate(
				head,
				_ => new HeartbeatState(n, utc, beat.Label, beat.Failures, beat.Failures),
				(_, previous) => new HeartbeatState(n, utc, beat.Label, beat.Failures, [.. previous.AllFailures, .. beat.Failures]));
			return Results.NoContent();
		});

		app.MapGet("/e2e/state", (string? head, bool? hits) => Results.Json(
			new ApiState(
				Reports.Where(report => head is null || report.Key == head).ToDictionary(report => report.Key, report => report.Value),
				Heartbeats.Where(beat => head is null || beat.Key == head).ToDictionary(beat => beat.Key, beat => beat.Value),
				Processes.Where(process => head is null || process.Key == head).ToDictionary(process => process.Key, process => process.Value),
				Environment.ProcessId,
				Aborted.ToArray(),
				Completed.Count,
				Hits.Where(hit => head is null || hit.Head == head)
					.GroupBy(HitKey.Of)
					.OrderBy(group => group.Key)
					.ToDictionary(group => group.Key, group => group.Count()),
				hits == true ? Hits.Where(hit => head is null || hit.Head == head).ToArray() : null),
			E2EJson.Default.ApiState));

		app.MapPost("/e2e/reset", () =>
		{
			Hits.Clear();
			Reports.Clear();
			Heartbeats.Clear();
			Processes.Clear();
			Aborted.Clear();
			Completed.Clear();
			Barriers.Clear();
			return Results.NoContent();
		});

		return app;
	}

	// The calls of one group of T31: see BarrierTiming.
	private sealed class HoldBarrier(int count)
	{
		private readonly TaskCompletionSource<(bool Reached, int AtOnce)> _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
		private int _arrived;
		private int _held;

		// Held: whether the call waited at the barrier; Reached and AtOnce: whether the count was held at the release, and
		// how many were.
		internal async Task<(bool Held, bool Reached, int AtOnce)> PassAsync(CancellationToken cancellation)
		{
			var arrived = Interlocked.Increment(ref _arrived);
			if (arrived > count)
			{
				return (false, true, count);
			}

			Interlocked.Increment(ref _held);
			if (arrived == 1)
			{
				_ = ReleaseAfterAsync(BarrierTiming.HoldTimeout);
			}

			if (arrived == count)
			{
				_ = ReleaseAfterAsync(BarrierTiming.Linger);
			}

			try
			{
				var (reached, atOnce) = await _released.Task.WaitAsync(cancellation);
				return (true, reached, atOnce);
			}
			catch (OperationCanceledException)
			{
				// A call its client gave up on is no longer held: the others are released all the same.
				Interlocked.Decrement(ref _held);
				throw;
			}
		}

		// The first of the two to end releases the calls.
		private async Task ReleaseAfterAsync(TimeSpan delay)
		{
			try
			{
				await Task.Delay(delay);
				var held = Volatile.Read(ref _held);
				_released.TrySetResult((held >= count, held));
			}
			catch (Exception exception)
			{
				_released.TrySetException(exception);
			}
		}
	}
}
