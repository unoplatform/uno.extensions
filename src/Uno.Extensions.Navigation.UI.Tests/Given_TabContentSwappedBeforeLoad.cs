using System;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Uno.Extensions.Hosting;
using Uno.Extensions.Navigation.Navigators;
using Uno.Extensions.Navigation.UI.Controls;
using Uno.Extensions.Navigation.UI.Tests.Pages.TabNav;
using Uno.UI.RuntimeTests;

namespace Uno.Extensions.Navigation.UI.Tests;

/// <summary>
/// A hot-reload element update can replace a tab's page while the navigation that showed
/// it is still waiting for that page to load. The replaced instance never loads, so a wait
/// held on it never ends: the tab's navigation stays in flight and the visibility region
/// never reveals the tab, which is left laid out at <c>Opacity = 0</c>
/// (#3332). The swap is simulated the way
/// <see cref="Given_FrameContentRehook"/> does it: <c>Frame.Content</c> is assigned and
/// the navigator is re-hooked, with no <c>Frame.Navigated</c>.
/// </summary>
[TestClass]
[RunsOnUIThread]
public class Given_TabContentSwappedBeforeLoad
{
	private const string ShellRoute = "TabbedMain";
	private const string DefaultTab = "TabA";

	private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
	private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(20);

	[TestMethod]
	public async Task When_DefaultTabPageIsSwappedBeforeItLoads_Then_TabIsRevealed()
	{
		var swap = new SwapRecord();
		SwapBeforeLoadTabPage.NavigatedBeforeLoad = page => ReplaceLikeHotReload(page, swap);

		var window = new Window();
		var initialization = StartShellAsync(window);
		try
		{
			await WaitUntilAsync(() => swap.Replacement is not null, "the default tab's page was never navigated to");
			swap.OriginalWasLoaded.Should().BeFalse("the scenario needs the page replaced before it loads");

			await WaitUntilAsync(
				() => FindDefaultTabHost(window) is { Opacity: 1, Visibility: Visibility.Visible },
				$"the default tab stayed hidden after its page was replaced: {Describe(window)}");

			FindDefaultTabHost(window)!.Content.Should().BeOfType<Frame>()
				.Which.Content.Should().BeSameAs(swap.Replacement, "the replacement page is the one shown");
			var completed = await Task.WhenAny(initialization, Task.Delay(Timeout));
			completed.Should().BeSameAs(initialization, "the initial navigation must complete once the tab is revealed");
		}
		finally
		{
			SwapBeforeLoadTabPage.NavigatedBeforeLoad = null;
			await CloseAsync(window, initialization);
		}
	}

	[TestMethod]
	public async Task When_DefaultTabPageIsNotSwapped_Then_TabIsRevealed()
	{
		var window = new Window();
		var initialization = StartShellAsync(window);
		try
		{
			await WaitUntilAsync(
				() => FindDefaultTabHost(window) is { Opacity: 1, Visibility: Visibility.Visible },
				$"the default tab was not revealed: {Describe(window)}");
		}
		finally
		{
			await CloseAsync(window, initialization);
		}
	}

	private static Task<IHost> StartShellAsync(Window window)
		=> window.InitializeNavigationAsync(
			buildHost: () => Task.FromResult(UnoHost
				.CreateDefaultBuilder(typeof(Given_TabContentSwappedBeforeLoad).Assembly)
				.UseNavigation(viewRouteBuilder: RegisterRoutes)
				.Build()),
			initialRoute: ShellRoute);

	private static void RegisterRoutes(IViewRegistry views, IRouteRegistry routes)
	{
		views.Register(
			new ViewMap<TabbedMainPage>(),
			new ViewMap<SwapBeforeLoadTabPage>(),
			new ViewMap<TabBPage>());

		routes.Register(
			new RouteMap("", Nested: new RouteMap[]
			{
				new RouteMap(ShellRoute, View: views.FindByView<TabbedMainPage>(), IsDefault: true,
					Nested: new RouteMap[]
					{
						new RouteMap(DefaultTab, View: views.FindByView<SwapBeforeLoadTabPage>(), IsDefault: true),
						new RouteMap("TabB", View: views.FindByView<TabBPage>()),
					}),
			}));
	}

	/// <summary>
	/// What Uno's frame element update does for a hot-reloaded page: a fresh instance is
	/// assigned to <c>Frame.Content</c>, then the navigation hot-reload handler re-hooks.
	/// </summary>
	private static void ReplaceLikeHotReload(SwapBeforeLoadTabPage original, SwapRecord swap)
	{
		if (swap.Replacement is not null || original.Frame is not { } frame || !ReferenceEquals(frame.Content, original))
		{
			return;
		}

		swap.OriginalWasLoaded = original.IsLoaded;
		var replacement = new SwapBeforeLoadTabPage();
		frame.Content = replacement;
		swap.Replacement = replacement;

		(frame.Navigator() as FrameNavigator)?.RehookCurrentViewAfterHotReload(new[] { typeof(SwapBeforeLoadTabPage) });
	}

	private static FrameView? FindDefaultTabHost(Window window)
		=> FindShell(window)?.ContentGrid.Children
			.OfType<FrameView>()
			.FirstOrDefault(host => Region.GetName(host) == DefaultTab || host.Name == DefaultTab);

	private static TabbedMainPage? FindShell(Window window)
		=> window.Content is ContentControl { Content: FrameView { Content: Frame { Content: TabbedMainPage shell } } }
			? shell
			: (window.Content as ContentControl)?.Content as TabbedMainPage;

	private static string Describe(Window window)
		=> FindDefaultTabHost(window) is { } host
			? $"host Opacity={host.Opacity}, Visibility={host.Visibility}, IsLoaded={host.IsLoaded}, size={host.ActualWidth}x{host.ActualHeight}"
			: "no host for the default tab";

	private static async Task WaitUntilAsync(Func<bool> condition, string failure)
	{
		var elapsed = Stopwatch.StartNew();
		while (!condition() && elapsed.Elapsed < Timeout)
		{
			await Task.Delay(PollInterval);
		}

		condition().Should().BeTrue(failure);
	}

	private static async Task CloseAsync(Window window, Task<IHost> initialization)
	{
		window.Content = null;
		window.Close();
		if (await Task.WhenAny(initialization, Task.Delay(Timeout)) == initialization && initialization.IsCompletedSuccessfully)
		{
			await initialization.Result.StopAsync();
		}
	}

	private sealed class SwapRecord
	{
		public bool OriginalWasLoaded { get; set; }

		public SwapBeforeLoadTabPage? Replacement { get; set; }
	}
}
