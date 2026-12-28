# 030 — Hot reload reports an unhandled TypeLoadException from FrameNavigator

## Problem

During a XAML hot reload, the console shows `NativeDispatcher unhandled exception` with a
`TypeLoadException` thrown from `FrameNavigator.OriginalType` (#3352). The edit itself is applied.
Seen in Uno Studio Live on WebAssembly, on a page with an `ItemsControl` and an
`ItemsPanelTemplate`, after a `Button.Resources` block was added to a button.

## Root cause (code-verified)

1. **The re-hook decides whether the view model changed by reading attributes.** When hot reload
   replaces a frame's page outside navigation, `RehookCurrentViewAfterHotReload` (#3130) calls
   `ViewModelUpdatedBy`, which maps every type of the delta to its original type through
   `OriginalType`. That method reads **all** custom attributes of each type
   (`GetCustomAttributes(inherit: false)`) to find `MetadataUpdateOriginalTypeAttribute`.
2. **Some delta types cannot have their attributes read.** A XAML delta includes generated nested
   types (template builders). In the reported case one of them carries a
   `MetadataUpdateOriginalTypeAttribute` that names an original type the runtime cannot resolve,
   so decoding the attribute throws `TypeLoadException`. Why the toolchain emits that type is
   outside this repository. Uno's own hot-reload client reads the same attribute on the same types
   inside `catch (TypeLoadException)`, logs `Type load error while processing
   MetadataUpdateOriginalTypeAttribute` as a warning, and carries on.
3. **Nothing catches it on the navigation side.** The exception leaves `OriginalType`,
   `ViewModelUpdatedBy`, `RehookCurrentViewAfterHotReload`, and the recursive region walk in
   `NavigationFrameContentUpdateHandler`, and reaches Uno's element-update agent, which reports
   it as unhandled.

The throw lands after the re-hook has adopted the new page. On that hot reload it also skips:

- the view-model refresh for the page (the page keeps the DataContext Uno copied over);
- the queued cancel of a load wait still on the old page (spec 029), which runs last;
- every region after this one in the walk, nested regions of the new page included.

MVUX `HotReloadService.UpdateApplication` is not affected: it reads only `ModelAttribute` first,
so it never decodes the original-type attribute of a non-model type.

## Fix

`OriginalType` treats a type whose original-type attribute cannot be read as its own original.

- It reads only `MetadataUpdateOriginalTypeAttribute` (`GetCustomAttribute<T>`), not every
  attribute, so no unrelated attribute is constructed.
- A `TypeLoadException` while reading it is caught. The type is returned as is and the exception
  is logged at Debug with the type's name. Uno's client already warns about the same type in the
  same cycle; a second warning would repeat it.
- `ViewModelUpdatedBy` keeps checking the remaining delta types, so a view model that is in the
  same delta is still detected.

`OriginalType` and `ViewModelUpdatedBy` become instance methods so they can use the navigator's
logger.

## Invariants

- A type whose original type cannot be read never counts as the mapped view model unless it is
  that view model type itself (identity is still compared).
- The re-hook runs to the end on such a delta: the view-model refresh is started, the load-wait
  cancel is queued, and the walk continues to the next region.
- Exceptions other than `TypeLoadException` are not caught here; their behaviour is unchanged.

## Requirements

```gherkin
Scenario: A hot reload delta holds a type whose original type cannot be loaded
  Given a page shown in a frame region, with a mapped view model
  And hot reload replaces the page outside navigation
  When the delta holds a generated type whose original type cannot be loaded
  Then no unhandled exception is reported
  And the replacement page is re-hooked as the region's view

Scenario: The view model is in the same delta as an unreadable type
  Given the same page and replacement
  When the delta holds the unreadable type and the mapped view model type
  Then the view model is rebuilt for the replacement page

Scenario: A XAML-only delta holds an unreadable type
  Given the same page and replacement
  When the delta holds the unreadable type and the page type only
  Then the replacement page keeps the copied view model
```

## Not covered

- An exception other than `TypeLoadException` while reading the attribute (for example a missing
  assembly) still stops the re-hook, as before.
- The region walk in `NavigationFrameContentUpdateHandler` still stops at the first navigator that
  throws for any other reason. Making the walk resilient per region is a separate change.
- The toolchain emitting an original type that cannot be loaded is outside this repository.

## Tests

`Given_FrameContentRehook` (`Uno.Extensions.Navigation.UI.Tests`), Skia desktop only (they build a
type with Reflection.Emit, as `Given_RouteResolverDefault` does):

- `When_DeltaHasUnreadableTypeAndViewModel_Then_ViewModelIsRebuilt` — the delta lists an emitted
  type whose `MetadataUpdateOriginalTypeAttribute` names a type that does not exist, before the
  view-model type. Reading its attributes throws the same `TypeLoadException` as in the field.
  Without the fix the re-hook throws.
- `When_XamlOnlyDeltaHasUnreadableType_Then_CopiedViewModelIsPreserved` — the delta lists the
  unreadable type and the page type. The copied view model is kept.

Both tests first assert that reading the emitted type's attributes throws `TypeLoadException`, so
a runtime that resolves the name cannot pass them for the wrong reason.

Not tested: the real hot-reload toolchain producing such a type. It was not reproduced live with
Uno SDK 7.1.35 (Playground, desktop and WebAssembly).
