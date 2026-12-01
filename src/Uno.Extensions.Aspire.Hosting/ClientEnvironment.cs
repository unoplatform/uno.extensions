using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using Aspire.Hosting.ApplicationModel;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Aspire.Hosting;

/// <summary>
/// Writes the environment of a head that has no process environment where the app's build reads it, before the head is
/// built. See specs/027-aspire-support/spec.md, "Baking the environment".
/// </summary>
[Experimental(UnoAppDiagnostics.ExperimentalId)]
internal static class ClientEnvironment
{
	private const string ClientPackageId = "Uno.Extensions.Aspire";

	// The values hold only while this AppHost runs: removed at its start and stop, and renewed in between, so a build
	// can tell a file left by a killed AppHost, which never reaches its stop.
	internal static void RemoveOutsideTheRun(IDistributedApplicationBuilder builder, UnoHeadResource head) =>
		builder.Eventing.Subscribe<BeforeStartEvent>((@event, _) =>
		{
			// The AppHost's own log: at stop, the dashboard that shows a head's log is going away.
			var logger = @event.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(UnoProjectBuilderExtensions));
			BakedEnvironment.Delete(head, logger);
			var lease = new Timer(_ => BakedEnvironment.RenewLease(head, logger), null, BakedEnvironment.LeaseRenewal, BakedEnvironment.LeaseRenewal);
			@event.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping.Register(() =>
			{
				head.WrittenClientEnvironment = null;
				// A renewal still running could write the file again after it is removed.
				using (var renewalsDone = new ManualResetEvent(false))
				{
					if (lease.Dispose(renewalsDone))
					{
						renewalsDone.WaitOne(TimeSpan.FromSeconds(5));
					}
				}

				BakedEnvironment.Delete(head, logger);
			});
			return Task.CompletedTask;
		});

	internal static async Task WriteAsync(
		UnoHeadResource head,
		Func<BakePlan, BakePlan> forHead,
		IReadOnlyCollection<KeyValuePair<string, string>> addedVariables,
		bool relayServices,
		DistributedApplicationExecutionContext executionContext,
		ILogger logger,
		CancellationToken cancellationToken) =>
		Write(head, await ResolveAsync(head, forHead, addedVariables, relayServices, executionContext, logger, cancellationToken).ConfigureAwait(false), logger);

	// Throws when a value cannot be written, so the head fails before it waits for the build lock.
	internal static async Task<(BakePlan Plan, string Values, RelayPlan? Relay)> ResolveAsync(
		UnoHeadResource head,
		Func<BakePlan, BakePlan> forHead,
		IReadOnlyCollection<KeyValuePair<string, string>> addedVariables,
		bool relayServices,
		DistributedApplicationExecutionContext executionContext,
		ILogger logger,
		CancellationToken cancellationToken)
	{
		var configuration = await ExecutionConfigurationBuilder.Create(head)
			.WithEnvironmentVariablesConfig()
			.BuildAsync(executionContext, logger, cancellationToken)
			.ConfigureAwait(false);

		// A partial environment would overwrite the last good values.
		if (configuration.Exception is { } failure)
		{
			throw new DistributedApplicationException($"The environment of '{head.Name}' could not be resolved, so nothing was written into the app: {failure.Message}", failure);
		}

		var environment = configuration.EnvironmentVariablesWithUnprocessed.Select(variable =>
		{
			var (name, (unprocessed, processed)) = variable;
			return (Name: name, Unprocessed: (object?)unprocessed, Processed: processed);
		});
		var resolved = BakedEnvironment.Plan(environment);
		var plan = BakedEnvironment.WithoutUnwritable(head.Name, forHead(resolved));

		// Beside the addresses the head reaches by itself: the app uses the placeholders only when it has the relay.
		var relay = relayServices ? BakedEnvironment.ForTheDevServer(head.Name, resolved) : null;
		IEnumerable<KeyValuePair<string, string>> added = relay is null ? addedVariables : addedVariables.Concat(relay.Variables);
		if (added.Any())
		{
			var variables = new SortedDictionary<string, string>(plan.Variables.ToDictionary(), StringComparer.Ordinal);
			foreach (var (name, value) in added)
			{
				variables[name] = value;
			}

			if (relay is { Targets.Count: > 0 })
			{
				// HTTP relay also works when the dashboard has no telemetry destination.
				variables[ServiceRelay.RelayIdVariable] = head.TelemetryRelayId;
			}

			plan = plan with { Variables = variables };
		}

		return (plan, BakedEnvironment.CreateValues(head.Name, plan), relay);
	}

	// Called under the app's build lock: two heads of one app with the same target framework share the file.
	internal static void Write(UnoHeadResource head, (BakePlan Plan, string Values, RelayPlan? Relay) resolved, ILogger logger)
	{
		// Before the values: the app that reads them may call a placeholder as soon as it starts.
		if (resolved.Relay is not null)
		{
			ServiceRelay.Write(head, resolved.Relay.Targets);
		}

		BakedEnvironment.Write(head.Name, BakedEnvironment.ValuesPath(head), resolved.Values);
		head.WrittenClientEnvironment = resolved.Values;
		LogPlan(logger, head.Name, resolved.Plan, resolved.Relay);
	}

	// Without the client package the app's build never reads the values, and nothing else would say so.
	// Called after the head's build, which restores: an earlier restore may still list the package.
	internal static void WarnIfTheAppDoesNotReadIt(ILogger logger, UnoHeadResource head)
	{
		bool? references;
		try
		{
			references = ProjectAssets.References(head.Project, ClientPackageId);
		}
		catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
		{
			// A restore may be rewriting the file; the check only advises.
			logger.LogDebug(exception, "Whether the app of '{Head}' references {Package} could not be read.", head.Name, ClientPackageId);
			return;
		}

		if (references == false)
		{
			logger.LogWarning(
				"The app of '{Head}' does not reference {Package}, so its build does not read what was written and the app gets none of its environment. Add the package to '{Project}'.",
				head.Name,
				ClientPackageId,
				head.Project.ProjectPath);
		}
	}

	// Lists are passed as they are: the logger joins them only when the level is enabled.
	private static void LogPlan(ILogger logger, string headName, BakePlan plan, RelayPlan? relay)
	{
		logger.LogInformation("Written into the app '{Head}': {Names}.", headName, plan.Variables.Keys);

		var isRelayed = relay is { Targets.Count: > 0 };
		if (isRelayed)
		{
			logger.LogInformation(
				"The app '{Head}' calls these through the dev server when its build has the relay of Uno.Extensions.Aspire: {Placeholders}.",
				headName,
				relay!.Targets.Keys);
		}

		var untrustedServices = plan.LeftOutUntrusted.Where(name => BakedEnvironment.IsServiceAddress(plan, name)).ToList();
		if (untrustedServices.Count > 0)
		{
			logger.LogInformation("Not written into the app '{Head}', because it does not trust the development certificate: {Names}.", headName, untrustedServices);
		}

		var untrustedOthers = plan.LeftOutUntrusted.Where(name => !BakedEnvironment.IsServiceAddress(plan, name)).ToList();
		if (untrustedOthers.Count > 0)
		{
			logger.LogWarning(
				"Not written into the app '{Head}', because their https address on the host's loopback uses the development certificate, which it does not trust: {Names}. Give them an http address.",
				headName,
				untrustedOthers);
		}

		if (plan.LeftOutUnwritable.Count > 0)
		{
			logger.LogWarning("Not written into the app '{Head}', because it cannot carry them: {Variables}.", headName, plan.LeftOutUnwritable);
		}

		if (plan.UnreachableServices.Count > 0 && isRelayed)
		{
			logger.LogInformation(
				"Without the dev server the app '{Head}' has no address for {Services}: only https was offered, which it does not trust.",
				headName,
				plan.UnreachableServices);
		}
		else if (plan.UnreachableServices.Count > 0)
		{
			logger.LogWarning(
				"The app '{Head}' gets no address for {Services}: only https was offered, which it does not trust. Give them an http endpoint.",
				headName,
				plan.UnreachableServices);
		}

		if (plan.SecretNames.Count > 0)
		{
			logger.LogWarning("Written into the app '{Head}' although they hold a secret, readable by anyone with the app: {Names}.", headName, plan.SecretNames);
		}
	}
}
