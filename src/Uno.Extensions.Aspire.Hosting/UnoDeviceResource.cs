using System.Diagnostics.CodeAnalysis;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>A Debug head deployed to an explicitly selected physical device.</summary>
[Experimental(UnoAppDiagnostics.ExperimentalId)]
public abstract class UnoDeviceResource : UnoHeadResource
{
	private protected UnoDeviceResource(string name, UnoProjectResource project, string platform, string deviceId)
		: base(name, project, platform)
	{
		DeviceId = deviceId;
	}

	/// <summary>The adb serial or hardware UDID used for deployment.</summary>
	public string DeviceId { get; }

	// Stable across runs for incremental builds; scoped separately from ordinary IDE/simulator outputs.
	internal string ArtifactsPath => Path.Join(Project.ProjectDirectory, "obj", "uno-aspire", "build", Name);
}
