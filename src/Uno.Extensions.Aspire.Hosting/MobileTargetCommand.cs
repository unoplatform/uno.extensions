using Aspire.Hosting.ApplicationModel;

namespace Aspire.Hosting;

// DCP marks every exception from BeforeResourceStartedEvent as FailedToStart. Ask before invoking
// the built-in lifecycle command (and, for Restart, before it stops the running application).
internal sealed class MobileTargetCommand(Func<IServiceProvider, CancellationToken, Task<string>> select)
{
	// One selection per command execution, not a shared pending answer on the resource. The built-in
	// command awaits the pre-start event in this execution context. Direct starts still discover normally.
	private readonly AsyncLocal<string?> _target = new();

	internal Task<string> TargetForStartAsync(IServiceProvider services, CancellationToken token) =>
		_target.Value is { } selected ? Task.FromResult(selected) : select(services, token);

	internal void Attach(IResource resource)
	{
		for (var i = 0; i < resource.Annotations.Count; i++)
		{
			if (resource.Annotations[i] is ResourceCommandAnnotation command &&
				(command.Name == KnownResourceCommands.StartCommand || command.Name == KnownResourceCommands.RestartCommand))
			{
				// Keep Aspire's lifecycle state rules, localized labels and command IDs.
				resource.Annotations[i] = new ResourceCommandAnnotation(command.Name, command.DisplayName, command.UpdateState,
					context => ExecuteAsync(command, context), command.DisplayDescription, command.Arguments, command.ConfirmationMessage,
					command.IconName, command.IconVariant, command.IsHighlighted, command.Visibility, command.ValidateArguments);
			}
		}
	}

	private async Task<ExecuteCommandResult> ExecuteAsync(ResourceCommandAnnotation command, ExecuteCommandContext context)
	{
		string target;
		try
		{
			target = await select(context.Services, context.CancellationToken).ConfigureAwait(false);
			context.CancellationToken.ThrowIfCancellationRequested();
		}
		catch (OperationCanceledException)
		{
			return CommandResults.Canceled();
		}

		_target.Value = target;
		try
		{
			return await command.ExecuteCommand(context).ConfigureAwait(false);
		}
		finally
		{
			_target.Value = null;
		}
	}
}
