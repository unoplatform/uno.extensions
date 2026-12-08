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
/// </remarks>
internal sealed class ServiceAddresses : ConfigurationProvider, IConfigurationSource
{
	private const string Prefix = "services__";
	private const string SectionPrefix = "services:";

	private readonly HashSet<string> _services = new(StringComparer.OrdinalIgnoreCase);

	internal ServiceAddresses()
	{
		foreach (DictionaryEntry variable in Environment.GetEnvironmentVariables())
		{
			if (variable.Key is not string name
				|| !name.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase)
				|| variable.Value is not string { Length: > 0 } address)
			{
				continue;
			}

			var key = name.Replace("__", ConfigurationPath.KeyDelimiter, StringComparison.Ordinal);
			var service = ServiceName(key);
			if (service.Length > 0)
			{
				Data[key] = address;
				_services.Add(service);
			}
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
