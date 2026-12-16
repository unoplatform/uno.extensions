using System.Globalization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AspireE2E.AppHost;

// Writes what the dashboard shows into a folder: the console log of each resource in <resource>.log, and every state
// change in resource-states.log. A resource's output does not reach the AppHost's own console, so without these files
// a head that fails to build leaves nothing to read once the AppHost is gone.
internal static class ResourceLogFiles
{
	private const string StatesFileName = "resource-states.log";

	// From BeforeStartEvent and not a hosted service: the AppHost starts its hosted services after the first build of
	// the heads, and the files have to show that build while it runs.
	internal static void WriteTo(IDistributedApplicationBuilder builder, string folder) =>
		builder.Eventing.Subscribe<BeforeStartEvent>((@event, cancellationToken) =>
		{
			// Stopped and not Stopping: the resources stop after the AppHost begins to stop, and their last lines (the head's
			// exit, the API's shutdown) are what a failed stop check needs.
			var stopping = @event.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStopped;
			var logger = @event.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ResourceLogFiles));
			var resourceLogs = @event.Services.GetRequiredService<ResourceLoggerService>();
			var notifications = @event.Services.GetRequiredService<ResourceNotificationService>();

			Directory.CreateDirectory(folder);
			foreach (var resource in @event.Model.Resources)
			{
				_ = WriteSafelyAsync(() => WriteLogAsync(resourceLogs, resource, folder, stopping), resource.Name, logger, stopping);
			}

			_ = WriteSafelyAsync(() => WriteStatesAsync(notifications, folder, stopping), StatesFileName, logger, stopping);
			return Task.CompletedTask;
		});

	// Fire and forget: a file that cannot be written must not stop the AppHost. The test script then fails on the
	// missing file, with this line in the AppHost's own log.
	private static async Task WriteSafelyAsync(Func<Task> write, string name, ILogger logger, CancellationToken stopping)
	{
		try
		{
			await write();
		}
		catch (OperationCanceledException) when (stopping.IsCancellationRequested)
		{
			// The AppHost is stopping.
		}
		catch (Exception exception)
		{
			logger.LogError(exception, "The log file of '{Name}' could not be written.", name);
		}
	}

	private static async Task WriteLogAsync(ResourceLoggerService resourceLogs, IResource resource, string folder, CancellationToken cancellationToken)
	{
		await using var file = new StreamWriter(Path.Join(folder, $"{resource.Name}.log"), append: false) { AutoFlush = true };
		await foreach (var lines in resourceLogs.WatchAsync(resource).WithCancellation(cancellationToken))
		{
			foreach (var line in lines)
			{
				await file.WriteLineAsync(line.Content.AsMemory(), cancellationToken);
			}
		}
	}

	// One line per change: time, resource, state and, once the resource has ended, its exit code.
	private static async Task WriteStatesAsync(ResourceNotificationService notifications, string folder, CancellationToken cancellationToken)
	{
		var last = new Dictionary<string, string>(StringComparer.Ordinal);
		await using var file = new StreamWriter(Path.Join(folder, StatesFileName), append: false) { AutoFlush = true };
		await foreach (var change in notifications.WatchAsync(cancellationToken))
		{
			if (change.Snapshot.State?.Text is not { Length: > 0 } text)
			{
				continue;
			}

			var ended = KnownResourceStates.TerminalStates.Contains(text) && change.Snapshot.ExitCode is not null;
			var state = ended ? $"{text} exit={change.Snapshot.ExitCode?.ToString(CultureInfo.InvariantCulture)}" : text;
			if (last.TryGetValue(change.Resource.Name, out var previous) && previous == state)
			{
				continue;
			}

			last[change.Resource.Name] = state;
			await file.WriteLineAsync($"{DateTime.UtcNow:O} {change.Resource.Name} {state}".AsMemory(), cancellationToken);
		}
	}
}
