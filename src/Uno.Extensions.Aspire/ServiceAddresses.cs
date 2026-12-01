using System.Collections;
using Microsoft.Extensions.Configuration;

namespace Uno.Extensions;

/// <summary>
/// The service addresses Aspire passes to the app as <c>services__*</c> environment variables, as configuration keys:
/// <c>services:api:http:0</c> for <c>services__api__http__0</c>.
/// </summary>
/// <remarks>
/// For every service it names, it replaces the whole section of the app's settings: an address of another scheme left
/// in a settings file would otherwise win under <c>https+http</c>. Names are compared ignoring case: an Android app
/// receives them in upper case.
/// <para>
/// A head that cannot reach the AppHost's machine also gets placeholder addresses the dev server relays, as
/// <c>UNO_ASPIRE_RELAYED_SERVICES__*</c> variables. When the app can use the relay, a service's placeholders are its only
/// addresses; otherwise they are ignored. See specs/027-aspire-support/spec.md, "API calls through the dev server".
/// </para>
/// </remarks>
internal sealed class ServiceAddresses : ConfigurationProvider, IConfigurationSource
{
	private const string Prefix = "services__";
	private const string SectionPrefix = "services:";

	// Set by Uno.Extensions.Aspire.Hosting; keep the two in step.
	internal const string RelayedPrefix = "UNO_ASPIRE_RELAYED_SERVICES__";

	private readonly HashSet<string> _services = new(StringComparer.OrdinalIgnoreCase);

	/// <param name="useRelayedAddresses">Whether the app can call a placeholder address through the dev server.</param>
	internal ServiceAddresses(bool useRelayedAddresses = false)
	{
		var relayed = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
		{
			if (variable.Key is not string name || variable.Value is not string { Length: > 0 } address)
			{
				continue;
			}

			if (name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
			{
				Add(Data, ToKey(name), address);
			}
			else if (useRelayedAddresses && name.StartsWith(RelayedPrefix, StringComparison.OrdinalIgnoreCase))
			{
				Add(relayed, ToKey(string.Concat(Prefix, name.AsSpan(RelayedPrefix.Length))), address);
			}
		}

		// A relayed service is called through the dev server only: its other addresses are ones the app cannot reach.
		var relayedServices = relayed.Keys.Select(ServiceName).ToHashSet(StringComparer.OrdinalIgnoreCase);
		foreach (var key in Data.Keys.Where(key => relayedServices.Contains(ServiceName(key))).ToList())
		{
			Data.Remove(key);
		}

		foreach (var (key, address) in relayed)
		{
			Data[key] = address;
		}

		foreach (var key in Data.Keys)
		{
			_services.Add(ServiceName(key));
		}
	}

	/// <summary>
	/// Whether the Aspire AppHost gave the app placeholder addresses: only then is there anything for the dev server to relay.
	/// </summary>
	internal static bool HasRelayedAddresses()
	{
		foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
		{
			if (variable.Key is string name
				&& name.StartsWith(RelayedPrefix, StringComparison.OrdinalIgnoreCase)
				&& variable.Value is string { Length: > 0 })
			{
				return true;
			}
		}

		return false;
	}

	private static string ToKey(string variable) => variable.Replace("__", ConfigurationPath.KeyDelimiter, StringComparison.Ordinal);

	// A variable with no service name is ignored.
	private static void Add(IDictionary<string, string?> addresses, string key, string address)
	{
		if (ServiceName(key).Length > 0)
		{
			addresses[key] = address;
		}
	}

	private static void Add(Dictionary<string, string> addresses, string key, string address)
	{
		if (ServiceName(key).Length > 0)
		{
			addresses[key] = address;
		}
	}

	// Fixed once built, with no reload: one instance can serve every configuration built from it.
	public IConfigurationProvider Build(IConfigurationBuilder builder) => this;

	// A key it does not have under a service it names reads as unset, hiding the settings' value.
	public override bool TryGet(string key, out string? value) =>
		base.TryGet(key, out value) || IsReplaced(key);

	public override IEnumerable<string> GetChildKeys(IEnumerable<string> earlierKeys, string? parentPath) =>
		base.GetChildKeys(parentPath is not null && IsReplaced(parentPath) ? [] : earlierKeys, parentPath);

	// Every configuration read reaches this provider first, since it is the last source.
	private bool IsReplaced(string path) =>
		_services.Count > 0
		&& path.StartsWith(SectionPrefix, StringComparison.OrdinalIgnoreCase)
		&& _services.Contains(ServiceName(path));

	private static string ServiceName(string path)
	{
		var rest = path.AsSpan(SectionPrefix.Length);
		var end = rest.IndexOf(ConfigurationPath.KeyDelimiter);
		return (end < 0 ? rest : rest[..end]).ToString();
	}
}
