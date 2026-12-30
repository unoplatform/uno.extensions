using System.Linq;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Uno.Toolkit.UI;

namespace Uno.Extensions.Navigation.UI.Tests.Pages.SelectorNav;

/// <summary>
/// Base for the shells of <c>Given_SelectorWithoutChildRegions</c>: a composite region whose
/// child regions are given by the derived page. <see cref="TabBar"/> is the selector under test.
/// </summary>
public abstract partial class SelectorShellPage : Page
{
	public TabBar TabBar { get; } = CreateTabBar("TabOne", "TabTwo");

	protected SelectorShellPage(params FrameworkElement[] otherRegions)
	{
		var shell = new StackPanel();
		Region.SetAttached(shell, true);
		foreach (var region in otherRegions.Append(TabBar))
		{
			shell.Children.Add(region);
		}

		Content = shell;
	}

	protected static TabBar CreateTabBar(params string[] tabs)
	{
		var tabBar = new TabBar();
		Region.SetAttached(tabBar, true);
		foreach (var tab in tabs)
		{
			var item = new TabBarItem { Content = tab, IsSelectable = true };
			Region.SetName(item, tab);
			tabBar.Items.Add(item);
		}

		return tabBar;
	}

	protected static Grid CreateContentRegion(string? name = null)
	{
		var content = new Grid();
		Region.SetAttached(content, true);
		Region.SetNavigator(content, "Visibility");
		if (name is not null)
		{
			Region.SetName(content, name);
		}

		return content;
	}
}

/// <summary>The usual shell: the content region beside the selector shows the selected tab.</summary>
public sealed partial class SelectorWithContentPage : SelectorShellPage
{
	public SelectorWithContentPage() : base(CreateContentRegion())
	{
	}
}

/// <summary>
/// A responsive shell: a <see cref="NavigationView"/> that hosts the content region, with the
/// selector under test beside it.
/// </summary>
public sealed partial class SelectorBesideNavigationViewPage : SelectorShellPage
{
	public SelectorBesideNavigationViewPage() : base(CreateNavigationView())
	{
	}

	private static NavigationView CreateNavigationView()
	{
		var navigationView = new NavigationView { IsSettingsVisible = false, Content = CreateContentRegion() };
		Region.SetAttached(navigationView, true);
		foreach (var tab in new[] { "TabOne", "TabTwo" })
		{
			var item = new NavigationViewItem { Content = tab };
			Region.SetName(item, tab);
			navigationView.MenuItems.Add(item);
		}

		return navigationView;
	}
}

/// <summary>Misconfigured: nothing beside the selector.</summary>
public sealed partial class SelectorAlonePage : SelectorShellPage
{
}

/// <summary>Misconfigured: the only region beside the selector is another selector without content.</summary>
public sealed partial class TwoSelectorsWithoutContentPage : SelectorShellPage
{
	public TwoSelectorsWithoutContentPage() : base(CreateTabBar("TabOne", "TabTwo"))
	{
	}
}

/// <summary>
/// Misconfigured: the content region is named after neither tab, so the composite region does not
/// forward the route to it.
/// </summary>
public sealed partial class SelectorWithOtherNamedContentPage : SelectorShellPage
{
	public SelectorWithOtherNamedContentPage() : base(CreateContentRegion("Elsewhere"))
	{
	}
}

/// <summary>
/// Misconfigured in the same way, one level down: the region beside the selector is a composite
/// region that accepts the route but has no child to forward it to.
/// </summary>
public sealed partial class SelectorWithOtherNamedContentInWrapperPage : SelectorShellPage
{
	public SelectorWithOtherNamedContentInWrapperPage() : base(CreateWrapper())
	{
	}

	private static Grid CreateWrapper()
	{
		var wrapper = new Grid { Children = { CreateContentRegion("Elsewhere") } };
		Region.SetAttached(wrapper, true);
		return wrapper;
	}
}

/// <summary>
/// Misconfigured: the second selector has no item for TabTwo, so the composite region rejects
/// that route and the content region never receives it.
/// </summary>
public sealed partial class SelectorsWithDifferentTabsPage : SelectorShellPage
{
	public SelectorsWithDifferentTabsPage() : base(CreateContentRegion(), CreateTabBar("TabOne"))
	{
	}
}
