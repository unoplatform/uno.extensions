using System.Diagnostics.CodeAnalysis;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.Logging;
using Uno.Extensions.Aspire.DevServer;

namespace Aspire.Hosting;

/// <summary>
/// Writes the environment of a head that has no process environment into a file the app's build reads.
/// </summary>
/// <remarks>
/// The build logic of Uno.Extensions.Aspire reads the file from the app's obj folder, so every Debug build of the app finds it.
/// See specs/027-aspire-support/spec.md, "Baking the environment".
/// </remarks>
[Experimental(UnoAppDiagnostics.ExperimentalId)]
internal static partial class BakedEnvironment
{
	internal const string ModifiableAssembliesVariable = "DOTNET_MODIFIABLE_ASSEMBLIES";
	internal const string ServerUrlsVariable = "ASPNETCORE_URLS";
	internal const string EnvironmentVariable = "DOTNET_ENVIRONMENT";

	// Part of the file name. Uno.Extensions.Aspire warns about a file of another version instead of reading it.
	// The format includes LeaseRenewal and the build's lease: changing either changes the version.
	internal const string FormatVersion = "v1";

	private const string ServicePrefix = "services__";
	private const string OtlpExporterPrefix = "OTEL_EXPORTER_OTLP_";
	private const string HeadersSuffix = "HEADERS";
	private const string ValuesTarget = "GetEnvironment";
	private const string TemporarySuffix = ".tmp";

	// For the head's process (the dev server, dotnet run), not written into the app.
	private static readonly HashSet<string> ProcessOnlyNames = new(StringComparer.Ordinal) { ModifiableAssembliesVariable, ServerUrlsVariable, EnvironmentVariable };

	// Every Debug build gets them, and anyone with the app can read them: see specs/027-aspire-support/spec.md, "Baking the environment".
	internal static BakePlan Plan(IEnumerable<(string Name, object? Unprocessed, string Processed)> environment)
	{
		var variables = new SortedDictionary<string, string>(StringComparer.Ordinal);
		var secretNames = new List<string>();
		var endpointNames = new HashSet<string>(StringComparer.Ordinal);

		foreach (var (name, unprocessed, processed) in environment)
		{
			if (ProcessOnlyNames.Contains(name) || IsOtlpHeaders(name))
			{
				continue;
			}

			variables[name] = processed;
			if (ContainsSecret(unprocessed))
			{
				secretNames.Add(name);
			}

			if (IsEndpoint(unprocessed))
			{
				endpointNames.Add(name);
			}
		}

		return new BakePlan(variables, secretNames) { EndpointNames = endpointNames };
	}

	/// <summary>
	/// Whether the variable holds headers of the OpenTelemetry exporter, which carry the dashboard's key: never written into the app.
	/// </summary>
	private static bool IsOtlpHeaders(string name) =>
		name.StartsWith(OtlpExporterPrefix, StringComparison.OrdinalIgnoreCase) && name.EndsWith(HeadersSuffix, StringComparison.OrdinalIgnoreCase);

	/// <summary>
	/// The browser takes the values as they are, except a quote or a backslash: Uno.Wasm.Bootstrap before 10.0.98 writes
	/// them into a JavaScript string without escaping them.
	/// </summary>
	internal static BakePlan ForWebAssembly(BakePlan plan) => plan with { UnwritableValueCharacters = "\"\\" };

	/// <summary>
	/// Replaces local service addresses with DevServer placeholders. The emulator never gets a direct loopback route.
	/// </summary>
	internal static BakePlan ForAndroid(BakePlan plan) => ForRelayedMobile(plan, android: true);

	/// <summary>On physical iOS, relay local origins but preserve case and the Apple bundler constraints.</summary>
	internal static BakePlan ForIOSDevice(BakePlan plan) => ForRelayedMobile(plan, android: false) with { UnwritableValueCharacters = "\\" };

