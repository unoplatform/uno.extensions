using System.Diagnostics.CodeAnalysis;
using System.Runtime.Loader;

namespace Uno.Extensions.Navigation;

public class RouteResolverDefault : RouteResolver
{
	public bool ReturnImplicitMapping { get; set; } = true;

	public string[] ViewSuffixes { get; set; } = new[] { "View", "Page", "Control", "Flyout", "Dialog", "Popup" };

	public string[] ViewModelSuffixes { get; set; } = new[] { "Model", "ViewModel", "VM" };

	private IDictionary<string, Type>? loadedTypes;

	private object? loadedTypesLock;

	private string loadedTypesScope = string.Empty;

	private readonly HashSet<string> implicitPaths = new();

	private bool isRestoringImplicitRoutes;

	public RouteResolverDefault(
		ILogger<RouteResolverDefault> logger,
		IRouteRegistry routes,
		IViewRegistry views
		) : base(logger, routes, views)
	{
	}

	protected override RouteInfo? InternalFindByPath(string? path)
	{
		var map = base.InternalFindByPath(path);
		return map ?? DefaultMapping(path: path).FirstOrDefault();
	}

	protected override RouteInfo[] InternalFindByViewModel(
		[DynamicallyAccessedMembers(Uno.Extensions.Diagnostics.Annotations.ViewModelRequirements)]
		Type? viewModel)
	{
		var map = base.InternalFindByViewModel(viewModel);
		return map.Any() ? map : DefaultMapping(viewModel: viewModel);
	}

	internal override RouteInfo? FindExistingByPath(string path)
		=> base.InternalFindByPath(path);

	internal override RouteInfo? FindExistingByViewModel(
		[DynamicallyAccessedMembers(Uno.Extensions.Diagnostics.Annotations.ViewModelRequirements)]
		Type viewModelType)
		=> base.InternalFindByViewModel(viewModelType).FirstOrDefault();

	protected override RouteInfo[] InternalFindByView(Type? view)
	{
		var map = base.InternalFindByView(view);
		return map.Any() ? map : DefaultMapping(view: view);
	}


	private RouteInfo[] DefaultMapping(
		string? path = null,
		Type? view = null,
		[DynamicallyAccessedMembers(Uno.Extensions.Diagnostics.Annotations.ViewModelRequirements)]
		Type? viewModel = null)
	{
		var routeMap = InternalDefaultMapping(path, view, viewModel);
		if (routeMap is not null)
		{
			// If the default mapping is being created by a mapped route resolver, the un-mapped
			// routemap may already be added to the Mappings table, so remove it.
			Mappings.Remove(route => route.Path == routeMap.Path);
			Mappings.Add(routeMap);
			if (routeMap.RenderView is not null || routeMap.ViewModel is not null)
			{
				implicitPaths.Add(routeMap.Path);
			}
			return new[] { routeMap };
		}
		return Array.Empty<RouteInfo>();
	}

	/// <summary>
	/// Rebuilds the registered routes, then resolves again the implicit routes that navigation already found.
	/// Nothing navigates here, so what is still missing is not a warning.
	/// </summary>
	internal override void Rebuild()
	{
		base.Rebuild();

		isRestoringImplicitRoutes = true;
		try
		{
			foreach (var path in implicitPaths.ToArray())
			{
				if (FindExistingByPath(path) is null)
				{
					DefaultMapping(path: path);
				}
			}
		}
		finally
		{
			isRestoringImplicitRoutes = false;
		}
	}

