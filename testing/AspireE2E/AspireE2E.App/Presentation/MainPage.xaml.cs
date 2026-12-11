namespace AspireE2E.App.Presentation;

public sealed partial class MainPage : Page
{
	public MainPage()
	{
		this.InitializeComponent();
		Probe.StatusChanged += (status, beat) => DispatcherQueue.TryEnqueue(() =>
		{
			if (status is not null)
			{
				Status.Text = status;
			}

			if (beat is not null)
			{
				Beat.Text = beat;
			}
		});
	}
}
