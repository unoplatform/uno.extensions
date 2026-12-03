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
/// never reveals the tab, which is left laid out at <c>Opacity = 0</c> (#3332). The swap is
/// simulated the way <see cref="Given_FrameContentRehook"/> does it: <c>Frame.Content</c> is
/// assigned and the navigator is re-hooked, with no <c>Frame.Navigated</c>.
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
		var navigationRoot = HostNavigationRoot();
		Task<IHost>? initialization = null;
		try
		{
			SwapBeforeLoadTabPage.NavigatedBeforeLoad = page => swap.Replacing ??= ReplaceOnceAwaitedAsync(page, swap, initialization);
			initialization = StartShellAsync(navigationRoot);

			await WaitUntilAsync(() => swap.Replacing is { IsCompleted: true }, "the default tab's page was never replaced");
			await swap.Replacing!;
			swap.WaitWasOnOriginal.Should().BeTrue("the scenario needs the page replaced while the navigation waits for it to load");
			swap.OriginalWasLoaded.Should().BeFalse("the scenario needs the page replaced before it loads");
			swap.NavigationWasInFlight.Should().BeTrue("the scenario needs the page replaced while its navigation is still waiting");
			swap.NavigatorWasRehooked.Should().BeTrue("the swapped frame must be driven by a FrameNavigator for the re-hook to run");

			await WaitUntilAsync(
				() => FindDefaultTabHost(navigationRoot) is { Opacity: 1, Visibility: Visibility.Visible },
				$"the default tab stayed hidden after its page was replaced: {Describe(navigationRoot)}");

			FindDefaultTabHost(navigationRoot)!.Content.Should().BeOfType<Frame>()
				.Which.Content.Should().BeSameAs(swap.Replacement, "the replacement page is the one shown");
			var completed = await Task.WhenAny(initialization, Task.Delay(Timeout));
			completed.Should().BeSameAs(initialization, "the initial navigation must complete once the tab is revealed");
		}
		finally
		{
			SwapBeforeLoadTabPage.NavigatedBeforeLoad = null;
			await StopAsync(initialization);
		}
	}

	[TestMethod]
	public async Task When_DefaultTabPageIsNotSwapped_Then_TabIsRevealed()
	{
		var navigationRoot = HostNavigationRoot();
		Task<IHost>? initialization = null;
		try
		{
			initialization = StartShellAsync(navigationRoot);

			await WaitUntilAsync(
				() => FindDefaultTabHost(navigationRoot) is { Opacity: 1, Visibility: Visibility.Visible },
				$"the default tab was not revealed: {Describe(navigationRoot)}");
		}
		finally
		{
			await StopAsync(initialization);
		}
	}

	// A fresh `new Window()` is not portable (see AGENTS.md): the shell is hosted in the runtime-tests window.
	private static ContentControl HostNavigationRoot()
	{
		var navigationRoot = new ContentControl
		{
			HorizontalAlignment = HorizontalAlignment.Stretch,
			VerticalAlignment = VerticalAlignment.Stretch,
			HorizontalContentAlignment = HorizontalAlignment.Stretch,
			VerticalContentAlignment = VerticalAlignment.Stretch,
		};

		UnitTestsUIContentHelper.SaveOriginalContent();
		UnitTestsUIContentHelper.CurrentTestWindow!.Content = navigationRoot;
		return navigationRoot;
	}

	private static Task<IHost> StartShellAsync(ContentControl navigationRoot)
		=> UnitTestsUIContentHelper.CurrentTestWindow!.InitializeNavigationAsync(
			buildHost: () => Task.FromResult(UnoHost
				.CreateDefaultBuilder(typeof(Given_TabContentSwappedBeforeLoad).Assembly)
				.UseNavigation(viewRouteBuilder: RegisterRoutes)
				.Build()),
			navigationRoot: navigationRoot,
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
	/// The swap waits until the navigator's load wait is on <paramref name="original"/>, so it
	/// exercises that wait on every head, whatever order the dispatcher runs the two in.
	/// </summary>
	private static async Task ReplaceOnceAwaitedAsync(SwapBeforeLoadTabPage original, SwapRecord swap, Task<IHost>? initialization)
	{
		if (original.Frame is not { } frame || frame.Navigator() is not FrameNavigator navigator)
		{
			return;
		}

		var elapsed = Stopwatch.StartNew();
		while (!ReferenceEquals(navigator.AwaitedContent, original) && !original.IsLoaded && elapsed.Elapsed < Timeout)
		{
			await Task.Yield();
		}

		if (!ReferenceEquals(frame.Content, original))
		{
			return;
		}

		swap.WaitWasOnOriginal = ReferenceEquals(navigator.AwaitedContent, original);
		swap.OriginalWasLoaded = original.IsLoaded;
		swap.NavigationWasInFlight = initialization is { IsCompleted: false };
		var replacement = new SwapBeforeLoadTabPage();
		frame.Content = replacement;
		swap.Replacement = replacement;

		navigator.RehookCurrentViewAfterHotReload(new[] { typeof(SwapBeforeLoadTabPage) });
		swap.NavigatorWasRehooked = true;
	}

	private static FrameView? FindDefaultTabHost(ContentControl navigationRoot)
		=> FindShell(navigationRoot)?.ContentGrid.Children
			.OfType<FrameView>()
			.FirstOrDefault(host => Region.GetName(host) == DefaultTab || host.Name == DefaultTab);

	private static TabbedMainPage? FindShell(ContentControl navigationRoot)
		=> navigationRoot.Content is FrameView { Content: Frame { Content: TabbedMainPage shell } }
			? shell
			: navigationRoot.Content as TabbedMainPage;

	private static string Describe(ContentControl navigationRoot)
		=> FindDefaultTabHost(navigationRoot) is { } host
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

	private static async Task StopAsync(Task<IHost>? initialization)
	{
		try
		{
			if (initialization is not null && await Task.WhenAny(initialization, Task.Delay(Timeout)) == initialization)
			{
				var host = await initialization;
				await host.StopAsync();
			}
		}
		finally
		{
			UnitTestsUIContentHelper.RestoreOriginalContent();
		}
	}

	private sealed class SwapRecord
	{
		public bool OriginalWasLoaded { get; set; }

		public bool NavigationWasInFlight { get; set; }

		public bool NavigatorWasRehooked { get; set; }

		public bool WaitWasOnOriginal { get; set; }

		public Task? Replacing { get; set; }

		public SwapBeforeLoadTabPage? Replacement { get; set; }
	}
}
