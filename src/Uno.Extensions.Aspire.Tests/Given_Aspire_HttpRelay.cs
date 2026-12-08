using System.Net;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.Kiota.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Uno.Extensions.Http;
using Uno.Extensions.Http.Kiota;

namespace Uno.Extensions.Aspire.Tests;

/// <summary>
/// What <c>UseAspire</c> does for a head the Aspire AppHost gave placeholder addresses, with and without the relay.
/// </summary>
[TestClass]
[DoNotParallelize]
public class Given_Aspire_HttpRelay
{
	private const string RelayIdVariable = "UNO_ASPIRE_HTTP_RELAY";
	private const string DirectVariable = "SERVICES__RELAYTEST__HTTP__0";
	private const string RelayedVariable = "UNO_ASPIRE_RELAYED_SERVICES__RELAYTEST__HTTPS__0";
	private const string Placeholder = "https://relaytest-https-0.uno-relay.invalid";

	// The build logic writes the same name.
	private const string RelaySupportSwitch = "Uno.Extensions.Aspire.DevServerHttpRelay.IsSupported";

	private DevServerHttpRelayClient? _previousRelay;
	private readonly FakeRelayConnection _devServer = new();
	private readonly StubHttpHandler _network = new(HttpStatusCode.OK);

	[TestInitialize]
	public void SetTheEnvironmentOfARelayedHead()
	{
		_previousRelay = DevServerHttpRelay.Current;
		DevServerHttpRelay.Current = null;
		Environment.SetEnvironmentVariable(DirectVariable, "http://10.0.2.2:5123");
		Environment.SetEnvironmentVariable(RelayedVariable, Placeholder);
	}

	[TestCleanup]
	public void ClearTheEnvironment()
	{
		DevServerHttpRelay.Current = _previousRelay;
		Environment.SetEnvironmentVariable(DirectVariable, null);
		Environment.SetEnvironmentVariable(RelayedVariable, null);
		Environment.SetEnvironmentVariable(RelayIdVariable, null);
	}

	private IHost BuildHost(Action<IHttpClientBuilder>? configure = null)
	{
		return new HostBuilder()
			.UseAspire(options => options.UseResilience = false)
			.ConfigureServices(services =>
			{
				var client = services
					.AddHttpClient(TestHost.ClientName, client => client.BaseAddress = new Uri("https+http://relaytest"))
					.ConfigurePrimaryHttpMessageHandler(() => _network);
				configure?.Invoke(client);
			})
			.Build();
	}

	[TestMethod]
	public async Task When_TheAppHasTheRelay_Then_TheServiceIsCalledThroughTheDevServerOverHttps()
	{
		Environment.SetEnvironmentVariable(RelayIdVariable, "0123456789abcdef0123456789abcdef");
		_devServer.RegisterAsTheBridge();
		using var host = BuildHost();

		using var response = await host.CreateTestClient().GetAsync("items");

		_network.Attempts.Should().Be(0);
		var sent = _devServer.Requests.Should().ContainSingle().Subject;
		sent.Url.Should().Be(Placeholder + "/items");
		sent.RelayId.Should().Be("0123456789abcdef0123456789abcdef");
		host.Services.GetServices<IHttpMessageHandlerBuilderFilter>().Should().ContainSingle(filter => filter is DevServerHttpHandlerFilter);
		var configuration = host.Services.GetRequiredService<IConfiguration>();
		configuration["services:relaytest:http:0"].Should().BeNull("the address the app cannot reach is hidden by the relayed one");
	}

	[TestMethod]
	public async Task When_TheBridgeRegistersTwice_Then_ExistingHandlersKeepReceivingAnswers()
	{
		Environment.SetEnvironmentVariable(RelayIdVariable, "0123456789abcdef0123456789abcdef");
		_devServer.RegisterAsTheBridge();
		using var host = BuildHost();
		using var client = host.CreateTestClient();
		var other = new FakeRelayConnection();

		other.RegisterAsTheBridge();
		using var response = await client.GetAsync("items").WaitAsync(TimeSpan.FromSeconds(5));

		response.StatusCode.Should().Be(HttpStatusCode.OK);
		_devServer.Requests.Should().ContainSingle();
		other.Requests.Should().BeEmpty();
	}

	// A service on another machine has no placeholder: the app reaches it by itself.
	[TestMethod]
	public void When_AServiceHasNoRelayedAddress_Then_ItKeepsItsDirectOne()
	{
		const string otherService = "SERVICES__RELAYTESTOTHER__HTTPS__0";
		Environment.SetEnvironmentVariable(RelayIdVariable, "0123456789abcdef0123456789abcdef");
		Environment.SetEnvironmentVariable(otherService, "https://example.devtunnels.ms");
		_devServer.RegisterAsTheBridge();
		try
		{
			using var host = BuildHost();

			var configuration = host.Services.GetRequiredService<IConfiguration>();
			configuration["services:relaytestother:https:0"].Should().Be("https://example.devtunnels.ms");
			configuration["services:relaytest:https:0"].Should().Be(Placeholder);
		}
		finally
		{
			Environment.SetEnvironmentVariable(otherService, null);
		}
	}

	// Without a relay id the head was not started by an AppHost that relays, whatever was left in its environment.
	[TestMethod]
	public async Task When_TheHeadHasNoRelayId_Then_TheDirectAddressIsUsed()
	{
		_devServer.RegisterAsTheBridge();
		using var host = BuildHost();

		using var response = await host.CreateTestClient().GetAsync("items");

		_network.RequestUris.Should().Equal(new Uri("http://10.0.2.2:5123/items"));
		_devServer.Requests.Should().BeEmpty();
		host.Services.GetServices<IHttpMessageHandlerBuilderFilter>().Should().NotContain(filter => filter is DevServerHttpHandlerFilter);
	}