	private static BakePlan ForRelayedMobile(BakePlan plan, bool android)
	{
		var relay = ForTheDevServer(plan);
		var variables = new SortedDictionary<string, string>(StringComparer.Ordinal);
		var omitted = new List<string>();
		// An endpoint alias such as API_HTTPS must resolve to the same destination as its services__ entry.
		var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
		foreach (var (placeholder, origin) in relay.Targets)
		{
			aliases.TryAdd(origin, placeholder);
		}

		foreach (var (name, value) in plan.Variables)
		{
			var baked = value;
			if (IsLoopbackAddress(value, out var uri))
			{
				if (!relay.Variables.TryGetValue(name, out var placeholder)
					&& !aliases.TryGetValue(uri.GetLeftPart(UriPartial.Authority), out placeholder))
				{
					// Arbitrary environment variables cannot authorize another destination.
					omitted.Add($"{name} (loopback URL without a referenced service)");
					continue;
				}

				// Preserve the alias's escaped path and query rather than treating it as a new origin.
				baked = uri.PathAndQuery == "/" && uri.Fragment.Length == 0 && !value.EndsWith('/')
					? placeholder
					: placeholder + uri.PathAndQuery + uri.Fragment;
			}

			if (!variables.TryAdd(android ? name.ToUpperInvariant() : name, baked))
			{
				throw new DistributedApplicationException($"The environment variable '{name}' cannot be written into the Android app: another one differs from it only by case.");
			}
		}

		return plan with { Variables = variables, RelayTargets = relay.Targets, LeftOutUnwritable = omitted };
	}

	/// <summary>
	/// What an iOS simulator can use. It shares the host's loopback, so an address there stays as it is, but is left
	/// out over <c>https</c>, whose development certificate the simulator does not trust.
	/// </summary>
	/// <remarks>
	/// The bundler writes a value into C source without escaping its backslashes, so a value with one cannot be written.
	/// </remarks>
	internal static BakePlan ForIOSSimulator(BakePlan plan)
	{
		var variables = new SortedDictionary<string, string>(StringComparer.Ordinal);
		var leftOutUntrusted = new List<string>();
		foreach (var (name, value) in plan.Variables)
		{
			if (IsLoopbackAddress(value, out var uri) && uri.Scheme == Uri.UriSchemeHttps)
			{
				leftOutUntrusted.Add(name);
				continue;
			}

			variables.Add(name, value);
		}

		return plan with
		{
			Variables = variables,
			UnwritableValueCharacters = "\\",
			LeftOutUntrusted = leftOutUntrusted,
			UnreachableServices = ServicesWithoutAddress(leftOutUntrusted, variables.Keys),
		};
	}

	/// <summary>
	/// Leaves out the variables the head cannot carry, with the reason. A service address that cannot be written stops the start
	/// instead: the app would not reach that service.
	/// </summary>
	internal static BakePlan WithoutUnwritable(string headName, BakePlan plan)
	{
		var variables = new SortedDictionary<string, string>(StringComparer.Ordinal);
		var leftOutUnwritable = new List<string>(plan.LeftOutUnwritable);
		foreach (var (name, value) in plan.Variables)
		{
			if (Unwritable(name, value, plan.UnwritableValueCharacters) is not { } reason)
			{
				variables[name] = value;
			}
			else if (IsServiceAddress(plan, name))
			{
				throw new DistributedApplicationException($"The environment variable '{name}' of '{headName}' cannot be written into the app: {reason}.");
			}
			else
			{
				leftOutUnwritable.Add($"{name} ({reason})");
			}
		}

		return plan with { Variables = variables, LeftOutUnwritable = leftOutUnwritable };
	}

	/// <summary>
	/// Whether the variable is a service address: <c>services__&lt;service&gt;__&lt;endpoint&gt;__&lt;index&gt;</c> in any case, or
	/// a variable Aspire set to an endpoint, such as <c>API_HTTP</c>.
	/// </summary>
	internal static bool IsServiceAddress(BakePlan plan, string name) =>
		name.StartsWith(ServicePrefix, StringComparison.OrdinalIgnoreCase) || plan.EndpointNames.Contains(name);

	/// <summary>
	/// The service addresses on the host's loopback, as placeholders the dev server relays: one for each endpoint, with the
	/// scheme of the address it stands for. Taken from the plan before it is made for the head, which may leave some out.
	/// </summary>
	/// <remarks>
	/// Every <c>services__</c> variable is treated as a service address, whether it passed the allow-list or was opted in.
	/// Only whole service origins may be authorized; a base path is not an origin-level grant.
	/// </remarks>
	internal static RelayPlan ForTheDevServer(BakePlan plan)
	{
		var variables = new SortedDictionary<string, string>(StringComparer.Ordinal);
		var targets = new SortedDictionary<string, string>(StringComparer.Ordinal);
		foreach (var (name, value) in plan.Variables)
		{
			if (!name.StartsWith(ServicePrefix, StringComparison.OrdinalIgnoreCase)
				|| !IsLoopbackAddress(value, out var uri))
			{
				continue;
			}

			if (uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.UserInfo.Length != 0)
			{
				throw new DistributedApplicationException($"The local service address '{name}' must be an HTTP or HTTPS origin without credentials, a base path, query or fragment to use the dev server relay.");
			}

			var endpoint = name[ServicePrefix.Length..];
			var placeholder = $"{uri.Scheme}://{PlaceholderHost(endpoint)}";
			if (!targets.TryAdd(placeholder, uri.GetLeftPart(UriPartial.Authority)))
			{
				throw new DistributedApplicationException(
					$"The service address '{name}' cannot be relayed by the dev server: another one gets the same placeholder, '{placeholder}'. Rename one of the two services or endpoints.");
			}

			variables[name] = placeholder;
		}

		return new RelayPlan(variables, targets);
	}

