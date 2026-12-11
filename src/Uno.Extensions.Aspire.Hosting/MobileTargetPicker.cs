namespace Aspire.Hosting;

// The dashboard interaction API is experimental in the pinned Aspire.Hosting release.
#pragma warning disable ASPIREINTERACTION001
internal static class MobileTargetPicker
{
	internal static async Task<string> SelectAsync(IReadOnlyList<KeyValuePair<string, string>> targets, string kind, string guidance,
		IInteractionService interactions, CancellationToken cancellationToken)
	{
		cancellationToken.ThrowIfCancellationRequested();
		if (targets.Count == 0)
		{
			throw new DistributedApplicationException($"No eligible {kind} found. {guidance}");
		}

		if (targets.Count == 1)
		{
			return targets[0].Key;
		}

		if (!interactions.IsAvailable)
		{
			throw new DistributedApplicationException($"Multiple targets are available for {kind}, but interactive selection is unavailable. {guidance}");
		}

		var result = await interactions.PromptInputAsync($"Select {kind}", $"Choose which {kind} to run on.", new InteractionInput
		{
			Name = "target",
			Label = kind,
			InputType = InputType.Choice,
			Required = true,
			Options = targets.ToArray(),
		}, cancellationToken: cancellationToken).ConfigureAwait(false);

		cancellationToken.ThrowIfCancellationRequested();
		if (result.Canceled)
		{
			throw new OperationCanceledException($"Selection of {kind} was canceled.", cancellationToken);
		}

		return result.Data.Value is { } choice && targets.Any(option => option.Key == choice)
			? choice
			: throw new DistributedApplicationException($"The selected {kind} was not offered by this resource.");
	}
}
#pragma warning restore ASPIREINTERACTION001
