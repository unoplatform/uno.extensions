namespace Aspire.Hosting;

/// <summary>
/// What a head without a process environment receives from the environment Aspire resolved for it.
/// </summary>
/// <param name="Variables">The variables written into the app.</param>
/// <param name="SecretNames">Names of the variables written whose value holds a secret.</param>
internal sealed record BakePlan(
	IReadOnlyDictionary<string, string> Variables,
	IReadOnlyList<string> SecretNames)
{
	/// <summary>Placeholder origins and their local destinations; null for heads that do not use the HTTP relay.</summary>
	public IReadOnlyDictionary<string, string>? RelayTargets { get; init; }

	/// <summary>
	/// Variables left out because their address is an <c>https</c> one on the host's loopback, which the head does not trust.
	/// </summary>
	public IReadOnlyList<string> LeftOutUntrusted { get; init; } = [];

	/// <summary>
	/// Services the head gets no address for, because every address was left out as untrusted.
	/// </summary>
	public IReadOnlyList<string> UnreachableServices { get; init; } = [];

	/// <summary>
	/// Names of the variables whose value is an endpoint of a resource in the model, in their name before the head changes it.
	/// </summary>
	public IReadOnlySet<string> EndpointNames { get; init; } = new HashSet<string>();

	/// <summary>
	/// Variables left out because the head cannot carry them, each with the reason.
	/// </summary>
	public IReadOnlyList<string> LeftOutUnwritable { get; init; } = [];

	/// <summary>
	/// Characters a value cannot have, because the head cannot carry them.
	/// </summary>
	public string UnwritableValueCharacters { get; init; } = string.Empty;
}
