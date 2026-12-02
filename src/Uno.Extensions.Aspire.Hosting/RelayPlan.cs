namespace Aspire.Hosting;

/// <summary>
/// What a head that cannot reach the host's loopback gets so the dev server relays its calls.
/// See specs/027-aspire-support/spec.md, "API calls through the dev server".
/// </summary>
/// <param name="Variables">The variables written into the app: a placeholder address for each relayed endpoint.</param>
/// <param name="Targets">From a placeholder origin to the address it stands for, for the dev server add-in.</param>
internal sealed record RelayPlan(
	IReadOnlyDictionary<string, string> Variables,
	IReadOnlyDictionary<string, string> Targets);
