using Uno.Extensions.Reactive;

namespace Playground.Views;

public sealed partial class FeedViewReloadPage : Page
{
	private static readonly TimeSpan LoadDelay = TimeSpan.FromSeconds(1.5);

	private int _pageLoads;
	private int _rawLoads;

	public FeedViewReloadPage()
	{
		this.InitializeComponent();

		// Counts the loads of this page instance: more than one means the cached page was shown again.
		Loaded += (_, _) => PageLoads.Text = $"This page instance was loaded {++_pageLoads} time(s).";

		RawFeed.Source = Feed.Async(async ct =>
		{
			await Task.Delay(LoadDelay, ct);

			return $"Load #{++_rawLoads} at {DateTime.Now:T}";
		});
	}
}
