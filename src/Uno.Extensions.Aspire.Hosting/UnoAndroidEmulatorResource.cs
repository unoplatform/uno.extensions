using System.Diagnostics.CodeAnalysis;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// The Android head of an Uno Platform app, deployed to a running emulator. Its environment is written into the app at build time.
/// </summary>
[Experimental(UnoAppDiagnostics.ExperimentalId)]
public sealed class UnoAndroidEmulatorResource : UnoHeadResource
{
	internal UnoAndroidEmulatorResource(string name, UnoProjectResource project)
		: base(name, project, "android")
	{
	}

	/// <summary>A pinned running emulator serial, or <c>null</c> to select at Start.</summary>
	public string? Device { get; internal set; }

	internal string? SelectedDevice { get; set; }
}
