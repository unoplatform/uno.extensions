using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AspireE2E.Contracts;

// The JSON the probe app and the API exchange, and what the test script reads from GET /e2e/state.
// Compiled into both projects, so the two sides cannot drift apart.

// What the API saw of a request to /e2e/echo.
internal sealed record Echo(
	string Method,
	string Scheme,
	string? Host,
	string Protocol,
	string? RawTarget,
	string? Path,
	string? Query,
	Dictionary<string, string[]> Headers,
	int BodyLength,
	string BodySha256,
	string? BodyText,
	string? ContentType,
	bool HasContentLength,
	string TransferEncoding);

// What the API received on /e2e/hash.
internal sealed record Hashed(int Length, string Sha256, string? ContentType, bool HasContentLength);

// The answer of /e2e/delay, once the delay is over.
// Partial, as is CheckResult: in the app, Uno.Extensions generates key equality for a record with an Id.
internal sealed partial record Delayed(string? Id, int Ms);

// T31's barrier, POST /e2e/barrier?group=&count=: the API holds each call of a group until `count` of them are held at
// once, then releases them together Linger later; when fewer arrive, it releases them HoldTimeout after the first one. A
// call that arrives past the count goes straight through. Here so that the probe names the same limits as the API.
internal static class BarrierTiming
{
	// Under the typed client's 10 s attempt timeout, with room for each call's way to the API and back; the 32 calls of
	// T31 have all arrived within a second in every run so far.
	internal static readonly TimeSpan HoldTimeout = TimeSpan.FromSeconds(5);

	// How long the calls stay held once the count is reached: the calls the relay refuses were sent with the 32 and must
	// reach the dev server before a slot is freed. A margin, not a measurement: they arrive within milliseconds.
	internal static readonly TimeSpan Linger = TimeSpan.FromSeconds(1);
}

// The answer of POST /e2e/barrier. Held: the call waited at the barrier (false: it arrived past the count and went straight
// through). Reached: the count was held at once when the barrier released. AtOnce: how many it held then. HeldMs: how long
// the API held this call.
internal sealed partial record BarrierPassed(string? Id, bool Held, bool Reached, int AtOnce, int HeldMs);

// A heartbeat that did not get through, as the app kept it until the next one that did.
internal sealed record HeartbeatFailure(int N, string Utc, double Seconds, string Type, string Message);

// The app's heartbeat: the failures since the last one that got through.
internal sealed record Heartbeat(IReadOnlyList<HeartbeatFailure> Failures, string Label);

// The last heartbeat of a head, with every failure it reported since the API started.
internal sealed record HeartbeatState(int N, string Utc, string Label, IReadOnlyList<HeartbeatFailure> Failures, IReadOnlyList<HeartbeatFailure> AllFailures);

// One check of the battery. Outcome is PASS, FAIL or NA.
internal sealed partial record CheckResult(string Id, string Name, string Outcome, double Seconds, string Detail);

// The report of a run of the battery, which the app posts to /e2e/report.
internal sealed record ProbeReport(
	string Head,
	int Run,
	bool Relayed,
	string Environment,
	string StartedUtc,
	double Seconds,
	int Passed,
	string[] Failed,
	string Runtime,
	string Os,
	int ProcessId,
	SortedDictionary<string, string> Variables,
	CheckResult[] Results);

// A request the API received under /e2e. Process: the app's process id, as its X-E2E-Process header gave it.
internal sealed record Hit(
	int Seq,
	DateTime Utc,
	string Head,
	string Process,
	string Test,
	string Method,
	string Scheme,
	string Host,
	string Protocol,
	string Path,
	string Query,
	bool HasTraceParent,
	string? TraceParent);

// The key of a count in GET /e2e/state's hitCounts: head|test|method|scheme|host|protocol|trace=<bool>. The probe, and the
// test script of a relayed head, add up the counts of one head, test and method by the key's start.
internal static class HitKey
{
	internal static string Of(Hit hit) => $"{hit.Head}|{hit.Test}|{hit.Method}|{hit.Scheme}|{hit.Host}|{hit.Protocol}|trace={hit.HasTraceParent}";

	internal static string Prefix(string head, string test, string method) => $"{head}|{test}|{method}|";
}

// GET /e2e/state: everything the API recorded.
internal sealed record ApiState(
	Dictionary<string, ProbeReport> Reports,
	Dictionary<string, HeartbeatState> Heartbeats,
	Dictionary<string, int> Processes,
	int ApiProcess,
	string[] Aborted,
	int Completed,
	Dictionary<string, int> HitCounts,
	Hit[]? Hits);

[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(Echo))]
[JsonSerializable(typeof(Hashed))]
[JsonSerializable(typeof(Delayed))]
[JsonSerializable(typeof(BarrierPassed))]
[JsonSerializable(typeof(Heartbeat))]
[JsonSerializable(typeof(ProbeReport))]
[JsonSerializable(typeof(ApiState))]
internal sealed partial class E2EJson : JsonSerializerContext
{
}

// The bodies the probe sends and asks for, the same on both sides, and their hash.
internal static class Payloads
{
	internal static byte[] Pattern(int size, int seed)
	{
		var bytes = new byte[size];
		for (var i = 0; i < size; i++)
		{
			bytes[i] = (byte)((i * 31 + seed + (i >> 8)) & 0xFF);
		}

		return bytes;
	}

	internal static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes));
}
