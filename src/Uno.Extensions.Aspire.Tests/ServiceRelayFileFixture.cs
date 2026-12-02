using System.Text.Json;
using Uno.Extensions.Aspire.DevServer;

namespace Uno.Extensions.Aspire.Tests;

/// <summary>
/// The file of a head's services, written where the AppHost writes it, under a relay id of its own.
/// </summary>
internal sealed class ServiceRelayFileFixture : IDisposable
{
	internal string RelayId { get; } = Guid.NewGuid().ToString("N");

	internal void Write(params (string Placeholder, string Target)[] services)
	{
		Directory.CreateDirectory(ServiceRelayFile.Folder);
		var targets = new ServiceRelayTargets(services.ToDictionary(service => service.Placeholder, service => service.Target));
		File.WriteAllText(ServiceRelayFile.PathOf(RelayId), JsonSerializer.Serialize(targets, ServiceRelayTargetsJsonContext.Default.ServiceRelayTargets));
	}

	public void Dispose() => File.Delete(ServiceRelayFile.PathOf(RelayId));
}
