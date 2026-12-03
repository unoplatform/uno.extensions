using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Uno.Extensions.Reactive.Core;
using Uno.Extensions.Reactive.Testing;
using Uno.Extensions.Reactive.UI;
using Uno.Toolkit;
using Uno.UI.RuntimeTests;

namespace Uno.Extensions.Reactive.WinUI.Tests;

[TestClass]
[RunsOnUIThread]
public class Given_FeedView : FeedTests
{
	[TestMethod]
	public async Task When_Loading()
	{
		var tcs = new TaskCompletionSource<int>();
		var src = Feed.Async(async ct => await tcs.Task);
		var sut = new FeedView { Source = src };
		var sutAsLoadable = sut as ILoadable;

		sutAsLoadable.IsExecuting.Should().BeTrue("The FeedView should consider itself as loading even before being inserted in the visual tree.");

		var isLoadingValues = new List<bool>();
		sutAsLoadable.IsExecutingChanged += (snd, e) => isLoadingValues.Add(sutAsLoadable.IsExecuting);

		await UIHelper.Load(sut, CT);

		isLoadingValues.Should().BeEmpty("The IsLoading should not have changed yet");

		tcs.SetResult(42);

		await TestHelper.WaitFor(() => isLoadingValues.Count > 0, CT);
	}

	[TestMethod]
	public async Task When_NotVisible_Then_DoesNotSubscribeToSource()
	{
		// This tests will also ensure that is the FeedView will not try to GoToState while it does not have any template yet.

		var isLoaded = false;
		var src = Feed.Async(async ct => isLoaded = true);
		var sut = new FeedView { Source = src };
		var root = new Grid { Visibility = Visibility.Collapsed, Children = { sut } };

		await UIHelper.Load(root, CT);

		isLoaded.Should().BeFalse("The FeedView should not have subscribed to the source while it is not visible.");

		root.Visibility = Visibility.Visible;

		await TestHelper.WaitFor(() => isLoaded, CT);

		isLoaded.Should().BeTrue("The FeedView should have subscribed to the source when it became visible.");
	}


	[TestMethod]
	public async Task When_GetSource_Then_ContextContainsDispatcher()
	{
		var result = new TaskCompletionSource<bool>();
		var timeout = new CancellationTokenSource(UIHelper.DefaultTimeout).Token;
		using var _ = CancellationTokenSource.CreateLinkedTokenSource(CT, timeout).Token.Register(() => result.TrySetResult(false));
		var src = Feed.Async(async ct => result.TrySetResult(SourceContext.Current.FindDispatcher() is not null));
		var sut = new FeedView { Source = src };

		await UIHelper.Load(sut, CT);

		(await result.Task).Should().BeTrue();
	}

	[TestMethod]
	public async Task When_Unloaded_Then_StopsEnumeratingSource()
	{
		var isEnumerating = false;
		var sut = new FeedView { Source = Feed.Create<int>(Enumerate) };
		var root = new Grid { Children = { sut } };
		await UIHelper.Load(root, CT);
		await UIHelper.WaitFor(() => isEnumerating, CT);

		root.Children.Remove(sut);

		await UIHelper.WaitFor(() => !isEnumerating, CT);

		async IAsyncEnumerable<Message<int>> Enumerate([EnumeratorCancellation] CancellationToken ct)
		{
			isEnumerating = true;
			try
			{
				await Task.Delay(Timeout.Infinite, ct);
			}
			catch (OperationCanceledException)
			{
			}
			isEnumerating = false;
			yield break;
		}
	}

	[TestMethod]
	public async Task When_SourceChangedFromCancellableStream_Then_ItsCancellationIsNotRendered()
	{
		var isEnumerating = false;
		var stream = Feed.AsyncEnumerable<int>(Enumerate);
		var state = Reactive.State.Value(this, () => 2);
		var sut = new FeedView { Source = stream };
		await UIHelper.Load(sut, CT);
		await UIHelper.WaitFor(() => isEnumerating, CT);

		sut.Source = state;
		await UIHelper.WaitFor(() => sut.State.Data is 2, CT);
		await UIHelper.WaitFor(() => !isEnumerating, CT);

		// The cancelled source still yields an error message, after the swap: nothing signals when it went through, so give it the default timeout.
		var errorShown = async () => await UIHelper.WaitFor(() => sut.State.Error is not null, CT);
		await errorShown.Should().ThrowAsync<TimeoutException>("the error comes from the cancellation of the previous source");
		sut.State.Data.Should().Be(2);

		async IAsyncEnumerable<int> Enumerate([EnumeratorCancellation] CancellationToken ct)
		{
			isEnumerating = true;
			try
			{
				// Feed.AsyncEnumerable turns the cancellation into an error message.
				await Task.Delay(Timeout.Infinite, ct);
			}
			finally
			{
				isEnumerating = false;
			}
			yield break;
		}
	}

	[TestMethod]
	public async Task When_SourceChangedFromFailedFeed_Then_ErrorCleared()
	{
		var failed = Feed.Async<int>(async ct => throw new InvalidOperationException("Load failed."));
		var sut = new FeedView { Source = failed };
		await UIHelper.Load(sut, CT);
		var errorRoot = UIHelper.GetChildren<FrameworkElement>(sut).Single(elt => elt.Name == "ErrorRoot");
		await UIHelper.WaitFor(() => errorRoot.Visibility is Visibility.Visible, CT);

		sut.Source = Reactive.State.Value(this, () => 2);

		await UIHelper.WaitFor(() => sut.State.Data is 2 && errorRoot.Visibility is Visibility.Collapsed, CT);
	}

