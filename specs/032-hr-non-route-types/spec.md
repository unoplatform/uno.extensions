# 032 — Hot reload warns about app types that are not routes

## Problem

After a hot reload, the console shows
`Navigation failed: Could not resolve type for path '<Name>'` for app types that were never routes:
`App`, `AppSettings`, `NoteItem`, `MainModel`, `EmbeddedXamlSourcesProvider` (#3353). Nobody
navigated anywhere. Seen in Uno Studio Live, where the previewed app runs in its own
`AssemblyLoadContext`, but the load context is not the cause: any app that uses hot reload is affected.

### Live reproduction

Playground sample, WebAssembly, Hot Reload on. With the home page shown, add a property to the
`Country` record (`Models/Country.cs`) and save. `Country` is a data type, not a route.

## Requirements

```gherkin
Scenario: A type that is not a route is hot reloaded
  Given a running app with registered routes
  When a hot reload updates a class that is not a view or view model of any route
  Then no navigation warning is logged
  And the app's routes stay as registered

Scenario: A page found by its name is shown while something else is hot reloaded
  Given a page shown through a route found by its name, with no view model
  When a hot reload updates a class unrelated to the page
  Then no navigation warning is logged

Scenario: A class is named like a registered route
  Given a registered route "Product" with nested routes
  When a hot reload updates a data class "Product" that is not registered
  Then the "Product" route keeps its view and its nested routes

Scenario: A route is added in code
  Given a page whose default nested route is not registered yet
  When a hot reload updates only the class that registers the routes, and adds that route
  Then the page shows its new default nested route

Scenario: The view model of the shown page is hot reloaded
  Given a page shown through a registered route, or through a route found by its name
  When a hot reload updates that page's view model
  Then the page gets a new instance of the view model
  And the user stays on the same page

Scenario: A page that did not exist yet is added
  Given the app tried to navigate to "News", and no type matched that name
  When a hot reload adds the class "NewsPage"
  Then navigating to "News" finds it by its name

Scenario: Navigation to a route that does not exist
  Given no route, view or view model matches the name "Missing"
  When the app navigates to "Missing"
  Then the warning "Could not resolve type for path 'Missing'" is still logged
```

## Root cause (code-verified)

1. After a hot reload, `NavigationRouteUpdateHandler` decides whether to walk the live regions.
   `HasRouteRegisteredType` asks the resolver about each updated type with `FindByView`, then
   `FindByViewModel`, and reads "not null" as "this type is a registered route".
2. With implicit mapping on, which is the default, the resolvers that apps use answer "not null" for
   practically any type. `RouteResolverDefault` and `MappedRouteResolver` fall back to
   `InternalDefaultMapping`, which makes up a route from the type name. For `NoteItem` it takes
   `NoteItem` as the view, then searches the loaded types for a view model (`NoteItemModel`,
   `NoteItemViewModel`, `NoteItemVM`). The miss is the logged warning.
3. The first updated type therefore "matches", and the loop stops there. That is why the field logs show
   at most one name per hot reload: the first type of the delta that is not in the route table.
4. The made-up route is **added to the route table** until the next rebuild, and replaces a route that
   has the same path. A data class `Product` replaces the registered `Product` route with one that has no
   nested routes. With `RouteResolverDefault`, an unregistered `HomeModel` does the same to `Home`,
   through the `FindByViewModel` of `CollectUpdatedViewModels`. (`MappedRouteResolver` makes no route
   for a view model that has no mapping.) A type of another load context would be stored too. The
   earlier fix for view types (spec 009, `a64cdcb3b`) closed one entrance to this.
5. The walk over the live regions has a second source of the same warning. The rebuild drops routes
   found by name, and `CascadeNewDefaultsFromRoot` then calls the public `FindByPath` for the shown
   route. For a page without a view model, or a region name with no matching type, that search misses and
   warns after every hot reload.

The unit tests of the handler did not show it because they use the plain `RouteResolver`, which has no
fallback.

## Implementation

**The hot-reload walk only reads the route table.** `RouteResolver` gets two internal lookups,
`FindExistingByPath` and `FindExistingByViewModel`. On `RouteResolverDefault` they skip the by-name
fallback; on `MappedRouteResolver` the second also translates an MVUX model to its bindable view model.
On any other resolver they are the public lookups, so a resolver that an app derives from `RouteResolver`
behaves as before. The public lookups, used by navigation, keep the fallback and the warning.

`CascadeNewDefaultsFromRoot` loses nothing by this: it looks for a default nested route, and a route
found by name never has nested routes.

**With implicit mapping on, any non-empty delta still walks the regions.** This is what happened
before, by accident: every type matched. It is now stated in `ShouldCascadeForUpdatedTypes`, before any
type is looked up. Skipping the walk for unregistered types would break working cases, because the delta
that matters may hold no registered type:

- a route added to the route builder: the delta lists the class that holds the builder;
- a page found by name: it is never registered;
- a navigation that failed because its view did not exist yet, waiting to be retried.

So the guard of studio.live#2293 (no walk for a XAML-only edit) **works only with implicit mapping off**.
That was already the case; the comments that said otherwise are corrected.

**A rebuild keeps the routes found by name.** `RouteResolverDefault` remembers the paths that the by-name
search resolved to a view or a view model. `Rebuild` first reloads the registered routes, then resolves
those paths again, unless one of them is registered now. Resolving again, instead of keeping the old
route, picks up an edited `ViewMap` and a view model that the delta adds. A type that is still missing is
logged at Debug: nothing navigates during a rebuild. The walk, the view-model refresh and the re-hook of a
replaced page then all find the shown route in the table.

**The by-name type index learns the types of the delta.** `RouteResolverDefault` builds the index once.
Types the delta adds are now merged into it, when they belong to a load context the index covers. As when
the index is built, a type of the app's own context wins over a same-named type of the default one. No
route is created. Before, a page added by hot reload could be reached by name only while the route made up
from its delta was in the table; without the merge, this fix would remove that. The index is a
`ConcurrentDictionary`, because a navigation may read it from another thread.

## Invariants

- A type in the delta never adds, replaces or removes a route by itself. A rebuild restores only routes
  that navigation found before.
- A route rebuild and the walk after it never log "Could not resolve type" as a warning.
- A registered route always wins over a restored one.
- The index never holds a type of another app's load context.

## Rejected

- **Log the miss at Debug.** It hides the message for real navigation failures too, and the made-up
  routes stay in the table.
- **Walk the regions only for registered types, also with implicit mapping on.** See the three cases
  above. A narrower trigger (route table changed, a retry is pending, or a shown page is in the delta)
  could make the studio.live#2293 guard work by default. It changes when regions are walked, so it does
  not belong in this fix.
- **Restore the shown route only when the name of an updated view model matches its path.** It misses a
  `ViewMap` whose view model is not named after the page, and a path that keeps the view suffix.
- **Rebuild the type index after each hot reload.** It scans every loaded assembly again, on the UI
  thread.

## Not covered

- A region name that a control asks for during navigation, and that does not resolve, still warns. The
  `Files` line of the field logs appears five seconds after the app starts, before any hot reload.
- A resolver that an app derives from `RouteResolverDefault` and that overrides the protected
  `InternalFindBy*` methods is not asked through them during a hot reload. Its `InternalDefaultMapping`
  still is.

## Tests

In `Uno.Extensions.Navigation.UI.Tests`, with the resolvers apps use. Red on `main`:

- `Given_NavigationRouteUpdateHandler`
  - `When_DeltaHasTypesThatAreNotRoutes_Then_NothingIsWarnedAndRouteTableIsUnchanged`: fails with the
    warning of the report;
  - `When_DeltaHasUnregisteredViewModelNamedLikeARoute_Then_RegisteredRouteIsKept`;
  - `When_DeltaHasClassWithTheNameOfARoute_Then_RegisteredRouteIsKept`.
- `Given_ActiveRouteVmRefresh.When_ActiveRouteIsImplicitWithoutViewModel_Then_UnrelatedDeltaWarnsNothing`:
  runs the real walk over a live page.
- `Given_RouteResolverDefault.When_HotReloadAddsTypeAfterIndexIsBuilt_Then_ResolvedByName`.

Green before and after, to keep what works:

- the three `ImplicitMapping` tests of `Given_NavigationRouteUpdateHandler`: when the regions are walked;
- `Given_ActiveRouteVmRefresh.When_ActiveRouteIsImplicitAndViewModelInDelta_Then_ViewModelRebuiltInPlace`
  (path with and without the view suffix) and
  `When_ActiveRouteComesFromViewMapAndViewModelInDelta_Then_ViewModelRebuiltInPlace`;
- `Given_RouteResolverDefault.When_HotReloadAddsTypeInOtherLoadContext_Then_NotResolved`;
- `Given_RouteResolverDefault.When_ViewModelOnlyInOtherLoadContext_Then_NotResolvedAndWarningNamesSearchedContexts`:
  the warning for a real lookup;
- `Given_TabBar_HotReload.When_MainPageGetsTabBarPagesAndRoutesAddedViaHR_Then_FirstPageIsDefaultlySelected`:
  a route added in code, with real hot reload. Its last delta holds only the class that gates the routes.

`Uno.Extensions.Navigation.Tests`:
`Given_RouteTypeIndex.When_TypeIsAddedToOwnLoadContext_Then_ItWinsOverIndexedDefaultType`.

The report itself is checked by hand (*Live reproduction*). The tests above call the same entry point as
the runtime, `NavigationRouteUpdateHandler.UpdateApplication`, or the two decisions it makes.
