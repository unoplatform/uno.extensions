namespace AspireE2E.App.Presentation;

public sealed partial class MainPage : Page
{
	public MainPage()
	{
		this.InitializeComponent();
		Probe.StatusChanged += (_, status) => DispatcherQueue.TryEnqueue(() =>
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
}
