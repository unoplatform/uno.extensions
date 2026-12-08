using System.Diagnostics.CodeAnalysis;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>A Debug head deployed to a physical device.</summary>
[Experimental(UnoAppDiagnostics.ExperimentalId)]
public abstract class UnoDeviceResource : UnoHeadResource
{
	private protected UnoDeviceResource(string name, UnoProjectResource project, string platform, string? deviceId)
		: base(name, project, platform)
	{
		DeviceId = deviceId;
		SelectedDevice = deviceId;
	}

	/// <summary>The configured adb serial or hardware UDID, or <c>null</c> for automatic selection at start.</summary>
	public string? DeviceId { get; }

	internal string? SelectedDevice { get; private set; }

	// Re-evaluate an omitted ID on every Start, never reusing a phone from a previous session.
	internal async Task ResolveDeviceAsync(Func<bool, CancellationToken, Task<string>> select, CancellationToken cancellationToken)
	{
		if (DeviceId is null)
		{
			SelectedDevice = null;
			SelectedDevice = await select(this is UnoiOSDeviceResource, cancellationToken).ConfigureAwait(false);
		}
	}

	// Stable across runs for incremental builds; scoped separately from ordinary IDE/simulator outputs.
	internal string ArtifactsPath => Path.Join(Project.ProjectDirectory, "obj", "uno-aspire", "build", Name);
}
