using System.Diagnostics.CodeAnalysis;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>An Uno head deployed to a physical Android device selected by adb serial.</summary>
[Experimental(UnoAppDiagnostics.ExperimentalId)]
public sealed class UnoAndroidDeviceResource : UnoDeviceResource
{
	internal UnoAndroidDeviceResource(string name, UnoProjectResource project, string? deviceId)
		: base(name, project, "android", deviceId)
	{
	}

	internal override bool IsIOS => false;
}
