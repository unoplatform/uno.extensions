using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Uno.Extensions.Hosting;
using Uno.Extensions.Navigation.UI.Controls;
using Uno.Extensions.Navigation.UI.Tests.Pages;
using Uno.Extensions.Navigation.UI.Tests.Pages.SelectorNav;
using Uno.Toolkit.UI;
using Uno.UI.RuntimeTests;

namespace Uno.Extensions.Navigation.UI.Tests;

/// <summary>
/// A selector such as a TabBar has no child regions: it selects the item, and a region beside it
/// shows the page. Having nothing to forward to is only a misconfiguration when no such region
/// shows the page. See spec 004, "Forwarding stage" (#3351).
/// </summary>
[TestClass]
[RunsOnUIThread]
public class Given_SelectorWithoutChildRegions
{
	private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);

	[TestMethod]
	public async Task When_ContentRegionShowsTheTab_Then_DoesNotWarn()
		=> AssertDoesNotWarn(await SwitchToTabTwoAsync<SelectorWithContentPage>(showsTabOne: true));

	[TestMethod]
	public async Task When_NavigationViewBesideItShowsTheTab_Then_DoesNotWarn()
		=> AssertDoesNotWarn(await SwitchToTabTwoAsync<SelectorBesideNavigationViewPage>(showsTabOne: true));

	[TestMethod]
	public async Task When_NothingBesideIt_Then_Warns()
		=> AssertWarns(await SwitchToTabTwoAsync<SelectorAlonePage>(showsTabOne: false));

	[TestMethod]
	public async Task When_OnlyAnotherEmptySelectorBesideIt_Then_Warns()
		=> AssertWarns(await SwitchToTabTwoAsync<TwoSelectorsWithoutContentPage>(showsTabOne: false));

	[TestMethod]
	public async Task When_ContentRegionHasAnotherName_Then_Warns()
		=> AssertWarns(await SwitchToTabTwoAsync<SelectorWithOtherNamedContentPage>(showsTabOne: false));

	[TestMethod]
	public async Task When_WrappedContentRegionHasAnotherName_Then_Warns()
		=> AssertWarns(await SwitchToTabTwoAsync<SelectorWithOtherNamedContentInWrapperPage>(showsTabOne: false));

	[TestMethod]
	public async Task When_AnotherRegionRejectsTheTab_Then_WarnsAndTheOldPageStays()
	{
		var result = await SwitchToTabTwoAsync<SelectorsWithDifferentTabsPage>(showsTabOne: true);

		AssertWarns(result);
		result.IsTabOneShown.Should().BeTrue("the content region never received the route");
	}

	/// <summary>
	/// A child region can attach while the sibling check is pending. "Selector: Found matching item"
	/// is logged during that check (and earlier, when nothing is parked yet), so resuming on it
	/// finds the request only if it was parked first.
	/// </summary>
	[TestMethod]
	public async Task When_ChildAttachesDuringTheCheck_Then_FindsTheParkedRequest()
	{
		var result = await SwitchToTabTwoAsync<SelectorWithContentPage>(showsTabOne: true, onSwitch: (tabBar, logs) =>
			logs.MessageLogged += (_, message) =>
			{
				if (message.Contains("Selector: Found matching item for path 'TabTwo'"))
				{
					_ = ((Navigator)tabBar.Navigator()!).TryResumePendingChildRequestAsync();
				}
			});

		result.Logs.Entries
			.Select(e => e.Message)
			.Where(m => m.Contains("'TabTwo'"))
			.Should().Contain(m => m.Contains("Resuming parked navigation 'TabTwo'"));
	}

	private static void AssertDoesNotWarn(TabSwitch result)
	{
		result.IsTabTwoShown.Should().BeTrue();
		result.Logs.Entries
			.Where(e => e.Level >= LogLevel.Information)
			.Select(e => e.Message)
			.Should().NotContain(
				m => m.Contains("has no children to forward request to (route: 'TabTwo'") || m.Contains("Parking navigation 'TabTwo'"),
				"the region beside the selector shows the page");
		result.Logs.Entries.Should().Contain(
			e => e.Level == LogLevel.Debug && e.Message.Contains("a sibling region is expected to show route 'TabTwo'"),
			"the absence of a warning only counts when the selector's own logger is captured");
	}

	private static void AssertWarns(TabSwitch result)
	{
		result.IsTabTwoShown.Should().BeFalse();
		result.Logs.Entries.Should().Contain(
			e => e.Level == LogLevel.Warning && e.Message.Contains("has no children to forward request to (route: 'TabTwo'"),
			"the tab is selected but no region shows its page");
	}

	/// <summary>Boots <typeparamref name="TShell"/> on TabOne and switches it to TabTwo.</summary>
	/// <param name="showsTabOne">Whether the shell can show TabOne; when it can, waits for it first.</param>
	/// <param name="onSwitch">Runs right before the switch.</param>
	private static async Task<TabSwitch> SwitchToTabTwoAsync<TShell>(
		bool showsTabOne,
		Action<TabBar, CapturingLoggerProvider>? onSwitch = null)
		where TShell : SelectorShellPage, new()
	{
		using var cts = new CancellationTokenSource(Timeout);
		var logs = new CapturingLoggerProvider();
		var root = new ContentControl
		{
			HorizontalContentAlignment = HorizontalAlignment.Stretch,
			VerticalContentAlignment = VerticalAlignment.Stretch,
		};

		UnitTestsUIContentHelper.SaveOriginalContent();
		var window = UnitTestsUIContentHelper.CurrentTestWindow!;
		window.Content = root;

		IHost? host = null;
		try
		{
			host = await window.InitializeNavigationAsync(
				buildHost: () => Task.FromResult(BuildHost<TShell>(logs)),
				navigationRoot: root,
				initialRoute: "Shell");

			TShell? shell = null;
			await UIHelper.WaitFor(
				() => (shell = FindShell<TShell>(root)) is { TabBar.SelectedIndex: 0 }
					&& (!showsTabOne || IsShown<TestPageOne>(shell)),
				cts.Token);

			onSwitch?.Invoke(shell!.TabBar, logs);
			await shell!.TabBar.Navigator()!.NavigateRouteAsync(shell, "TabTwo");

			shell.TabBar.SelectedIndex.Should().Be(1, "the selector handled the route");
			return new(logs, IsShown<TestPageOne>(shell), IsShown<TestPageTwo>(shell));
		}
		finally
		{
			if (host is not null)
			{
				await host.StopAsync();
			}

			UnitTestsUIContentHelper.RestoreOriginalContent();
		}
	}

	private static IHost BuildHost<TShell>(ILoggerProvider logs)
		where TShell : SelectorShellPage, new()
		=> UnoHost
			.CreateDefaultBuilder(typeof(Given_SelectorWithoutChildRegions).Assembly)
			.ConfigureServices(services => services.AddLogging(logging => logging
				.SetMinimumLevel(LogLevel.Trace)
				.AddProvider(logs)))
			.UseToolkitNavigation()
			.UseNavigation(
				viewRouteBuilder: (views, routes) =>
				{
					views.Register(
						new ViewMap<TShell>(),
						new ViewMap<TestPageOne>(),
						new ViewMap<TestPageTwo>());

					routes.Register(
						new RouteMap("", Nested:
						[
							new RouteMap("Shell", View: views.FindByView<TShell>(), IsDefault: true, Nested:
							[
								new RouteMap("TabOne", View: views.FindByView<TestPageOne>(), IsDefault: true),
								new RouteMap("TabTwo", View: views.FindByView<TestPageTwo>()),
							]),
						]));
				})
			.Build();

	private static TShell? FindShell<TShell>(ContentControl root)
		where TShell : SelectorShellPage
		=> (root.Content as FrameView)?.Content is Frame { Content: TShell shell } ? shell : null;

	private static bool IsShown<TPage>(DependencyObject root)
		where TPage : Page
	{
		if (root is UIElement { Visibility: Visibility.Collapsed })
		{
			return false;
		}

		return root is TPage
			|| Enumerable
				.Range(0, VisualTreeHelper.GetChildrenCount(root))
				.Any(i => IsShown<TPage>(VisualTreeHelper.GetChild(root, i)));
	}

	private sealed record TabSwitch(CapturingLoggerProvider Logs, bool IsTabOneShown, bool IsTabTwoShown);
}
