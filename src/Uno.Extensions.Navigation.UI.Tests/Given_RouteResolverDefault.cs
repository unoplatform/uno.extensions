#if !__ANDROID__ && !__IOS__ && !__WASM__ && !WINDOWS && !__MACCATALYST__
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.Loader;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Uno.Extensions.Navigation;
using Uno.Extensions.Navigation.UI;

namespace Uno.Extensions.Navigation.UI.Tests;

/// <summary>
/// Guards the implicit by-name route lookup of <see cref="RouteResolverDefault"/> end to end, through the resolver's
/// own anchor assembly. Given_RouteTypeIndex in Uno.Extensions.Navigation.Tests covers the index itself.
/// </summary>
[TestClass]
public class Given_RouteResolverDefault
{
	[TestMethod]
	public void When_ViewModelOnlyInOtherLoadContext_Then_NotResolvedAndWarningNamesSearchedContexts()
	{
		var otherContext = new AssemblyLoadContext("OtherAppLoadContext", isCollectible: true);
		try
		{
			var id = Guid.NewGuid().ToString("N");
			LoadEmittedAssembly(otherContext, $"OtherApp{id}", $"OtherApp{id}Model");
			var logs = new CapturingLoggerProvider();
			var resolver = CreateResolver(logs);

			var otherRoute = resolver.FindByPath($"OtherApp{id}");
			var ownRoute = resolver.FindByPath("ImplicitLookupProbe");

			(otherRoute?.ViewModel).Should().BeNull("a type loaded only into another app's load context must not be resolved");
			ownRoute.Should().NotBeNull();
			ownRoute!.ViewModel.Should().Be(typeof(ImplicitLookupProbeViewModel),
				"a type in the resolver's own load context must still be resolved by name");
			logs.Entries.Should().Contain(e =>
				e.Level == LogLevel.Warning
				&& e.Message.Contains($"'OtherApp{id}'")
				&& e.Message.Contains("the default load context")
				&& e.Message.Contains("ViewMap/RouteMap"));
		}
		finally
		{
			otherContext.Unload();
		}
	}

	/// <summary>
	/// The by-name type index is built once. A type that hot reload adds later must still be found, so that a
	/// navigation that failed for want of that type succeeds when it is retried.
	/// </summary>
	[TestMethod]
	public void When_HotReloadAddsTypeAfterIndexIsBuilt_Then_ResolvedByName()
	{
		var id = Guid.NewGuid().ToString("N");
		var resolver = CreateResolver(new CapturingLoggerProvider());
		(resolver.FindByPath($"Late{id}")?.ViewModel).Should().BeNull("the type does not exist yet, and this builds the index");
		var added = LoadEmittedAssembly(AssemblyLoadContext.Default, $"Late{id}", $"Late{id}Model").GetTypes().Single();

		ApplyDelta(resolver, added);

		(resolver.FindByPath($"Late{id}")?.ViewModel).Should().Be(added);
	}

	[TestMethod]
	public void When_HotReloadAddsTypeInOtherLoadContext_Then_NotResolved()
	{
		var otherContext = new AssemblyLoadContext("OtherAppLoadContext", isCollectible: true);
		try
		{
			var id = Guid.NewGuid().ToString("N");
			var resolver = CreateResolver(new CapturingLoggerProvider());
			resolver.FindByPath($"Other{id}");
			var added = LoadEmittedAssembly(otherContext, $"Other{id}", $"Other{id}Model").GetTypes().Single();

			ApplyDelta(resolver, added);

			(resolver.FindByPath($"Other{id}")?.ViewModel).Should().BeNull("it belongs to another app");
		}
		finally
		{
			otherContext.Unload();
		}
	}

	private static void ApplyDelta(RouteResolver resolver, params Type[] updatedTypes)
	{
		var services = new ServiceCollection();
		var context = new NavigationRouteContext
		{
			RouteBuilder = (_, _) => { },
			Views = new ViewRegistry(services),
			Routes = new RouteRegistry(services),
			Resolver = resolver,
		};
		NavigationRouteUpdateHandler.Register(context);
		try
		{
			NavigationRouteUpdateHandler.UpdateApplication(updatedTypes);
		}
		finally
		{
			NavigationRouteUpdateHandler.Unregister(context);
		}
	}

	private static RouteResolverDefault CreateResolver(CapturingLoggerProvider logs)
	{
		var services = new ServiceCollection();
		var loggerFactory = LoggerFactory.Create(builder => builder.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
		return new RouteResolverDefault(loggerFactory.CreateLogger<RouteResolverDefault>(), new RouteRegistry(services), new ViewRegistry(services));
	}

	private static Assembly LoadEmittedAssembly(AssemblyLoadContext context, string assemblyName, string typeName)
	{
		var builder = new PersistedAssemblyBuilder(new AssemblyName(assemblyName), typeof(object).Assembly);
		var module = builder.DefineDynamicModule(assemblyName);
		module.DefineType($"{assemblyName}.{typeName}", TypeAttributes.Public | TypeAttributes.Class).CreateType();

		using var stream = new MemoryStream();
		builder.Save(stream);
		stream.Position = 0;
		return context.LoadFromStream(stream);
	}

	public class ImplicitLookupProbeViewModel
	{
	}
}
#endif
