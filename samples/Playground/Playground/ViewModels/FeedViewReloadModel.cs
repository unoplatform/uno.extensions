using Uno.Extensions.Reactive;

namespace Playground.ViewModels;

/// <summary>
/// MVUX model of the <see cref="Views.FeedViewReloadPage"/>, a cached page whose FeedViews are unloaded when navigating
/// away and loaded again when coming back.
/// </summary>
/// <remarks>
/// Values are records: for a record the generated view model exposes a bindable, which is a feed a FeedView can
/// subscribe to, whereas for a primitive (int, string) it exposes the bare value.
/// </remarks>
public partial record FeedViewReloadModel
{
	// Long enough to see the loading state (and a skeleton), short enough to iterate on.
	private static readonly TimeSpan LoadDelay = TimeSpan.FromSeconds(1.5);

	// Long enough to navigate away before the value changes.
	private static readonly TimeSpan IncrementDelay = TimeSpan.FromSeconds(3);

	private readonly Signal _reload = new();
	private readonly Signal _retry = new();
	private int _loads;
	private int _flakyLoads;

	/// <summary>
	/// A state changed by the commands below, including while the page is not shown.
	/// </summary>
	public IState<CounterValue> Counter => State.Value(this, () => new CounterValue(0));

	/// <summary>
	/// A feed which counts its loads: the generated view model wraps it in a state, so coming back should not load it again.
	/// </summary>
	public IFeed<LoadInfo> Loaded => Feed.Async(async ct =>
	{
		await Task.Delay(LoadDelay, ct);

		return new LoadInfo($"Load #{Interlocked.Increment(ref _loads)} at {DateTime.Now:T}");
	}, _reload);

	/// <summary>
	/// A feed whose first load fails: <see cref="RetryLater"/> loads it again after a delay, to recover while another page is shown.
	/// </summary>
	public IFeed<LoadInfo> Flaky => Feed.Async(async ct =>
	{
		await Task.Delay(LoadDelay, ct);

		var load = Interlocked.Increment(ref _flakyLoads);
		return load is 1
			? throw new InvalidOperationException("The first load fails.")
			: new LoadInfo($"Load #{load} at {DateTime.Now:T}");
	}, _retry);

	/// <summary>
	/// Loads <see cref="Loaded"/> again: going to another page before it completes unloads its FeedView while it is refreshing.
	/// </summary>
	public void Reload()
		=> _reload.Raise();

	/// <summary>
	/// Loads <see cref="Flaky"/> again after a delay, to recover from its error while another page is shown.
	/// </summary>
	public async ValueTask RetryLater(CancellationToken ct)
	{
		await Task.Delay(IncrementDelay, ct);
		_retry.Raise();
	}

	public async ValueTask Increment(CancellationToken ct)
		=> await Counter.UpdateAsync(AddOne, ct);

	/// <summary>
	/// Increments the <see cref="Counter"/> after a delay, to change it while another page is shown.
	/// </summary>
	public async ValueTask IncrementLater(CancellationToken ct)
	{
		await Task.Delay(IncrementDelay, ct);
		await Counter.UpdateAsync(AddOne, ct);
	}

	private static CounterValue AddOne(CounterValue? value)
		=> new((value?.Count ?? 0) + 1);
}

public record CounterValue(int Count);

public record LoadInfo(string Description);
