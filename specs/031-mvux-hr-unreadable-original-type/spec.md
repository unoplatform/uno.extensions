# 031 — MVUX hot reload throws on a type whose original type cannot be loaded

## Problem

MVUX's hot reload maps a hot-reloaded type back to its original type through
`HotReloadService.GetOriginalType` (#3361). On a type whose `MetadataUpdateOriginalTypeAttribute`
names a type that cannot be loaded, it throws `TypeLoadException`.

The hot-reload toolchain does produce such types: XAML template builders added during a session
(spec 030, *Live reproduction*). Navigation hit the same throw in `FrameNavigator.OriginalType`
(#3352, fixed by #3360). No MVUX caller reaches such a type today (see *Root cause*), so this is
hardening: a new caller, or a model type in that state, would throw out of MVUX's hot-reload
handler.

### Live reproduction

Playground sample (it references MVUX), WebAssembly, Uno SDK 7.1.35, with a temporary log line at
the top of the loop in `HotReloadService.UpdateApplication` that reads `ModelAttribute` and calls
`GetOriginalType` for each type, each inside a `try`/`catch`. Run the three saves of spec 030's
*Live reproduction*. On the third save the delta holds `HomePage+__HomePage_<hash>#3+…_ItePanTem#4`:

- reading its `ModelAttribute` works ("not a model"), so `UpdateApplication` skips it;
- `GetOriginalType` on the same type throws `TypeLoadException: Could not load type
  …+__HomePage_<hash>+…_ItePanTem while decoding custom attribute: (null)`.

## Requirements

```gherkin
Scenario: A hot reload delta holds a type whose original type cannot be loaded
  Given an app that uses MVUX, with hot reload on
  When a delta holds a generated type whose original type cannot be loaded
  Then MVUX's hot reload does not throw
  And it treats that type as having no original type

Scenario: The unreadable type comes before a model update in the same delta
  Given an app with an MVUX model
  When a delta holds a model type whose original type cannot be loaded, then a new generation of another model
  Then the new generation of the other model is still recorded for hot patching
```

The second scenario drives the hot-reload entry point with a model type in that state. No such
model type is known to occur; the scenario shows that one unreadable type cannot stop the pass.

## Root cause (code-verified)

1. **`GetOriginalType` reads every attribute, unguarded.** It calls `GetCustomAttributes()` and
   matches `MetadataUpdateOriginalTypeAttribute` by name (a project may generate its own copy of the
   attribute, so matching by type is not possible here). Decoding the attribute that names a missing
   type throws.
2. **No caller reaches such a type today.**
   - `UpdateApplication` first reads `ModelAttribute`; that read does not decode the other
     attributes, so a template builder is skipped as "not a model" before `GetOriginalType` runs.
   - `AsyncFeed.GetOriginalRootType` and `FeedDependencyRegistry` first walk up to the outermost
     declaring type. For a template builder that is the page, whose attributes read fine.
   - `TryHotPatch` and `BindableViewModelBase` pass model types only.
3. **If one did, the exception would leave MVUX's hot-reload handler.** In `UpdateApplication` it
   would also skip the rest of the delta: the later model updates and the `ApplicationUpdated`
   event that refreshes feeds.

## Fix

**`GetOriginalType` returns `null` for a type whose original type cannot be read.**

- Same catch family as navigation (spec 030): `TypeLoadException`, and `FileNotFoundException`,
  `FileLoadException` or `BadImageFormatException` when the named assembly cannot be loaded.
- `null` already means "no original type" to every caller: `UpdateApplication` skips the type, and
  the others fall back to the type itself (`?? type`).
- The catch logs at Debug: the type's full name, and the exception's type and message. Not a
  warning, for the reason spec 030 gives: such a type is a generated template builder, never a
  model, and the app developer can do nothing about it.
- Matching by name is unchanged.

A helper shared with navigation's `FrameNavigator.OriginalType` was considered and not done: the two
live in assemblies that do not reference each other, and they match the attribute differently (by
name here, by type in navigation).

## Invariants

- `GetOriginalType` never throws for a type whose original type cannot be loaded.
- Such a type is never mapped to an original type, so it is never recorded as a model's new
  generation.
- Other exceptions from `GetOriginalType` are not caught.

## Not covered

- The toolchain emitting an original type that cannot be loaded is outside this repository.

## Tests

`Given_HotReloadService` (`Uno.Extensions.Reactive.Tests`, plain .NET):

- `When_OriginalTypeCannotBeLoaded_Then_GetOriginalTypeReturnsNull` — a type emitted with
  Reflection.Emit carries a `MetadataUpdateOriginalTypeAttribute` that names a type that does not
  exist. `GetOriginalType` returns `null` instead of throwing.
- `When_UnreadableModelTypePrecedesModelUpdate_Then_ModelUpdateIsTracked` — goes through
  `UpdateApplication`. The delta lists an emitted model type with that attribute, then an emitted
  new generation of another model. The second one must be recorded as a shadow.

Both first assert that reading the emitted type's attributes throws `TypeLoadException`, so a
runtime that resolves the name cannot pass them for the wrong reason. The second also asserts that
reading `ModelAttribute` on the unreadable type works, so the type reaches `GetOriginalType`.

Not tested:

- the Debug log: the hot-reload service logs through a static logger;
- Mono: the tests run on CoreCLR; the live reproduction ran on WebAssembly (Mono);
- an assembly that cannot be loaded (the emitted type names a missing type in a loaded assembly).

## Verification

Filled in as the work is verified.
