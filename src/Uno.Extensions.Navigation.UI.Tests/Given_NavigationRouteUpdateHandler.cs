using System;
using System.Collections.Generic;
using System.Linq;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Uno.Extensions.Navigation;
using Uno.Extensions.Navigation.Regions;
using Uno.Extensions.Navigation.UI;

namespace Uno.Extensions.Navigation.UI.Tests;

[TestClass]
public partial class Given_NavigationRouteUpdateHandler
{
	[TestMethod]
	public void When_Unregister_Then_ContextLiveTreeReferencesCleared()
	{
		var resolver = CreateResolver();
		var context = new NavigationRouteContext
		{
			RouteBuilder = (_, _) => { },
			Views = new ViewRegistry(new ServiceCollection()),
			Routes = new RouteRegistry(new ServiceCollection()),
			Resolver = resolver,
			RootRegion = new FakeRegion(),
		};

		NavigationRouteUpdateHandler.Register(context);
		NavigationRouteUpdateHandler.Unregister(context);

		context.Resolver.Should().BeNull("Unregister must drop the resolver so the route tree is released");
		context.RootRegion.Should().BeNull("Unregister must drop the live region tree reference");
	}

	[TestMethod]
	public void When_RootRegionSet_Then_ItIsHeldWeakly()
	{
		var context = new NavigationRouteContext
		{
			RouteBuilder = (_, _) => { },
			Views = new ViewRegistry(new ServiceCollection()),
			Routes = new RouteRegistry(new ServiceCollection()),
		};

		var reference = AssignRootRegion(context);

		for (var i = 0; i < 10 && reference.IsAlive; i++)
		{
			GC.Collect();
			GC.WaitForPendingFinalizers();
			GC.Collect();
		}

		reference.IsAlive.Should().BeFalse("RootRegion must be held weakly so it does not pin the region tree");
		context.RootRegion.Should().BeNull("a collected root region reads back as null");
	}

