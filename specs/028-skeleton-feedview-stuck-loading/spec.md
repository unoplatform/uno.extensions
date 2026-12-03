# SkeletonFeedViewStyle stays on the skeleton when applied through an implicit style

Status: fixed. The style was never the trigger: any `FeedView` whose `Source` is bound from the `DataContext` was
broken by `SkeletonFeedViewStyle`. Root cause and fix below; regression guarded by `Given_FeedView_Skeleton`.
A second, separate cause showed up in a design-time host that unloads and reloads the `FeedView`; see the last section.

## What happens

A downstream app applied `SkeletonFeedViewStyle` to every `FeedView` through an app-level implicit style.
The skeleton draws correctly while a feed loads, then never goes away:

| Feed outcome | Expected | Observed |
|---|---|---|
| Never completes | Skeleton | Skeleton, derived from the `ValueTemplate`, four placeholder rows |
| Returns items | `ValueTemplate` with data | Skeleton still shown 30 to 75 seconds after launch |
| Returns an empty list | `NoneTemplate` | Skeleton still shown |
| Throws | `ErrorTemplate` | Skeleton still shown |

It affects list feeds and single-value feeds alike. `stuck-after-load.png` in this folder is the
"returns items" case in a standalone desktop app.

## How the style was applied

A resource dictionary merged in `App.xaml`, after the theme resources:

```xml
<ResourceDictionary xmlns="http://schemas.microsoft.com/winfx/2006/xaml/presentation"
                    xmlns:x="http://schemas.microsoft.com/winfx/2006/xaml"
                    xmlns:mvux="using:Uno.Extensions.Reactive.UI">
    <ResourceDictionary.MergedDictionaries>
        <ResourceDictionary Source="ms-appx:///Uno.Extensions.Reactive.UI/View/FeedView.xaml" />
    </ResourceDictionary.MergedDictionaries>

    <Style TargetType="mvux:FeedView" BasedOn="{StaticResource SkeletonFeedViewStyle}">
        <Setter Property="NoneTemplate">
            <Setter.Value>
                <DataTemplate>
                    <TextBlock Text="Nothing here yet" />
                </DataTemplate>
            </Setter.Value>
        </Setter>
        <Setter Property="ErrorTemplate">
            <Setter.Value>
                <DataTemplate>
                    <TextBlock Text="This could not be loaded" />
                </DataTemplate>
            </Setter.Value>
        </Setter>
    </Style>
</ResourceDictionary>
```

The pages declare plain `<mvux:FeedView Source="{Binding Items}">` elements with a `ValueTemplate` and no
`Style` attribute.

## The app

- MVUX models whose feeds come from in-memory services. The service methods return
  `ValueTask.FromResult(...)`, so each feed completes synchronously.
- Target `net10.0-desktop`, `Uno.Sdk` `7.1.0-dev.634`, `Toolkit` and `SimpleTheme` Uno features.
- `Uno.Extensions.Reactive.WinUI` `8.1.0-dev.38`, built from `dd52bb69a` (the base of this branch).
  Note that the app's SDK resolves `8.0.1` by default, which has no `SkeletonFeedViewStyle`. Its `BasedOn` then
  resolves to nothing and the default template applies, so a repro must pin `UnoExtensionsVersion`.

## What was ruled out

| Variable | Runs | Result |
|---|---|---|
| Uno.Extensions version alone | Same app and version, library default style | Works |
| Uno.Extensions version alone | Same app and version, implicit style holding only the two template setters, no `BasedOn` | Works; `NoneTemplate` shows |
| Design-time host | Skeleton style inside a design-time canvas, then as a standalone exe | Stuck in both |
| Toolkit version | Skeleton style on `Uno.Toolkit.WinUI` `11.1.0-dev.10`, then `11.0.1` | Stuck in both |
| Capture timing | Screen captured at 15, 30, 40, 45 and 75 seconds | Stuck at each |

## The three untested differences, resolved

1. **Implicit style with `BasedOn`:** not a factor. A runtime test applying the style that way from the
   application resources passes; the style is only how this app picked up the skeleton template.
2. **Synchronous completion:** not a factor. In the broken app the feed is never subscribed to at all.
3. **Uno.WinUI build:** not a factor. The bug reproduces on this repo's Uno 7.0 stables once `Source` is bound.

The real difference is that the tests and the Playground's `SkeletonFeedPage` assign `FeedView.Source` in code,
while the app binds it from the `DataContext`.

## Root cause

