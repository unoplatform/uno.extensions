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
/// Reproduces spec 006: the initial navigation dies silently when the hosting tree is
/// re-grafted (detached and re-attached) while the request is being forwarded to child
/// regions — the production case is Hot Design re-hosting an ALC-loaded app's content
/// moments after launch, leaving the shell Frame permanently empty (blank app).
///
/// The deterministic seam: the FrameView's inner Frame raises Loaded while it is still
/// empty (navigation only lands after the parent forwards the request), and the
/// child-forwarding continuation is queued behind that dispatch. Detaching the window
/// content inside Frame.Loaded therefore always lands between "child region attached"
/// and "request forwarded" — the same gap the in-vivo timeline shows
/// (Frame loaded t=1647, tree unloaded t=1900, request dropped, blank forever).
/// </summary>
[TestClass]
[RunsOnUIThread]
public class Given_NestedNavReloadRecovery
{
	private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(15);

	[TestMethod]
	public async Task When_ContentDetachedDuringInitialNavigation_Then_RouteResumesOnReattach()
	{
		var window = new Window();

		var initTask = window.InitializeNavigationAsync(
			buildHost: () => Task.FromResult(UnoHost
				.CreateDefaultBuilder(typeof(Given_NestedNavReloadRecovery).Assembly)
				.UseNavigation(
					viewRouteBuilder: (views, routes) =>
					{
						views.Register(
							new ViewMap<TestPageOne>());

						routes.Register(
							new RouteMap("", Nested: new RouteMap[]
							{
								new RouteMap("TestPageOne", View: views.FindByView<TestPageOne>(), IsDefault: true),
							}));
					})
				.Build()),
			// Explicit initial route, matching the production app shape (the generated
			// apps navigate initialRoute: "Main"): this drives the root ContentControl
			// navigator's Show() → FrameView → inner Frame region — the topology whose
			// mid-flight re-graft this test exercises. (Descending from "" to an
			// IsDefault leaf requires children to already be attached — see
			// HotReload.Spec.md "Initial route must be explicit".)
			initialRoute: "TestPageOne");

		var root = window.Content as ContentControl;
		root.Should().NotBeNull("Window.Content should be the navigation root ContentControl");

		IHost? host = null;
		try
		{
			// Hook the inner Frame's Loaded synchronously, when the root shows the FrameView:
			// polling for the Frame can miss it on a window that loads it within a tick.
			Frame? frame = null;
			var detachedDuringLoad = false;
			var contentCallback = root!.RegisterPropertyChangedCallback(ContentControl.ContentProperty, (_, _) =>
			{
				if (frame is null && root.Content is FrameView { Content: Frame f })
				{
					frame = f;
					f.Loaded += OnFrameLoaded;
				}
			});

			void OnFrameLoaded(object s, RoutedEventArgs e)
			{
				frame!.Loaded -= OnFrameLoaded;

				// Re-graft equivalent: the host detaches the app content mid-bootstrap
				// (production: Hot Design moves Window content into its own host).
				// Runs inside the Loaded dispatch — before the queued child-forwarding
				// continuation of the in-flight initial navigation.
				detachedDuringLoad = true;
				window.Content = new Border();
			}

			// The initial navigation completes (today: "successfully", having silently
			// dropped the child-bound route because the frame region detached).
			using (var initCts = new CancellationTokenSource(TestTimeout))
			{
				var completed = await Task.WhenAny(initTask, Task.Delay(Timeout.Infinite, initCts.Token));
				completed.Should().Be(initTask, "initial navigation should complete (not hang) while the content is detached");
			}

			host = await initTask;
			root.UnregisterPropertyChangedCallback(ContentControl.ContentProperty, contentCallback);

			// Preconditions for the scenario: the detach really happened during load and
			// the frame is still empty (the route was dropped, not delivered).
			detachedDuringLoad.Should().BeTrue("the Frame.Loaded hook must observe the load (scenario precondition)");
			frame!.Content.Should().BeNull("the dropped child-bound route must not have reached the frame yet (scenario precondition)");

			// Re-graft completes: the app content returns to the tree (production: Hot
			// Design's host materializes its template and re-attaches the content).
			window.Content = root;

			// The initial route must reach the frame once its region re-attaches.
			using (var cts = new CancellationTokenSource(TestTimeout))
			{
				await UIHelper.WaitFor(
					() => frame!.Content is TestPageOne,
					cts.Token);
			}

			(frame!.Content is TestPageOne).Should().BeTrue(
				"the initial navigation must resume after the content is re-attached — " +
				"a dropped child-forward that never resumes leaves the shell permanently blank (spec 006)");
		}
		finally
		{
			if (host is not null)
			{
				await host.StopAsync();
			}
		}
	}

