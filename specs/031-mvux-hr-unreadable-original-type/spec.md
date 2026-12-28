# 031 — MVUX hot reload throws on a type whose original type cannot be loaded

## Problem

MVUX's hot reload maps a hot-reloaded type back to the type it came from through
`HotReloadService.GetOriginalType` (#3361). On a type whose `MetadataUpdateOriginalTypeAttribute`
names a type that cannot be loaded, it throws `TypeLoadException`.

The hot-reload toolchain does produce such types: the generated builder of a XAML template that was
added during the session. Navigation hit the same throw in `FrameNavigator.OriginalType` (#3352,
fixed by #3360, in review). No MVUX caller was seen to reach such a type in the reproduction below (see
*Root cause*), so this is hardening: a new caller, or a model type in that state, would throw out
of MVUX's hot-reload handler.

### Live reproduction

Playground sample (it references MVUX), WebAssembly, Uno SDK 7.1.35, with a temporary log line at
the top of the loop in `HotReloadService.UpdateApplication` that reads `ModelAttribute` and calls
`GetOriginalType` for each type, each inside a `try`/`catch`. `HomePage.xaml` holds an
`ItemsControl` with an `ItemsPanelTemplate`. Three saves, with the app running:

1. Add a resource to a button elsewhere on the page.
2. Add `Spacing="8"` to the template's panel, and add a second `ItemsControl` with its own
   `ItemsPanelTemplate` (`Spacing="20"`).
3. Change `20` to `28`.

On the third save the delta holds `HomePage+__HomePage_<hash>#3+…_ItePanTem#4`:

- reading its `ModelAttribute` works ("not a model"), so `UpdateApplication` skips it;
- `GetOriginalType` on the same type throws `TypeLoadException: Could not load type
  …+__HomePage_<hash>+…_ItePanTem while decoding custom attribute: (null)`.

## Requirements

```gherkin
Scenario: A hot reload delta holds a type whose original type cannot be loaded
  Given an app that uses MVUX, with hot reload on
  When a delta holds a generated type whose original type cannot be loaded
  Then MVUX's hot reload does not throw

Scenario: The unreadable type comes before a model update in the same delta
  Given an app with an MVUX model
  When a delta holds a model type whose original type cannot be loaded, then a new generation of another model
  Then the new generation of the other model is still applied
  And feeds are still told about the delta
  And a warning names the model type that could not be applied, once

Scenario: Another attribute on the type cannot be loaded
  Given an app with an MVUX model
  When a delta holds a new generation of that model that also carries an unrelated attribute that cannot be loaded
  Then the new generation of the model is still applied
```

The second scenario drives the hot-reload entry point with a model type in that state. No such
model type was seen; the scenario shows that one type whose original cannot be loaded does not stop
the pass. Its warning step is not automated (see *Tests*).

## Root cause (code-verified)

1. **`GetOriginalType` builds every attribute of the type, unguarded.** It calls
   `GetCustomAttributes()`, then looks for `MetadataUpdateOriginalTypeAttribute` by name (a project
   may generate its own copy of the attribute, so matching by type is not possible here). Building
   the attribute that names a missing type throws, and so does building any other attribute with a
   `Type` argument that cannot be loaded.
2. **No caller was seen to reach such a type.**
   - `UpdateApplication` first reads `ModelAttribute`; that read builds only `ModelAttribute`, so a
     template builder is skipped as "not a model" before `GetOriginalType` runs.
   - `AsyncFeed.GetOriginalRootType`, used when a feed subscribes, by `FeedDependencyRegistry`, and
     by `AsyncFeed`'s `ApplicationUpdated` handler for every type of the delta, first walks up to the
     outermost declaring type. For a template builder that is the page, whose attributes read fine.
   - `TryHotPatch` and `BindableViewModelBase` pass model types only.

   That is what the reproduction showed, not a proof: a page or a model added during the session,
   then edited again, could be in the same state.
3. **If one did, the exception would leave MVUX's hot-reload handler.** In `UpdateApplication` it
   would also skip the rest of the delta: the later model updates, and the `ApplicationUpdated`
   event that refreshes feeds.

## Fix

**`GetOriginalType` reads only the original-type attribute, and returns `null` when the type it
names cannot be loaded.**

- It walks `GetCustomAttributesData()`, matches the attribute by full name as before, and reads its
  one constructor argument. No attribute is built, and no other attribute's arguments are decoded,
  so an unrelated attribute whose `Type` argument cannot be loaded does not matter.
- It catches `TypeLoadException`, and `FileNotFoundException`, `FileLoadException` or
  `BadImageFormatException` when the named assembly cannot be loaded — the same family as
  navigation's fix in #3360. The `try` covers the whole walk: listing the attributes loads each
  attribute's class, and a runtime may decode the arguments then rather than when they are read.
  CoreCLR decodes them when read (tested); Mono too (live run, *Verification*).
- `null` already means "no original type" to every caller: `UpdateApplication` skips the type, and
  the others fall back to the type itself (`?? type`).
- A type that failed is remembered in a `ConditionalWeakTable`, so later calls return `null` without
  reading it again. The feed paths call `GetOriginalType` once per live feed for every type of a
  delta, and once per type a feed depends on when it subscribes; without this, each call would throw
  and warn again. The table holds its keys weakly, so it never keeps a type's load context alive.
- The first failure logs a **warning** on the
  `Uno.Extensions.Reactive.Core.HotReload.HotReloadService` category: the type's full name, that it
  is treated as having no original type, and the exception's type and message, not the stack trace. No
  known producer reaches this catch, so a hit is unexpected, and in `UpdateApplication` it means a
  model update was dropped: the developer must be able to see it. The message is built only when
  warnings are on.

Rejected:

- **Catching around `GetCustomAttributes()`.** It fixes the throw but still builds every attribute:
  one unrelated attribute that cannot be loaded would hide a readable original type and drop the
  update. The third scenario covers it.
- **Logging at Debug**, as navigation does. Navigation hits its catch on every such delta, for
  types the developer cannot act on; here a hit is unexpected and may drop a model update.
- **A per-type guard in the `UpdateApplication` loop.** It would also cover a `ModelAttribute`
  whose type cannot be loaded, which nobody has seen. Not done here; see *Not covered*.
- **A helper shared with navigation's `FrameNavigator.OriginalType`.** Both packages reference
  `Uno.Extensions.Core`, so one is possible, but it would need a new public API there (or
  `InternalsVisibleTo` to both) for one `try`/`catch`, and the two sites match the attribute
  differently (by name here, by type in navigation). A third call site would justify it.
- **Remembering failed types in a dictionary.** A strong `Type` key would pin collectible load
  contexts; the `ConditionalWeakTable` does not.

## Invariants

- `GetOriginalType` never throws for a type whose original type, or its assembly, cannot be loaded.
- Such a type is never mapped to an original type, so it is never recorded as a model's new
  generation.
- The arguments of an attribute other than `MetadataUpdateOriginalTypeAttribute` are never
  decoded by `GetOriginalType`.
- A type whose original type cannot be loaded throws and warns once (twice at most if two threads
  hit it for the first time together).
- Other exceptions from `GetOriginalType` are not caught.
- `MetadataUpdateOriginalTypeAttribute` is not inherited, so reading only the type's own
  attributes finds the same attribute as before.

## Not covered

- The toolchain emitting an original type that cannot be loaded is outside this repository.
- `UpdateApplication` reads `ModelAttribute` before `GetOriginalType`. A `ModelAttribute` whose
  bindable type cannot be loaded would still throw out of the pass. Not seen.
- An unrelated attribute whose own class cannot be loaded still makes listing the attributes
  throw, so the type is treated as having no original type. Not seen.
- An `ApplicationUpdated` subscriber that throws stops the subscribers after it. Unrelated to
  this fix.

## Tests

`Given_HotReloadService` (`Uno.Extensions.Reactive.Tests`, plain .NET). Each test emits types with
Reflection.Emit, and the class resets the hot-reload service before and after each test.

- `When_OriginalTypeCannotBeLoaded_Then_GetOriginalTypeReturnsNull` — the attribute names a type
  missing from an assembly that loads. A second call also returns `null`.
- `When_OriginalTypeAssemblyCannotBeLoaded_Then_GetOriginalTypeReturnsNull` — the attribute names a
  type in an assembly that does not exist (`FileNotFoundException`).
- `When_AnotherAttributeCannotBeLoaded_Then_ModelUpdateIsTracked` — goes through
  `UpdateApplication` with a new model generation that carries an unrelated attribute whose `Type`
  argument cannot be loaded, listed before the original-type attribute (asserted) so the walk passes
  it. It must be recorded as a shadow.
- `When_UnreadableModelTypePrecedesModelUpdate_Then_ModelUpdateIsTrackedAndFeedsAreNotified` — goes
  through `UpdateApplication` with a model type whose original cannot be loaded, then a new
  generation of another model. The second must be recorded as a shadow, and `ApplicationUpdated`
  must fire with the delta.

Each first asserts that building the emitted type's attributes throws, so a runtime that resolves
the name cannot pass them for the wrong reason. The last one also asserts that reading `ModelAttribute`
works, so the type reaches `GetOriginalType`.

Not tested:

- the warning: the hot-reload service logs through a logger created once, when the class first
  loads, so a test cannot swap in a capturing provider. The live run could not show it either: the
  Playground does not route MVUX's logs to the console;
- Mono: the tests run on CoreCLR. The live run on WebAssembly (Mono) covers the unreadable
  original type, and checks that listing the attributes does not decode their arguments.

## Verification

- **Tests (CoreCLR)**: `Given_HotReloadService` and the hot-reload integration tests pass (16 passed,
  1 skipped). The four new tests fail against the unfixed `GetOriginalType` and pass with the fix.
- **Full `Uno.Extensions.Reactive.Tests` suite**: 1660 passed, 1 failed:
  `Given_FeedToListFeedAdapter.When_ClassNoComparerAndUpdate_Then_TrackItemsUsingKeyEquality`, a
  5-second timing test unrelated to hot reload. It passes on a clean checkout of this branch, alone
  and alongside the hot-reload tests, and on `main`.
- **Release build** of `Uno.Extensions.Reactive`: 0 warnings, 0 errors.
- **Live, WebAssembly (Mono)**: the Playground sample, Uno SDK 7.1.35, with the fix and the same
  temporary log line as *Live reproduction*, which also lists each type's attributes. Same three
  saves. On the third save the new template's next generation
  (`…StaPanΞ6_IteCon_ItePanΞ0_ItePanTem#3`) lists its five attributes without error, so Mono does not
  decode their arguments while listing them, and `GetOriginalType` returns none instead of
  throwing. All three edits show in the app.
- **Docs**: markdownlint and cspell clean on this spec.
