using System.Diagnostics.CodeAnalysis;
using Aspire.Hosting.ApplicationModel;
using Uno.Extensions.Aspire.DevServer;

namespace Aspire.Hosting;

/// <summary>
/// Lets a head that cannot reach the host's loopback call its services through the dev server: the app gets a placeholder for
/// each endpoint, and the dev server add-in of Uno.Extensions.Aspire finds the address it stands for under the head's relay
/// id, in a file in the user's profile. See specs/027-aspire-support/spec.md, "API calls through the dev server".
/// </summary>
[Experimental(UnoAppDiagnostics.ExperimentalId)]
internal static class ServiceRelay
{
	/// <summary>
	/// The AppHost setting that turns the relay on when <c>true</c>, for example <c>Uno__DevServer__RelayServices=true</c>.
	/// </summary>
	internal const string EnabledSetting = "Uno:DevServer:RelayServices";

	/// <summary>
	/// The prefix of the variables that carry the placeholders. Uno.Extensions.Aspire reads the same prefix: keep the two in step.
	/// </summary>
	internal const string VariablePrefix = "UNO_ASPIRE_RELAYED_SERVICES__";

	// Kept separate from the telemetry switch, even though both use the same id.
	internal const string RelayIdVariable = "UNO_ASPIRE_HTTP_RELAY";

	// Off until an emulator connects to its dev server quickly: with it on, a call waits for that connection.
	internal static bool IsEnabled(string? setting)
	{
		if (setting is null)
		{
			return false;
		}

		return bool.TryParse(setting, out var enabled)
			? enabled
			: throw new DistributedApplicationException($"The setting {EnabledSetting} is '{setting}': set it to true or false.");
	}

	/// <summary>
	/// Whether the dev server relays the calls of <paramref name="head"/>: the AppHost asked for it, the head cannot reach the
	/// host's loopback by itself, and its app has a dev server.
	/// </summary>
	/// <param name="setting">The value of <see cref="EnabledSetting"/>. Read for every head, so a value that is not one stops the AppHost whatever its heads.</param>
	/// <param name="head">The head.</param>
	/// <param name="cannotReachTheHost">Whether the head runs where the host's loopback is not its own.</param>
	internal static bool AppliesTo(string? setting, UnoHeadResource head, bool cannotReachTheHost) =>
		IsEnabled(setting) && cannotReachTheHost && head.Project.DevServer is not null;

	internal static string TargetsPath(UnoHeadResource head) => ServiceRelayFile.PathOf(head.TelemetryRelayId);

	/// <summary>
	/// Writes the services the head may call through the dev server. An empty list replaces the one of an earlier start.
	/// </summary>
	internal static void Write(UnoHeadResource head, IReadOnlyDictionary<string, string> targets)
	{
		try
		{
			TelemetryRelay.Write(
				TargetsPath(head),
				new ServiceRelayTargets(new Dictionary<string, string>(targets, StringComparer.Ordinal)),
				ServiceRelayTargetsJsonContext.Default.ServiceRelayTargets);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
		{
			throw new DistributedApplicationException($"The services of '{head.Name}' could not be written to '{TargetsPath(head)}': {exception.Message}", exception);
		}
	}
}
