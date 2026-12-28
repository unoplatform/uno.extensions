using System;
using System.Threading;
using System.Threading.Tasks;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Uno.Extensions.Hosting;
using Uno.Extensions.Navigation.UI.Controls;
using Uno.Extensions.Navigation.UI.Tests.Pages;
using Uno.Extensions.Navigation.UI.Tests.ViewModels;
using Uno.UI.RuntimeTests;

namespace Uno.Extensions.Navigation.UI.Tests;

/// <summary>
/// uno.extensions#3362: <see cref="NavigationFrameContentUpdateHandler"/> re-hooks each frame region
/// on its own, so one region whose re-hook throws does not stop the others. Two sibling frame
/// regions (<see cref="RehookTwoFramesPage"/>) both get replaced content, and resolving one
/// region's route throws during the re-hook (<see cref="FailingRouteResolver"/>). The test runs
/// once per failing region, so in one of the two runs the failing region comes first in the walk,
/// whatever order the walk uses. Each region shares its name with its route, so the warning check
/// cannot tell the region name from the route name.
/// </summary>
public partial class Given_FrameContentRehook
{
	private const string RegionOne = RehookTwoFramesPage.RegionOneName;
	private const string RegionTwo = RehookTwoFramesPage.RegionTwoName;

	[TestMethod]
	public Task When_RegionOneFailsToRehook_Then_RegionTwoIsStillRehooked()
		=> AssertOtherRegionStillRehookedAsync(failingRegion: RegionOne, otherRegion: RegionTwo);

	[TestMethod]
	public Task When_RegionTwoFailsToRehook_Then_RegionOneIsStillRehooked()
		=> AssertOtherRegionStillRehookedAsync(failingRegion: RegionTwo, otherRegion: RegionOne);

	private async Task AssertOtherRegionStillRehookedAsync(string failingRegion, string otherRegion)
	{
		var (host, resolver, hostPage) = await SetupTwoFrameRegionsAsync();
		var previousRegionLogger = Uno.Extensions.Navigation.UI.Region.Logger;
		var logs = new CapturingLoggerProvider();

		try
		{
			var (failingReplacement, _) = SwapRegionContent(hostPage, failingRegion);
			var (otherReplacement, otherVm) = SwapRegionContent(hostPage, otherRegion);

			Uno.Extensions.Navigation.UI.Region.Logger = logs.CreateLogger(nameof(NavigationFrameContentUpdateHandler));
			resolver.FailOnPath = failingRegion;

			var rehook = () => NavigationFrameContentUpdateHandler.AfterVisualTreeUpdate(new[] { typeof(HotReloadVmPage) });

			rehook.Should().NotThrow("a failure in one region must not escape the hot-reload handler");
			resolver.FailOnPath = null;
			resolver.FailureCount.Should().Be(1,
				$"precondition: the re-hook of '{failingRegion}', and only it, must hit the failing route lookup");

			using var cts = new CancellationTokenSource(Timeout);
			await UIHelper.WaitFor(() => otherReplacement.InjectedNavigator is not null, cts.Token);

			otherReplacement.DataContext.Should().BeSameAs(otherVm,
				$"'{otherRegion}' must be re-hooked as usual: a XAML-only delta keeps the copied view model");
			failingReplacement.InjectedNavigator.Should().BeNull(
				$"the re-hook of '{failingRegion}' fails at the route lookup, which runs before it changes any state or queues a refresh");
			logs.Entries.Should().ContainSingle(
				entry => entry.Level == LogLevel.Warning
					&& entry.Message.Contains(failingRegion)
					&& entry.Exception is InvalidOperationException
					&& entry.Exception.Message.StartsWith(FailingRouteResolver.FailureMessagePrefix, StringComparison.Ordinal),
				"the failing region is logged as a warning, with its name and the exception");
		}
		finally
		{
			resolver.FailOnPath = null;
			Uno.Extensions.Navigation.UI.Region.Logger = previousRegionLogger;
			await host.StopAsync();
		}
	}

	private async Task<(IHost Host, FailingRouteResolver Resolver, RehookTwoFramesPage HostPage)> SetupTwoFrameRegionsAsync()
	{
		var window = new Window();

		var host = await window.InitializeNavigationAsync(
			buildHost: async () => UnoHost
				.CreateDefaultBuilder(typeof(Given_FrameContentRehook).Assembly)
				.UseNavigation(
					viewRouteBuilder: (views, routes) =>
					{
						views.Register(
							new ViewMap<RehookTwoFramesPage>(),
							new ViewMap<HotReloadVmPage, HotReloadVm>());

						routes.Register(
							new RouteMap("", Nested: new RouteMap[]
							{
								new RouteMap(
									"RehookTwoFramesPage",
									View: views.FindByView<RehookTwoFramesPage>(),
									IsDefault: true,
									Nested: new RouteMap[]
									{
										new RouteMap(RegionOne, View: views.FindByView<HotReloadVmPage>(), IsDefault: true),
										new RouteMap(RegionTwo, View: views.FindByView<HotReloadVmPage>()),
									}),
							}));
					},
					configure: config => config with { RouteResolver = typeof(FailingRouteResolver) },
					configureServices: (_, services) => services.AddSingleton<FailingRouteResolver>())
				.Build(),
			initialRoute: "RehookTwoFramesPage");

		var resolver = host.Services.GetRequiredService<FailingRouteResolver>();
		host.Services.GetRequiredService<IRouteResolver>().Should().BeSameAs(resolver,
			"precondition: navigation must resolve routes through the failing resolver");

		var root = (ContentControl)window.Content!;
		using var cts = new CancellationTokenSource(Timeout);
		await UIHelper.WaitFor(() => FindHostPage(root) is { } page && HasViewModel(page.FrameOne), cts.Token);

		var hostPage = FindHostPage(root)!;
		var hostNavigator = hostPage.Navigator()
			?? throw new InvalidOperationException("The host page has no navigator.");
		var response = await hostNavigator.NavigateRouteAsync(hostPage, "./" + RegionTwo).WaitAsync(Timeout);
		response.Should().NotBeNull($"precondition: the host page must answer the navigation to '{RegionTwo}'");
		response!.Success.Should().BeTrue($"precondition: the host page must navigate its '{RegionTwo}' frame");
		await UIHelper.WaitFor(() => HasViewModel(hostPage.FrameTwo), cts.Token);

		return (host, resolver, hostPage);
	}

	private static RehookTwoFramesPage? FindHostPage(ContentControl root)
		=> root.Content is FrameView frameView && frameView.FindName("NavigationFrame") is Frame frame
			? frame.Content as RehookTwoFramesPage
			: null;

	private static Frame RegionFrame(RehookTwoFramesPage hostPage, string regionName)
		=> regionName == RegionOne ? hostPage.FrameOne : hostPage.FrameTwo;

	private static bool HasViewModel(Frame frame)
		=> frame.Content is HotReloadVmPage { DataContext: HotReloadVm };

	private static (HotReloadVmPage Replacement, HotReloadVm CopiedViewModel) SwapRegionContent(RehookTwoFramesPage hostPage, string regionName)
	{
		var frame = RegionFrame(hostPage, regionName);
		var viewModel = (HotReloadVm)((HotReloadVmPage)frame.Content).DataContext;
		return (SwapFrameContent(frame, viewModel), viewModel);
	}
}
