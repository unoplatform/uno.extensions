using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Uno.Extensions.Aspire.Hosting.Tests;

[TestClass]
public class Given_MobileTargetCommand
{
	[TestMethod]
	[DataRow(false)]
	[DataRow(true)]
	public async Task When_PickerCanceledThenRetried_Then_OnlyTheConfirmedCommandReachesTheLifecycle(bool restart)
	{
		var attempts = 0;
		var starts = 0;
		var picker = new MobileTargetCommand((_, _) => ++attempts == 1
			? throw new OperationCanceledException("Dismissed")
			: Task.FromResult($"target-{attempts}"));
		var resource = new ExecutableResource("phone", "dotnet", ".");
		var name = restart ? KnownResourceCommands.RestartCommand : KnownResourceCommands.StartCommand;
		resource.Annotations.Add(new ResourceCommandAnnotation(name, "Start or restart", _ => ResourceCommandState.Enabled, async context =>
		{
			starts++;
			(await picker.TargetForStartAsync(context.Services, context.CancellationToken)).Should().Be("target-2");
			return new ExecuteCommandResult { Success = true };
		}, null, arguments: null, null, null, null, true));
		picker.Attach(resource);
		using var services = new ServiceCollection().BuildServiceProvider();
		var command = resource.Annotations.OfType<ResourceCommandAnnotation>().Single();
		var context = new ExecuteCommandContext { Services = services, ResourceName = resource.Name, CancellationToken = default, Logger = NullLogger.Instance, Arguments = new([]) };

		(await command.ExecuteCommand(context)).Canceled.Should().BeTrue();
		starts.Should().Be(0, "cancel must not start or stop the resource");
		(await command.ExecuteCommand(context)).Success.Should().BeTrue();
		starts.Should().Be(1);
		attempts.Should().Be(2, "pre-start must use the confirmed choice instead of asking twice");
		(await picker.TargetForStartAsync(services, default)).Should().Be("target-3", "a later direct start needs a fresh selection");
	}

	[TestMethod]
	public async Task When_StartIsClickedAgainWhileSelecting_Then_TheSecondStartIsRejected()
	{
		var choice = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
		var attempts = 0;
		var starts = 0;
		var picker = new MobileTargetCommand((_, _) => { attempts++; return choice.Task; });
		var resource = new ExecutableResource("phone", "dotnet", ".");
		resource.Annotations.Add(new ResourceCommandAnnotation(KnownResourceCommands.StartCommand, "Start", _ => ResourceCommandState.Enabled, _ =>
		{
			starts++;
			return Task.FromResult(new ExecuteCommandResult { Success = true });
		}, null, arguments: null, null, null, null, true));
		picker.Attach(resource);
		using var services = new ServiceCollection().BuildServiceProvider();
		var logger = new RecordingLogger();
		var command = resource.Annotations.OfType<ResourceCommandAnnotation>().Single();
		var context = new ExecuteCommandContext { Services = services, ResourceName = resource.Name, CancellationToken = default, Logger = logger, Arguments = new([]) };

		var first = command.ExecuteCommand(context);
		var second = command.ExecuteCommand(context);
		var rejectedAtOnce = second.IsCompleted;
		choice.SetResult("target");

		rejectedAtOnce.Should().BeTrue("the second start must not wait on the open picker");
		(await second).Success.Should().BeFalse();
		(await second).Message.Should().Contain("already");
		(await first).Success.Should().BeTrue();
		attempts.Should().Be(1, "a second click must not open a second picker");
		starts.Should().Be(1);
		logger.Messages.Should().ContainMatch("*Selecting*target*");
		(await command.ExecuteCommand(context)).Success.Should().BeTrue("the gate is released once a selection completes");
	}

	private sealed class RecordingLogger : ILogger
	{
		internal List<string> Messages { get; } = [];

		public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

		public bool IsEnabled(LogLevel logLevel) => true;

		public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
			Messages.Add(formatter(state, exception));
	}
}
