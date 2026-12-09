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

	// Whether the device is an iOS one, discovered with Xcode rather than adb.
	internal abstract bool IsIOS { get; }

	internal Task<string> SelectDeviceAsync(Func<bool, CancellationToken, Task<string>> discover, CancellationToken token) =>
		DeviceId is { } pinned ? Task.FromResult(pinned) : discover(IsIOS, token);

	// Stable across runs for incremental builds; scoped separately from ordinary IDE/simulator outputs.
	internal string ArtifactsPath => Path.Join(Project.ProjectDirectory, "obj", "uno-aspire", "build", Name);
}
