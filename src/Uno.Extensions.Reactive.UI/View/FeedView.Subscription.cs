using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Uno.Extensions.Reactive.Bindings;
using Uno.Extensions.Reactive.Core;
using Uno.Extensions.Reactive.Dispatching;
using Uno.Extensions.Reactive.Logging;
using Uno.Extensions.Reactive.Sources;
using Uno.Extensions.Reactive.UI.Utils;
using Uno.Extensions.Reactive.Utils;
#if WINUI
using _Page = Microsoft.UI.Xaml.Controls.Page;
#else
using _Page = Windows.UI.Xaml.Controls.Page;
#endif

namespace Uno.Extensions.Reactive.UI;

public partial class FeedView
{
	private class Subscription : IDisposable
	{
		private readonly CancellationTokenSource _ct = new();
		private readonly RequestSource _requests = new();
		private readonly TokenSetAwaiter<RefreshToken> _refresh = new();
		private readonly FeedView _view;
		private readonly VisualStateHelper _visualStateManager;
		private SourceContext? _context;

		public ISignal<IMessage> Feed { get; }

		public Subscription(FeedView view, ISignal<IMessage> feed, bool isNewFeed)
		{
			_view = view;
			Feed = feed;

			_visualStateManager = new VisualStateHelper(_view);
			_ = Enumerate(isNewFeed);
		}

		public bool RequestRefresh(Action completionAction)
			=> _refresh.WaitFor(_requests.RequestRefresh(), completionAction);

		private async Task Enumerate(bool isNewFeed)
		{
			try
			{
				// When feed changes, we consider us as loading (but only until we get the first non transient value).
				// Subscribing again to the same feed (e.g. after a reload) keeps showing its data while waiting for the next message.
				if (isNewFeed)
				{
					_view.SetIsLoading(true);
				}

				// Note: Here we expect the Feed to be an IState, so we use the Feed.GetSource instead of ctx.GetOrCreateSource().
				//		 The 'ctx' is provided only for safety to improve caching, but it's almost equivalent to SourceContext.None
				//		 (especially when using SourceContext.GetOrCreate(_view)).

				var ctx = SourceContext.Find(_view.DataContext)
					?? SourceContext.Find(FindPage()?.DataContext)
					?? SourceContext.GetOrCreate(_view);
				ctx = _context = SourceContextHelper.CreateChildContext(ctx, _view, _requests);

				var isFirstMessage = true;
				await foreach (var message in FeedUIHelper.GetSource(Feed, ctx).WithCancellation(_ct.Token).ConfigureAwait(true))
				{
					if (_ct.IsCancellationRequested)
					{
						// Disposed: what the source sends while it stops (e.g. the error raised by its cancellation) is not ours to render.
						break;
					}

					Update(isFirstMessage ? new FirstMessage(message) : message);
					isFirstMessage = false;

					if (!message.Current.IsTransient)
					{
						_view.SetIsLoading(false);
						_view._subscribedFeed = Feed;
						_refresh.Received(message.Current.Get(MessageAxis.Refresh));
					}
				}
			}
			catch (Exception) when (_ct.IsCancellationRequested)
			{
				// Disposed: the view was unloaded or its source changed (e.g. the source throws on its disposed context).
			}
			catch (Exception error)
			{
				this.Log().Error(error, "Subscription to feed failed, view will no longer render updates made by the VM.");
			}
		}

		private void Update(IMessage message)
		{
			try
			{
				_view.State.Update(message);

				if (_view.VisualStateSelector?.GetVisualStates(_view, message).ToList() is { Count: > 0 } visualStates)
				{
					foreach (var state in visualStates)
					{
						_visualStateManager.GoToState(state.stateName, state.shouldUseTransition);
					}
				}
			}
			catch (Exception error)
			{
				this.Log().Error(error, "Failed to change visual state.");
			}
		}

		/// <summary>
		/// The first message of a subscription, rendered against everything the template may still show.
		/// </summary>
		/// <remarks>
		/// The first message of a subscription is diffed against an empty message, so the axes it does not set (no error, no progress)
		/// are not in its changes. The template may still show the states of a previous subscription to the same view
		/// (e.g. <c>Indeterminate</c> when it was unloaded while loading, or <c>Error</c>), so they are requested again.
		/// </remarks>
		private sealed class FirstMessage : IMessage
		{
			private static readonly MessageAxis[] _unsetIsOff = [MessageAxis.Error, MessageAxis.Progress];

			public FirstMessage(IMessage message)
			{
				Previous = message.Previous;
				Current = message.Current;
				Changes = new ChangeCollection();
				foreach (var axis in message.Changes)
				{
					message.Changes.Contains(axis, out var changeSet);
					Changes.Set(axis, changeSet);
				}
				foreach (var axis in _unsetIsOff)
				{
					if (!Changes.Contains(axis))
					{
						Changes.Set(axis);
					}
				}
			}

			public IMessageEntry Previous { get; }

			public IMessageEntry Current { get; }

			public ChangeCollection Changes { get; }
		}

		private FrameworkElement? FindPage()
		{
			var elt = _view as FrameworkElement;
			do
			{
				elt = VisualTreeHelper.GetParent(elt) as FrameworkElement;
			} while (elt is not _Page and not null);

			return elt;
		}

		/// <inheritdoc />
		public void Dispose()
		{
			_ct.Cancel();
			// GetSource ignores _ct: disposing the context cancels the source.
			// A state's enumeration still only ends with its next message, which the loop above then drops.
			_ = _context?.DisposeAsync();
			_requests.Dispose();
			_refresh.Dispose();
		}
	}
}
