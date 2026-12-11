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

// A heartbeat that did not get through, as the app kept it until the next one that did.
internal sealed record HeartbeatFailure(int N, string Utc, double Seconds, string Type, string Message);

// The app's heartbeat: the failures since the last one that got through.
internal sealed record Heartbeat(IReadOnlyList<HeartbeatFailure> Failures, string Label);

// The API's answer to a heartbeat: the next command for the head ("rerun", "exit"), if any.
internal sealed record HeartbeatReply(string? Command);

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

// A request the API received under /e2e.
internal sealed record Hit(
	int Seq,
	DateTime Utc,
	string Head,
	string Test,
	string Method,
	string Scheme,
	string Host,
	string Protocol,
	string Path,
	string Query,
	bool HasTraceParent,
	string? TraceParent);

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
[JsonSerializable(typeof(Heartbeat))]
[JsonSerializable(typeof(HeartbeatReply))]
[JsonSerializable(typeof(ProbeReport))]
[JsonSerializable(typeof(ApiState))]
internal sealed partial class E2EJson : JsonSerializerContext
{
}
