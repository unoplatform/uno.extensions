using System;
using Microsoft.Extensions.Logging;

namespace Uno.Extensions.Navigation.UI.Tests;

/// <summary>
/// The default route resolver, except that resolving <see cref="FailOnPath"/> throws.
/// Lets a test make one region's hot-reload re-hook fail without changing navigation code.
/// </summary>
internal sealed class FailingRouteResolver : RouteResolverDefault
{
	/// <summary>Start of the message of every exception this resolver throws.</summary>
	public const string FailureMessagePrefix = "Test failure resolving route";

	public FailingRouteResolver(
		ILogger<RouteResolverDefault> logger,
		IRouteRegistry routes,
		IViewRegistry views)
		: base(logger, routes, views)
	{
	}

	/// <summary>The route path whose lookup throws; <c>null</c> resolves every path normally.</summary>
	public string? FailOnPath { get; set; }

	/// <summary>How many lookups threw.</summary>
	public int FailureCount { get; private set; }

	/// <inheritdoc />
	protected override RouteInfo? InternalFindByPath(string? path)
	{
		if (FailOnPath is not null && string.Equals(path, FailOnPath, StringComparison.Ordinal))
		{
			FailureCount++;
			throw new InvalidOperationException($"{FailureMessagePrefix} '{path}'.");
		}

		return base.InternalFindByPath(path);
	}
}
