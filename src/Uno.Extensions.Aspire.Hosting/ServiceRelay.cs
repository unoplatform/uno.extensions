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
	// Kept separate from the telemetry switch, even though both use the same id.
	internal const string RelayIdVariable = "UNO_ASPIRE_HTTP_RELAY";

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
			throw new DistributedApplicationException($"The services of '{head.Name}' could not be written to the HTTP relay file ({exception.GetType().Name}).");
		}
	}
}
