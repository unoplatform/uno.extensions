using System.Diagnostics.CodeAnalysis;

namespace Aspire.Hosting.ApplicationModel;

/// <summary>
/// The iOS head of an Uno Platform app, run on a selected simulator. Its environment is written into the app at build time.
/// </summary>
[Experimental(UnoAppDiagnostics.ExperimentalId)]
public sealed class UnoiOSSimulatorResource : UnoHeadResource
{
	private LaunchedApp? _launchedApp;

	internal UnoiOSSimulatorResource(string name, UnoProjectResource project)
		: base(name, project, "ios")
	{
	}

	/// <summary>
	/// The name or UDID of the simulator the head runs on, or <c>null</c> to select an available simulator at Start.
	/// </summary>
	public string? Device { get; internal set; }

	/// <summary>
	/// The UDID of the simulator of the current run: <see cref="Device"/>, else the target chosen when the head started.
	/// </summary>
	internal string? SelectedDevice { get; set; }

	/// <summary>
	/// Records the app the head's run is about to launch, once its build succeeded.
	/// </summary>
	internal void SetLaunchedApp(LaunchedApp app) => Volatile.Write(ref _launchedApp, app);

	/// <summary>
	/// The app the head launched, and forgets it: the head's stop and the AppHost's stop close it once between them, and
	/// never an app launched since, from an IDE for example.
	/// </summary>
	internal LaunchedApp? TakeLaunchedApp() => Interlocked.Exchange(ref _launchedApp, null);

	/// <summary>
	/// An app a head launched: where, and its bundle identifier, which closes it.
	/// </summary>
	internal sealed record LaunchedApp(string Udid, string BundleIdentifier);
}
