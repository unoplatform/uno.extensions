# 030 — Hot reload reports an unhandled TypeLoadException from FrameNavigator

## Problem

During a XAML hot reload, the console shows `NativeDispatcher unhandled exception` with a
`TypeLoadException` thrown from `FrameNavigator.OriginalType` (#3352). The edit itself is applied.
Seen in Uno Studio Live on WebAssembly (Uno 7.1.0-dev.668), on a page with an `ItemsControl` and an
`ItemsPanelTemplate`, after a `Button.Resources` block was added to a button.

With Uno SDK 7.1.35 the same throw happens, but no error reaches the console: Uno's element-update
agent catches it, logs it at Trace and records it on the hot-reload operation, which marks that
operation failed. The re-hook still stops half-way (see *Root cause*).

### Live reproduction

Playground sample, WebAssembly, Uno SDK 7.1.35, Hot Reload on. On `HomePage.xaml`, first add an
`ItemsControl` whose `ItemsPanelTemplate` holds a `StackPanel`, before the *Code behind samples*
button, and restart the app. Then save after each step. Steps 1 and 2 only advance the generated
types; the delta of step 3 holds the unreadable one.

1. Add a `Button.Resources` block to the *Code behind samples* button.
2. Add `Spacing="8"` to that template's `StackPanel`, and add a second
   `ItemsControl` with an `ItemsPanelTemplate` (`StackPanel Spacing="20"`) before the
   *View Model samples* button.
3. Change `Spacing="20"` to `Spacing="28"`.

The delta of step 3 lists
`HomePage+__HomePage_<hash>#2+…_ItePanTem#3`, whose `MetadataUpdateOriginalTypeAttribute` names a
type that does not exist (`…+__HomePage_<hash>+…_ItePanTem`, without the generation suffix).
Reading its attributes throws `TypeLoadException: Could not load type …+__HomePage_<hash>+…_ItePanTem
while decoding custom attribute: (null)`, the same message as in the report (#3352). The
generation numbers depend on how the saves are batched: a second run, where step 2 went in as two
hot reloads, produced `…#3+…_ItePanTem#4`.

## Requirements

```gherkin
Scenario: A hot reload delta holds a type whose original type cannot be loaded
  Given a page shown in a frame region, with a mapped view model
  And hot reload replaces the page outside navigation
  When the delta holds a generated type whose original type cannot be loaded
  Then no unhandled exception is reported
  And the replacement page gets its view model refreshed

Scenario: The view model is in the same delta as an unreadable type
  Given the same page and replacement
  When the delta holds the unreadable type and a new generation of the mapped view model
  Then the view model is rebuilt for the replacement page

Scenario: A XAML-only delta holds an unreadable type
  Given the same page and replacement
  When the delta holds the unreadable type and the page type only
  Then the replacement page keeps the copied view model

Scenario: One region fails to re-hook
  Given an app with several navigation regions
  When re-hooking one region after a hot reload fails
  Then a warning names the failing region
  And the other regions are still re-hooked
```

The last scenario is a safeguard: no known input makes a region's re-hook fail once the
unreadable type is handled. Its test makes one region fail on purpose (#3362).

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
   outside this repository. In the field build (7.1.0-dev.668), Uno's own hot-reload client read
   the same attribute inside `catch (TypeLoadException)` and logged `Type load error while
   processing MetadataUpdateOriginalTypeAttribute` as a warning. That warning did not appear in
   the 7.1.35 runs.
3. **Nothing catches it on the navigation side.** The exception leaves `OriginalType`,
   `ViewModelUpdatedBy`, `RehookCurrentViewAfterHotReload`, and the recursive region walk in
   `NavigationFrameContentUpdateHandler`, and reaches Uno's element-update agent. In the field
   build that agent reported it as unhandled on the dispatcher; in 7.1.35 it reports it to the
   hot-reload operation and logs it at Trace.

The throw lands after the re-hook has adopted the new page and bumped the refresh token. On that
hot reload it also skips:

- the view-model refresh for the page (the page keeps the DataContext Uno copied over), and the
  token bump has already turned any earlier queued refresh into a no-op;
- the queued cancel of a load wait still on the old page (spec 029), which runs last;
- every region after this one in the walk, nested regions of the new page included.

MVUX `HotReloadService.UpdateApplication` is not affected by this case: it reads only
`ModelAttribute` first, so it never decodes the original-type attribute of a non-model type. Its
`GetOriginalType` also reads every attribute, but is only called on model types.

## Fix

**`OriginalType` treats a type whose original-type attribute cannot be read as its own original.**

- It reads only `MetadataUpdateOriginalTypeAttribute` (`GetCustomAttribute<T>`), not every
  attribute, so no unrelated attribute is constructed. Matching by the framework attribute's type,
  not by name, is unchanged: MVUX matches by name because a project can generate its own copy of
  the attribute, which the framework copy makes unnecessary on the target frameworks of this repo.
- A failure to resolve the type the attribute names is caught: `TypeLoadException`, and
  `FileNotFoundException`, `FileLoadException` or `BadImageFormatException` when the named
  assembly cannot be loaded. The type is returned as is.
- The catch logs at Debug: the delta type's full name, and the exception's type and message (the
  message carries the name that could not be resolved). Not a warning: such a type is a template
  builder, never the view model, so treating it as its own original loses nothing, and the app
  developer can do nothing about it. Uno 7.1.0-dev.668 warned about the same type; that warning
  did not appear in the 7.1.35 runs, where this case showed only at Debug.

**`ViewModelUpdatedBy` checks each delta type in a loop.** It returns at the first type that is
the view model type itself, before reading any attribute, then compares original types. A
type that cannot be read does not stop the loop, so a view model later in the same delta is still
detected. `OriginalType` and `ViewModelUpdatedBy` become instance methods for the navigator's
logger.

**`RehookCurrentViewAfterHotReload` decides "view model updated" before it changes any state.**
The decision moves before `_content` is replaced, so nothing after the first state change reads
attributes. Once the content is adopted, the load-wait cancel runs in a `finally`, so it is queued
even if naming the page, re-parenting it or starting the refresh fails.

**`NavigationFrameContentUpdateHandler` re-hooks each region on its own.** A failure re-hooking
one region is logged as a warning (region name, exception type and message) and the walk goes on to its children
and to the next regions. This is the same boundary rule `NavigationRouteUpdateHandler` already
applies per context: the hot-reload pipeline has no resilience to an exception thrown back from a
handler.

## Invariants

- A type whose original type cannot be read never counts as the mapped view model unless it is
  that view model type itself.
- `RehookCurrentViewAfterHotReload` reads no attribute after it changes `_content`, and always
  queues the cancel of waits on the old content once it has changed it.
- A failure in one region never stops the re-hook of another region.
- Other exceptions from `OriginalType` are not caught there; the per-region catch in the handler
  is what keeps them from reaching the dispatcher.

## Not covered

- The toolchain emitting an original type that cannot be loaded is outside this repository.
- MVUX `HotReloadService.GetOriginalType` has no guard. It is only reached for model types today
  (#3361).
- A frame region that a Visibility panel hides is not re-hooked at all: showing a child clears the
  panel's region children (`PanelVisiblityNavigator`), so only the shown region is in the walk.

## Tests

`Given_FrameContentRehook` (`Uno.Extensions.Navigation.UI.Tests`). The two unreadable-type tests
build a type with Reflection.Emit, so they are behind the same desktop-only guard as
`Given_RouteResolverDefault`:

- `When_DeltaHasUnreadableTypeAndViewModel_Then_ViewModelIsRebuilt` — goes through the hot-reload
  entry point (`NavigationFrameContentUpdateHandler.AfterVisualTreeUpdate`). The delta lists an
  emitted type whose `MetadataUpdateOriginalTypeAttribute` names a type that does not exist, then
  the page type, then an emitted new generation of the view model (linked to it by the same
  attribute). The view model is found only by reading original types past the unreadable one.
  Without the fix the handler throws the same `TypeLoadException` as in the field.
- `When_XamlOnlyDeltaHasUnreadableType_Then_CopiedViewModelIsPreserved` — the delta lists the
  unreadable type and the page type. Once the refresh has injected the navigator into the
  replacement page (it does in both branches), the copied view model is kept.

Both tests first assert that `GetCustomAttribute<MetadataUpdateOriginalTypeAttribute>()` on the
emitted type throws `TypeLoadException`, so a runtime that resolves the name cannot pass them for
the wrong reason.

The per-region catch (#3362):

- `When_RegionOneFailsToRehook_Then_RegionTwoIsStillRehooked` and
  `When_RegionTwoFailsToRehook_Then_RegionOneIsStillRehooked` — a page holds two sibling frame
  regions (`RehookTwoFramesPage`), both live in the region tree, and both get replaced content.
  The app resolves routes through `FailingRouteResolver`, a test subclass of
  `RouteResolverDefault` plugged in with `NavigationConfiguration.RouteResolver`, which throws
  for one region's route. The re-hook of that region fails at the route lookup, before it changes
  any state; the test checks
  that nothing escapes the handler, the other region is re-hooked (its navigator is injected and
  the copied view model kept), the failing one is not, and one warning holds the failing region's
  name (shared with its route here) and the injected exception. A precondition checks that
  exactly one lookup failed.
- Running once per failing region puts the failing region first in the walk in one of the runs,
  whatever order the walk uses. That run is the one that catches a walk that stops at the
  failure: with the catch moved around the whole walk, its other region is never re-hooked. (The
  other run fails too, but only because that warning has no region name.)
- No production code changes for these tests.

Not tested:

- the real hot-reload toolchain producing such a type: reproduced by hand only (*Live
  reproduction*), not by an automated test;
- Mono by an automated test: the tests run on CoreCLR (Skia desktop). Mono threw
  `TypeLoadException` in the field and in the live reproduction (WebAssembly), where the fix
  caught it; another exception type from Mono for
  a different unresolvable name would still be caught per region by the handler;
- the load-wait cancel being queued after an unreadable type (it follows from the re-hook
  completing; spec 029's tests cover the cancel itself);
- an assembly that cannot be loaded (the emitted type names a missing type in a loaded assembly);
- the children of a failing region: the region-failure tests use two sibling regions, so a catch
  that wrapped a region together with its child regions would still pass them;
- the state a failing region is left in: its navigator keeps the old content, and waits on the old
  content are not cancelled.

These classes are not in the CI runtime-test filter, which runs only `_HotReload` classes and the
Storage, Authentication and Aspire test namespaces. They run locally.

## Verification

Skia desktop runtime-tests head, Debug: both tests fail on `main` with `TypeLoadException` thrown
from `FrameNavigator.OriginalType`, and pass with the fix.

Live, with the *Live reproduction* steps: on `main`, the attribute read on the step-3 type throws
`TypeLoadException` inside the re-hook (seen through a temporary log line) and FrameNavigator logs
nothing more. With the fix, FrameNavigator logs `Cannot read the original type of hot-reload type
'…_ItePanTem#3', treating it as its own original: TypeLoadException: …` at Debug and the edits are
applied.
