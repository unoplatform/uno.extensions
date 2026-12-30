# SelectorNavigator — `Show()` Returns Null By Design, Must Not Be Treated As A Failed View Resolution

**Status:** In progress
**Affects:** `Uno.Extensions.Navigation.UI`, `Uno.Extensions.Navigation.Toolkit.UI`
**Follows:** [003-hot-reload-navigation-route-resolver](../003-hot-reload-navigation-route-resolver/spec.md)

Symptom: "[Navigation] Menu pages silently fail to resolve after Hot Reload — Show() returned null with no exception thrown".

## Problem

An app generated with a bottom-`TabBar` shell (or a sidebar `NavigationView`
shell) renders its default tab, but after Hot Reload deltas are applied the menu items
stop navigating: clicking any tab logs

```text
warn: Uno.Extensions.Navigation.Toolkit.Navigators.TabBarNavigator[0]
      ExecuteRequestAsync - Navigation to 'Reading' failed: Show() returned null.
      No matching view was found or created. ...
```

(`NavigationViewNavigator` on the sidebar variant) with no exception. The app sits on
whichever page it was already showing. The exported app — launched as a normal Uno app
with no hot-reload hosting — navigates correctly, so the warning is specific to the
hot-reload path.

## Root cause — the selector's intentional `null` is misclassified as a missing view

`TabBarNavigator` and `NavigationViewNavigator` both derive from
`SelectorNavigator<TControl>`. `SelectorNavigator.Show()` **always returns `null` by
design**:

```csharp
// SelectorNavigator.Show()
if (item != null && SelectedItem != item)
{
    SelectedItem = item;
}
// Don't return path, as we need for path to be passed down to children
return default;
```

It selects the matching `TabBarItem` / `NavigationViewItem` and returns `null` so the
route flows on to the **sibling** content region (the `Region.Navigator="Visibility"`
panel) that actually renders the page. `RegionCanNavigate` has already verified the item
exists before `Show()` is ever called, so a `null` result here is a *successful
delegation*, not a failed view resolution.

`ControlNavigator<TControl>.ExecuteRequestAsync` treats a `null` `Show()` result as a
failure unless one specific success case applies (spec 003, Fix 4):

```csharp
if (mapping?.RenderView is { } renderView && renderView.IsSubclassOf(typeof(Page))
    && CurrentView is FrameView fv) { ... return Route.Empty; }   // FrameView wrapper only
```

For a selector, `CurrentView` is the selected `TabBarItem` / `NavigationViewItem` — **never
a `FrameView`** — so this branch never matches. Every selector navigation therefore falls
through to the failure path, which:

1. logs the misleading `"Show() returned null. No matching view was found or created."`
   warning (the smoking-gun line), and
2. calls `RememberPendingFailedRequest(request)`.

Step 2 is the damaging part. Spec 003's hot-reload self-heal (`Fix 3`) walks the live
region tree on **every** hot-reload delta and re-issues every `ControlNavigator` with a
pending failed request (`RetryPendingFailedRequestsFromRoot`). Because a selector records a
phantom pending request on *every* tab switch, each subsequent HR delta re-issues a stale
selector navigation. During a burst of deltas the retry walk repeatedly re-navigates the
selector, thrashing the active tab — "navigation silently breaks after every Hot
Reload pass."

