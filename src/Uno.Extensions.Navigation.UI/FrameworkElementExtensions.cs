using System.Diagnostics.CodeAnalysis;

namespace Uno.Extensions.Navigation;

public static class FrameworkElementExtensions
{
	/// <summary>
	/// Attaches the specified IServiceProvider instance to the <paramref name="element"/> using the
	/// Region.ServiceProvider attached property. Any child element can access the IServiceProvider
	/// instance by traversing up the ancestor hierarchy
	/// </summary>
	/// <param name="element">The UIElement to attach the IServiceProvider instance to</param>
	/// <param name="services">The IServiceProvider instance</param>
	/// <returns>The attached IServiceProvider instance - scoped for use in this visual hierarchy</returns>
	public static IServiceProvider AttachServiceProvider(this UIElement element, IServiceProvider services)
	{
		var scopedServices = services.CreateScope().ServiceProvider;
		element.SetServiceProvider(scopedServices);
		return scopedServices;
	}

	public static Task HostAsync(
		this FrameworkElement root,
		IServiceProvider sp,
		string? initialRoute = "",
		Type? initialView = null,
		[DynamicallyAccessedMembers(Uno.Extensions.Diagnostics.Annotations.ViewModelRequirements)]
		Type? initialViewModel = null,
		Func<IServiceProvider, INavigator, Task>? initialNavigate = null)
	{
		var services = sp.CreateNavigationScope();

		// Create the Root region
		var elementRegion = new NavigationRegion(sp.GetRequiredService<ILogger<NavigationRegion>>(), root, services);

		var nav = elementRegion.Navigator();
		if (nav is not null)
		{
			var initialNavigation = () => nav.NavigateRouteAsync(root, initialRoute ?? string.Empty);

			// LaunchRoute() returns an empty route, not null, when there's no launch URL (desktop,
			// mobile). Keep only a real one: an empty launch route would match an initial navigation
			// that lands on the "" shell route and skip the initial view/view model navigation below.
			var launchRoute = sp.GetService<IOptions<HostConfiguration>>()?.Value?.LaunchRoute() is { } route && !route.IsEmpty()
				? route
				: null;
			var start = () => Task.CompletedTask;
			if (launchRoute is not null)
			{
				start = () => nav.NavigateRouteAsync(root, launchRoute.FullPath());
			}
			else if (initialNavigate is not null)
			{
				start = () => initialNavigate(services, nav);
			}
			else if (initialView is not null)
			{
				start = () => nav.NavigateViewAsync(root, initialView);
			}
			else if (initialViewModel is not null)
			{
				start = () => nav.NavigateViewModelAsync(root, initialViewModel);
			}
			var fullstart = async () =>
			{
				var response = await initialNavigation();

				if (response is null)
				{
					var logger = sp.GetService<ILogger<NavigationRegion>>();
					if (logger?.IsEnabled(LogLevel.Warning) == true)
					{
						logger.LogWarning(
							"Initial navigation returned null for route '{InitialRoute}' - " +
							"the application may display a blank screen. " +
							"Verify that route registrations include an IsDefault route and that the shell's visual tree is loaded.",
							initialRoute);
					}
				}

				// Skip start() only for a deep link the initial navigation already landed on (#2607).
				// With no launch URL the launch route is empty, not null; it must not be compared, or an
				// initial navigation that also ends on an empty route (no IsDefault route) would skip
				// initialNavigate and leave a blank screen (#2763).
				if (launchRoute is null ||
					launchRoute.IsEmpty() ||
					!launchRoute.FullPath().Equals(response?.Route?.FullPath(), StringComparison.OrdinalIgnoreCase))
				{
					await start();
				}
			};
			var startupTask = elementRegion.Services!.Startup(fullstart);
			return startupTask;
		}
		return Task.CompletedTask;
	}

	internal static async Task Startup(this IServiceProvider services, Func<Task> afterStartup)
	{
		var startupServices = services
								.GetServices<IHostedService>()
									.Select(x => x as IStartupService)
									.Where(x => x is not null)
								.Union(services.GetServices<IStartupService>()).ToArray();

		var startServices = startupServices.Select(x => x?.StartupComplete() ?? Task.CompletedTask).ToArray();
		if (startServices?.Any() ?? false)
		{
			await Task.WhenAll(startServices);
		}
		var postStartupTask = afterStartup();
		await postStartupTask;
	}

	private static DispatcherQueue? GetDispatcher(this FrameworkElement? element) =>
#if WINUI
		element?.DispatcherQueue;
#else
		Windows.ApplicationModel.Core.CoreApplication.MainView.DispatcherQueue;
#endif

