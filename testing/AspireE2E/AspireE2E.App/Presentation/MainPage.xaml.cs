namespace AspireE2E.App.Presentation;

public sealed partial class MainPage : Page
{
	public MainPage()
	{
		this.InitializeComponent();
		// The probe is static: the page listens only while it is shown, so the probe never holds a page that is gone.
		Loaded += (_, _) => Probe.StatusChanged += OnStatusChanged;
		Unloaded += (_, _) => Probe.StatusChanged -= OnStatusChanged;
	}

	private void OnStatusChanged(object? sender, ProbeStatusEventArgs status) => DispatcherQueue.TryEnqueue(() =>
	{
		if (status.Battery is not null)
		{
			Status.Text = status.Battery;
		}

		if (status.Heartbeat is not null)
		{
			Beat.Text = status.Heartbeat;
		}
	});
}
