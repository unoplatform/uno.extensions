using System.Diagnostics.CodeAnalysis;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// The iOS head of an Uno Platform app, run on a booted simulator. Its environment is written into the app at build time.
/// </summary>
[Experimental(UnoAppDiagnostics.ExperimentalId)]
public sealed class UnoiOSSimulatorResource : UnoHeadResource
{
	internal UnoiOSSimulatorResource(string name, UnoProjectResource project)
		: base(name, project, "ios")
	{
	}

	/// <summary>
	/// The name or UDID of the simulator the head runs on, or <c>null</c> to use the one booted simulator.
	/// </summary>
	public string? Device { get; internal set; }

	/// <summary>
	/// The UDID of the simulator of the current run: <see cref="Device"/>, else the one booted when the head started.
	/// </summary>
	internal string? SelectedDevice { get; set; }

	/// <summary>
	/// The app's bundle identifier, its <c>ApplicationId</c>, read when the head first starts; <c>null</c> when it sets none.
	/// </summary>
	internal string? ApplicationId { get; set; }
}