	// The relay is off in the AppHost by default: a head with a relay id and the bridge, as every head has for its
	// telemetry, keeps its clients as they are.
	[TestMethod]
	public async Task When_TheAppHostGaveNoPlaceholder_Then_TheClientsAreLeftAsTheyAre()
	{
		Environment.SetEnvironmentVariable(RelayIdVariable, "0123456789abcdef0123456789abcdef");
		Environment.SetEnvironmentVariable(RelayedVariable, null);
		_devServer.RegisterAsTheBridge();
		using var host = BuildHost();

		using var response = await host.CreateTestClient().GetAsync("items");

		host.Services.GetServices<IHttpMessageHandlerBuilderFilter>().Should().NotContain(filter => filter is DevServerHttpHandlerFilter);
		_network.RequestUris.Should().Equal(new Uri("http://10.0.2.2:5123/items"));
	}

	// Only the Android and iOS builds of an app can relay: the build logic turns the switch off for every other one, a
	// WebAssembly or desktop app's included, so a head with a relay id, the placeholders and the relay keeps its direct addresses.
	[TestMethod]
	public async Task When_TheBuildDoesNotSupportTheRelay_Then_TheDirectAddressIsUsed()
	{
		Environment.SetEnvironmentVariable(RelayIdVariable, "0123456789abcdef0123456789abcdef");
		_devServer.RegisterAsTheBridge();
		AppContext.SetSwitch(RelaySupportSwitch, false);
		try
		{
			using var host = BuildHost();

			using var response = await host.CreateTestClient().GetAsync("items");

			_network.RequestUris.Should().Equal(new Uri("http://10.0.2.2:5123/items"));
			_devServer.Requests.Should().BeEmpty();
			host.Services.GetServices<IHttpMessageHandlerBuilderFilter>().Should().NotContain(filter => filter is DevServerHttpHandlerFilter);
		}
		finally
		{
			// What an app without the switch gets.
			AppContext.SetSwitch(RelaySupportSwitch, true);
		}
	}

	// Through Uno.Extensions.Http itself: it chains the delegating handlers of the container into the primary handler, and
	// Kiota adds its own. All of them run before the relay.
	[TestMethod]
	public async Task When_AKiotaClientCallsARelayedService_Then_TheContainersHandlersRunBeforeTheRelay()
	{
		Environment.SetEnvironmentVariable(RelayIdVariable, "0123456789abcdef0123456789abcdef");
		_devServer.RegisterAsTheBridge();
		using var host = new HostBuilder()
			.UseAspire()
			.ConfigureServices((context, services) => services
				.AddTransient<DelegatingHandler, AddsAuthorization>()
				// The handler Uno.Extensions.Http takes as the one that reaches the network. Replacing the primary handler
				// afterwards, as the other tests do, would drop the chain this test is about.
				.AddSingleton<HttpMessageHandler>(_network)
				.AddKiotaClient<KiotaClientOfTheService>(context, new EndpointOptions { Url = "https+http://relaytest" }))
			.Build();

		await host.Services.GetRequiredService<KiotaClientOfTheService>().GetItemsAsync(CancellationToken.None);

		var sent = _devServer.Requests.Should().ContainSingle().Subject;
		new Uri(sent.Url).GetLeftPart(UriPartial.Authority).Should().Be(Placeholder);
		sent.Headers["Authorization"].Should().Equal("Bearer from-the-app");
		_network.Attempts.Should().Be(0);
	}

	// The handlers Uno.Extensions.Http chains into the primary handler, authentication among them, run for a relayed request.
	[TestMethod]
	public async Task When_TheAppChainsHandlersIntoThePrimaryOne_Then_TheyRunBeforeTheRelay()
	{
		Environment.SetEnvironmentVariable(RelayIdVariable, "0123456789abcdef0123456789abcdef");
		_devServer.RegisterAsTheBridge();
		using var host = BuildHost(client => client.ConfigurePrimaryHttpMessageHandler(() => new AddsAuthorization { InnerHandler = _network }));

		using var response = await host.CreateTestClient().GetAsync("items");

		_devServer.Requests.Should().ContainSingle().Which.Headers["Authorization"].Should().Equal("Bearer from-the-app");
		_network.Attempts.Should().Be(0);
	}

	[TestMethod]
	public async Task When_TheAppCallsAnotherHost_Then_TheRelayLeavesItToTheNetwork()
	{
		Environment.SetEnvironmentVariable(RelayIdVariable, "0123456789abcdef0123456789abcdef");
		_devServer.RegisterAsTheBridge();
		using var host = BuildHost();

		using var response = await host.CreateTestClient().GetAsync("https://example.com/other");

		_network.RequestUris.Should().Equal(new Uri("https://example.com/other"));
		_devServer.Requests.Should().BeEmpty();
	}

	/// <summary>Shaped like a generated Kiota client, calling the service by its logical name.</summary>
	private sealed class KiotaClientOfTheService(IRequestAdapter adapter)
	{
		public Task GetItemsAsync(CancellationToken ct) =>
			adapter.SendNoContentAsync(new RequestInformation { HttpMethod = Method.GET, URI = new Uri("https+http://relaytest/items") }, cancellationToken: ct);
	}

	private sealed class AddsAuthorization : DelegatingHandler
	{
		protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
		{
			request.Headers.TryAddWithoutValidation("Authorization", "Bearer from-the-app");
			return base.SendAsync(request, cancellationToken);
		}
	}
}
