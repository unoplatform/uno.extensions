using Aspire.Hosting;
using Aspire.Hosting.ApplicationModel;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace Uno.Extensions.Aspire.Hosting.Tests;

[TestClass]
public class Given_MobileTargetPicker
{
	private const string Kind = "Android device";
	private const string Guidance = "Specify deviceId to pin a device.";

	private static IReadOnlyList<KeyValuePair<string, string>> Targets =>
	[
		new("serial-first", "First phone (USB)"),
		new("serial-second", "Second phone (USB)"),
		new("serial-third", "Third phone (USB)"),
	];

	[TestMethod]
	public async Task When_SeveralTargetsExist_Then_DashboardPromptShowsLabelsAndReturnsSecondKey()
	{
		var targets = Targets;
		using var cancellation = new CancellationTokenSource();
		var interactions = new FakeInteractionService
		{
			Respond = input =>
			{
				input.Name.Should().Be("target");
				input.Label.Should().Be(Kind);
				input.InputType.Should().Be(InputType.Choice);
				input.Required.Should().BeTrue();
				input.Options.Should().Equal(targets);
				input.Value = targets[1].Key;
				return Task.FromResult(InteractionResult.Ok(input));
			},
		};

		var selected = await MobileTargetPicker.SelectAsync(targets, Kind, Guidance, interactions, cancellation.Token);

		selected.Should().Be("serial-second");
		interactions.PromptCount.Should().Be(1);
		interactions.Title.Should().Be($"Select {Kind}");
		interactions.Message.Should().Be($"Choose which {Kind} to run on.");
		interactions.Token.Should().Be(cancellation.Token);
	}

	[TestMethod]
	[DataRow(null)]
	[DataRow("")]
	[DataRow("unoffered-serial")]
	[DataRow("Second phone (USB)")]
	[DataRow("SERIAL-SECOND")]
	public async Task When_ResponseIsInvalidOrUnoffered_Then_SelectionFails(string? choice)
	{
		var interactions = new FakeInteractionService
		{
			Respond = input =>
			{
				input.Value = choice;
				return Task.FromResult(InteractionResult.Ok(input));
			},
		};
		Func<Task> select = () => MobileTargetPicker.SelectAsync(Targets, Kind, Guidance, interactions, CancellationToken.None);

		await select.Should().ThrowAsync<DistributedApplicationException>()
			.WithMessage($"The selected {Kind} was not offered by this resource.");
		interactions.PromptCount.Should().Be(1);
	}

	[TestMethod]
	public async Task When_DashboardSelectionIsCanceled_Then_NoTargetIsReturned()
	{
		using var cancellation = new CancellationTokenSource();
		var interactions = new FakeInteractionService
		{
			Respond = input =>
			{
				// Even a valid value must not override the canceled result.
				input.Value = "serial-second";
				return Task.FromResult(InteractionResult.Cancel(input));
			},
		};
		Func<Task> select = () => MobileTargetPicker.SelectAsync(Targets, Kind, Guidance, interactions, cancellation.Token);

		var exception = (await select.Should().ThrowAsync<OperationCanceledException>()).Which;
		exception.CancellationToken.Should().Be(cancellation.Token);
		cancellation.IsCancellationRequested.Should().BeFalse();
		interactions.PromptCount.Should().Be(1);
	}

	[TestMethod]
	[DataRow(0)]
	[DataRow(1)]
	[DataRow(3)]
	public async Task When_TokenIsAlreadyCanceled_Then_SelectionIsCanceledWithoutPrompting(int targetCount)
	{
		using var cancellation = new CancellationTokenSource();
		cancellation.Cancel();
		var interactions = new FakeInteractionService();
		Func<Task> select = () => MobileTargetPicker.SelectAsync(Targets.Take(targetCount).ToArray(), Kind, Guidance, interactions, cancellation.Token);

		var exception = (await select.Should().ThrowAsync<OperationCanceledException>()).Which;
		exception.CancellationToken.Should().Be(cancellation.Token);
		interactions.PromptCount.Should().Be(0);
	}

	[TestMethod]
	public async Task When_TokenIsCanceledWhilePromptIsPending_Then_ValidResponseIsNotAccepted()
	{
		using var cancellation = new CancellationTokenSource();
		var response = new TaskCompletionSource<InteractionResult<InteractionInput>>(TaskCreationOptions.RunContinuationsAsynchronously);
		var interactions = new FakeInteractionService { Respond = _ => response.Task };
		var selection = MobileTargetPicker.SelectAsync(Targets, Kind, Guidance, interactions, cancellation.Token);
		interactions.PromptCount.Should().Be(1);
		interactions.Token.Should().Be(cancellation.Token);
		selection.IsCompleted.Should().BeFalse();

		cancellation.Cancel();
		response.SetResult(InteractionResult.Ok(new InteractionInput { Name = "target", InputType = InputType.Choice, Value = "serial-second" }));
		Func<Task> select = () => selection;

		var exception = (await select.Should().ThrowAsync<OperationCanceledException>()).Which;
		exception.CancellationToken.Should().Be(cancellation.Token);
	}

