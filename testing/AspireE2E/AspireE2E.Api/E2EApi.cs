using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http.Features;

namespace AspireE2E.Api;

// Test-only endpoints for the end-to-end test of Uno.Extensions.Aspire: every hit is recorded with what the API saw.
internal static class E2EApi
{
	private sealed record Hit(int Seq, DateTime Utc, string Head, string Test, string Method, string Scheme, string Host, string Protocol, string Path, string Query, bool HasTraceParent, string? TraceParent);

	private static int _seq;
	private static readonly ConcurrentQueue<Hit> Hits = new();
	private static readonly ConcurrentDictionary<string, JsonNode?> Reports = new();
	private static readonly ConcurrentDictionary<string, JsonObject> Heartbeats = new();
	private static readonly ConcurrentDictionary<string, ConcurrentQueue<string>> Commands = new();
	private static readonly ConcurrentQueue<string> Aborted = new();
	private static readonly ConcurrentQueue<string> Completed = new();

	// The process of each head, as its last request named it: the test script checks that it ends with its head.
	private static readonly ConcurrentDictionary<string, int> Processes = new();

	internal static byte[] Pattern(int size, int seed)
	{
		var bytes = new byte[size];
		for (var i = 0; i < size; i++)
		{
			bytes[i] = (byte)((i * 31 + seed + (i >> 8)) & 0xFF);
		}

		return bytes;
	}

	private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));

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
			await context.Response.WriteAsJsonAsync(new
			{
				method = request.Method,
				scheme = request.Scheme,
				host = request.Host.Value,
				protocol = request.Protocol,
				rawTarget = context.Features.Get<IHttpRequestFeature>()?.RawTarget,
				path = request.Path.Value,
				query = request.QueryString.Value,
				headers = request.Headers.ToDictionary(header => header.Key, header => header.Value.ToArray()),
				bodyLength = body.Length,
				bodySha256 = Sha(body),
				bodyText = isText && body.Length < 8192 ? Encoding.UTF8.GetString(body) : null,
				contentType = request.ContentType,
				hasContentLength = request.ContentLength is not null,
				transferEncoding = request.Headers.TransferEncoding.ToString(),
			}, context.RequestAborted);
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
			return Results.Json(new { length = body.Length, sha256 = Sha(body), contentType = context.Request.ContentType, hasContentLength = context.Request.ContentLength is not null });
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
			return Results.Json(new { id, ms });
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
			Reports[head] = await JsonNode.ParseAsync(context.Request.Body);
			return Results.NoContent();
		});

		// The app's heartbeat: carries the failures since its last success, and takes the next command for the head.
		app.MapPost("/e2e/heartbeat", async (HttpContext context, string head, int n) =>
		{
			var body = await JsonNode.ParseAsync(context.Request.Body) as JsonObject ?? [];
			body["n"] = n;
			body["utc"] = DateTime.UtcNow.ToString("O");
			if (Heartbeats.TryGetValue(head, out var previous) && previous["allFailures"] is JsonArray all)
			{
				previous.Remove("allFailures");
				body["allFailures"] = all;
			}

			var failures = body["allFailures"] as JsonArray ?? [];
			body["allFailures"] = failures;
			if (body["failures"] is JsonArray fresh)
			{
				foreach (var failure in fresh)
				{
					failures.Add(failure?.DeepClone());
				}
			}

			Heartbeats[head] = body;
			var command = Commands.TryGetValue(head, out var queue) && queue.TryDequeue(out var next) ? next : null;
			return Results.Json(new { command });
		});

		app.MapPost("/e2e/command", (string head, string cmd) =>
		{
			Commands.GetOrAdd(head, _ => new()).Enqueue(cmd);
			return Results.NoContent();
		});

		app.MapGet("/e2e/state", (string? head, bool? hits) => Results.Json(new
		{
			reports = Reports.Where(report => head is null || report.Key == head).ToDictionary(report => report.Key, report => report.Value),
			heartbeats = Heartbeats.Where(beat => head is null || beat.Key == head).ToDictionary(beat => beat.Key, beat => (JsonNode?)beat.Value.DeepClone()),
			processes = Processes.Where(process => head is null || process.Key == head).ToDictionary(process => process.Key, process => process.Value),
			apiProcess = Environment.ProcessId,
			aborted = Aborted.ToArray(),
			completed = Completed.Count,
			hitCounts = Hits.Where(hit => head is null || hit.Head == head)
				.GroupBy(hit => $"{hit.Head}|{hit.Test}|{hit.Method}|{hit.Scheme}|{hit.Host}|{hit.Protocol}|trace={hit.HasTraceParent}")
				.OrderBy(group => group.Key)
				.ToDictionary(group => group.Key, group => group.Count()),
			hits = hits == true ? Hits.Where(hit => head is null || hit.Head == head).ToArray() : null,
		}, new JsonSerializerOptions { WriteIndented = true }));

		app.MapPost("/e2e/reset", () =>
		{
			Hits.Clear();
			Reports.Clear();
			Heartbeats.Clear();
			Processes.Clear();
			Aborted.Clear();
			Completed.Clear();
			return Results.NoContent();
		});

		return app;
	}
}
