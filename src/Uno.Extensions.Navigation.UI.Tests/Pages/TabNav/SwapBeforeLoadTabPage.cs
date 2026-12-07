using System;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace Uno.Extensions.Navigation.UI.Tests.Pages.TabNav;

/// <summary>
/// Tab content that reports, right after the frame navigated to it and before it loads,
/// so a test can replace it the way a hot-reload element update does.
/// </summary>
public sealed partial class SwapBeforeLoadTabPage : Page
{
	public SwapBeforeLoadTabPage()
	{
		Content = new TextBlock { Text = "Swap before load" };
	}

	/// <summary>Invoked once per navigated instance, on the dispatcher, ahead of the frame that raises Loaded.</summary>
	public static Action<SwapBeforeLoadTabPage>? NavigatedBeforeLoad { get; set; }

	protected override void OnNavigatedTo(NavigationEventArgs e)
	{
		base.OnNavigatedTo(e);

		DispatcherQueue.TryEnqueue(DispatcherQueuePriority.High, () => NavigatedBeforeLoad?.Invoke(this));
	}
}