	[TestMethod]
	public async Task When_InteractionIsUnavailableForSeveralTargets_Then_FailureIncludesPinningGuidance()
	{
		var interactions = new FakeInteractionService { IsAvailable = false };
		Func<Task> select = () => MobileTargetPicker.SelectAsync(Targets, Kind, Guidance, interactions, CancellationToken.None);

		await select.Should().ThrowAsync<DistributedApplicationException>()
			.WithMessage($"Multiple targets are available for {Kind}, but interactive selection is unavailable. {Guidance}");
		interactions.PromptCount.Should().Be(0);
	}

	[TestMethod]
	public async Task When_NoTargetsExist_Then_FailureIncludesGuidanceWithoutPrompting()
	{
		var interactions = new FakeInteractionService { IsAvailable = false };
		Func<Task> select = () => MobileTargetPicker.SelectAsync([], Kind, Guidance, interactions, CancellationToken.None);

		await select.Should().ThrowAsync<DistributedApplicationException>()
			.WithMessage($"No eligible {Kind} found. {Guidance}");
		interactions.PromptCount.Should().Be(0);
	}

	[TestMethod]
	public async Task When_OneTargetExists_Then_KeyIsReturnedWithoutAvailableInteraction()
	{
		var interactions = new FakeInteractionService { IsAvailable = false };

		var selected = await MobileTargetPicker.SelectAsync([Targets[1]], Kind, Guidance, interactions, CancellationToken.None);

		selected.Should().Be("serial-second");
		interactions.PromptCount.Should().Be(0);
	}

	// Aspire 13.6.5 requires experimental progress/terminal members on IInteractionService.
#pragma warning disable ASPIREINTERACTION001, ASPIRETERMINAL001
	private sealed class FakeInteractionService : IInteractionService
	{
		public bool IsAvailable { get; init; } = true;
		public Func<InteractionInput, Task<InteractionResult<InteractionInput>>> Respond { get; init; } =
			_ => throw new AssertFailedException("No input prompt was expected.");
		public int PromptCount { get; private set; }
		public string? Title { get; private set; }
		public string? Message { get; private set; }
		public CancellationToken Token { get; private set; }

		public Task<InteractionResult<InteractionInput>> PromptInputAsync(string title, string? message, InteractionInput input,
			InputsDialogInteractionOptions? options = null, CancellationToken cancellationToken = default)
		{
			PromptCount++;
			Title = title;
			Message = message;
			Token = cancellationToken;
			return Respond(input);
		}

		public Task<InteractionResult<bool>> PromptConfirmationAsync(string title, string message,
			MessageBoxInteractionOptions? options = null, CancellationToken cancellationToken = default) =>
			throw new AssertFailedException("Unexpected confirmation prompt.");

		public Task<InteractionResult<bool>> PromptMessageBoxAsync(string title, string message,
			MessageBoxInteractionOptions? options = null, CancellationToken cancellationToken = default) =>
			throw new AssertFailedException("Unexpected message box.");

		public Task<InteractionResult<InteractionInput>> PromptInputAsync(string title, string? message, string inputLabel, string placeHolder,
			InputsDialogInteractionOptions? options = null, CancellationToken cancellationToken = default) =>
			throw new AssertFailedException("Unexpected text input prompt.");

		public Task<InteractionResult<InteractionInputCollection>> PromptInputsAsync(string title, string? message, IReadOnlyList<InteractionInput> inputs,
			InputsDialogInteractionOptions? options = null, CancellationToken cancellationToken = default) =>
			throw new AssertFailedException("Unexpected multiple input prompt.");

		public Task<InteractionResult<bool>> PromptNotificationAsync(string title, string message,
			NotificationInteractionOptions? options = null, CancellationToken cancellationToken = default) =>
			throw new AssertFailedException("Unexpected notification.");

		public Task<InteractionResult<bool>> PromptProgressAsync(string message,
			ProgressInteractionOptions? options = null, CancellationToken cancellationToken = default) =>
			throw new AssertFailedException("Unexpected progress prompt.");

		public Task<InteractionResult<bool>> PromptTerminalAsync(string message, AspireTerminal terminal,
			TerminalInteractionOptions? options = null, CancellationToken cancellationToken = default) =>
			throw new AssertFailedException("Unexpected terminal prompt.");
	}
#pragma warning restore ASPIREINTERACTION001, ASPIRETERMINAL001
}