	[TestMethod]
	public async Task When_SourceClearedAndRestoredBeforeData_Then_StillLoading()
	{
		var pending = new TaskCompletionSource<int>();
		var feed = Feed.Async(async ct => await pending.Task);
		var sut = new FeedView { Source = feed };
		var loadable = (ILoadable)sut;
		await UIHelper.Load(sut, CT);
		await UIHelper.WaitFor(() => loadable.IsExecuting, CT);

		sut.Source = null;
		sut.Source = feed;

		loadable.IsExecuting.Should().BeTrue("nothing of the feed has been shown yet");
		pending.SetResult(1);
		await UIHelper.WaitFor(() => sut.State.Data is 1 && !loadable.IsExecuting, CT);
	}

	[TestMethod]
	public async Task When_UnloadedAndLoadedAgain_Then_RendersNewValues()
	{
		var src = Reactive.State.Value(this, () => 1);
		var sut = new FeedView { Source = src };
		var root = new Grid { Children = { sut } };
		await UIHelper.Load(root, CT);
		await UIHelper.WaitFor(() => sut.State.Data is 1, CT);

		await Reload(root, sut, CT);
		await src.SetAsync(2, CT);

		await UIHelper.WaitFor(() => sut.State.Data is 2, CT);
		((ILoadable)sut).IsExecuting.Should().BeFalse();
	}

	[TestMethod]
	public async Task When_SourceClearedAndRestored_Then_RendersNewValues()
	{
		var src = Reactive.State.Value(this, () => 1);
		var sut = new FeedView { Source = src };
		await UIHelper.Load(sut, CT);
		await UIHelper.WaitFor(() => sut.State.Data is 1, CT);

		sut.Source = null;
		sut.Source = src;
		await src.SetAsync(2, CT);

		await UIHelper.WaitFor(() => sut.State.Data is 2, CT);
	}

	[TestMethod]
	public async Task When_CachedPageNavigatedAwayAndBack_Then_RendersValuesSetMeanwhileAndAfter()
	{
		var src = Reactive.State.Value(this, () => 1);
		var frame = new Frame();
		await UIHelper.Load(frame, CT);
		frame.Navigate(typeof(CachedFeedPage), new FeedHost(src));
		var page = (CachedFeedPage)frame.Content;
		await UIHelper.WaitFor(() => page.FeedView.State.Data is 1, CT);

		frame.Navigate(typeof(Page));
		await UIHelper.WaitFor(() => !page.FeedView.IsLoaded, CT);
		await src.SetAsync(2, CT);
		var loadable = (ILoadable)page.FeedView;
		var wentLoading = false;
		loadable.IsExecutingChanged += (_, _) => wentLoading |= loadable.IsExecuting;
		frame.GoBack();

		frame.Content.Should().BeSameAs(page, "the page is cached");
		await UIHelper.WaitFor(() => page.FeedView.IsLoaded && page.FeedView.State.Data is 2, CT);
		wentLoading.Should().BeFalse("coming back to the same feed must not flash the loading state (e.g. a skeleton)");

		await src.SetAsync(3, CT);
		await UIHelper.WaitFor(() => page.FeedView.State.Data is 3, CT);
		loadable.IsExecuting.Should().BeFalse();
	}

	/// <summary>
	/// Removes the <paramref name="feedView"/> from its <paramref name="parent"/> and adds it back, waiting for it to be unloaded then loaded again.
	/// </summary>
	internal static async Task Reload(Panel parent, FeedView feedView, CancellationToken ct)
	{
		var unloaded = false;
		var loaded = false;
		feedView.Unloaded += (_, _) => unloaded = true;
		feedView.Loaded += (_, _) => loaded = unloaded;

		parent.Children.Remove(feedView);
		await UIHelper.WaitFor(() => unloaded, ct);
		parent.Children.Add(feedView);
		await UIHelper.WaitFor(() => loaded, ct);
	}

	/// <summary>
	/// Stands in for a page's view model.
	/// </summary>
	public sealed class FeedHost(IFeed<int> feed)
	{
		/// <summary>The feed a FeedView binds its Source to.</summary>
		public IFeed<int> Feed { get; } = feed;
	}

	/// <summary>
	/// A cached page whose FeedView binds its Source from the navigation parameter, as an MVUX page does from its view model.
	/// </summary>
	public sealed partial class CachedFeedPage : Page
	{
		public CachedFeedPage()
		{
			NavigationCacheMode = Microsoft.UI.Xaml.Navigation.NavigationCacheMode.Required;
			FeedView.SetBinding(FeedView.SourceProperty, new Microsoft.UI.Xaml.Data.Binding { Path = new PropertyPath(nameof(FeedHost.Feed)) });
			Content = FeedView;
		}

		public FeedView FeedView { get; } = new();

		protected override void OnNavigatedTo(Microsoft.UI.Xaml.Navigation.NavigationEventArgs e)
			=> DataContext = e.Parameter;
	}
}
