using Microsoft.Extensions.Http;

namespace Uno.Extensions;

/// <summary>
/// Puts a <see cref="DevServerHttpHandler"/> innermost in every client of the factory: directly above the handler that reaches
/// the network.
/// </summary>
/// <remarks>
/// Uno.Extensions.Http chains the handlers it resolves from the container, authentication among them, into the primary
/// handler. The relay goes under those, so they run for a relayed request too.
/// </remarks>
/// <param name="relay">The dev server connection.</param>
/// <param name="relayId">The relay id the Aspire AppHost gave the head.</param>
internal sealed class DevServerHttpHandlerFilter(DevServerHttpRelayClient relay, string relayId) : IHttpMessageHandlerBuilderFilter
{
	public Action<HttpMessageHandlerBuilder> Configure(Action<HttpMessageHandlerBuilder> next) => builder =>
	{
		// After every other configuration of the client, which may replace or chain the primary handler.
		next(builder);
		builder.PrimaryHandler = AboveTheNetwork(
			builder.PrimaryHandler,
			new DevServerHttpHandler(relay, relayId, DevServerHttpHandler.DefaultConnectionWait, DevServerHttpHandler.DefaultRetryDelay));
	};

	/// <summary>
	/// Inserts <paramref name="handler"/> above the last handler of the chain that starts at <paramref name="primary"/>.
	/// </summary>
	internal static HttpMessageHandler AboveTheNetwork(HttpMessageHandler primary, DelegatingHandler handler)
	{
		if (primary is not DelegatingHandler first)
		{
			handler.InnerHandler = primary;
			return handler;
		}

		var last = first;
		while (last.InnerHandler is DelegatingHandler next)
		{
			last = next;
		}

		// A chain that ends nowhere is left as it is: it fails as it would have.
		if (last.InnerHandler is { } network)
		{
			handler.InnerHandler = network;
			last.InnerHandler = handler;
		}

		return first;
	}
}