	// "api__https__0" gets "api-https-0.uno-relay.invalid": a host name takes letters, digits and hyphens, in labels of 63.
	private static string PlaceholderHost(string endpoint)
	{
		var label = NotInAHostName().Replace(endpoint.Replace("__", "-", StringComparison.Ordinal).ToLowerInvariant(), "-").Trim('-');
		if (label.Length > MaxHostLabelLength)
		{
			label = label[..MaxHostLabelLength].TrimEnd('-');
		}

		return label + ServiceRelayFile.PlaceholderSuffix;
	}

	/// <summary>
	/// Where the head's values are written. Uno.Extensions.Aspire reads the same path and format: keep the two in step,
	/// and change <see cref="FormatVersion"/> with the format so a mismatched client warns instead of reading it.
	/// </summary>
	internal static string ValuesPath(UnoHeadResource head) =>
		Path.Join(head.Project.ProjectDirectory, "obj", "uno-aspire",
			head is UnoDeviceResource ? Path.Join("devices", head.TelemetryRelayId) : string.Empty,
			$"{head.TargetFramework}.{FormatVersion}.values.proj");

	/// <summary>
	/// The project that returns the values, called by the app's build.
	/// </summary>
	internal static string CreateValues(string headName, BakePlan plan)
	{
		var items = new XElement("ItemGroup");
		foreach (var (name, value) in plan.Variables)
		{
			if (Unwritable(name, value, plan.UnwritableValueCharacters) is { } reason)
			{
				throw new DistributedApplicationException($"The environment variable '{name}' of '{headName}' cannot be written into the app: {reason}.");
			}

			items.Add(new XElement("_UnoAspireEnvironment", new XAttribute("Include", name), new XAttribute("Value", EscapeForMSBuild(value))));
		}

		return new XElement(
			"Project",
			items,
			new XElement("Target", new XAttribute("Name", ValuesTarget), new XAttribute("Returns", "@(_UnoAspireEnvironment)"))).ToString();
	}

	// Never leaves a half-written file for a build to read.
	internal static void Write(string headName, string path, string content)
	{
		try
		{
			Directory.CreateDirectory(Path.GetDirectoryName(path) ?? throw new ArgumentException("The path has no directory.", nameof(path)));
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			throw new DistributedApplicationException($"The environment of '{headName}' could not be written to '{path}': {exception.Message}", exception);
		}

		// Unique per write: two heads of one app may write the same file at once.
		var temporaryPath = $"{path}.{Path.GetRandomFileName()}{TemporarySuffix}";
		try
		{
			File.WriteAllText(temporaryPath, content, Encoding.UTF8);
			File.Move(temporaryPath, path, overwrite: true);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			// A temporary file left here is removed with the values, see Delete.
			throw new DistributedApplicationException($"The environment of '{headName}' could not be written to '{path}': {exception.Message}", exception);
		}
	}

	// While the AppHost runs it renews the file this often; the app's build ignores a file older than
	// _UnoAspireEnvironmentLeaseMinutes in Uno.Extensions.Aspire.targets, so one left by a killed AppHost stops counting.
	internal static readonly TimeSpan LeaseRenewal = TimeSpan.FromMinutes(1);

