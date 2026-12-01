# SkeletonFeedViewStyle stays on the skeleton when applied through an implicit style

Status: fixed. The style was never the trigger: any `FeedView` whose `Source` is bound from the `DataContext` was
broken by `SkeletonFeedViewStyle`. Root cause and fix below; regression guarded by `Given_FeedView_Skeleton`.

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
