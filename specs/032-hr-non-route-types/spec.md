# 032 — Hot reload warns about app types that are not routes

## Problem

After a hot reload, the console shows
`Navigation failed: Could not resolve type for path '<Name>'` for app types that were never routes:
`App`, `AppSettings`, `NoteItem`, `MainModel`, `EmbeddedXamlSourcesProvider` (#3353). Nobody
navigated anywhere. Seen in Uno Studio Live, where the previewed app runs in its own
`AssemblyLoadContext`, but the load context plays no part: any app that uses hot reload is affected.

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

Scenario: A class is named like a registered route
  Given a registered route "Home" with nested routes and no view model
  When a hot reload updates a class "HomeModel" that is not registered
  Then the "Home" route keeps its view and its nested routes

Scenario: A route is added in code
  Given a page whose default nested route is not registered yet
  When a hot reload updates only the class that registers the routes, and adds that route
  Then the page shows its new default nested route

Scenario: The view model of the shown page is hot reloaded
  Given a page shown through a registered route, or through a route found by its name
  When a hot reload updates that page's view model
  Then the page gets a new instance of the view model
  And the user stays on the same page

Scenario: Navigation to a route that does not exist
  Given no route, view or view model matches the name "Missing"
  When the app navigates to "Missing"
  Then the warning "Could not resolve type for path 'Missing'" is still logged
```

## Root cause (code-verified)

1. After a hot reload, `NavigationRouteUpdateHandler` decides whether to walk the live regions.
   `HasRouteRegisteredType` asks the resolver about each updated type with `FindByView`, then
   `FindByViewModel`, and reads "not null" as "this type is a registered route".
2. The apps' resolvers never answer null for `FindByView`. `RouteResolverDefault` and
   `MappedRouteResolver` fall back to `InternalDefaultMapping`, which makes up a route from the type
   name. For `NoteItem` it takes `NoteItem` as the view, then searches the loaded types for a view
   model (`NoteItemModel`, `NoteItemViewModel`, `NoteItemVM`). The miss is the logged warning.
3. The first updated type always "matches", so the loop stops there. That is why the field logs show
   one name per hot reload: the first type of the delta that is not already in the route table.
4. The made-up route is **added to the route table**, and stays there until the next rebuild. When its
   path equals a registered one, it replaces it. `CollectUpdatedViewModels` reaches this through
   `FindByViewModel`: with `RouteResolverDefault`, an unregistered `HomeModel` maps to path `Home` and
   replaces the registered `Home` route with one that has no nested routes. The earlier fix for view
   types (spec 009, `a64cdcb3b`) closed one entrance to the same problem.

The unit tests of the handler did not show it because they use the plain `RouteResolver`, which has no
fallback.

## Implementation

**Asking about a delta type never creates a route.** `RouteResolver` gets internal lookups that only
read the current route table, `FindExistingByView` and `FindExistingByViewModel`.
`MappedRouteResolver` overrides the second to translate an MVUX model to its bindable view model
first, as its public lookup does. `NavigationRouteUpdateHandler` uses only these for delta types. The
public lookups, which navigation itself uses, are unchanged, and so is their warning.

**With implicit mapping on, any non-empty delta still walks the regions.** This is what happened
before, by accident: every type matched. It is now stated, through `RouteResolver.MapsTypesByName`
(`RouteResolverDefault` returns `ReturnImplicitMapping`). Skipping the walk for unregistered types
would break working cases, because the delta that matters may hold no registered type:

- a route added to the route builder: the delta lists the class that holds the builder;
- a page found by name: it is never registered;
- a navigation that failed because its view did not exist yet, waiting to be retried.

With implicit mapping off, or with the plain `RouteResolver`, the walk still needs a registered type
(studio.live#2293).

**The view-model refresh reads the table after the shown route is resolved.** A route found by name
leaves the table on each rebuild and comes back when its path is looked up.
`RefreshUpdatedActiveRoutesFromRoot` therefore resolves the region's active route first, then checks
whether a delta type maps to that route's view model.

## Invariants

- Hot reload never adds, replaces or removes a route because of a type in the delta. Only the route
  builder and real navigation change the route table.
- A delta type is looked up with `FindExisting*`, never with the public `FindBy*`.
- The warning stays a warning: when it shows, something did try to navigate.

## Rejected

- **Log the miss at Debug.** It hides the message for real navigation failures too, and the made-up
  routes stay in the table.
- **Walk the regions only for registered types, also with implicit mapping on.** See the three cases
  above.

## Not covered

- A page found by name that hot reload adds, after the by-name type index was built, is not in that
  index. Before this change it could be reached by name when it happened to be the first type of the
  delta, and only until the next hot reload. Registering the route, or navigating by view type, works.
- A name that a control asks for as a route and that does not resolve still warns (the `Files` line of
  the field logs). That is a real lookup by path, not a hot reload.

## Tests

`Given_NavigationRouteUpdateHandler` (`Uno.Extensions.Navigation.UI.Tests`), with the resolvers apps use:

- `When_DeltaHasTypesThatAreNotRoutes_Then_NothingIsWarnedAndRouteTableIsUnchanged`: red on `main`,
  with the warning of the report;
- `When_DeltaHasUnregisteredViewModelNamedLikeARoute_Then_RegisteredRouteIsKept`: red on `main`;
- `When_ImplicitMappingIsEnabled_Then_CascadeIsAllowedForUnregisteredType`,
  `When_ImplicitMappingIsEnabledAndDeltaIsEmpty_Then_CascadeIsSkipped` and
  `When_ImplicitMappingIsDisabled_Then_CascadeFollowsRegisteredTypes`: pin when the regions are walked.

`Given_ActiveRouteVmRefresh.When_ActiveRouteIsImplicitAndViewModelInDelta_Then_ViewModelRebuiltInPlace`
pins the refresh of a page found by name.
`Given_RouteResolverDefault.When_ViewModelOnlyInOtherLoadContext_Then_NotResolvedAndWarningNamesSearchedContexts`
already pins the warning for a real lookup.

The scenario of a route added in code is covered with real hot reload by
`Given_TabBar_HotReload.When_MainPageGetsTabBarPagesAndRoutesAddedViaHR_Then_FirstPageIsDefaultlySelected`:
its last delta holds only the class that gates the routes.
