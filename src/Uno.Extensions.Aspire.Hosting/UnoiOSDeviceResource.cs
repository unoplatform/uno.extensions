using System.Diagnostics.CodeAnalysis;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>An Uno head deployed to a physical iOS device selected by hardware UDID.</summary>
[Experimental(UnoAppDiagnostics.ExperimentalId)]
public sealed class UnoiOSDeviceResource : UnoDeviceResource
{
	internal UnoiOSDeviceResource(string name, UnoProjectResource project, string? deviceId)
		: base(name, project, "ios", deviceId)
	{
	}

	internal override bool IsIOS => true;
}