Spec 003 explicitly anticipated this collision for the `ContentControlNavigator` /
`PanelVisiblityNavigator` `FrameView` case ("the wrapper navigator would record a pending
retry for a route that is actually being handled by the inner `FrameNavigator`") and added
Fix 4 — but only for the `FrameView` shape. The identical collision on the
`SelectorNavigator` was not covered.

## Design

A navigator whose `Show()` legitimately returns `null` because the navigation is owned by
another region must advertise that, so `ExecuteRequestAsync` does not record a phantom
pending hot-reload retry or log a spurious warning.

### Fix — `ControlNavigator.IsNullShowResultExpected`

Add a virtual hook on the `ControlNavigator` base, defaulting to `false`:

```csharp
/// <summary>
/// When <c>true</c>, a <c>null</c> result from <c>Show()</c> is a successful
/// delegation rather than a failed view resolution ...
/// </summary>
protected virtual bool IsNullShowResultExpected => false;
```

`SelectorNavigator<TControl>` overrides it to `true`: it has already verified (in
`RegionCanNavigate`) that the requested item exists, selects it in `Show()`, and delegates
page rendering to the sibling content region.

`ControlNavigator<TControl>.ExecuteRequestAsync`, in the `executedPath is null` block,
after the existing `FrameView` branch, treats the expected-null case as success:

```csharp
if (IsNullShowResultExpected)
{
    // SelectorNavigator (TabBar / NavigationView) selected the item and delegates
    // the page to the sibling content region. Successful delegation, not a missing
    // view: clear any stale pending slot and do NOT record an HR retry.
    ClearPendingFailedRequest();
    return Route.Empty;
}
```

The route flow is unchanged — the failure path already returned `Route.Empty`, so `Trim`
still keeps the request route intact for the sibling/child regions. The *only* behavioral
differences are: (a) no false warning, and (b) `ClearPendingFailedRequest()` instead of
`RememberPendingFailedRequest()`, so the selector never enters the HR retry set.

### Why not change `SelectorNavigator.Show()` to return a non-null path?

`Show()` returns `null` deliberately so the route is passed down to children
(`// Don't return path, as we need for path to be passed down to children`). Returning the
path would make `CoreNavigateAsync` `Trim` it off the request and starve the sibling
content region. The fix keeps the existing return contract and only corrects the
*classification* of that `null` in the caller.

## Verification

### Framework regression test (red → green)

`Given_TabBar_HotReload.When_TabNavigated_Then_NoPendingFailedRequestRecorded`:

1. Boot the two-tab TabBar app (empty `Region.Navigator="Visibility"` content grid +
   `TabBarItem`s with `Region.Name`, page-typed routes — the exact scaffolded shape).
2. Navigate to `TabTwo`; wait for its content VM (confirms navigation succeeded).
3. Assert the `TabBarNavigator`'s `HasPendingFailedRequest` is `false`.

Without the fix the selector records a phantom pending request on the successful
navigation and the assertion fails (red). With the fix it passes (green). The existing
TabBar HR tests continue to pass because the route flow is unchanged.

### Product-level reproduction

A product-level runtime test scaffolds the **real** shell shape (empty Visibility region +
separate page *types* created on demand, as a generated TabBar shell emits) instead of
pre-instantiated named child panels, so it exercises the on-demand `FrameView` + selector
path that the production scaffolding actually produces.

## Forwarding stage: a selector without child regions (#3351)

The fix above corrects how the `null` is read while the request is **executed**. The same
delegation was misread one step later, when the request is **forwarded**.

### Problem

Every tab switch logs, although the page is shown:

```text
warn: Uno.Extensions.Navigation.Toolkit.Navigators.TabBarNavigator[0]
      CoreNavigateAsync - Region '' has no children to forward request to (route: 'Projects', view loaded: True)
```

After `Show()`, `ControlNavigator.CoreNavigateAsync` hands the untrimmed route to
`Navigator.CoreNavigateAsync`, which forwards it to the region's children. A `TabBar` never has
any: the page is shown by a sibling region, which received its own copy of the request from the
composite parent. The empty child set is therefore normal, not a misconfiguration.

### Expected behavior

A tab is clicked, or requested through the selector's own navigator:

| Shell | The selector logs |
| --- | --- |
| Selector beside a content region that shows the tab | Debug |
| Selector beside a `NavigationView` that hosts the content region | Debug |
| Selector with no other region beside it | Warning |
| Selector beside other selectors only, none of which hosts a content region | Warning |
| Selector beside a content region whose name does not match the route, directly or in a composite region | Warning |
| Selector beside a content region, but another region under the same parent rejects the route | Warning |

In the last row the composite parent rejects the route because one of its children does. The
selector then handles the request alone and the content region never receives it: the tab is
selected and the old page stays. The warning is the only one logged for that mistake.

The Debug line is `Region '<name>' has no children - a sibling region is expected to show route
'<Route.Base>' (request stays parked)`. It carries `Route.Base` only, never the full route, whose data can hold tokens. It
replaces the Information line `Parking navigation '<route>' ... will resume when a child region
attaches`, which is just as misleading for a selector that has no children to wait for.

### Fix: `Navigator.IsHandedToSiblingRegionAsync`

The no-children branch of `Navigator.CoreNavigateAsync` asks this private method which level to
log at. It is a heuristic, because the selector cannot see where the parent sent the request. All
of these must hold, cheapest first:

1. **The navigator delegates its view**: `IsNullShowResultExpected` is `true`.
2. **A sibling receives the route and shows content.** It receives it when it is unnamed, or its
   name matches the route or the parent's current route: the filter `ForwardToChildrenAsync` uses,
   shared as `RegionExtensions.ReceivesForwardedRoute`. It shows content when it has a view of
   its own. A selector or a composite region has none: one of its children must receive the route
   and show content.
3. **The parent accepts the route** (`ParentCanNavigate`). `RedirectNavigateAsync` asks the same
   question to choose between sending the request to the parent and handling it in the selector.

### Invariants

- **Park first, then ask.** The request is parked in the same dispatcher turn as the
  `Region.Children.Count == 0` check, before anything is awaited. A `NavigationView` can be
  childless for a moment while its content is re-grafted (spec 006). If a child attached while the
  question was pending and the request was not parked yet, nothing would resume it.
- **The question never fails a navigation.** It only picks a log level. An exception is logged at
  Debug, by type only, and the warning is kept. The `catch` is inside the dispatched delegate:
  without threading (WebAssembly) every delegate is queued, and `DispatcherQueueExtensions`
  rethrows its exception on the dispatcher, out of reach of a `catch` around the call.
- **Only logging changes.** Routing, waiting for children and parking stay as they are.
- The question is asked only when Warning is enabled. It costs two or three dispatcher hops per tab
  switch on WebAssembly, in the selector's own task, so the page is not held back. It repeats the
  `CanNavigate` calls the redirect already made.

### Rejected

- **Never warn for a selector.** Hides the misconfigured shells above, which log no other warning.
- **Stop at "a sibling exists".** Two selectors with no content region would silence each other.
- **Skip the forwarding stage for selectors.** A `NavigationView` that hosts its content region
  depends on it.
- **Let the parent tell the selector.** It needs per-hop state on the public `NavigationRequest`,
  cleared on every redirect and kept out of parked requests. Too much for a log level.

### Known limits

The warning can still appear although the page is shown when:

- a request comes from above (for example `Main/TabTwo`) and either the selector has no item for it
  or another sibling rejects it. That is one line out of 154 in the audit behind #3351;
- the parent is neither a composite region, a visibility panel nor a selector (for example a
  `Frame`), or the request asks for a result, so `ParentCanNavigate` answers `false`;
- the sibling `NavigationView` or composite region has not attached its content region yet, at
  startup or during hot reload;
- the selector is wrapped in a composite region of its own, so the content region is not a sibling.

It is missing when `DependsOn` sends a request to the selector alone although the parent accepts it.

### Verification

`Given_SelectorWithoutChildRegions` has at least one test per row of the table. The first two fail without
the fix. The others pass before and after, and guard the warning. One more test resumes the parked
request while the question is pending, and fails if the request is parked after it. The exception
path has no test.

## How to apply

When a navigator returns `null` from `Show()` as a *contract* (it delegated the view to
another region) rather than as a *failure* (it could not resolve the view), the caller's
"null == failure" branch must distinguish the two. Conflating them poisons any retry/queue
keyed off the failure signal — here, spec 003's hot-reload retry walk re-issued a phantom
selector navigation on every delta. The `FrameView` wrapper and the `SelectorNavigator` are
two shapes of the same "intentionally null" contract; a third shape should reuse
`IsNullShowResultExpected`.

That one property covers both stages: execution (no failed-view warning, no hot-reload retry) and
forwarding (no missing-children warning while a sibling shows the view).
