# 029 — A tab stays invisible when hot reload replaces its page before the page loads

## Problem

An app with a visibility region (a `NavigationView` or `TabBar` shell whose content area is
`Region.Navigator="Visibility"`) can show an empty content area for its default tab. The tab's
page is in the tree and laid out, and the selector shows the tab selected, but nothing is drawn.
Selecting the same tab again does nothing; selecting another tab and coming back draws it.

Observed in an app hosted in a preview surface (#3332): the tab's `FrameView` was at
`Opacity = 0`, `Visibility = Visible`, with the hot-reloaded page inside it.

## Root cause (code-verified)

1. **The visibility region hides before it reveals.** `PanelVisiblityNavigator.Show` sets the
   incoming `FrameView` to `Opacity = 0` and only `PostNavigateAsync` sets it back to `1`.
   `PostNavigateAsync` runs in the `finally` of `Navigator.CoreNavigateAsync`, after the
   request has been forwarded to the child regions — so it runs when the child navigation
   **returns**, not before.
2. **The child navigation waits on one page instance.** The child `FrameNavigator` navigates
   the `Frame` and then, in `CheckLoadedAsync`, waits for `_content` — the page instance that
   `Frame.Navigate` created — to load. The wait gives up only if the `Frame` itself unloads
   (`EnsureLoadedWhileHostAttached`, spec 006).
3. **Hot reload replaces that instance.** Uno's element update assigns a new page to
   `Frame.Content` without `Frame.Navigated`. `RehookCurrentViewAfterHotReload` (#3130) points
   `_content` at the new page, but a `CheckLoadedAsync` already in flight keeps waiting on the
   old one. The old page has left the tree and never loads; the `Frame` is still loaded, so
   the wait is never cancelled.
4. **Nothing reveals the tab.** The child navigation never returns, so the visibility region's
   `PostNavigateAsync` never runs and the `FrameView` stays at `Opacity = 0`. The initial
   navigation task never completes either.

The window between `Frame.Navigate` and the page's `Loaded` is normally one frame. It is long
when the app's content is not being rendered — hidden by its host, or in a background tab —
because `Loaded` is raised on a frame tick. That is when a hot-reload delta lands inside it.

## Fix

`FrameNavigator` gives up every load wait on content that has been replaced, and waits for the
replacement instead.

- The navigator holds one cancellation source for "the current content was replaced". Every
  `CheckLoadedAsync` in flight waits with its token, so overlapping navigations give up together.
- `RehookCurrentViewAfterHotReload` swaps in a fresh source right after it points `_content` at
  the replacement, so a wait that starts during the re-hook (the view-model refresh can run
  inline on desktop and navigate) gets the new source. It cancels the old source last, after the
  replacement has been named and re-parented, so a wait that gives up finds the replacement
  ready. The cancel is queued on the dispatcher, so the navigation it resumes does not run inside
  the hot-reload element-update walk. If the dispatcher refuses the work, the cancel runs inline.
- `CheckLoadedAsync` reads the source before `_content`, then loops:
  - when a wait ends and `_content` is no longer the instance it waited on, it waits again on the
    current one, and logs both page types at Debug;
  - when a wait is given up with the content unchanged but its source has since been replaced, it
    waits again with the current source. This covers a re-hook that lands between the two reads;
  - a wait given up with the content and the source unchanged (the host unloaded) ends, and is
    logged at Debug.
- `EnsureElementLoaded` removes its `Loaded`, `Loading`, `LayoutUpdated` and `SizeChanged`
  handlers when the wait is cancelled, not only when the element loads. Every swap now cancels a
  wait, and a handler left on the replaced page would keep it alive. A timeout cancels from a
  timer thread, so the handlers are then removed on the element's dispatcher.
- `EnsureLoadedWhileHostAttached` takes an optional token for this, linked with its own
  host-unloaded token.

The visibility region is not changed: once the child navigation returns, the existing
`PostNavigateAsync` reveals the tab.

## Invariants

- The source is cancelled only by the re-hook, which runs only when `Frame.Content` is a
  different instance from `_content`. A normal navigation never cancels a wait.
- A wait that ends while `_content` has changed is followed by a wait on the current content, so
  child regions are attached to the page that is actually in the frame before the request is
  forwarded.
- The re-hook runs on the UI thread. `CheckLoadedAsync` runs on whatever thread the navigation
  continues on (an MVUX command, for example), so `_content` and the source are read without a
  lock. Reading the source first makes any re-hook after that read cancel it, so a wait paired
  with stale state always ends and is repeated rather than hanging or giving up.
- A host that unloads still ends the wait without a retry (spec 006 behaviour is unchanged).

## Not covered

- A later `Frame.Navigate` on the same frame changes `_content` without cancelling, and a swap
  to content that is not a `FrameworkElement` leaves `_content` on the old instance and does
  not cancel. An earlier wait on a page that never loads then still lasts until the host
  unloads, as before this change.
- A hot-reload cycle that arrives with an empty type list is skipped by
  `NavigationFrameContentUpdateHandler` before any re-hook, so it does not reach this fix.
- `ContentControlNavigator` has the same wait on a captured `_content`, and no hot-reload
  re-hook. It is not changed here: no failure has been observed on it.
- `PanelVisiblityNavigator.CheckLoadedAsync` still waits on its `FrameView` with no timeout
  and no host awareness. That is a separate path to the same symptom and is not changed here.

## Tests

`Given_TabContentSwappedBeforeLoad` (`Uno.Extensions.Navigation.UI.Tests`):

- `When_DefaultTabPageIsSwappedBeforeItLoads_Then_TabIsRevealed` — replaces the default tab's
  page the way the frame element update does, then re-hooks. The swap waits until the
  navigator's load wait is on the original page (`FrameNavigator.AwaitedContent`), so the wait is
  exercised on every head whatever order the dispatcher runs the swap and the navigation in.
  The test asserts that the wait was on the original page, that the page had not loaded, that the
  initial navigation was still in flight, and that the re-hook ran. Without the fix the tab's
  `FrameView` stays at `Opacity = 0`, `Visibility = Visible`, loaded and laid out.
- `When_DefaultTabPageIsNotSwapped_Then_TabIsRevealed` — the same shell with no swap, as the
  control case.

Not tested:

- two overlapping waits on the same content;
- a host that unloads during a wait that carries the new token;
- the real hot-reload walk reaching the navigator mid-navigation (the test calls the re-hook directly);
- a re-hook landing between the source and content reads of a wait started off the UI thread;
- the handlers being removed after a cancel (no handler count is observable).

## Verification

Skia desktop runtime tests head, Debug: the swap test is red with the two source files from
`main` and green with the fix. The neighbouring navigation classes (`Given_FrameContentRehook`,
`Given_TabNavigation`, `Given_NestedNavReloadRecovery`, `Given_UnmaterializedFrameContent`) pass.
Red without the fix was checked on that head only.