`SkeletonFeedViewStyle` pointed the `InitialSkeleton` presenter's `Source` at its templated parent:

```xml
<utu:SkeletonPresenter x:Name="InitialSkeleton"
                       Source="{Binding RelativeSource={RelativeSource TemplatedParent}}" ... />
```

In every released Uno Toolkit (`main`, `release/stable/11.0`, the `11.0.1` package), `SkeletonView.OnSourceChanged`
does `(Source as FrameworkElement)?.InheritDataContextFrom(this)`: it binds the **source's** `DataContext` to its
own. Here the source is the `FeedView`, and the presenter inherits its `DataContext` from that same `FeedView`. So
the `FeedView`'s `DataContext` is bound to a value derived from itself. That cycle settles on `null` and stops the
`FeedView` from inheriting the page's view model.

With a null `DataContext`, `Source="{Binding Items}"` never resolves. The `FeedView` never subscribes and gets no
message, so `ILoadable.IsExecuting` stays at its initial `true` and the skeleton stays on top for good. Every feed
outcome looks the same because none of them reach the view. The library default style is unaffected because it
has no `SkeletonPresenter`.

Observed in the app:

```text
FeedView(DataContext=null, LOCAL) < Grid(MenuViewModel) < ... < MenuPage(MenuViewModel)
FeedView Source=null, no subscription, IsExecuting=True; InitialSkeleton Source=FeedView, IsLoading=True
```

## Fix

`SkeletonFeedViewStyle` now gives the presenter a `utu:LoadableSource` instead of the `FeedView`.
`LoadableSource` relays the `FeedView`'s `ILoadable` state and does not touch its source's `DataContext`.
`SkeletonView` binds the `LoadableSource`'s `DataContext` instead, which is harmless. The change is template-only;
no public API changes.

The Toolkit behavior is still a trap for any template that points a `SkeletonView`/`LoadingView` `Source` at an
ancestor. That is worth raising with the Toolkit, but it is not needed for this fix.

## Verification

- `Given_FeedView_Skeleton` now binds `Source="{Binding Feed}"` from an inherited `DataContext`, as a page does.
  Before the fix, four tests failed: `When_Loaded_Then_ValueShownAndSkeletonHidden`,
  `When_Refreshed_Then_LiveContentCoveredUntilLoaded`, `When_SourceChanged_Then_ValueTemplateSkeletonShownAgain`,
  and the new `When_SourceBoundFromDataContext_Then_DataContextStillInherited`. After the fix, all six pass on
  the desktop runtime-test head.
- The CoffeeShop app with the fixed library: every `FeedView` inherits `MenuViewModel`, subscribes, and reports
  `IsExecuting=False`, and `InitialSkeleton` is collapsed. The feed outcomes end in the expected state:
  returns items → `DataGroup=Some`, returns an empty list → `DataGroup=None`, throws → `ErrorGroup=Error`.
- Release build of `Uno.Extensions.Reactive.WinUI` is clean for `net10.0` and `net10.0-windows10.0.19041`
  (msbuild).

## Still stuck after an unload and reload: a second, separate cause

Retested on `8.1.0-dev.42`, which contains the fix above. A standalone desktop app works. The same app shown in a
design-time host is still stuck: the host moves the app's content into its canvas shortly after first load, which
unloads and reloads every element. Logged on one `FeedView`:

| Time | Event | `IsExecuting` | Template root |
|---|---|---|---|
| 125 ms | `Loaded` | true | A |
| 400 ms | `DataContext` set, feed delivers | becomes false | A |
| 702 ms | `Unloaded` | false | A |
| 2430 ms | `Template` changed | false | none |
| 2434 ms | `DataContext` null, then set again, twice | true | none |
| 2752 ms | `Loaded` | true, and stays true | B |

### Cause

Two defects in `View/FeedView.cs` and `View/FeedView.Subscription.cs` combine:

1. `Disable` (on `Unloaded`) and the not-ready branch of `Subscribe` dispose `_subscription` but keep the field.
   On `Loaded`, `Subscribe(feed)` sees `_subscription.Feed == feed` and returns early, so nothing subscribes again.
2. `Subscription.Dispose` does not stop the subscription. It cancels a token passed through `WithCancellation`, but
   `FeedUIHelper.GetSource` is an iterator without `[EnumeratorCancellation]` and only watches the context's
   token, and the subscription's child `SourceContext` was never disposed.

Because of 2, the outcome depends on the source:

- A state (what MVUX view models expose) keeps feeding the "disposed" subscription, so the view keeps updating and
  looks fine, but every unload leaks one live subscription. Navigating away from and back to a cached page
  (`NavigationCacheMode.Required`) works this way on `main`.
- A `Feed.Async`-style source ends when the subscription's request source is disposed. If the bound `Source` went
  null while unloaded (the inherited `DataContext` is cleared), the loading flag is set back to true and no message
  ever clears it: the skeleton stays up.

### Fix

- Clear `_subscription` wherever it is disposed without a replacement, so `Loaded` subscribes again.
- `Subscription.Dispose` disposes its child `SourceContext`, which cancels the source enumeration. A state's
  enumeration still only ends with the state's next message. Exceptions raised while disposed are expected and no
  longer logged as a failed subscription.
- A disposed subscription renders nothing more. Cancelling a `Feed.AsyncEnumerable` or `Feed.Create` source makes it
  yield an error message; rendered, it showed the error and replaced the next source's data.
- Only a different feed sets the loading flag. Subscribing again to the feed whose data is shown keeps the current
  flag; otherwise every return to a cached page would flash the loading state (the whole skeleton with
  `SkeletonFeedViewStyle`) until the first message arrived. The feed counts as shown once a non-transient message
  arrives, and is forgotten when `Source` is set to null.
- The first message of a subscription also requests the Error and Progress states. It is diffed against an empty
  message, so "no error" and "no progress" are never in its changes, while the template keeps the states of the
  previous subscription: a view unloaded during a refresh (`Indeterminate`) whose state finished meanwhile kept the
  skeleton over its live content for good. On `main` the leaked subscription cleared it while unloaded.

On return, the new subscription replays the state's current value, so changes made while the view was unloaded
still show without a subscription held in the meantime.

A `FeedView` whose `Source` is a raw feed (e.g. `Feed.Async` set from code-behind, not exposed by a generated view
model) loads it again on return: nothing outside the `FeedView` holds its value, and a feed is cold. Accepted: on
`main` such a view instead kept its old data and could no longer update or refresh. Generated view models always
expose a state (`BindableViewModelBase.Property` wraps feeds with `GetOrCreateState`), so MVUX pages are not affected.

### Verification

Runtime tests on the desktop head (`Given_FeedView`, `Given_FeedView_Skeleton`):

| Test | Before | After |
|---|---|---|
| `When_Unloaded_Then_StopsEnumeratingSource` | fails | passes |
| `When_UnloadedAndLoadedAgain_Then_SkeletonHiddenAndRefreshWorks` | fails | passes |
| `When_UnloadedAndLoadedAgain_Then_RendersNewValues` | passes (via the leak) | passes |
| `When_SourceClearedAndRestored_Then_RendersNewValues` | passes (via the leak) | passes |
| `When_CachedPageNavigatedAwayAndBack_Then_RendersValuesSetMeanwhileAndAfter` | passes (via the leak) | passes |

The last three go red with only the context disposal, so they guard the clearing of `_subscription`. The cached-page
test also asserts the loading flag never turns on when coming back; it failed until the loading-flag change.

Added after review, against `main`, the first version of this fix (737514d75) and the final one:

| Test | `main` | 737514d75 | Final |
|---|---|---|---|
| `When_SourceChangedFromCancellableStream_Then_ItsCancellationIsNotRendered` | fails (old source never stopped) | fails (error rendered, data replaced) | passes |
| `When_UnloadedWhileRefreshingAndStateLoadedMeanwhile_Then_LiveContentUncoveredOnReload` | passes (via the leak) | fails (skeleton stays) | passes |
| `When_SourceChangedFromFailedFeed_Then_ErrorCleared` | fails | fails | passes |
| `When_SourceClearedAndRestoredBeforeData_Then_StillLoading` | fails | fails | passes |

The last two were also broken on `main`: the error of a previous source stayed shown, and clearing then restoring the
same `Source` before its data arrived cleared the loading flag for good.

Manual check: the Playground's "FeedView reload (cached page)" page (`FeedViewReloadPage`, `NavigationCacheMode=Required`,
navigated with Uno.Extensions navigation). Changing the state while on another page and coming back shows the new value
at once, with no loading flag change, in both the default and the skeleton style; the feed exposed by the view model is
not loaded again; the raw `Feed.Async` is. Note for such samples: bind `FeedView.Source` to a record or list feed. For a
primitive (`int`, `string`) the generated view model exposes the bare value, which is not a feed.