	[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
	private static WeakReference AssignRootRegion(NavigationRouteContext context)
	{
		var region = new FakeRegion();
		context.RootRegion = region;
		return new WeakReference(region, trackResurrection: false);
	}

	private sealed class FakeRegion : IRegion
	{
		public string? Name => null;
		public Microsoft.UI.Xaml.FrameworkElement? View => null;
		public IServiceProvider? Services => null;
		public IRegion? Parent => null;
		public System.Collections.Generic.ICollection<IRegion> Children { get; } = new System.Collections.Generic.List<IRegion>();
		public void ReassignParent() { }
		public void Detach() { }
	}

	[TestMethod]
	public void When_UpdatedTypesAreNull_Then_CascadeIsAllowed()
	{
		var resolver = CreateResolver();

		var shouldCascade = NavigationRouteUpdateHandler.ShouldCascadeForUpdatedTypes(null, resolver);

		shouldCascade.Should().BeTrue();
	}

	[TestMethod]
	public void When_UpdatedTypeIsNotNavigationRegistered_Then_CascadeIsSkipped()
	{
		var resolver = CreateResolver();

		var shouldCascade = NavigationRouteUpdateHandler.ShouldCascadeForUpdatedTypes([typeof(GeneratedXamlPartial)], resolver);

		shouldCascade.Should().BeFalse();
	}

	[TestMethod]
	public void When_UpdatedTypeIsRegisteredView_Then_CascadeIsAllowed()
	{
		var resolver = CreateResolver();

		var shouldCascade = NavigationRouteUpdateHandler.ShouldCascadeForUpdatedTypes([typeof(RegisteredPage)], resolver);

		shouldCascade.Should().BeTrue();
	}

	[TestMethod]
	public void When_UpdatedTypeIsRegisteredViewModel_Then_CascadeIsAllowed()
	{
		var resolver = CreateResolver();

		var shouldCascade = NavigationRouteUpdateHandler.ShouldCascadeForUpdatedTypes([typeof(RegisteredViewModel)], resolver);

		shouldCascade.Should().BeTrue();
	}

	[TestMethod]
	public void When_CollectUpdatedViewModels_WithNullTypes_Then_Empty()
	{
		var resolver = CreateResolver();

		NavigationRouteUpdateHandler.CollectUpdatedViewModels(null, resolver).Should().BeEmpty(
			"an unknown delta must refresh nothing — conservative default");
	}

	[TestMethod]
	public void When_CollectUpdatedViewModels_WithUnregisteredType_Then_Empty()
	{
		var resolver = CreateResolver();

		NavigationRouteUpdateHandler.CollectUpdatedViewModels([typeof(GeneratedXamlPartial)], resolver).Should().BeEmpty();
	}

	[TestMethod]
	public void When_CollectUpdatedViewModels_WithRegisteredViewModel_Then_ContainsViewModel()
	{
		var resolver = CreateResolver();

		NavigationRouteUpdateHandler.CollectUpdatedViewModels([typeof(RegisteredViewModel)], resolver)
			.Should().BeEquivalentTo(new[] { typeof(RegisteredViewModel) });
	}

	[TestMethod]
	public void When_CollectUpdatedViewModels_WithRegisteredViewOnly_Then_Empty()
	{
		var resolver = CreateResolver();

		// Updated views are owned by Uno's element-update walk; a view-only delta must not
		// trigger a view-model rebuild (it would discard un-persisted view-model state on
		// every page edit — the behavior Given_FrameContentRehook pins).
		NavigationRouteUpdateHandler.CollectUpdatedViewModels([typeof(RegisteredPage)], resolver).Should().BeEmpty();
	}

	[TestMethod]
	public void When_CollectUpdatedViewModels_WithMappedModel_Then_ContainsBindableViewModel()
	{
		var services = new ServiceCollection();
		var views = new MappedViewRegistry(services, new Dictionary<Type, Type>
		{
			[typeof(MappedModel)] = typeof(BindableMappedModel),
		});
		var routes = new RouteRegistry(services);
		views.Register(new ViewMap<RegisteredPage, MappedModel>());
		routes.Register(new RouteMap("Mapped", View: views.FindByViewModel<MappedModel>()));
		var resolver = new MappedRouteResolver(NullLogger<MappedRouteResolver>.Instance, routes, views);

		NavigationRouteUpdateHandler.CollectUpdatedViewModels([typeof(MappedModel)], resolver)
			.Should().BeEquivalentTo(new[] { typeof(BindableMappedModel) },
				"the delta contains the model type, but the route table holds the mapped " +
				"(bindable) view model — the MVUX shape from #3142");
	}

	[TestMethod]
	public void When_CollectUpdatedViewModels_WithViewTypeOnDefaultResolver_Then_EmptyAndRouteTableIntact()
	{
		var services = new ServiceCollection();
		var views = new ViewRegistry(services);
		var routes = new RouteRegistry(services);
		var viewMap = new ViewMap<FrameworkElementPage>();
		views.Register(viewMap);
		// Route registered at the view type's full name — the same shape as the TabBar HR
		// tests, where RouteResolverDefault's convention fallback derives that exact path
		// from the type name on a FindByViewModel miss and would REPLACE the real mapping.
		routes.Register(new RouteMap("FrameworkElementPage", View: viewMap));
		var resolver = new RouteResolverDefault(NullLogger<RouteResolverDefault>.Instance, routes, views);

		var collected = NavigationRouteUpdateHandler.CollectUpdatedViewModels([typeof(FrameworkElementPage)], resolver);

		collected.Should().BeEmpty(
			"view types are owned by the element-update walk and must not trigger view-model refreshes");
		var mapping = resolver.FindByPath("FrameworkElementPage");
		mapping.Should().NotBeNull();
		mapping!.RenderView.Should().Be(typeof(FrameworkElementPage),
			"the lookup must not let the convention fallback replace the registered mapping");
		mapping.ViewModel.Should().BeNull(
			"the registered route has no view model; a view-typed ViewModel here is route-table corruption");
	}

	/// <summary>
	/// Apps use <see cref="RouteResolverDefault"/> or <see cref="MappedRouteResolver"/> (MVUX), whose public lookups
	/// fall back to a route made up from the type name. The plain <see cref="RouteResolver"/> has no such fallback.
	/// </summary>
	[TestMethod]
	public void When_DeltaHasTypesThatAreNotRoutes_Then_NothingIsWarnedAndRouteTableIsUnchanged()
	{
		var logs = new CapturingLoggerProvider();
		var resolver = CreateMappedResolver(logs);
		var routesBefore = resolver.Routes;
		logs.Entries.Should().Contain(e => e.Message.Contains("RouteResolver constructed"), "the resolver must log to this provider");

		ProcessDelta([typeof(GeneratedXamlPartial), typeof(NoteItem), typeof(SettingsModel)], resolver);

		logs.Entries.Where(e => e.Level >= LogLevel.Warning).Select(e => e.Message).Should().BeEmpty(
			"a type of the delta that is not a route is not a failed navigation");
		resolver.Routes.Should().Equal(routesBefore, "asking about a type must not make it a route");
	}

	[TestMethod]
	public void When_DeltaHasUnregisteredViewModelNamedLikeARoute_Then_RegisteredRouteIsKept()
	{
		var services = new ServiceCollection();
		var views = new ViewRegistry(services);
		var routes = new RouteRegistry(services);
		var home = new ViewMap<HomePage>();
		views.Register(home);
		routes.Register(new RouteMap("Home", View: home, Nested: [new RouteMap("Child")]));
		var resolver = new RouteResolverDefault(NullLogger<RouteResolverDefault>.Instance, routes, views);

		ProcessDelta([typeof(HomeModel)], resolver);

		var route = resolver.FindByPath("Home")!;
		route.RenderView.Should().Be(typeof(HomePage));
		route.Nested.Select(r => r.Path).Should().Equal(["Child"],
			"'HomeModel' is not registered, so it must not replace the registered 'Home' route");
	}

	[TestMethod]
	public void When_DeltaHasClassWithTheNameOfARoute_Then_RegisteredRouteIsKept()
	{
		var services = new ServiceCollection();
		var views = new MappedViewRegistry(services, new Dictionary<Type, Type>());
		var routes = new RouteRegistry(services);
		var product = new ViewMap<ProductPage>();
		views.Register(product);
		routes.Register(new RouteMap("Product", View: product, Nested: [new RouteMap("Child")]));
		var resolver = new MappedRouteResolver(NullLogger<MappedRouteResolver>.Instance, routes, views);

		ProcessDelta([typeof(Product)], resolver);

		resolver.FindByPath("Product")!.Nested.Select(r => r.Path).Should().Equal(["Child"],
			"the 'Product' data class is not the 'Product' route");
	}

	[TestMethod]
	public void When_ImplicitMappingIsEnabled_Then_CascadeIsAllowedForUnregisteredType()
	{
		var resolver = CreateMappedResolver(new CapturingLoggerProvider());

		NavigationRouteUpdateHandler.ShouldCascadeForUpdatedTypes([typeof(NoteItem)], resolver).Should().BeTrue(
			"the delta that adds a route to the route builder lists the type holding the builder, not the route's types");
	}

	[TestMethod]
	public void When_ImplicitMappingIsEnabledAndDeltaIsEmpty_Then_CascadeIsSkipped()
	{
		var resolver = CreateMappedResolver(new CapturingLoggerProvider());

		NavigationRouteUpdateHandler.ShouldCascadeForUpdatedTypes([], resolver).Should().BeFalse();
	}

	[TestMethod]
	public void When_ImplicitMappingIsDisabled_Then_CascadeFollowsRegisteredTypes()
	{
		var resolver = CreateMappedResolver(new CapturingLoggerProvider());
		resolver.ReturnImplicitMapping = false;

		NavigationRouteUpdateHandler.ShouldCascadeForUpdatedTypes([typeof(NoteItem)], resolver).Should().BeFalse();
		NavigationRouteUpdateHandler.ShouldCascadeForUpdatedTypes([typeof(RegisteredPage)], resolver).Should().BeTrue();
		NavigationRouteUpdateHandler.ShouldCascadeForUpdatedTypes([typeof(MappedModel)], resolver).Should().BeTrue();
	}

	private static void ProcessDelta(Type[] updatedTypes, RouteResolver resolver)
	{
		NavigationRouteUpdateHandler.ShouldCascadeForUpdatedTypes(updatedTypes, resolver);
		NavigationRouteUpdateHandler.CollectUpdatedViewModels(updatedTypes, resolver);
	}

	private static ProbeMappedRouteResolver CreateMappedResolver(CapturingLoggerProvider logs)
	{
		var services = new ServiceCollection();
		var views = new MappedViewRegistry(services, new Dictionary<Type, Type>
		{
			[typeof(MappedModel)] = typeof(BindableMappedModel),
		});
		var routes = new RouteRegistry(services);
		views.Register(new ViewMap<RegisteredPage, MappedModel>());
		routes.Register(new RouteMap("Mapped", View: views.FindByViewModel<MappedModel>()));

		var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
		return new ProbeMappedRouteResolver(loggerFactory.CreateLogger<MappedRouteResolver>(), routes, views);
	}

	private sealed class ProbeMappedRouteResolver(
		ILogger<MappedRouteResolver> logger,
		IRouteRegistry routes,
		MappedViewRegistry views) : MappedRouteResolver(logger, routes, views)
	{
		public RouteInfo[] Routes => [.. Mappings];
	}

	private static RouteResolver CreateResolver()
	{
		var services = new ServiceCollection();
		var views = new ViewRegistry(services);
		var routes = new RouteRegistry(services);
		var registeredView = new ViewMap<RegisteredPage, RegisteredViewModel>();

		views.Register(registeredView);
		routes.Register(new RouteMap("Registered", View: registeredView));

		return new RouteResolver(NullLogger<RouteResolver>.Instance, routes, views);
	}

	private sealed class RegisteredPage
	{
	}

	private sealed class RegisteredViewModel
	{
	}

	private sealed class GeneratedXamlPartial
	{
	}

	private sealed class NoteItem
	{
	}

	private sealed class SettingsModel
	{
	}

	private sealed class HomePage
	{
	}

	private sealed class HomeModel
	{
	}

	private sealed class ProductPage
	{
	}

	private sealed class Product
	{
	}

	private sealed partial class FrameworkElementPage : Microsoft.UI.Xaml.FrameworkElement
	{
	}

	private sealed class MappedModel
	{
	}

	private sealed class BindableMappedModel
	{
	}
}