	protected virtual RouteInfo? InternalDefaultMapping(
		string? path = null,
		Type? view = null,
		[DynamicallyAccessedMembers(Uno.Extensions.Diagnostics.Annotations.ViewModelRequirements)]
		Type? viewModel = null)
	{
		if (path is null && view is null && viewModel is null)
		{
			return default;
		}

		if (!ReturnImplicitMapping)
		{
			if (Logger.IsEnabled(LogLevel.Debug)) Logger.LogDebugMessage("Implicit mapping disabled");
			return default;
		}

		// Trim any qualifiers
		path = path.ExtractBase(out _, out _);

		// If no path is provided, attempt to get a path from the view or viewmodel type provided
		if (string.IsNullOrWhiteSpace(path))
		{
			path = PathFromTypes(view, viewModel);
		}

		// If path is still null, we can't build a mapping, so just return
		if (path is null || string.IsNullOrWhiteSpace(path))
		{
			if (Logger.IsEnabled(LogLevel.Warning))
				Logger.LogWarningMessage($"Unable to resolve path from types. Path: '{path}', View: '{view?.Name}', ViewModel: '{viewModel?.Name}'");
			return default;
		}

		// Attempt to find a viewmap to build the routeinfo from
		var viewMap = ViewMaps.Items.FirstOrDefault(x =>
		{
			var mapView = x.View ?? x.ViewSelector?.Invoke();
			var mapViewModel = x.ViewModel;
			var mapPath = PathFromTypes(mapView, mapViewModel);
			return mapPath == path;
		});
		if (viewMap is not null)
		{
			var viewFunc = (viewMap.View is not null) ?
										   () => viewMap.View :
										   viewMap.ViewSelector;
			var defaultMapFromViewMap = new RouteInfo(
										   Path: path,
										   View: viewFunc,
										   ViewAttributes: viewMap.ViewAttributes,
										   ViewModel: viewMap.ViewModel,
										   Data: viewMap.Data?.Data,
										   ToQuery: viewMap?.Data?.UntypedToQuery,
										   FromQuery: viewMap?.Data?.UntypedFromQuery,
										   ResultData: viewMap?.ResultData,
										   IsDialogViewType: () =>
										   {
											   return IsDialogViewType(viewFunc?.Invoke());
										   });
			Mappings.Add(defaultMapFromViewMap);
			if (Logger.IsEnabled(LogLevel.Debug)) Logger.LogDebugMessage($"Created default mapping from viewmap - Path '{defaultMapFromViewMap.Path}'");
			return defaultMapFromViewMap;
		}

		if (Logger.IsEnabled(LogLevel.Information))
			Logger.LogInformationMessage($"For better performance (avoid reflection), create mapping for path '{path}', view '{view?.Name}', view model '{viewModel?.Name}'");

		if (view is null)
		{
			var trimmedPath = TrimSuffices(path, ViewModelSuffixes);
			view = TypeFromPath(trimmedPath, true, ViewSuffixes, type => type.IsSubclassOf(typeof(FrameworkElement)));

			if (view is not null)
			{
				if (Logger.IsEnabled(LogLevel.Information))
					Logger.LogInformationMessage($"Potential conflict detected: The route '{path}' resolved to a common control or class name '{view.Name}'. This could lead to unexpected behavior.");
			}
			
		}

		if (viewModel is null)
		{
			var trimmedPath = TrimSuffices(path, ViewSuffixes);
			viewModel = TypeFromPath(trimmedPath, false, ViewModelSuffixes);
		}

		if (path is not null && !string.IsNullOrWhiteSpace(path))
		{
			var defaultMap = new RouteInfo(path, View: () => view, ViewModel: viewModel, IsDialogViewType: () =>
			{
				return IsDialogViewType(view);
			});
			if (Logger.IsEnabled(LogLevel.Debug)) Logger.LogDebugMessage($"Created default mapping - Path '{defaultMap.Path}'");
			Mappings.Add(defaultMap);
			return defaultMap;
		}

		if (Logger.IsEnabled(LogLevel.Warning)) Logger.LogWarningMessage($"Unable to create default mapping for path '{path}', view '{view?.Name}', view model '{viewModel?.Name}'");
		return default;
	}

