using System.Diagnostics.CodeAnalysis;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// The iOS head of an Uno Platform app, run on a booted simulator. Its environment is written into the app at build time.
/// </summary>
[Experimental(UnoAppDiagnostics.ExperimentalId)]
public sealed class UnoiOSSimulatorResource : UnoHeadResource
{
	private string? _runningDevice;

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
	/// The app's bundle identifier, read after each build of the head; <c>null</c> when it could not be read.
	/// </summary>
	internal string? ApplicationId { get; set; }

	/// <summary>
	/// Records the simulator the head's build was just made for, where its run launches the app.
	/// </summary>
	internal void SetRunningDevice(string udid) => Volatile.Write(ref _runningDevice, udid);

	/// <summary>
	/// The simulator the head's app was launched on, and forgets it: the head's stop and the AppHost's stop close the app
	/// once between them, and never one launched since, from an IDE for example.
	/// </summary>
	internal string? TakeRunningDevice() => Interlocked.Exchange(ref _runningDevice, null);
}