	// A build removes a file whose lease expired while this AppHost still ran, paused in a debugger or asleep:
	// the renewal writes it again, so the next build has the values.
	internal static void RenewLease(UnoHeadResource head, ILogger logger)
	{
		var path = ValuesPath(head);
		try
		{
			if (File.Exists(path))
			{
				File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
			}
			else if (head.WrittenClientEnvironment is { } values)
			{
				Write(head.Name, path, values);
				logger.LogInformation("The environment of '{Head}' was written again to '{Path}', which a build had removed as expired.", head.Name, path);
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or DistributedApplicationException)
		{
			// The next renewal tries again. Five failures in a row and the app's build ignores the file.
			logger.LogWarning(exception, "The environment of '{Head}' in '{Path}' could not be renewed. A build ignores it once it is not renewed for a few minutes.", head.Name, path);
		}
	}

	// A file left after the AppHost stops would put a dead address into the app's next build.
	internal static void Delete(UnoHeadResource head, ILogger logger)
	{
		var path = ValuesPath(head);
		var folder = Path.GetDirectoryName(path);
		if (folder is null || !Directory.Exists(folder))
		{
			return;
		}

		try
		{
			File.Delete(path);
			foreach (var temporaryPath in Directory.EnumerateFiles(folder, $"{Path.GetFileName(path)}.*{TemporarySuffix}"))
			{
				File.Delete(temporaryPath);
			}

			// A device head's folder belongs to this AppHost run only: no later run knows its name.
			if (head is UnoDeviceResource && !Directory.EnumerateFileSystemEntries(folder).Any())
			{
				Directory.Delete(folder);
			}
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			logger.LogWarning(exception, "The environment of '{Head}' could not be removed from '{Path}'. Delete it, or the app's next build carries its values.", head.Name, path);
		}
	}

	// A path such as C:\data parses as a loopback file URI, and "localhost:5000" as a URI with no host.
	private static bool IsLoopbackAddress(string value, [NotNullWhen(true)] out Uri? uri) =>
		Uri.TryCreate(value, UriKind.Absolute, out uri)
		&& (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
		&& uri.IsLoopback;

	// "services__api__https__0" names the service "api".
	private static List<string> ServicesWithoutAddress(IEnumerable<string> leftOut, IEnumerable<string> bakedNames) =>
		leftOut
			.Where(name => name.StartsWith(ServicePrefix, StringComparison.Ordinal))
			.Select(name => name.Split("__")[1])
			.Distinct()
			.Where(service =>
			{
				var prefix = $"{ServicePrefix}{service}__";
				return !bakedNames.Any(baked => baked.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
			})
			.ToList();

	private static bool IsEndpoint(object? value) => value switch
	{
		EndpointReference or EndpointReferenceExpression => true,
		ReferenceExpression { IsConditional: false, ValueProviders: { Count: > 0 } providers } => providers.All(IsEndpoint),
		_ => false,
	};

	private static bool ContainsSecret(object? value) => value switch
	{
		ParameterResource parameter => parameter.Secret,
		ConnectionStringReference or IResourceWithConnectionString => true,
		ReferenceExpression { IsConditional: true } conditional => ContainsSecret(conditional.WhenTrue) || ContainsSecret(conditional.WhenFalse),
		ReferenceExpression expression => expression.ValueProviders.Any(ContainsSecret),
		_ => false,
	};

	private static string? Unwritable(string name, string value, string unwritableValueCharacters)
	{
		if (!VariableName().IsMatch(name))
		{
			return "its name has a character other than a letter, a digit, '_' or '-'";
		}

		if (value.AsSpan().IndexOfAny('\r', '\n') >= 0)
		{
			return "its value has a line break";
		}

		if (value.AsSpan().IndexOfAny(unwritableValueCharacters) >= 0)
		{
			return $"its value has {string.Join(" or ", unwritableValueCharacters.Select(character => $"'{character}'"))}, which this head cannot carry";
		}

		return null;
	}

	// A backslash too: MSBuild on macOS and Linux turns an unescaped one in an item into a slash, taking it for a path.
	private static string EscapeForMSBuild(string value)
	{
		var escaped = new StringBuilder(value.Length);
		foreach (var character in value)
		{
			if ("%*?@$();'\\".Contains(character))
			{
				escaped.Append('%').Append(((int)character).ToString("X2"));
			}
			else
			{
				escaped.Append(character);
			}
		}

		return escaped.ToString();
	}

	// Aspire resource and endpoint names, part of services__<resource>__<endpoint>__0, often have hyphens.
	[GeneratedRegex("^[A-Za-z_][A-Za-z0-9_-]*$")]
	private static partial Regex VariableName();

	private const int MaxHostLabelLength = 63;

	[GeneratedRegex("[^a-z0-9-]")]
	private static partial Regex NotInAHostName();
}