	/// <summary>
	/// Waits for <paramref name="element"/> to load, but gives up as soon as
	/// <paramref name="hostView"/> leaves the tree (or is already detached): a child
	/// element cannot load while its hosting subtree is detached — waiting on a
	/// detached subtree hangs the navigation pipeline forever (spec 006: the hosting
	/// tree being re-grafted mid-navigation, e.g. Hot Design wrapping the app content
	/// during bootstrap). The wait is cancelled via the <see cref="EnsureLoaded"/>
	/// cancellation token when the host unloads.
	/// Callers fall through on <see langword="false"/>; the request is then parked by
	/// the child-forwarding stage and resumed when the region re-attaches.
	/// </summary>
	/// <param name="element">The element to wait for.</param>
	/// <param name="hostView">The view hosting <paramref name="element"/>.</param>
	/// <param name="cancellation">Cancelled by a caller that knows <paramref name="element"/> will never load, e.g. because it was replaced.</param>
	/// <returns><see langword="true"/> when <paramref name="element"/> loaded; <see langword="false"/> when the wait was given up.</returns>
	internal static async Task<bool> EnsureLoadedWhileHostAttached(this FrameworkElement? element, FrameworkElement? hostView, CancellationToken cancellation = default)
	{
		if (element is null)
		{
			return false;
		}

		if (hostView is null)
		{
			return await element.EnsureLoaded(cancellation: cancellation);
		}

		using var waitCancelled = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
		RoutedEventHandler onUnloaded = (_, _) => waitCancelled.Cancel();
		hostView.Unloaded += onUnloaded;
		try
		{
			// Checked after subscribing to Unloaded so a detach in between can't be missed.
			if (!hostView.IsLoaded)
			{
				return element.IsLoaded;
			}

			return await element.EnsureLoaded(cancellation: waitCancelled.Token);
		}
		finally
		{
			hostView.Unloaded -= onUnloaded;
		}
	}

	internal static async Task<bool> EnsureLoaded(this FrameworkElement? element, int? timeoutInSeconds = default, CancellationToken cancellation = default)
	{
		if (element is null)
		{
			return false;
		}

		var dispatcher = element.GetDispatcher();
		var success = true;
		if (dispatcher is not null)
		{
			using var cancelSource = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
			if (timeoutInSeconds is not null)
			{
				cancelSource.CancelAfter(TimeSpan.FromSeconds(timeoutInSeconds.Value));
			}
			var cancelToken = cancelSource.Token;
			success = await dispatcher.ExecuteAsync(async () =>
			{
				try
				{
					await EnsureElementLoaded(element, cancelToken);
					return true;
				}
				catch
				{
					if (cancelToken.IsCancellationRequested)
					{
						return false;
					}
					else
					{
						throw;
					}
				}
			});
		}


#if __ANDROID__
		// EnsureLoaded can return from LayoutUpdated causing the remaining task to continue from the measure pass.
		// This is problematic as modifying the visual tree during that moment
		// could potentially leave the visual tree in a broken state.
		// By yielding here, we avoid such situation from happening.
		await Task.Yield();
#endif

		return success;
	}
	private static Task EnsureElementLoaded(this FrameworkElement? element, CancellationToken cancellationToken)
	{
		if (element == null ||
			element.IsLoaded)
		{
			return Task.CompletedTask;
		}

		var completion = new TaskCompletionSource<bool>();

		// Note: We're attaching to three different events to
		// a) always detect when element is loaded (sometimes Loaded is never fired)
		// b) detect as soon as IsLoaded is true (Loading and Loaded not always in right order)

		RoutedEventHandler? loaded = null;
		EventHandler<object>? layoutChanged = null;
		TypedEventHandler<FrameworkElement, object>? loading = null;
		SizeChangedEventHandler? sizeChanged = null;

		void Detach()
		{
			element.Loaded -= loaded;
			element.Loading -= loading;
			element.LayoutUpdated -= layoutChanged;
			element.SizeChanged -= sizeChanged;
		}

		CancellationTokenRegistration? rego = null;
		Action timeoutAction = () =>
		{
			rego?.Dispose();
			completion.TrySetCanceled(cancellationToken);

			// A timeout cancels from a timer thread; the handlers are removed on the element's thread.
			if (element.DispatcherQueue is { HasThreadAccess: false } queue)
			{
				queue.TryEnqueue(Detach);
			}
			else
			{
				Detach();
			}
		};

		rego = cancellationToken.Register(timeoutAction);

		Action<bool> loadedAction = (overrideLoaded) =>
		{
			if (element.IsLoaded ||
				(element.ActualHeight > 0 && element.ActualWidth > 0))
			{
				rego?.Dispose();

#pragma warning disable CS8625 // Cannot convert null literal to non-nullable reference type.
				completion.TrySetResult(true);
#pragma warning restore CS8625 // Cannot convert null literal to non-nullable reference type.

				Detach();
			}
		};

		loaded = (s, e) => loadedAction(false);
		loading = (s, e) => loadedAction(false);
		layoutChanged = (s, e) => loadedAction(true);
		sizeChanged = (s, e) => loadedAction(true);

		element.Loaded += loaded;
		element.Loading += loading;
		element.LayoutUpdated += layoutChanged;
		element.SizeChanged += sizeChanged;

		if (element.IsLoaded ||
			(element.ActualHeight > 0 && element.ActualWidth > 0))
		{
			loadedAction(false);
		}

		return completion.Task;
	}

	internal static async ValueTask InjectServicesAndSetDataContextAsync(
		this FrameworkElement view,
		IServiceProvider services,
		INavigator navigation,
		object? viewModel)
	{
		if (view is not null)
		{
			if (viewModel is not null &&
				view.DataContext != viewModel)
			{
				view.DataContext = viewModel;
				if(view is IForceBindingsUpdate updatableView)
				{
					await updatableView.ForceBindingsUpdateAsync();
				}
			}
		}

		if (view is IInjectable<INavigator> navAware)
		{
			navAware.Inject(navigation);
		}

		if (view is IInjectable<IServiceProvider> spAware)
		{
			spAware.Inject(services);
		}
	}
}
