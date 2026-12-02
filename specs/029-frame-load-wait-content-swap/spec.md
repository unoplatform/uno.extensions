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

`FrameNavigator` gives up a load wait whose content has been replaced, and waits for the
replacement instead.

- `CheckLoadedAsync` holds a cancellation source for the wait in flight and loops: when the
  wait ends and `_content` is no longer the instance it waited on, it waits again on the
  current one.
- `RehookCurrentViewAfterHotReload` cancels that source right after it re-points `_content`.
- `EnsureLoadedWhileHostAttached` takes an optional token for this, linked with its own
  host-unloaded token.

The visibility region is not changed: once the child navigation returns, the existing
`PostNavigateAsync` reveals the tab.

## Invariants

- A load wait is cancelled only by the re-hook, which runs only when `Frame.Content` is a
  different instance from `_content`. A normal navigation never cancels it.
- After a cancelled wait, the navigator still waits for the page that is actually in the
  frame, so child regions are attached before the request is forwarded, as before.
- A host that unloads still ends the wait without a retry (spec 006 behaviour is unchanged).

## Not covered

- `ContentControlNavigator` has the same wait on a captured `_content`, and no hot-reload
  re-hook. It is not changed here: no failure has been observed on it.
- `PanelVisiblityNavigator.CheckLoadedAsync` still waits on its `FrameView` with no timeout
  and no host awareness. That is a separate path to the same symptom and is not changed here.

## Tests

`Given_TabContentSwappedBeforeLoad` (`Uno.Extensions.Navigation.UI.Tests`):

- `When_DefaultTabPageIsSwappedBeforeItLoads_Then_TabIsRevealed` — replaces the default tab's
  page before it loads, the way the frame element update does, then re-hooks. Without the fix
  the tab's `FrameView` stays at `Opacity = 0`, `Visibility = Visible`, loaded and laid out.
- `When_DefaultTabPageIsNotSwapped_Then_TabIsRevealed` — the same shell with no swap, as the
  control case.