	/// <summary>
	/// Same re-graft, on the shape an app gets from <c>NavigateAsync&lt;Shell&gt;()</c> with a
	/// view-model-only shell route: the root shows a FrameView and forwards an <b>empty</b> route,
	/// which the child Frame only gets after <c>DefaultRouteRequest</c> resolves the IsDefault page.
	/// With the children detached, that lookup sees an empty child list (#3364).
	/// </summary>
	[TestMethod]
	public async Task When_ContentDetachedWhileDefaultRouteIsForwarded_Then_DefaultPageShownOnReattach()
	{
		var window = UnitTestsUIContentHelper.CurrentTestWindow!;
		var root = new ContentControl
		{
			HorizontalAlignment = HorizontalAlignment.Stretch,
			VerticalAlignment = VerticalAlignment.Stretch,
			HorizontalContentAlignment = HorizontalAlignment.Stretch,
			VerticalContentAlignment = VerticalAlignment.Stretch,
		};

		UnitTestsUIContentHelper.SaveOriginalContent();
		window.Content = root;

		// Detach inside the gap between the root navigator's "Region has N children" check and its
		// dispatched read of those children: the trace line is written synchronously between the two.
		var detachAfterChildCheck = new LogMessageHookProvider(
			"CoreNavigateAsync - Region has ",
			() => window.Content = new Border());
		var logs = new CapturingLoggerProvider();

		IHost? host = null;
		try
		{
			var initTask = window.InitializeNavigationAsync(
				buildHost: () => Task.FromResult(UnoHost
					.CreateDefaultBuilder(typeof(Given_NestedNavReloadRecovery).Assembly)
					.ConfigureServices(services => services.AddLogging(logging =>
					{
						logging.SetMinimumLevel(LogLevel.Trace);
						logging.AddProvider(detachAfterChildCheck);
						logging.AddProvider(logs);
					}))
					.UseNavigation(
						viewRouteBuilder: (views, routes) =>
						{
							views.Register(
								new ViewMap(ViewModel: typeof(StartupShellModel)),
								new ViewMap<TestPageOne>());

							routes.Register(
								new RouteMap("", View: views.FindByViewModel<StartupShellModel>(), Nested: new RouteMap[]
								{
									new RouteMap("TestPageOne", View: views.FindByView<TestPageOne>(), IsDefault: true),
								}));
						})
					.Build()),
				navigationRoot: root);

			using (var initCts = new CancellationTokenSource(TestTimeout))
			{
				var completed = await Task.WhenAny(initTask, Task.Delay(Timeout.Infinite, initCts.Token));
				completed.Should().Be(initTask, "initial navigation should complete (not hang) while the content is detached");
			}

			host = await initTask;

			detachAfterChildCheck.HasFired.Should().BeTrue("the content must be detached after the child check (scenario precondition)");
			var frameView = root.Content.Should().BeOfType<FrameView>("the root shows the shell's FrameView (scenario precondition)").Subject;
			var frame = frameView.Content.Should().BeOfType<Frame>("the FrameView hosts the shell's Frame (scenario precondition)").Subject;
			frame.Content.Should().BeNull("the default route must not have reached the frame before the re-attach (scenario precondition)");

			window.Content = root;

			using (var cts = new CancellationTokenSource(TestTimeout))
			{
				await UIHelper.WaitFor(() => frame.Content is TestPageOne, cts.Token);
			}

			(frame.Content is TestPageOne).Should().BeTrue(
				"the default route must reach the frame once its region re-attaches — " +
				"dropping it leaves the shell's frame permanently empty (#3364)");
			logs.Entries.Should().Contain(
				e => e.Message.Contains("Parking navigation") && e.Message.Contains("child regions detached while the request was forwarded"),
				"the forward must be parked by the empty child read, not by an earlier or later check");
			logs.Entries.Should().NotContain(
				e => e.Message.Contains("Route is still empty after applying defaults"),
				"the empty-route forward must not reach the default-route lookup with no children");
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
}
