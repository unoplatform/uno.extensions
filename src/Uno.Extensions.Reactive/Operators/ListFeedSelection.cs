using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Uno.Extensions.Reactive.Core;
using Uno.Extensions.Reactive.Logging;
using Uno.Extensions.Reactive.Utils;

namespace Uno.Extensions.Reactive.Operators;

internal sealed class ListFeedSelection<TSource, TOther> : IListState<TSource>, IStateImpl
{
	internal static MessageAxis<object?> SelectionUpdateSource { get; } = MessageAxis.SelectionSource;
	
	// Sentinel marker to indicate selection was cleared due to data changes (not an explicit user action)
	private static readonly object InternalSelectionClear = new();

	private readonly IListFeed<TSource> _source;
	private readonly IState<TOther> _selectionState;
	private readonly Func<IImmutableList<TSource>, SelectionInfo, Option<TOther>, Option<TOther>> _selectionToOther;
	private readonly Func<IImmutableList<TSource>, Option<TOther>, SelectionInfo> _otherToSelection;
	private readonly CancellationTokenSource _ct;
	private readonly string _name;
	private readonly SubscriptionMode _mode;

	private int _state = State.New;
	private IState<IImmutableList<TSource>>? _impl;
	private volatile SelectionFeedUpdate? _selectionFromState;

	private static class State
	{
		public const int New = 0;
		public const int Enabled = 1;
		public const int Disposed = int.MaxValue;
	}

	public ListFeedSelection(
		IListFeed<TSource> source,
		IState<TOther> selectionState,
		Func<IImmutableList<TSource>, SelectionInfo, Option<TOther>, Option<TOther>> selectionToOther,
		Func<IImmutableList<TSource>, Option<TOther>, SelectionInfo> otherToSelection,
		string logTag,
		SubscriptionMode mode = SubscriptionMode.Default)
	{
		_source = source;
		_selectionState = selectionState;
		_selectionToOther = selectionToOther;
		_otherToSelection = otherToSelection;
		_name = logTag;
		_mode = mode;

		// We must share the lifetime of the selectionState, so we share its Context.
		var ctx = ((IStateImpl)selectionState).Context;
		_ct = CancellationTokenSource.CreateLinkedTokenSource(ctx.Token); // We however allow early dispose of this state
		Context = ctx;

		if (mode is SubscriptionMode.Eager)
		{
			Enable();
		}
	}

	/// <inheritdoc />
	public SourceContext Context { get; }

	/// <inheritdoc />
	public IRequestSource Requests => Enable().Requests;

	/// <inheritdoc />
	public IAsyncEnumerable<Message<IImmutableList<TSource>>> GetSource(SourceContext context, CancellationToken ct = default)
		=> Enable().GetSource(context, ct);

	/// <inheritdoc />
	public async ValueTask UpdateMessageAsync(Action<MessageBuilder<IImmutableList<TSource>>> updater, CancellationToken ct)
	{
		var isTracked = false; // The updater is re-applied on each rebuild of the message, the selection is tracked only once.
		await Enable()
			.UpdateMessageAsync(
				u =>
				{
					var currentData = u.CurrentData;
					var currentSelection = u.Get(MessageAxis.Selection);

					updater(u);

					var updatedData = u.CurrentData;
					var updatedSelection = u.Get(MessageAxis.Selection);

					var dataHasChanged = !OptionEqualityComparer<IImmutableList<TSource>>.Default.Equals(updatedData, currentData);
					var selectionHasChanged = currentSelection != updatedSelection;

					if (dataHasChanged && !selectionHasChanged)
					{
						// The data has been updated, but not the selection.
						// While this could be valid, it might also cause some OutOfRange, so for now we just clear it.
						// TODO: This is only to ensure reliability, we should detect changes on the collection and update the SelectionInfo accordingly!
						u.Set(MessageAxis.Selection, MessageAxisValue.Unset, null);

						// Mark this as an internal clear due to data changes, not an explicit selection change
						u.Set(SelectionUpdateSource, InternalSelectionClear);
						selectionHasChanged = true;
					}
					else if (selectionHasChanged)
					{
						// This is an explicit selection change from the caller
						u.Set(SelectionUpdateSource, this);

						// It reaches the selection state asynchronously, while the source can publish a new list before that,
						// so it is tracked now to be re-applied on that list. https://github.com/unoplatform/uno.extensions/issues/3258
						if (!isTracked)
						{
							isTracked = true;
							_selectionFromState?.TrackSelectionFromList(
								updatedData.SomeOrDefault(ImmutableList<TSource>.Empty),
								u.GetSelectionInfo() ?? SelectionInfo.Empty);
						}
					}
				},
				ct)
			.ConfigureAwait(false);
	}