	[UnconditionalSuppressMessage("Trimming", "IL2072", Justification = "Codepath originally intended for non-trimming use. If this is the linchpin, we're doomed.")]
	[return: DynamicallyAccessedMembers(Uno.Extensions.Diagnostics.Annotations.ViewModelRequirements)]
	private Type? TypeFromPath(string path, bool allowMatchExact, IEnumerable<string> suffixes, Func<Type, bool>? condition = null)
	{
		if (string.IsNullOrWhiteSpace(path))
		{
			if (Logger.IsEnabled(LogLevel.Warning))
				Logger.LogWarningMessage($"Navigation failed: Empty or null path provided.");
			return default;
		}

		if (allowMatchExact && TryGetLoadedType(path, out var type))
		{
			if (Logger.IsEnabled(LogLevel.Debug))
				Logger.LogDebugMessage($"Auto-resolve: Exact type match found for path '{path}' → {type.FullName}");
			return type;
		}

		foreach (var suffix in suffixes)
		{
			if (TryGetLoadedType($"{path}{suffix}", out type))
			{
				if (condition?.Invoke(type) ?? true)
				{
					if (Logger.IsEnabled(LogLevel.Debug))
						Logger.LogDebugMessage($"Auto-resolve: Found type '{path}{suffix}' → {type.FullName} (suffix match)");
					return type;
				}
				else if (Logger.IsEnabled(LogLevel.Trace))
				{
					Logger.LogTraceMessage($"Auto-resolve: Type '{path}{suffix}' found but failed condition check (not a FrameworkElement subclass?)");
				}
			}
		}
		if (isRestoringImplicitRoutes)
		{
			if (Logger.IsEnabled(LogLevel.Debug))
				Logger.LogDebugMessage($"Auto-resolve: No type found again for path '{path}' after a route rebuild");
		}
		else if (Logger.IsEnabled(LogLevel.Warning))
			Logger.LogWarningMessage($"Navigation failed: Could not resolve type for path '{path}'. Searched {loadedTypesScope}; types in any other load context need an explicit ViewMap/RouteMap.");

		return null;

		[UnconditionalSuppressMessage("Trimming", "IL2026", Justification = "LoadedTypes has the message; suppress use to limit contagion.")]
		bool TryGetLoadedType(string path, [NotNullWhen (true)] out Type? type)
        {
            return LoadedTypes.TryGetValue(path, out type);
        }
	}

	private string PathFromTypes(
		Type? view,
		[DynamicallyAccessedMembers(Uno.Extensions.Diagnostics.Annotations.ViewModelRequirements)]
		Type? viewModel)
	{
		if (view is null && viewModel is null)
		{
			return string.Empty;
		}

		var path = ViewTypeToPath(view);
		if (!string.IsNullOrWhiteSpace(path))
		{
			return path;
		}

		return ViewModelTypeToPath(viewModel);
	}

	private string ViewTypeToPath(Type? view)
	{
		return TypeToPath(view, ViewSuffixes);
	}

	private string ViewModelTypeToPath(Type? view)
	{
		return TypeToPath(view, ViewModelSuffixes);
	}

	private string TypeToPath(Type? view, IEnumerable<string> suffixes)
	{
		var path = view?.Name + string.Empty;
		return TrimSuffices(path, suffixes);
	}

	private string TrimSuffices(string? path, IEnumerable<string> suffixes)
	{
		if (path is null)
		{
			return string.Empty;
		}

		var best = path;
		foreach (var item in suffixes)
		{
			var candidate = path.TrimEnd(item, StringComparison.InvariantCultureIgnoreCase);
			if (candidate.Length < best.Length)
			{
				best = candidate;
			}
		}

		return best;
	}

	public IDictionary<string, Type> LoadedTypes
	{
		[RequiresUnreferencedCode("From Assembly.GetTypes(): Types might be removed")]
		get => LazyInitializer.EnsureInitialized(ref loadedTypes, ref loadedTypesLock, IndexLoadedTypes);
	}

	/// <summary>
	/// Lets the by-name lookup find the types that a hot reload added after the index was built.
	/// </summary>
	internal void IndexUpdatedTypes(Type[] updatedTypes)
	{
		// An index that is not built yet will find these types by itself.
		if (loadedTypes is { } types)
		{
			RouteTypeIndex.Add(types, typeof(RouteResolverDefault).Assembly, updatedTypes);
		}
	}

	[RequiresUnreferencedCode("From Assembly.GetTypes(): Types might be removed")]
	private IDictionary<string, Type> IndexLoadedTypes()
	{
		var (ownContext, types) = RouteTypeIndex.For(typeof(RouteResolverDefault).Assembly, (assembly, error) =>
		{
			if (Logger.IsEnabled(LogLevel.Warning))
				Logger.LogWarning(error, "Auto-resolve: Types of assembly {Assembly} could not all be loaded; those that failed are not searched for implicit routes", assembly.FullName);
		});

		loadedTypesScope = ownContext == AssemblyLoadContext.Default
			? "the default load context"
			: $"load context '{ownContext.Name}' and the default one";
		if (Logger.IsEnabled(LogLevel.Debug))
			Logger.LogDebugMessage($"Auto-resolve: Indexed {types.Count} types from {loadedTypesScope}");

		return types;
	}
}
