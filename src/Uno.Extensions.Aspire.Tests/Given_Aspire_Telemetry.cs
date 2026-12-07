using System.Diagnostics;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using OpenTelemetry.Trace;

namespace Uno.Extensions.Aspire.Tests;

[TestClass]
public class Given_Aspire_Telemetry
{
	private const string OtlpEndpointKey = "OTEL_EXPORTER_OTLP_ENDPOINT";
	private const string TelemetryRelayKey = "UNO_ASPIRE_TELEMETRY_RELAY";

	private static readonly TimeSpan SendWait = TimeSpan.FromSeconds(30);

	[TestCleanup]
	public void RemoveTheBridge() => AppContext.SetData(DevServerTelemetry.SendKey, null);

	[TestMethod]
	public async Task When_TheDevServerRelaysTheTelemetry_Then_LogsAreSentOverItWithTheRelayId()
	{
		var logsRelayId = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
		SetTheBridge((relayId, signal) =>
		{
			if (signal == "logs")
			{
				logsRelayId.TrySetResult(relayId);
			}
		});

		SendALog();

		(await logsRelayId.Task.WaitAsync(SendWait)).Should().Be("relay-1");
	}

	[TestMethod]
	public async Task When_TheRelayedExportIsSent_Then_WhatTheSendLogsIsNotExportedAgain()
	{
		var suppressed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
		SetTheBridge((_, _) => suppressed.TrySetResult(OpenTelemetry.Sdk.SuppressInstrumentation));

		SendALog();

		(await suppressed.Task.WaitAsync(SendWait)).Should().BeTrue("the dev server client logs every send");
	}

	// Stands in for the bridge an app's Debug build compiles in.
	private static void SetTheBridge(Action<string, string> onSend) =>
		AppContext.SetData(DevServerTelemetry.SendKey, new Func<string, string, byte[], Task<bool>>((relayId, signal, _) =>
		{
			onSend(relayId, signal);
			return Task.FromResult(true);
		}));

	private static void SendALog()
	{
		using var host = TestHost.CreateBuilder((TelemetryRelayKey, "relay-1"))
			.UseEnvironment(Environments.Development)
			.UseAspire()
			.Build();

		host.Services.GetRequiredService<ILogger<Given_Aspire_Telemetry>>().LogWarning("Relayed");
		// Disposing flushes the exporters into the queue, which sends on its own.
	}

	[TestMethod]
	public void When_NoOtlpEndpoint_Then_NoTelemetryIsRegistered()
	{
		using var host = TestHost.CreateBuilder().UseAspire().Build();

		host.Services.GetService<TracerProvider>().Should().BeNull();
		host.Services.GetServices<IHostedService>().Should().BeEmpty();
	}

	[TestMethod]
	public async Task When_OtlpEndpoint_Then_HttpClientCallIsTraced()
	{
		using var server = LoopbackServer.Start();
		var exported = new List<Activity>();
		using var host = TestHost.CreateBuilder((OtlpEndpointKey, server.Address.ToString()))
			.UseEnvironment(Environments.Development)
			.UseAspire()
			.ConfigureServices(services => services
				.ConfigureOpenTelemetryTracerProvider(tracing => tracing.AddInMemoryExporter(exported))
				.AddHttpClient(TestHost.ClientName))
			.Build();
		await host.StartAsync();

		await host.CreateTestClient().GetAsync(server.Address);
		host.Services.GetRequiredService<TracerProvider>().ForceFlush();

		exported.Should().Contain(activity => activity.Kind == ActivityKind.Client);
		await host.StopAsync();
	}

	[TestMethod]
	public void When_OtlpEndpointOutsideDevelopment_Then_NoTelemetryIsRegistered()
	{
		using var host = TestHost.CreateBuilder((OtlpEndpointKey, "http://localhost:4317"))
			.UseEnvironment(Environments.Production)
			.UseAspire()
			.Build();

		host.Services.GetService<TracerProvider>().Should().BeNull("a released app exports nothing unless it asks to");
	}

	[TestMethod]
	public void When_ExportInAllEnvironments_Then_TelemetryIsRegisteredOutsideDevelopment()
	{
		using var host = TestHost.CreateBuilder((OtlpEndpointKey, "http://localhost:4317"))
			.UseEnvironment(Environments.Production)
			.UseAspire(options => options.ExportTelemetryInAllEnvironments = true)
			.Build();

		host.Services.GetService<TracerProvider>().Should().NotBeNull();
	}
}