	private IState<IImmutableList<TSource>> Enable()
	{
		switch (Interlocked.CompareExchange(ref _state, State.Enabled, State.New))
		{
			case State.Disposed: throw new ObjectDisposedException(_name);
			case State.Enabled when _impl is not null: return _impl;
			case State.Enabled:
			{
				SpinWait.SpinUntil(() => _impl is not null || _state != State.Enabled, 100); // Timeout to avoid dead-lock, indicates a deeper issue, like error while instantiating the StateImpl.

				return _impl ?? throw new ObjectDisposedException(_name);
			}
		}

		var impl = new StateImpl<IImmutableList<TSource>>(Context, _source.AsFeed(), SubscriptionMode.Eager);
		_impl = impl;

		Context
			.GetOrCreateSource(_selectionState)
			.Where(msg => msg.Changes.Contains(MessageAxis.Data))
			.ForEachAwaitWithCancellationAsync(SyncFromStateToList, ConcurrencyMode.AbortPrevious, _ct.Token);

		Context
			.GetOrCreateSource(impl)
			.Where(msg => msg.Changes.Contains(MessageAxis.Selection) 
				&& msg.Current.Get(SelectionUpdateSource) != _selectionState
				&& msg.Current.Get(SelectionUpdateSource) != InternalSelectionClear)
			.ForEachAwaitWithCancellationAsync(SyncFromListToState, ConcurrencyMode.AbortPrevious, _ct.Token);

		return impl;

		async ValueTask SyncFromStateToList(Message<TOther> otherMsg, CancellationToken ct)
		{
			// Note: We sync only the SelectedItem. Error, Transient and any other axis are **not** expected to flow between the 2 sources.

			var currentSelectionFromState = _selectionFromState;
			if (otherMsg.Current.Get(SelectionUpdateSource) == this && currentSelectionFromState is not null)
			{
				// The selection has been made on the list, which is already selected accordingly, so we don't re-apply it now.
				// But as it's only a volatile update of the list, it will be lost on the next message of the source (refresh, next page, etc.),
				// so we keep track of it to have it re-applied (by key) on the new list instead of the previous value of the state.
				// https://github.com/unoplatform/uno.extensions/issues/3258
				currentSelectionFromState.Other = otherMsg.Current.Data;
				return;
			}

			var updatedSelectionFromState = new SelectionFeedUpdate(this, otherMsg.Current.Data);
			_selectionFromState = updatedSelectionFromState;

			if (currentSelectionFromState is not null)
			{
				impl.Inner.Replace(currentSelectionFromState, updatedSelectionFromState);
			}
			else
			{
				impl.Inner.Add(updatedSelectionFromState);
			}
		}

		async ValueTask SyncFromListToState(Message<IImmutableList<TSource>> implMsg, CancellationToken ct)
		{
			var selectionInfo = implMsg.Current.GetSelectionInfo() ?? SelectionInfo.Empty;
			var items = implMsg.Current.Data.SomeOrDefault(ImmutableList<TSource>.Empty);

			await _selectionState
				.UpdateMessageAsync(
					otherMsg =>
					{
						try
						{
							otherMsg
								.Set(SelectionUpdateSource, this)
								.Data(_selectionToOther(items, selectionInfo, otherMsg.CurrentData));
						}
						catch (Exception error)
						{
							this.Log().Error(error, $"Failed to push selection from the list to the state for {_name}.");
						}
					},
					ct)
				.ConfigureAwait(false);
		}
	}

	private class SelectionFeedUpdate : IFeedUpdate<IImmutableList<TSource>>
	{
		private readonly ListFeedSelection<TSource, TOther> _owner;
		private readonly object _gate = new();
		private Option<TOther> _other;

		public SelectionFeedUpdate(ListFeedSelection<TSource, TOther> owner, Option<TOther> other)
		{
			_owner = owner;
			_other = other;
		}

		/// <summary>
		/// The value of the selection state to apply on the list. Can be updated without re-applying it,
		/// when the list already reflects it (i.e. the selection has been made on the list).
		/// </summary>
		public Option<TOther> Other
		{
			get { lock (_gate) { return _other; } }
			set { lock (_gate) { _other = value; } }
		}

		/// <summary>
		/// Tracks a selection made on the list, before the selection state has been updated with it.
		/// </summary>
		public void TrackSelectionFromList(IImmutableList<TSource> items, SelectionInfo selection)
		{
			lock (_gate)
			{
				try
				{
					_other = _owner._selectionToOther(items, selection, _other);
				}
				catch (Exception)
				{
					// Not tracked. The same failure is logged when the selection is pushed to the state.
				}
			}
		}

		public bool IsActive(Message<IImmutableList<TSource>>? parent, bool parentChanged, IMessageEntry<IImmutableList<TSource>> msg)
			=> !parentChanged || !(parent?.Changes.Contains(MessageAxis.Selection) ?? false);

		public bool IsCompactable() => true;

		public void Apply(bool _, MessageBuilder<IImmutableList<TSource>, IImmutableList<TSource>> msg)
		{
			var items = msg.CurrentData.SomeOrDefault(ImmutableList<TSource>.Empty);
			var selection = _owner._otherToSelection(items, Other);

			msg
				.Set(MessageAxis.Selection, selection)
				.Set(SelectionUpdateSource, _owner._selectionState);
		}
	}

	/// <inheritdoc />
	public async ValueTask DisposeAsync()
	{
		_state = State.Disposed;
		_ct.Cancel();
		if (_impl is not null)
		{
			await _impl.DisposeAsync().ConfigureAwait(false);
		}
	}
}
