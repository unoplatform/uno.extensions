using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.Loader;

namespace Uno.Extensions.Navigation;

/// <summary>
/// Builds the by-name type index that <see cref="RouteResolverDefault"/> searches for implicit routes.
/// </summary>
/// <remarks>
/// Must stay UI-free: Uno.Extensions.Navigation.Tests compiles this file in directly.
/// </remarks>
internal static class RouteTypeIndex
{
	/// <summary>
	/// Indexes the classes of the load context that loaded <paramref name="anchor"/>, then those of the default context.
	/// </summary>
	/// <param name="anchor">The assembly whose load context is searched first.</param>
	/// <param name="onTypeLoadFailure">Called for each assembly whose types could not all be loaded.</param>
	/// <returns>The load context searched first, and the index.</returns>
	[RequiresUnreferencedCode("From Assembly.GetTypes(): Types might be removed")]
	internal static (AssemblyLoadContext OwnContext, IDictionary<string, Type> Types) For(
		Assembly anchor,
		Action<Assembly, Exception>? onTypeLoadFailure = null)
	{
		var ownContext = AssemblyLoadContext.GetLoadContext(anchor) ?? AssemblyLoadContext.Default;
		return (ownContext, Build(OwnAndDefaultContextAssemblies(ownContext), onTypeLoadFailure));
	}

	/// <summary>
	/// Adds to <paramref name="index"/> the classes of <paramref name="types"/> that <see cref="For"/> would have indexed
	/// for <paramref name="anchor"/>. As there, a type of the own context wins over a same-named type of the default one.
	/// </summary>
	internal static void Add(IDictionary<string, Type> index, Assembly anchor, IEnumerable<Type> types)
	{
		var newTypes = types.Where(t => t.IsClass && !(index.TryGetValue(t.Name, out var known) && known == t)).ToArray();
		if (newTypes.Length == 0)
		{
			return;
		}

		var ownContext = AssemblyLoadContext.GetLoadContext(anchor) ?? AssemblyLoadContext.Default;
		var assemblies = OwnAndDefaultContextAssemblies(ownContext).Where(IsIndexed).ToHashSet();
		foreach (var type in newTypes.Where(t => assemblies.Contains(t.Assembly)))
		{
			if (!index.TryAdd(type.Name, type) && IsOwn(type) && !IsOwn(index[type.Name]))
			{
				index[type.Name] = type;
			}
		}

		bool IsOwn(Type type) => AssemblyLoadContext.GetLoadContext(type.Assembly) == ownContext;
	}

	private static bool IsIndexed(Assembly assembly)
		=> !(assembly.FullName ?? string.Empty).StartsWith("_") && !AssemblyExtensions.IsExcluded(assembly);

	/// <summary>
	/// The assemblies of <paramref name="ownContext"/>, followed by those of the default context.
	/// </summary>
	/// <remarks>
	/// The own context comes first, and <see cref="Build"/> keeps the first type per name, so the own context wins over a
	/// same-named type in the default one. A default-context assembly whose simple name the own context also has is
	/// skipped: code in the own context binds to its own copy, never to the default one.
	/// </remarks>
	private static Assembly[] OwnAndDefaultContextAssemblies(AssemblyLoadContext ownContext)
	{
		var ownAssemblies = ownContext.Assemblies.ToArray();
		if (ownContext == AssemblyLoadContext.Default)
		{
			return ownAssemblies;
		}

		var ownNames = new HashSet<string?>(ownAssemblies.Select(asb => asb.GetName().Name), StringComparer.OrdinalIgnoreCase);
		return ownAssemblies
			.Concat(AssemblyLoadContext.Default.Assemblies.Where(asb => !ownNames.Contains(asb.GetName().Name)))
			.ToArray();
	}

	/// <summary>
	/// Maps each class name in <paramref name="assemblies"/> to its type, keeping the first type found for a name.
	/// </summary>
	[RequiresUnreferencedCode("From Assembly.GetTypes(): Types might be removed")]
	private static IDictionary<string, Type> Build(IEnumerable<Assembly> assemblies, Action<Assembly, Exception>? onTypeLoadFailure)
	{
		// Hot reload adds to the index while a navigation may read it from another thread.
		var types = new ConcurrentDictionary<string, Type>();
		foreach (var asb in assemblies.Where(IsIndexed))
		{
			var asbTypes = asb.SafeGetTypes(out var error);
			foreach (var t in asbTypes.Where(t => t.IsClass))
			{
				types.TryAdd(t.Name, t);
			}

			if (error is not null)
			{
				onTypeLoadFailure?.Invoke(asb, error);
			}
		}

		return types;
	}
}
