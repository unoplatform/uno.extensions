# 027 - Aspire support for Uno apps

**Status: lots 1 to 4 and 6 in progress (code done; open items listed below), lot 7 in progress (see
`progress.md`), lot 5 not started. Lot 8 physical-device contract specified below; explicit-ID and name-only dashboard GET/POST, logs, traces and launcher stop exercised; a zero-argument hardware run and paired Wi-Fi deployment remain open.**

The design is extracted from a working sample: an Uno app on desktop, WebAssembly and Android, an
ASP.NET Core API and a PostgreSQL container under one AppHost. The sample is local and not in the
repository: it is where each head was run by hand, and the tests under *Tests* guard the
behavior in the repository. Anything not run on it is marked *unproven*.

Still open: running the published WebAssembly app, an AOT publish, and stopping a head on macOS
and Linux.

## Problem

An Uno app with a backend has no supported way to run the whole solution locally in one step.
Aspire does this for .NET, and three things stop an Uno app from taking part:

1. **The AppHost cannot add the app.** `AddProject` rejects a multi-target project ("Your project
   targets multiple frameworks"), so each head has to be an `AddExecutable` running
   `dotnet run -f <tfm>`.
2. **The app cannot use the service defaults.** The `aspire-servicedefaults` template depends on
   the ASP.NET Core shared framework, which an Uno head cannot reference. Without it the app has no
   service discovery, no resilience and no telemetry in the dashboard.
3. **The injected environment does not reach every head.** Aspire passes addresses as environment
   variables on the process it starts. A browser has no process environment, and an Android app
   does not inherit the one `dotnet run` had.

## Decision

Two packages:

| Package | Referenced by | Does |
|---|---|---|
| `Uno.Extensions.Aspire` | the Uno app | Service discovery, resilience and OpenTelemetry on the Uno.Extensions host; the build logic that reads a baked environment |
| `Uno.Extensions.Aspire.Hosting` | the AppHost | Registers the app's heads as Aspire resources and delivers their environment |

- The client package works with the `AddExecutable` workaround, so it ships first. The AppHost
  package needs it in the app for the heads whose environment is baked.
- The client half is a **package, not a project template** as Aspire's own service defaults are:
  an `UnoFeatures` entry needs a package, and the Kiota coordination below needs library code.
  Uno.Sdk's `Aspire` feature adds it, at the version of the other `Uno.Extensions` packages; with an
  SDK that predates the feature, the app references the package.
- The whole `Uno.Extensions.Aspire.Hosting` surface is marked `[Experimental]`. It stays so after
  the Android lot, until stopping a head is verified on macOS and Linux and telemetry through the
  dev server is verified on Android: the Android head also depends on a target of .NET for Android that is not
  public (see *Android emulator*).
- Its dependency on `Aspire.Hosting` is 13.6.5 or later, with no upper bound. Earlier versions carry
  a security advisory, and a range would refuse each new major on release, as 17 followed 13. The
  package builds against 13.6.5, and its tests have run on 13.6.5 and 17; CI runs them on 17.

## Client package: `Uno.Extensions.Aspire`

`net10.0`, no UI dependency, so every head references the same assembly. `IsAotCompatible` is set
and the package builds with no trim or AOT warning and no suppression.

```csharp
this.CreateBuilder(args)
    .Configure(host => host
        .UseConfiguration(configure: config => config.EmbeddedSource<App>())
        .UseAspire()
        .UseHttp((context, services) => services.AddKiotaClient<TasksApiClient>(context, name: "TasksApi")));
```

`UseAspire()` is an `IHostBuilder` extension in namespace `Uno.Extensions`, the app's counterpart of
the `AddServiceDefaults()` call in an Aspire service. It is named after its package, as every
Uno.Extensions host entry point is (`UseHttp`, `UseNavigation`, ...): it does more than Aspire's
service defaults, and an app that does not call it gets none of it. `Use*` and not `Add*`, because
it extends `IHostBuilder`; `Add*` is Aspire's convention on `IHostApplicationBuilder`. An optional
`configure` takes `AspireOptions`: Aspire's own
service defaults are a project the app edits, which a package cannot be, so the options turn the
resilience handler or the telemetry off, and change the resilience handler after unsafe methods
are excluded from retries. Every call changes the same options, in call order, and the parts are
added when the host is built: a library can call `UseAspire()` and the app change a choice
afterwards. `ConfigureResilience` is a delegate like any other property: assigning it replaces an
earlier caller's, and `+=` adds to it.

### Service discovery

`AddServiceDiscovery()` on the container and on every `HttpClient`
(`ConfigureHttpClientDefaults`). An endpoint section keeps a logical address:

```json
{ "TasksApi": { "Url": "https+http://api" } }
```

`AddClientWithEndpoint` sets it as `BaseAddress` unchanged, and the resolver replaces the host per
request from `services:api:http:0`, which Aspire injects as `services__api__http__0`.

**Injected addresses win.** The Uno host adds environment variables first and the app's embedded
`appsettings*.json` after, and the later source wins. So `UseAspire` adds one more source
holding the `services__*` environment variables only, after every other source. It registers that
source from a host configuration step, which runs before the app configuration steps are walked,
so the source lands last whatever the order of `UseAspire` and `UseConfiguration`.

- For a service Aspire passes addresses for, those are its only addresses: the source hides that
  service's section in every source before it, settings files and command-line arguments
  included. Other services and other keys keep the usual precedence. A variable with no service
  name or no address is ignored.
- A `services` section in a settings file is a fallback: it is used when nothing is injected, as
  when the app runs without the AppHost.
- So a settings file naming `services:api:https:0` while Aspire passes only `services:api:http:0`,
  as on Android, leaves `https+http` with the `http` address Aspire passed.
- A literal `Url` in a settings file is still used as is, since the resolver never sees it. Apps
  that run under Aspire keep the logical form in every settings file.
- Names are compared ignoring case: an Android app receives them in upper case.

### Resilience

`AddStandardResilienceHandler` on every `HttpClient`, with retries disabled for unsafe methods
(`Retry.DisableForUnsafeHttpMethods()`): a retried `POST` after a timed-out insert creates a
duplicate.

- **Defaults apply to every client from the factory**, including third-party and authentication
  clients: 10 s per attempt, 30 s in total, 3 retries, a circuit breaker. A long upload, a
  download or a streamed response exceeds them.
- **Per-client opt-out** is the standard `RemoveAllResilienceHandlers()`, passed through the
  `configure` callback of `AddClient` / `AddKiotaClient`. It is still marked experimental
  (`EXTEXP0001`), so the app suppresses that diagnostic where it calls it. The how-to shows it.
- **Handler order.** The resilience and discovery handlers sit outside the handlers Uno.Extensions
  resolves from the container (authentication, diagnostics), so those run once per attempt.

**One retry layer with Kiota.** `AddKiotaClient` attaches Kiota's default handlers, including its
own `RetryHandler`, which runs inside the resilience handler. Measured with both layers on: a
failing `POST` is sent four times, because Kiota retries unsafe methods and the rule above only
governs the outer layer. `RetryHandler` falls back to a `RetryHandlerOption` from the container,
so:

- `UseAspire` sets a key in the host builder's `Properties` when it is called with the
  resilience handler on. With it off, Kiota keeps its own retries.
- The key means "`UseAspire` added the resilience handler", not "a resilience handler is
  present": an app that adds its own standard resilience handler still stacks Kiota's retries.
- The key is read across separately versioned packages. It is a constant, so its value is compiled
  into `Uno.Extensions.Http.Kiota` and no internal method is called across the two. An older Kiota
  package ignores it, so the packages are used at the same version.
- `AddKiotaClient` reads the key from the `Properties` of the `HostBuilderContext` it already
  receives. When set, it registers a no-retry `RetryHandlerOption` with `TryAddSingleton`.

Consequences:

- An app that never calls `UseAspire` gets no change: no option is registered.
- The key is written when `UseAspire` is called and read when the container is built, so
  the order of `UseAspire` and `UseHttp` does not matter.
- An app that registers its own `RetryHandlerOption` keeps it.
- A `RetryHandlerOption` passed on a single request still wins inside Kiota and brings the second
  layer back for that request.
- A Kiota client that removes the resilience handler has no retries unless the app registers an
  option for it.

No new public type is added to `Uno.Extensions.Http` or `Uno.Extensions.Http.Kiota`.

### Telemetry

OpenTelemetry is registered **only** when `OTEL_EXPORTER_OTLP_ENDPOINT` is present in
configuration, the same gate as the server template, **and** the host environment is Development.
An app started without Aspire registers no exporter, no instrumentation and no hosted service.

- **A released app exports nothing by default.** The endpoint can appear in an app's configuration
  on someone else's machine, as an environment variable. `ExportTelemetryInAllEnvironments` opts a
  released app in.
- The AppHost sets `DOTNET_ENVIRONMENT=Development` on every head, as Aspire does for its projects,
  and Uno's default host reads it. An app that sets its own environment keeps it.

When the gate is open: logs (formatted message and scopes), metrics (HttpClient and runtime) and
traces (HttpClient). The service name comes from the `OTEL_SERVICE_NAME` Aspire injects, so each
head appears under its resource name. A WebAssembly, Android or iOS head the AppHost started with a
dev server sends them through it (see *Telemetry through the dev server*); a desktop head, or any app
without one, sends them to the endpoint with `UseOtlpExporter()`.

- **WebAssembly only through the dev server.** A browser exports only in a Debug build that has the
  bridge, behind the feature switch `Uno.Extensions.Aspire.DevServerTelemetry.IsSupported`, which
  every other build sets to `false`, so the linker still removes the OpenTelemetry code from a
  Release `browserwasm` build.
- **An unreachable collector never fails or delays a request.** Export runs off the request path,
  and through the dev server it never waits for the dev server.
- **Flushing.** The last batch is sent when the host stops. With the collector unreachable,
  stopping the host took about nine seconds in a test, so an app never stops or disposes its host
  synchronously on the UI thread. A killed process loses its last batch. The how-to does not yet
  show a window-close flush: a bounded one has not been tried on a real app.
- **Request headers reach the dashboard.** `DiagnosticHandler` logs every request header at
  Information, and those logs are exported when the gate is open. Lot 1 logs the path without the
  query string, and a header value only when it is known to carry no credential: `Accept`,
  `Content-Type`, `User-Agent` and `traceparent` as they are, `Location`, `Content-Location` and
  `Referer` without their query string, every other value redacted, as `HttpClientFactory`
  logging does since .NET 9. A deny-list of names would miss `Signature` or `X-Session-Id`. This
  changes the log output of a published package, so the release notes say so.

### Dependencies

Added to `Directory.Packages.props`, referenced by `Uno.Extensions.Aspire` only:
`Microsoft.Extensions.ServiceDiscovery`, `Microsoft.Extensions.Http.Resilience`,
`OpenTelemetry.Extensions.Hosting`, `OpenTelemetry.Exporter.OpenTelemetryProtocol`,
`OpenTelemetry.Instrumentation.Http`, `OpenTelemetry.Instrumentation.Runtime`.

- Central transitive pinning turns each version into a floor for every app. Lot 1 uses the
  versions the sample ran on (resilience and service discovery 10.10.0, OpenTelemetry 1.20.1).
  They restore with the repository's `Microsoft.Extensions.*` 10.0.12 unchanged, and bring no
  gRPC or protobuf package. An app on the current Uno.Sdk restoring without a downgrade error is
  not checked yet.
- OpenTelemetry is 1.15.2 or later, the first release whose batch workers run without threads.
- **WebAssembly size gates the first stable release.** On a trimmed Release publish of the sample,
  the package adds 0.17 MB Brotli-compressed and no OpenTelemetry assembly. Removing a dependency
  after a stable release is breaking, so the decision to exclude one for `browserwasm` is made
  then.

## AppHost package: `Uno.Extensions.Aspire.Hosting`

`net10.0`, references `Aspire.Hosting`. Never referenced by an app head, and it needs no
Uno.Extensions code.

```csharp
var app = builder.AddUnoProject("app", "../MyApp/MyApp.csproj");

app.AddDesktop().WithReference(api).WaitFor(api);
app.AddWebAssembly().WithReference(api).WaitFor(api);
app.AddAndroidEmulator().WithReference(api).WaitFor(api);
app.AddiOSSimulator().WithReference(api).WaitFor(api);
```

| Method | Returns |
|---|---|
| `AddUnoProject(string name, string projectPath)` | `IResourceBuilder<UnoProjectResource>` |
| `AddDesktop(string? name = null)` | `IResourceBuilder<UnoDesktopResource>` |
| `AddWebAssembly(string? name = null)` | `IResourceBuilder<UnoWebAssemblyResource>` |
| `AddAndroidEmulator(string? name = null)` | `IResourceBuilder<UnoAndroidEmulatorResource>` |
| `AddiOSSimulator(string? name = null)` | `IResourceBuilder<UnoiOSSimulatorResource>` |
| `AddAndroidDevice([ResourceName] string? name = null, string? deviceId = null)` | `IResourceBuilder<UnoAndroidDeviceResource>` |
| `AddiOSDevice([ResourceName] string? name = null, string? deviceId = null)` | `IResourceBuilder<UnoiOSDeviceResource>` |
| `WithDevice(string device)` | the iOS simulator head it was called on |
| `WithTargetFramework(string tfm)` | the head it was called on |
| `WithLaunchProfile(string profileName)` | the desktop head it was called on |

- `WithLaunchProfile` takes the desktop head only: a profile's `applicationUrl` overrides the port
  the AppHost serves the WebAssembly head on.

- `AddUnoProject` holds the project path and starts no process. It is not a resource in the model,
  so only heads appear in the dashboard. A project file that does not exist fails the AppHost at
  that call. The AppHost has no `ProjectReference` to the app.
- The names follow Aspire's MAUI integration, `AddMauiProject` and `MauiProjectResource`, which
  has the same shape: a project path that starts no process, with one resource per platform.
- The API is in the `Aspire.Hosting` namespace, as Aspire integrations are, and is marked
  experimental under the diagnostic id `UNOASPIRE001`.
- Default head names are `<app>-desktop`, `<app>-wasm`, `<app>-android`, `<app>-ios`, `<app>-android-device` and `<app>-ios-device`. Multiple physical devices require distinct explicit head names and device IDs, each with its own references and environment.
- References are declared per head, because the address a head can use differs per head.

### How a head runs

| Head | Process | Environment delivery |
|---|---|---|
| Desktop | `dotnet run --project <path> -f <tfm> --no-build --no-launch-profile` in the project folder | Process environment |
| WebAssembly | the same, plus an HTTP endpoint for the served app | Baked into the bootstrapper at build time |
| Android emulator | the same, plus `-p:AdbTarget=-e` | Baked into the APK at build time |
| iOS simulator | the same, plus `-p:Device=<udid>`, `-p:_DeviceName=:v2:udid=<udid>` and the app's output paths (see *iOS simulator*) | Baked into the app bundle at build time |
| Android device | Explicit serial selection; no emulator flag | Baked into the APK by the selected head's scoped build |
| iOS device | Explicit hardware UDID selection on macOS/Xcode | Baked into the device app by the selected head's scoped build |

- **Target framework.** The one of the head's platform in the project file's `TargetFramework` or
  `TargetFrameworks`, read without evaluating the project. When the file names none or computes
  them from properties, the AppHost's .NET version with the platform (`net10.0-desktop`,
  `net10.0-browserwasm`, `net10.0-android`). `WithTargetFramework` overrides it. A start fails with
  a message naming the project's frameworks when they do not include the head's.
  - A platform with a version, such as `net10.0-android36.0`, matches its platform.
  - A group that appends to the list, `$(TargetFrameworks);net10.0-ios`, adds its own values. Any
    other property makes the list unknown, and no start is refused on it.
- **Launch profile.** None by default. Without `--no-launch-profile`, `dotnet run` takes the first
  profile, which may belong to another head. `WithLaunchProfile` opts in; a profile's own
  `environmentVariables` then override what Aspire injects.
- **Build.** Heads share one project and its `obj` folder, and two builds of it at once fail. So
  before a head starts, the integration builds it under a lock held per app: the head shows as
  *Queued* while another head of the app builds, then *Building* while `dotnet build -f <tfm>` runs,
  with the build output in its log. It then runs with `--no-build`, which still deploys an Android
  app, and the lock covers the build only. The arguments given with `WithArgs` that change what
  the build produces or where are passed to the build too, since `--no-build` would otherwise drop
  them: properties, configuration, runtime, architecture and OS, joined or separate, and nothing
  after `--`. A head given a Release configuration gets no address written into it. The build gets
  none of the head's environment, so no
  value reaches a binary log. A build fails the head after ten minutes. Builds an IDE makes are not
  serialized with these. This follows the build queue of Aspire's own MAUI integration, which holds
  its lock until an Android app ends.
- **Build order.** A head builds only once the resources it waits for (`WaitFor`, `WaitForStart`,
  `WaitForCompletion`) are ready. Until then its dev server is not started, since that restores
  the app, and its environment is not read. The dashboard's Start command on a waiting head
  starts its build at once; Aspire's own wait, which follows the build, still holds the app until
  they are ready. Aspire builds its own projects before starting them, and a backend often shares a project with the app,
  such as a data contracts library: two builds of it at once fail with `CS2012`. Measured on a
  generated `-server -aspire` app with no `obj` folder: without the wait, the head's build and
  Aspire's build of the server wrote the same assembly, and one of them failed. A head that shares
  a project with a resource it does not wait for can still collide.
- **Start.** The desktop head starts with the AppHost. The WebAssembly, Android and iOS heads start
  from the dashboard, so a run does not build every head. Emulator/simulator heads need a running
  emulator/simulator; physical-device heads need the selected connected hardware.
  Aspire's own `WithExplicitStart()` turns automatic start off for the desktop head.
- **Stop (non-device heads).** Stopping a head ends the app, not only `dotnet run`, whether the head or the whole
  AppHost is stopped. For the Android head, the app on the emulator ends too. No code of the integration does this: it is Aspire's process handling,
  verified on Windows and *unproven* on macOS and Linux. Physical-device stop ends AppHost launch
  tooling only; it does not guarantee termination of the app on hardware.
- **Publish.** In publish mode the project file is not checked, so a publish runs where the app
  is not checked out.
- **Not published.** A head is left out of the deployment manifest.
- **Failure.** A failed build stops the head, with the build output in its console log.

### Hot Reload

Every head connects to a dev server, with or without an IDE. The `uno.devserver` CLI does the
work; the AppHost only runs it and reads the result.

- **Which CLI.** The app's `UnoVersion`, which the Uno.Sdk sets: its `Uno.WinUI.DevServer` package
  and the CLI are released with that version, the CLI picks its dev server by it, and another
  version may not know the options or the dev server of that release. Before the first head builds,
  the AppHost restores the app, under its build lock, since the CLI finds the dev server in the NuGet
  cache only, then reads the property. Both get ten minutes together. The restore is a no-op once
  done. An app without the Uno.Sdk
  gets no dev server, and a value that is not a package version is not passed to the CLI.
- **Where.** In the first folder above the app's project that holds a solution: the CLI looks for a
  solution in its working folder only, and a dev server serves a solution. An app in no solution
  gets none.
- **Reuse or start.** When the first head of the solution starts, the AppHost runs the CLI's
  `start` command with the AppHost as the parent process. An AppHost run where no head starts, a
  test run for example, starts nothing. The CLI reuses the dev server already running for the
  solution, an IDE's for example, so the IDE's tools see the heads, and replaces one whose parent
  process is gone or that has none. Otherwise it starts one that stops with the AppHost, even a
  killed one. The AppHost does not wait for the CLI, which may return or stay to relay the dev
  server's output: it reads the port from `uno.devserver disco --json`, retrying for two minutes
  while the dev server registers. It never takes a dev server the CLI is about to replace, such as
  the one of an AppHost that was just stopped and started again.
- **Stop.** The AppHost never stops a dev server itself. One it started notices the AppHost is gone,
  stops within seconds and removes its registration; one it reused keeps running. An AppHost that
  stops before the dev server registers stops the CLI, and whatever the CLI started.
- **In the dashboard** it is `uno-devserver`: *Running*, with its port, its process and who started
  it; *Unavailable* or *FailedToStart*, with the reason and how to turn it off; or *Exited*, when it
  stops during the run. One serves every app of a solution; an app in another solution gets
  `uno-devserver-2`, and so on. A head shows *Waiting for dev server* until the port is known.
- **Port.** A head's build gets `-p:UnoRemoteControlPort=<port>`, the property an IDE sets through
  `.csproj.user`. The Uno.Sdk turns it into the addresses the app connects to, for every head. It
  overrides a value set in the project, and it comes before the head's own arguments, so a port given
  with `WithArgs` wins. A head waits up to 15 minutes for the port, then builds without one, and that run
  has no Hot Reload.
- **Off.** The AppHost setting `Uno:DevServer:Enabled` set to `false`
  (`Uno__DevServer__Enabled=false` as an environment variable) adds no dev server: heads are built as
  before, with the port an IDE wrote, if any. A value other than `true` or `false` stops the AppHost.
  Use it offline, in CI, or to keep a dev server from listening: it accepts connections on every
  network interface, as one an IDE starts does, and on Windows a first start can ask to add a
  firewall rule.
- `DOTNET_MODIFIABLE_ASSEMBLIES=debug` is set on every head: `dotnet run --no-launch-profile` does
  not set it.
- An IDE opened after the AppHost starts a dev server of its own: the heads keep the AppHost's for
  that run. A dev server the AppHost started stops with it, even if an IDE uses it meanwhile.
- A CLI that cannot start the dev server, or whose output the AppHost does not recognize, leaves the
  dev server *Unavailable* with its version in the reason. A CLI that fails is reported as soon as it
  exits, not after the two minutes. One still running when the two minutes end is stopped, so it
  starts no dev server nobody uses, and the log shows the output of the last `disco` that failed.
- The CLI relays the output of a dev server it starts while it runs: the dev server's later log
  lines are not in the dashboard.

Verified on a generated `-preset recommended -server -aspire` app with desktop and WebAssembly
heads, never built before: the AppHost restored it, the CLI started the dev server, both heads
connected, a XAML edit reached the desktop window and the browser, and when only the AppHost was
ended, the dev server stopped within seconds and removed its registration. With a dev server
already running for the solution, the heads used it and it survived the AppHost. With the setting
off, no dev server was added.

### Telemetry through the dev server

A WebAssembly, Android or iOS head sends its telemetry to the dashboard over its dev server
connection: the dashboard's OTLP endpoint speaks gRPC, which a browser cannot, and listens on the
host's loopback, which an emulator cannot reach, and an iOS app does not inherit the environment
that would name it. A desktop head reaches the dashboard itself, so it exports
there directly, and its telemetry does not depend on the dev server.

- **App.** A Debug build of an app that uses the dev server compiles
  `Uno.Extensions.Aspire.TelemetryBridge.cs` from the client package's `buildTransitive` folder. Its
  module initializer hands the client a send function, through the app's `AppContext` data, so the
  package adds no public type. It asks the dev server to load the add-in once per connection, since
  the dev server loads add-ins per connection, and each export of the connection waits for that
  request. A failure there stops nothing: the app starts without the bridge. When
  the app has a relay id, `UseAspire` points the OTLP exporters, over HTTP and protobuf, at a
  handler that queues each export and returns at once: on WebAssembly and Android the exporter blocks
  on the send, on WebAssembly from the logging call itself. A browser exports each log as it is
  written, since it has no background thread, and no metrics.
- **Queue.** One sender passes the exports to the send function one at a time, in order, so the
  add-in is requested before the first export of each connection. Exports wait while the dev server
  is not connected, up to 4 MB, and the oldest are dropped past that. The client reports itself
  connected while it reconnects, so the bridge takes a send the client could not make, or a socket
  that closed under the send, as not connected. The sender tries again after a second, then waits
  twice as long each time, up to 30 seconds, since each try makes the client log an error. An export
  sent while the client reconnected is sent again, since it may have reached the new connection
  before the add-in: a duplicate rather than a loss. Consecutive exports of one signal go as one
  frame, up to 256 KB: OTLP export requests concatenate into one. An export that fails otherwise
  while the dev server stays connected is dropped, not tried again. Exports still queued when the
  process exits are lost.
- **Dev server.** The add-in, `tools/devserver/Uno.Extensions.Aspire.DevServer.dll` in the client
  package, receives each export and posts it to the dashboard, framed for gRPC or as HTTP protobuf,
  as the head's `OTEL_EXPORTER_OTLP_PROTOCOL` says, with the dashboard's API key. It drops a frame
  whose relay id is not a bare GUID, whose signal is not `logs`, `traces` or `metrics`, or that has
  no payload or one over 4 MB. It posts to the dashboard directly, never through a proxy or a
  redirect, since the request carries the key. It does not wait for the dashboard before handling the
  connection's next frame; with 16 exports already on their way it drops the next one, so a stalled
  dashboard does not pile them up. It logs the first failure of each kind as a warning, the rest at
  Debug, whatever relay id the frame names, since the sender chooses it. Anyone on the network can
  send frames, so it drops a malformed one at Debug, and one longer than any export makes before
  reading it.
- **AppHost.** Each WebAssembly, Android or iOS head gets a relay id, new for every run. Before the
  head builds, the AppHost writes the OTLP endpoint, protocol and headers Aspire resolves for a resource that is never added
  to the model to `%LOCALAPPDATA%\Uno Platform\Aspire\telemetry\<relay id>.v1.json` (the user's local
  application data folder elsewhere), readable by the user only off Windows. It renews the file every
  minute and removes it when it stops; a starting AppHost removes the files no AppHost renewed for
  five minutes, which a killed one left. When the endpoint cannot be resolved or the file written,
  the head starts anyway, with a warning, and sends no telemetry. The dashboard key never reaches a
  WebAssembly, Android or iOS head. The add-in reads only a file named by a well-formed relay id.
- **WebAssembly, Android and iOS** get the relay id written into the app with `OTEL_SERVICE_NAME`, the
  head's name, and `OTEL_RESOURCE_ATTRIBUTES` with the instance id the dashboard knows the head by,
  so its telemetry shows under the head's resource. Aspire leaves both for its process launcher to
  fill in, which a baked value never reaches.
- A dev server an IDE started serves the add-in too: the app asks for it.
- The relay id lets whoever can connect to the dev server send telemetry to the dashboard. The dev
  server already loads any add-in a connection names.

Verified on the generated sample with a dev server started outside the AppHost and reused by it: the
browser's logs and the desktop head's metrics reached the dashboard under their resources. The
desktop head ran with Vulkan rendering off: on the test machine, Uno's Win32 host crashed creating a
Vulkan swap chain with or without this change. The Android emulator head's logs and metrics reached
the dashboard too. Not verified: macOS, Linux, and a dev server Visual Studio or Rider started.

**Alternatives considered.**

- **The dashboard's OTLP endpoint over HTTP, with CORS for the browser.** The browser would hold
  the dashboard's API key, and an emulator still cannot reach the host's loopback over the
  development certificate it does not trust.
- **`adb reverse` for Android.** Android only, set up again for every emulator start, and the key
  would be written into the app.
- **A dev tunnel**, as Aspire's MAUI integration does. Every developer signs in to the tunnel
  service, the traffic leaves the machine, and an anonymous tunnel exposes the dashboard endpoint
  publicly. A reachable trusted endpoint remains an alternative for a physical device; lot 8 uses
  the Uno dev server relay for loopback services and OTLP.

### API calls through the dev server

Lot 7. A head that cannot reach the host's loopback calls the services it references over its dev
server connection, as its telemetry does. It needs no dev tunnel, no sign-in and no certificate on
the device, and the app keeps `https` addresses. The app opens no connection to the service, so no
cleartext exception applies to it, and the dev server connection needed none on the emulator.

**Default and only loopback API route for Android emulator and physical-device heads.** No feature setting or cleartext policy. If the AppHost disables the dev server, one of these heads referencing a loopback HTTP(S) service fails at startup with guidance to enable it or supply a reachable endpoint. Non-loopback endpoints stay direct.

**Which heads.** The Android emulator and physical Android/iOS devices (lot 8) use the relay for
referenced loopback services. Desktop, WebAssembly and the standard iOS simulator keep their
existing direct service paths. Adding device heads must not alter simulator selection or routing.

```text
app: HttpClient ─► resilience, discovery, authentication … ─► DevServerHttpHandler
        │ HttpRelayRequest frame                     ▲ HttpRelayResponse frame
        ▼                                            │
dev server: HttpRelayProcessor ─► allow-list of the head's relay file ─► https://localhost:7123
```

- **Placeholder addresses.** For every `services__*` variable written into the app whose value is
  an HTTP(S) address on the host's loopback, the AppHost replaces its origin with a placeholder of the same scheme (e.g. `https://api-https-0.uno-relay.invalid`). Matching endpoint aliases use the same route and retain path and query. An unrelated variable cannot authorize a new loopback destination. The emulator gets no direct machine address. `.invalid` never resolves if the app lacks the bridge.
- **Only Android and iOS apps have it.** Only a head that cannot reach the host's loopback is given
  placeholders, and only an Android or iOS app runs as one. The bridge's relay part,
  `Uno.Extensions.Aspire.HttpRelayBridge.cs`, is compiled into the Debug build of an Android or iOS
  app only, beside the telemetry bridge, through two partial methods the compiler drops from any
  other build. The feature switch `Uno.Extensions.Aspire.DevServerHttpRelay.IsSupported` is set to
  `false` for every other app and for every optimized build, so the linker also drops the handler
  and the client from a `browserwasm` build. An app the build logic did not set it for keeps the
  relay, which stays inert without placeholders.
- **Service discovery.** The app consumes ordinary `services__*` keys. When the AppHost gives it a relay id and its bridge is available, factory clients intercept placeholder requests; other URLs use the normal transport.
- **Relay file.** Before the head builds, the AppHost writes
  `%LOCALAPPDATA%\Uno Platform\Aspire\services\<relay id>.v1.json` (the user's local application
  data folder elsewhere): each placeholder origin with the real address it stands for. Same relay
  id, lease, removal and user-only access as the telemetry file. The app gets the id in
  `UNO_ASPIRE_HTTP_RELAY`, independently of whether telemetry is available. The add-in reads the file
  named by a well-formed relay id for each request and refuses it if it is missing, expired or
  dated in the future. Changes to the allow-list therefore take effect on an existing connection.
  A stopped or expired lease is never honored; after a long pause, the AppHost has to renew it
  before requests resume. A deleted file is written again only when the head starts.
- **App.** `UseAspire` adds `DevServerHttpHandler` to every `HttpClient` of the factory as
  the innermost delegating handler, through an `IHttpMessageHandlerBuilderFilter` that runs after
  every other configuration of the client. It goes directly above the handler that reaches the
  network: under the resilience and discovery handlers, and under the handlers Uno.Extensions.Http
  chains into the primary handler, authentication among them, so all of them run for a relayed
  request and each attempt is relayed once. A request to another host goes on to the network
  handler untouched. A request to a placeholder never reaches it and opens no socket:
  - The request is sent as one frame: relay id, request id, method, placeholder URL, headers, body.
  - It completes when the response frame with its id arrives. The bridge passes every frame of the
    relay's scope from `RemoteControlClient.FrameReceived`, which runs on the connection's receive
    loop: a pending request completes on another thread.
  - Cancellation releases the caller even if the transport is still writing a frame. The app
    cancels a request on the DevServer only once that write succeeds, and does not overlap its
    own HTTP relay writes. An overall 105-second relay deadline applies even when the caller
    supplies no timeout.
  - While the dev server is not connected, the request waits up to 5 seconds, under the resilience
    handler's 10-second attempt, then fails with an `HttpRequestException` that names the dev
    server. It is not queued as telemetry is.
  - When the connection drops, every request already sent fails the same way: its answer went with
    the connection. A request counts as sent only once its send has succeeded: the send that finds
    the connection closed makes the client reconnect, and the client reports the loss from inside
    that send, before it connects. So a request the service ran is never reported as failed for a
    connection that closed before it was sent. The price: a connection really lost while a send is
    under way, until the send returns, is not seen, with or without a reconnect. The send runs off
    the caller's context so that a busy UI thread does not lengthen that window. That request ends
    on the caller's timeout: the resilience handler's 10-second attempt by default, which retries a
    safe method and fails the others with its own timeout error; without it, `HttpClient`'s 100
    seconds or the relay's 105. Telling the two losses apart would take the connection each notice
    is about, which the send function does not carry.
  - A synchronous `Send` to a placeholder throws `NotSupportedException`.
- **Dev server.** `HttpRelayProcessor`, in the same add-in, takes the connection's
  `IRemoteControlServer` in its constructor. For each request frame it:
  - looks the placeholder origin up in the head's relay file, by exact match, and answers with an
    error when it is not there. The app never names the real address;
  - sends the request to the real address with the path and query of the placeholder URL, without
    waiting for it before handling the connection's next frame;
  - answers with one frame: status, headers and body, or an error;
  - sends its answers one at a time.
- **What the relay does in place of the primary handler**, which a relayed request never reaches:
  - *Decompression*: the add-in decompresses, as the platform handlers do.
  - *Redirects*: not followed. The app gets the `3xx`, with a `Location` that points at a listed
    address written back as its placeholder, so a handler that follows it (Kiota's) stays on the
    relay. A `Location` to any other host is passed as it is and reaches the app's primary handler.
  - *Cookies*: explicit `Cookie` and `Set-Cookie` headers pass through. The relay bypasses the
    platform cookie container, so authentication that relies on the container is not supported.
  - *Tracing*: the handler starts the client span itself, on the activity source
    `Uno.Extensions.Aspire.Http`, and writes the trace context into the request headers, so the
    API's span is its child. `UseAspire` adds the source to the traces it exports.
  - *Metrics*: none. `http.client.*` metrics come from the primary handler.
- **Limits of a request.**
  - 16 MB for a request body and for a response body. A larger request fails in the app before it
    is sent; a larger response is answered with an error.
  - No streaming: the response arrives whole. Server-sent events, WebSockets and SignalR do not
    go through. Neither gRPC (including unary calls) nor HTTP/2-only endpoints are supported.
  - 100 seconds in the add-in, then an error. 32 requests of a connection on their way at once; the
    next one is answered with an error.
  - Hop-by-hop headers (`Connection`, `Transfer-Encoding`, `Upgrade` …) and `Host` are not
    forwarded: the add-in's own client sets them for the real address.
- **Only `HttpClient`s of the factory.** A WebView, the system browser of a sign-in, a native image
  loader or a client created with `new HttpClient()` gets a placeholder it cannot resolve.

**Trust.**

- The relay id is written into the app. Whoever has it and can connect to the dev server, which
  listens on every network interface, can call the services listed for that head, and only those,
  while the AppHost runs. The id is new for every run, and the file goes with the AppHost.
- The add-in validates the API's certificate as any client on the host does, and never turns
  validation off: the host trusts the development certificate.
- The frames cross the dev server connection, `ws://` today: on Wi-Fi, a request's `Authorization`
  header and body are readable on the local network, as Hot Reload traffic is. An emulator's
  connection stays on the machine. The connection uses `wss://` when the dev server serves TLS, with
  no change here.
- The relay does not log headers, bodies, relay ids, or exception text. The add-in logs the
  status at Debug and warns once per reason per connection.

**Proven and unproven.**

- *Proven on the dev server hosts of Uno 7.0.29, the version this repository pins, and
  7.1.0-dev.634*, with a WebSocket client standing in for the app and an HTTP listener for the API:
  the dev server loads both processors of the add-in, gives `HttpRelayProcessor` the connection's
  `IRemoteControlServer`, and its answers read back with System.Text.Json, body and headers. Which
  serializer a dev server writes frames with depends on its version: an older one is not checked. A `POST` reached the listener with its headers, its body and
  the listener's own `Host`; a redirect came back with its `Location` as the placeholder; an unlisted
  placeholder was refused; three requests sent back to back were each answered.
- *Proven by compiling it:* the bridge builds against `Uno.WinUI.DevServer` 7.0.29 and 7.1.0-dev.634
  with warnings as errors, with and without its relay part. The repository's bridge compile check also compiles both sources.
- *Read in the client's code, not run:* `RemoteControlClient.FrameReceived` is raised for a frame
  whose scope has no client processor (7.1.0-dev.634 and 6.5.229).
- *Proven on an Android emulator* (API 36, macOS host, Uno 7.0.29, Aspire 13.6.5), on a generated
  `-preset recommended` app with an ASP.NET Core API offering `http` and `https`, under an AppHost
  in the earlier opt-in prototype: the app resolved
  `https+http://api` to the `https` placeholder, and its first `GET` and `POST`, made through
  `AddClient`, were answered in 1.7 seconds in all. The API saw `https`, its own `localhost` host
  and the app's `traceparent`. The app had **no network security configuration**: neither the
  relayed calls nor the dev server connection needed cleartext to be allowed.
- With no dev server connection (the emulator was in airplane mode), each attempt failed after 5
  seconds with the message that names the dev server, as designed.
- *Proven on a physical Android device* (Pixel 10 Pro, API 37, same host and versions), with the
  same sample and no head of its own: the emulator head's run arguments were changed in the test
  AppHost to `--device <serial>`. The first `GET` and `POST` were answered in 2.0 seconds, the
  first attempt made as the app started, so the device connected to the dev server at once. The API
  saw `https` and `localhost`. The app reached the dev server over Wi-Fi, at the host's LAN address
  (`adb reverse` was not set); USB carried the deploy only. Not tried: a device on another network,
  or with USB alone.
- *Proven on a physical iOS device* (iPhone 14, iOS 26.6, .NET for iOS 27.1, same host and sample),
  with no head and no AppHost support at all: the app was built by hand for `net10.0-ios`, with the
  values the running AppHost had written for the Android head passed as `--setenv` in
  `MtouchExtraArgs`, and with `-p:UnoRemoteControlPort` set to the dev server's port. The first
  `GET` and `POST` were answered in 1.3 seconds, over `https`, through the dev server, which the
  phone reached over the tunnel macOS sets up for a paired device (an IPv6 address of the host on a
  `utun` interface), not at the host's LAN address. `Info.plist` had `NSLocalNetworkUsageDescription` and no App Transport Security exception.
  Without the port, the app found no dev server and each call failed with the message that names
  it. So an iOS head (lot 8) needs a way to write the environment into the app, which `--setenv`
  gives, and the dev server port on its build.
- In the historical prototype, with an emulator and a device attached, `dotnet run` refused to pick one ("multiple devices are
  available"): `-p:AdbTarget=-e` does not answer it, so that prototype emulator head did not start. This is not the current
  physical-device selection contract; lot 8 selects physical hardware separately.
- *Unproven:* Refit and Kiota clients on a device (a Kiota client is covered by a test with a
  stand-in for the connection), real authentication, Hot Reload running beside the calls, and the
  span in the dashboard in these lot 7 runs. Later explicit-ID dashboard GET/POST traces were
  verified in lot 8 below; the other gaps remain.

**Known limits.**

- An Android emulator took about three minutes to connect to its dev server (lot 6). This can delay the first local API call. Not tried: `-p:UnoRemoteControlHost=10.0.2.2` on the
  emulator head's build.
- The HTTP relay serializes its own writes on the app and add-in. In particular an abandoned
  request's cancel cannot overtake its frame. These gates are not connection-wide: Hot Reload,
  keep-alive, and telemetry still follow the DevServer transport's own write behavior.

**Alternatives considered.**

- **A dev tunnel**, as Aspire's MAUI integration does: see *Telemetry through the dev server*. It
  also carries streams, gives every component of the app a real address, and is reachable from
  another network.
- **A byte tunnel over the connection**, through `SocketsHttpHandler.ConnectCallback`: streams,
  HTTP/2 and the handler's own redirects, tracing and metrics would work. But the app would run TLS
  with the API itself and meet the development certificate again, the platform handlers of Android
  and iOS have no such callback, and frames are a poor carrier for a byte stream with no flow
  control.
- **Replacing the primary handler** instead of adding a delegating one: it would drop what the app
  configured on its primary handler for every other host.
- **`adb reverse` for each endpoint:** Android over USB or an emulator only, and `https` still meets
  the development certificate.
- **A reverse proxy in the dev server**, one listener per service: every component would have a real
  address, streams included. It needs the dev server to serve TLS with a certificate the device
  trusts, and add-ins to open listeners. It is the follow-up once the dev server has TLS.

### Desktop

Receives its environment like any process. Gets `WithOtlpExporter()` so the dashboard endpoint and
service name are injected.

When no dev server is available, the Hot Reload client's failed connection attempts appear in the
dashboard as failed requests of the head.

### Baking the environment (WebAssembly, Android and iOS)

Proven for WebAssembly in lot 3 and for the Android emulator in lot 4.

Before a head is built, the integration resolves its environment and writes a **values file** into
the app's own `obj` folder, `obj/uno-aspire/<target framework>.v1.values.proj`. It is a small
project that returns name and value pairs, the same for every platform.

The client package `Uno.Extensions.Aspire` ships build logic (`buildTransitive`) that calls it
when it exists and turns the pairs into what the platform understands: `WasmShellMonoEnvironment`
items for WebAssembly; for Android, the `RuntimeEnvironmentVariable` items `dotnet run -e` adds,
added before .NET for Android's `_GenerateEnvironmentFiles`, which writes them into the app's own
environment file; for iOS, the environment variables .NET for iOS compiles into the app (see
*iOS simulator*). For these non-device heads, nothing is passed on the command line, so their Debug builds find it: the
head's own, and the one an IDE makes while the AppHost runs. This shared per-TFM mechanism
serves WebAssembly, emulator and simulator heads only. Lot 8 requires head-scoped device builds
and environment delivery; ordinary IDE builds must not automatically consume phone-head values.

**Alternatives considered.**

- **A command-line property**, as Aspire's MAUI integration passes a targets file to `dotnet run`:
  a build the IDE makes never sees it. The first version of this design did so, and an IDE build of
  the WebAssembly target removed the address while the head ran.
- **An imported file holding the values:** a changed value changes an import, and the app is
  compiled again. The values file is called with the `MSBuild` task instead.
- **Delivery at run time through a gateway**, as Aspire's Blazor integration does: the page reads
  its configuration from the AppHost before it boots, and APIs and telemetry are proxied from the
  same origin. No CORS, no file left behind, telemetry possible in the browser. It needs a hook in
  `Uno.Wasm.Bootstrap` that runs before the app boots, which does not exist yet; no public API names build
  time, so it can replace it.
- **A push over the Uno dev server's channel:** no rebuild and nothing in the build output, but
  the addresses arrive after startup, and it requires a running dev server.

A consequence: a WebAssembly or Android emulator app started from the IDE gets the addresses only once its
head has been started from the dashboard in this AppHost run.

What depends on the head kind is decided by the AppHost, which knows it: what is left out below,
for Android the upper-case names and relay placeholders, and for the iOS simulator the omission of local `https`. The build
logic only maps.

The file is valid while the AppHost runs:

- It is written at every start of the head, never in publish mode, right before its build and under
  the app's build lock: non-device heads of one app with the same target framework share the file, so each
  build reads its own head's values. When the environment fails to resolve, or a value cannot be
  written, the start fails before it waits for the lock, and the last file stays: a partial
  environment would overwrite good values. Whether a value changed in the dashboard during a run reaches the
  next start is not measured.
- Stopping the head alone leaves it: the services it points to still run.
- The AppHost removes it when it stops and again when it starts, and renews it every minute in
  between. A killed AppHost, which is what an IDE's stop does, never reaches its stop. So a Debug
  build removes a file not renewed for five minutes, or dated in the future, with warning
  `UNOASPIRE103`, rather than bake addresses nobody serves. Removing it means a build that treats
  warnings as errors fails once, not every time. The age is measured in UTC. The build output lists
  the names it read.
- An AppHost that is still running, only paused in a debugger or on a machine that slept, writes
  a removed file again at its next renewal, from what the head last wrote. Its stop waits for a
  renewal in progress before it removes the file, so none comes back after.
- The renewal and the lease are part of the file's format: changing either changes the version in
  its name. A test checks that several renewals fit in the lease.
- A changed value reaches an incremental build. The WebAssembly bootstrapper writes its
  configuration and .NET for Android its environment file on every build, and a redeployed Android
  app carries the new file. Checked by hand: a changed port, rebuilt and redeployed with no clean.
- A removal that fails is a warning in the AppHost's own log, which outlives the dashboard.

Consequences:

- The app's csproj names no resource, but the app has to reference `Uno.Extensions.Aspire`.
  Without it the head runs and the app has no address. After the head's build, which restores, the
  AppHost reads the libraries of the app's `obj/project.assets.json`, with a source-generated
  serializer, and warns if the package is not among them: a reference that depends on a property
  passed to the head is checked on the start that changes it. With another intermediate output
  path there is no such file and nothing is checked.
- The path is the app's project folder, so the projects the app references, which have their own
  folder, read nothing.
- The AppHost and the client package agree on the path and the format of the file. The format
  version is in the file name: a client that finds only another format's file warns
  (`UNOASPIRE101`) and reads nothing. Packages of different versions that write and read the same
  format work together; the warning asks for the same version of both, which always agree.
- Two heads of the same app for the same target framework share one file.
- Two AppHosts running the same app remove each other's file. A head whose target framework
  changed after an AppHost was killed leaves the old framework's file until it is deleted.

**Every variable of the head is baked**, as the desktop head's process gets them all, so an app
reads the same configuration on every head. A baked value is readable by anyone who loads the page
or unpacks the APK, but only Debug builds made while the AppHost runs carry one (below).

- Left out: the variables of the head's own process (`DOTNET_MODIFIABLE_ASSEMBLIES`,
  `ASPNETCORE_URLS`, `DOTNET_ENVIRONMENT`), and the OpenTelemetry exporter's headers
  (`OTEL_EXPORTER_OTLP_HEADERS` and the per-signal ones, in any case), which carry the dashboard's
  key: anyone with the app could write to the dashboard.
- A value that holds a secret is baked, and the head's log warns with its name. The check follows a
  value into the expressions it is built from: a secret parameter, or a connection string.
- *Alternative considered:* bake only service endpoints, with an opt-in per name for anything else.
  Rejected: the values reach only Debug builds on the developer's machine, and the filter made a
  baked head see less than the desktop head for little protection.

The head's log says what happened, with names and never values:

- Information: the names written into the app.
- Information: for the iOS simulator, the service addresses left out over `https` on the host's loopback.
- Warning: for the iOS simulator, a service with no address left once those are out.
- Warning: for the iOS simulator, any other variable left out over `https` on the host's loopback.
- Warning: a variable left out because the head cannot carry it, with the reason.
- Warning: the names written whose value holds a secret.

The build logic's warnings have their own codes, `UNOASPIRE101` to `UNOASPIRE104`, so a build that
treats warnings as errors can silence one without silencing the experimental API's `UNOASPIRE001`.

**No baked value reaches a shipped artifact.**

- The build logic reads the file only in the `Debug` configuration, not optimized and not a
  publish (`_IsPublishing`). Any other build regenerates its bootstrapper configuration without
  the values. A `-t:Publish` through MSBuild with `-p:Configuration=Debug` does not set
  `_IsPublishing` and is not covered.
- A value that changes between two AppHost runs reaches the next build.
- **Not covered:** `dotnet publish --no-build` after a Debug build copies the bootstrapper
  configuration as built, address included. Nothing runs without a build. The how-to says to
  publish with a build. Such an app calls only the address it was built with, since that address
  replaces the service's section of its settings.

**Incremental builds stay incremental.** The file is not imported, so a changed value does not
compile the app again. It is written only when its content changes, with variables in a fixed order,
through a temporary file, unique per write, so a build never reads half of one. A write that
fails stops the head with a message naming it and the path; a temporary file it leaves is removed
with the values.

**The files are written, not concatenated.** XML is produced by an XML writer, values are escaped
for MSBuild, and a value containing a line break, or a name outside `[A-Za-z_][A-Za-z0-9_-]*`,
cannot be written. Such a variable is left out with a warning, so a variable nobody meant for the
app does not stop the head; a service address that cannot be written stops the start instead,
since the app would not reach that service. A service address is a `services__*` variable or one
Aspire set to an endpoint, such as `API_HTTP`. The hyphen is allowed because Aspire resource and endpoint names, part of a service
address's name, often have one. A WebAssembly value containing a quote or a backslash cannot be
written either: Uno.Wasm.Bootstrap before 10.0.98 writes it into a JavaScript string without escaping it. Android names are written in upper case, because the Android runtime drops lowercase ones;
configuration keys are case-insensitive, so the app reads them unchanged.

### WebAssembly

- The integration owns the port the app is served on: the head has an endpoint named `http`
  (`UnoWebAssemblyResource.EndpointName`), and its target port is passed to the dev server as
  `ASPNETCORE_URLS`. The app's launch settings are not read.
- The head has an HTTP health check on `/`: healthy once the app is served.
- The served endpoint is local, not external.
- The dev server's own variables (`ASPNETCORE_URLS`, `DOTNET_MODIFIABLE_ASSEMBLIES`) stay in its
  process and are not baked.
- No `WithOtlpExporter()`: the dashboard key would be public in the page. Its telemetry goes through
  the dev server, see *Telemetry through the dev server*.
- The browser calls the API directly, so the API needs a CORS policy. The how-to restricts it to
  the WebAssembly head's origin, passed to the API by the AppHost, not to any origin.

### Android emulator

Implemented in lot 4. The sample first ran this head through a preview integration built for
another framework, with the address set by hand; a stable package cannot depend on that.

- The head runs `dotnet run -f net10.0-android --no-build -p:AdbTarget=-e`, which deploys to the
  running emulator and stays attached to the app.
- The head bakes service placeholders for the dev server relay as described above. Android names are converted to upper case; names differing only by case are rejected. No `10.0.2.2` service address or network security exception is needed.
- The build logic hooks a target and an item of .NET for Android that are not public, the hook
  Aspire's MAUI integration relies on too. The item is read by the Android workload 36.1.118, not
  by 36.1.2. After the build it checks that the values reached the environment file, and warns
  (`UNOASPIRE102`) naming them when they did not, for an older workload or a renamed target.
- No `WithOtlpExporter()`: its telemetry goes through the dev server, see *Telemetry through the dev
  server*.
- The head needs exactly one running emulator: with `-p:AdbTarget=-e`, adb targets the only
  emulator and ignores attached devices. Booting one is out of scope.

### iOS simulator

*Partly proven*: its tests run on Windows. On a Mac with Xcode 27.1, `-p:Device` reached the
simulator launcher with the iOS 27.1 workload pack only; the 26.0 pack ignored it, and passed
`-p:_DeviceName` on.

- The AppHost has to run on macOS with Xcode. Elsewhere, the head's start fails saying so, before
  the build, whether or not it names a simulator.
- The head runs `dotnet run -f net10.0-ios --no-build -p:Device=<udid> -p:_DeviceName=:v2:udid=<udid>`.
  `dotnet run` lists every simulator installed, and with no terminal to ask in, it stops unless it
  is given one. The `Device` property is what its `--device` option sets, read by the iOS SDK 26.2
  and later; `_DeviceName` is the one every SDK reads. The UDID is in upper case, as .NET for iOS
  compares it.
- The run also gets `-p:_MlaunchStandardOutputPath=/dev/stdout` and
  `-p:_MlaunchStandardErrorPath=/dev/stderr`, so that the app's output reaches the head's log
  through a pty.
  - Why: the head's output is a pipe, not a terminal. Without an output path, mlaunch then starts
    the app with `simctl launch --console`, which gives the app two FIFOs and waits for their
    content with events. As observed on macOS 27.2, such a reader is not woken while one write
    larger than the FIFO's free space is blocked, though a blocking read is. The FIFO took 8,192
    bytes before such a write blocked. The 16 KB of
    [unoplatform/uno.extensions#3340](https://github.com/unoplatform/uno.extensions/issues/3340)
    is consistent with draining it by hand: on a 20,000-byte entry, each read of 8,192 bytes let the
    blocked write go on by as much, and after 16,384 bytes the rest fit. The app's log entries are mirrored to
    `stderr` in one write each, so an entry over 8 KB, an exception with a long stack trace for
    example, froze the logging thread for good, then every thread that logged, with the head still
    shown as running. A plain `dotnet run` whose output is redirected freezes the same way; in a
    terminal it does not.
  - To recognize the freeze: `lsof -p <app pid> -a -d 2` shows a `launch_console-<pid>-2` FIFO in
    the simulator's `data/tmp` folder, and `sample <app pid> 2` shows a thread in
    `_os_log_impl_mirror_to_stderr` / `writev` for the whole sample.
  - Given an output path, mlaunch gives the app a pty instead, reads it with a blocking read and
    writes what it reads to the path, here its own output. It still waits for the app, so the head
    runs while the app does and finishes when it exits, by itself or not, and the stop below is
    unchanged.
  - The head sets only these internal names of the iOS SDK. The 27.2 SDK copies `StandardOutputPath`
    and `StandardErrorPath` over them inside its launch target, where a value set in a target wins
    over a `-p:` one, so a path set under a public name in the app's project or with `WithArgs`
    wins; one set with `WithArgs` under an internal name comes later on the command line, and
    `dotnet run` keeps the last. An internal name set in the app's project loses to the head's. The
    26.x packs read only the internal names.
  - Should a later SDK stop reading the internal names, the head would be back on
    `simctl launch --console`, and an entry over 8 KB would freeze the app again: the 10,000 and
    20,000-character check below is what catches it. That check is run by hand on a Mac: no test
    lane starts a simulator, and the unit tests only assert the arguments.
  - The app's `stderr`, where its log entries and its `Console` output arrive, stays the head's
    `stderr`, as it was through `--console`, so the dashboard marks every app line as an error. The
    pty ends lines with `\r\n`; the head's log shows them without the `\r`. A stream sent to a file
    no longer reaches the head's log.
  - An entry longer than about 32 KB reaches the head's log cut at that length (one of 200,000
    characters arrived as 32,719): the limit is the system log's, the same in a terminal, and the
    telemetry carries the whole entry.
  - *Proven* on macOS 27.2 with Xcode 27.2 and the 27.2 pack: entries of 10,000 and 20,000
    characters, and the ones after them, reached the head's log, and an output path set as above
    won. The 26.0 pack turns the internal names into mlaunch's `--stdout` and `--stderr`, but was
    not run: it needs Xcode 26.0, and with that check off, its mlaunch does not find this Xcode's
    simulator app.
- Without `WithDevice`, the head lists the available iOS simulators with `xcrun simctl list
  devices --json` at each Start; an unavailable one, left by a runtime Xcode no longer has, is left
  out, since its build would succeed and its launch fail. One simulator is taken; several go to the
  dashboard picker, booted ones first (see [Mobile target picker](#mobile-target-picker-all-four-mobile-heads));
  none stops the start with guidance.
  `WithDevice` names one instead, by name, such as `iPhone 17`, which works on every Mac, or by
  UDID, which only works on the Mac that created the simulator. The name or UDID is checked against
  that list before the build, and the start fails when no simulator has it; a name on several
  runtimes takes the booted one, else asks for a UDID. Booting it is out of scope.
- When the head stops, or the AppHost does, the AppHost closes the app with `xcrun simctl
  terminate <udid> <bundle id>`: stopping `dotnet run` and mlaunch leaves it running. The bundle id
  is the app's `ApplicationId`, evaluated after each build of the head with its build options. When
  it cannot be read, the head warns that the app stays, saying why. An app that sets its bundle id
  only in its Info.plist is one of those: reading that would mean running a target of .NET for iOS
  that is not public, and that compiles the app's manifest.
  Only the app the head launched is closed, once: a head whose build failed closes nothing, and
  after the head's stop, the AppHost's stop leaves alone an app started since, from an IDE for
  example.
- The simulator shares the host's loopback, so an address there is written unchanged, over
  **`http` only**: the simulator does not trust the development certificate either. What is left
  out is logged as for Android. Names keep their case. A value with a backslash cannot be written:
  the bundler writes values into C source without escaping it.
- The build logic adds the values to the environment variables .NET for iOS compiles into the app,
  the ones `--setenv` in `MtouchExtraArgs` adds, after its `_ParseBundlerArguments` target. They
  are in the app, not in its launch, so a simulator app an IDE starts gets them too. An ordinary
  IDE device build gets none of these simulator values: there, `localhost` is the device itself.
  Lot 8 supplies a physical head's own environment only to its scoped device build. A variable of the same
  name set by the project is replaced, since the bundler refuses a name given twice. Neither the
  target nor the item is public: after the build, the build logic checks that the bundler's options
  carry every value, in the format of .NET 10 or of .NET 9, and warns (`UNOASPIRE104`) naming the
  ones they do not. It checks only a build that writes those options itself: not the outer build of
  several runtime identifiers, not a build paired to a Mac, and not one that makes no app bundle.
- A changed value changes the bundler's options, whose hash makes .NET for iOS run the trimmer
  again, so an incremental build carries it. Each AppHost run changes the telemetry relay id, so
  the first build of a run does that work once.
- An API that redirects `http` to `https` sends the simulator to the untrusted certificate, as on
  Android.
- No `WithOtlpExporter()`: its telemetry goes through the dev server, as on Android.
- On a Mac with Xcode 26.6 and the iOS 26.0 workload pack, the head ran the app, which reached the
  API over `http` and sent its telemetry, and a XAML change reached it through Hot Reload. With
  Xcode 27.1 and the 27.1 pack, Hot Reload did not apply to the app the head started: not
  root-caused. *Unproven:* App Transport Security for `http` to the host.

### Physical-device heads (lot 8)

This is the name-first, optional-ID device-head contract added by [PR #3337](https://github.com/unoplatform/uno.extensions/pull/3337). The manual phone runs recorded in lot 7 remain historical transport evidence. The explicit-ID dashboard runs below exercised orchestration, GET/POST, logs, traces and launcher stop; the name-only verification below covers implicit hardware selection.

- **API and identity.** `AddAndroidDevice([ResourceName] string? name = null, string? deviceId = null)` and
  `AddiOSDevice([ResourceName] string? name = null, string? deviceId = null)` return separate device resources. Defaults are
  `<app>-android-device` and `<app>-ios-device`. Distinct explicit names allow multiple heads of
  the same platform and project, each with independent references, waits and environment.
  `AddAndroidDevice()` / `AddiOSDevice()` use default names and implicit selection;
  `AddAndroidDevice("phone")` / `AddiOSDevice("phone")` change only the resource name.
  Pin hardware with `AddAndroidDevice(deviceId: serial)` / `AddiOSDevice(deviceId: udid)`, or
  supply both `name:` and `deviceId:`. Multiple heads require distinct names; pin IDs to bind each head to a particular device.
  An omitted/null ID requests implicit selection; reject explicitly blank IDs and duplicate names
  with actionable diagnostics. A single eligible device is selected automatically; several open
  the dashboard picker (see [Mobile target picker](#mobile-target-picker-all-four-mobile-heads)); none fails with
  guidance to connect one or pin an ID.
  Recommend IDs from local AppHost configuration rather than hard-coded machine-specific values.
- **Android selection.** With no ID, consider only authorized USB physical phones, excluding
  emulators and paired Wi-Fi targets. For pinned selection, use the exact authorized serial listed
  by `adb devices`; paired Wi-Fi requires this explicit `deviceId`. Never apply the
  emulator flag `AdbTarget=-e` or rewrite loopback to an emulator address. No cleartext policy is
  required or generated for the relay route.
- **iOS selection.** With no ID, consider only available physical iOS devices, excluding simulators.
  An explicit ID is the hardware UDID, not a simulator name or simulator UDID. Require macOS,
  Xcode, device pairing/trust, Developer Mode, and valid app signing/provisioning for that phone.
  Device builds target hardware. Do not reuse simulator discovery, simulator runtime selection or
  `simctl terminate` for device heads. `AddiOSSimulator()` and `WithDevice(...)` keep their API; their
  implicit selection follows the Mobile target picker.
- **Lifecycle.** Both device heads require explicit start and are run-only, excluded from publish
  deployment manifests. Start builds and deploys to the selected hardware. Stop (including AppHost
  shutdown) ends the AppHost-owned launch tooling. It must not promise termination of the installed
  app on physical hardware; the app may remain running after the tooling exits.
- **Build and environment isolation.** Scope phone builds, artifacts and environment to the head.
  Two named heads using the same TFM must not consume or overwrite one another's baked values or
  launch an artifact built with another head's configuration. Serialize shared project build work
  where needed. Never expose a phone head's environment through the ordinary per-TFM IDE import;
  ordinary IDE builds receive no automatic physical-head injection, even while AppHost runs.
  Preserve existing WebAssembly/emulator/simulator behavior. Debug-only, non-publish guards and
  lease cleanup apply to device environment delivery too.
- **Services and telemetry.** Referenced loopback HTTP(S) services use the lot 7 allow-listed relay;
  OTLP uses the existing telemetry relay with dashboard credentials kept host-side. The phone must
  reach the Uno dev server over a reachable host address/network or paired-device connection.
  Deployment connectivity alone is insufficient. Non-loopback service endpoints remain direct.
  There is no cleartext, emulator-address or direct-loopback fallback. Disabled DevServer plus a
  loopback reference fails with actionable guidance. Existing relay limits and the unencrypted
  dev server trust boundary still apply; host-side HTTPS does not secure the phone-to-host leg.
- **Diagnostics.** Explain missing/unauthorized devices, unreachable dev server and signing errors
  without logging secrets, tokens, environment values or secret-bearing command lines. Client
  artifacts are readable by anyone who has them; backend secrets must not be baked into them.

**Historical explicit-ID USB verification ([#3337](https://github.com/unoplatform/uno.extensions/pull/3337)):** On a Pixel 10 Pro and a paired iPhone, disposable native .NET apps
used the Uno client build targets and the AppHost device APIs with explicit hardware IDs. Each harness published the
real head pre-start event, executed the resolved SDK run command and read back the head-scoped
environment value from the running app. Android selected the phone while an emulator was also
online; iOS signed for hardware with an existing development profile. The iOS smoke used a
one-run `ValidateXcodeVersion=false` override because Xcode 27.2 did not match the installed
workload; this is not a product setting or a supported-toolchain claim. These initial smokes did not drive the dashboard or make a service request.

**Historical explicit-ID dashboard and relay verification ([#3337](https://github.com/unoplatform/uno.extensions/pull/3337)):** In a separate run, the Aspire 13.6.5 dashboard's
Start button for each named head, configured with an explicit hardware ID, deployed a disposable Uno app to the USB-connected Pixel and
iPhone. Both builds had `uno-relay.invalid` service addresses. A backend bound exclusively to
`127.0.0.1` received each phone's unique GET and POST, including its matching POST body. The
live dashboard's **Structured logs** displayed each resource's `GET_POST_OK` marker; **Traces**
displayed GET and POST under each resource. No host-side probe request or fake OTLP receiver was
used. The app used Uno 7.0.29; the DevServer selected by the CLI on this Mac was 7.1.0-dev.671.
The iOS toolchain caveat above applies. USB was used for deployment; this is not a Wi-Fi-only
deployment test or proof that the phones' DevServer connections traveled over USB.

The dashboard's Stop button ended each SDK launcher. Aspire described each exit (143/SIGTERM)
as unexpected, and both phone apps continued sending requests until cleanup. Stopping a head
is therefore not a substitute for closing the app on the phone. Both test apps were uninstalled.

**Name-only USB verification:** `AddAndroidDevice("pixel")` and `AddiOSDevice("iphone")` were started from the dashboard without IDs. The Pixel was selected with an emulator online; the iPhone was selected with Xcode. The loopback-only backend recorded GET and POST with each phone’s marker and matching POST body. Each resource reported success in Structured logs and GET/POST spans in Traces. The iOS harness used the same one-run Xcode version-check override noted above. Zero-argument registration was unit-tested; a separate zero-argument hardware run and paired Wi-Fi deployment were not tested.

**Acceptance checklist:** zero-argument, name-only, named `deviceId`, default-name and multiple-named-head
coverage; zero-device failures and non-interactive multiple-device failures; USB-only Android implicit selection excluding
emulators and Wi-Fi; physical-only iOS implicit selection; explicit-start/run-only metadata; exact Android serial selection including paired Wi-Fi
and absence of emulator flags; hardware iOS selection/signing diagnostics; isolated build outputs
and environments for two heads sharing a TFM; no ordinary IDE phone injection; loopback relay and
non-loopback direct routing; OTLP credential isolation; unchanged pinned-simulator behavior; stop cancels
launch tooling without claiming hardware app termination. Repeat real-device GET/POST and OTLP
smokes through the name-first public APIs, covering implicit single-phone selection and explicit IDs,
recording Android USB/pinned Wi-Fi and iOS prerequisites separately.

## Out of scope

- A WinAppSDK head of its own or a Mac Catalyst head.
- Publishing or deploying an Uno head through Aspire. This is the local development loop only.
- Booting an iOS simulator from the AppHost: `dotnet run` launches on the selected UDID.
- A server-side service defaults project: the Aspire template covers it.
- Evaluating the project to find its target frameworks.

## Open questions

1. **WebAssembly traces and metrics.** A browser's logs reach the dashboard; its traces have not
   been verified, and it exports no metrics: a periodic metric reader has not been tried without a
   background thread.

## Lots

Dependency-ordered. Lots 1 to 4 go out as three pull requests, cut by what a reviewer checks
rather than by head:

- **Client package**: lot 1.
- **AppHost package**: lots 2, 3 and 4 without the baking, so the three heads run as processes
  and the WebAssembly and Android apps have no address yet.
- **Baking the environment**: the rest of lots 3 and 4, the values file and the client package's
  build logic that reads it.

Later lots are one pull request each.

1. **Client package.** `Uno.Extensions.Aspire`; the `Properties` key read by `AddKiotaClient`;
   header redaction in `DiagnosticHandler`; the size measurement. The how-to under `doc/Learn/`
   ships with the last of the three pull requests, once it can show the whole feature.
2. **AppHost package, desktop.** `AddUnoProject`, `AddDesktop`, `WithTargetFramework`,
   `WithLaunchProfile`, the start and stop behavior.
3. **AppHost package, WebAssembly.** Opens with the baking spike. `AddWebAssembly`, the values
   file and the client package's build logic that reads it.
4. **AppHost package, Android emulator.** `AddAndroidEmulator` (its original HTTP-only rewrite is superseded by lot 7).
5. **Feature and template.** An `Aspire` entry in `UnoFeatures` and a template option. Both live
   in other repositories and follow the packages.
6. **Telemetry through the dev server**, for every head.
7. **API calls through the dev server.** The add-in's `HttpRelayProcessor`, the app's
   `DevServerHttpHandler`, the relayed addresses and relay file of the Android emulator head, replacing its direct loopback addresses.
8. **Device heads.** Physical Android and iOS devices, on the relay of lot 7.

Lots 1 and 2 are enough to run an app's desktop head with its backend in one step. The iOS simulator
head (`AddiOSSimulator`, `WithDevice`, the bundler hook) follows lot 6, before lot 7: it shares
the host's loopback, so it needs no relay. Its bundler hook is what a physical iOS device head
(lot 8) uses to write the environment into the app.

## Tests

- `Uno.Extensions.Aspire.Tests` runs `UseAspire` on a host with stub handlers and a
  loopback server: which address a request goes to, how many attempts it makes with and without
  Kiota, what is exported, and what `DiagnosticHandler` logs.
- `Uno.Extensions.Aspire.UI.Tests`, a runtime test, checks that the injected address wins on Uno's
  own host builder, the one apps get, before and after the settings are added.
- `Uno.Extensions.Aspire.Hosting.Tests` works on the application model with endpoints allocated by
  the test: run arguments and environment, target frameworks, the build lock with a real
  `dotnet build` of a project that builds instantly, what is written into the app and logged, and
  when the file is removed.
- `Given_HttpRelayForwarder` and `Given_HttpRelayProcessor`, in `Uno.Extensions.Aspire.Tests`, run the
  add-in against a loopback server and a relay file the test wrote: what is forwarded, what is
  refused, the rewritten `Location`, the limits, and that answers go out one at a time.
  `Given_DevServerHttpHandler` runs the app's handler against a stand-in for the connection: a
  placeholder is relayed and another host is not, cancellation, a dropped connection, the wait for
  a connection, overlapping requests, and the span.
- `Given_AppBuildLogic`, in the same project, runs the client package's build logic with MSBuild in
  a process, on a project that stands in for the app, against the file the AppHost wrote.
- The end-to-end test, below, is the only one that starts an AppHost: the packed packages, a dev
  server, an API and the app's desktop head, as a developer runs them.

### End-to-end test with a real AppHost

The projects above work on the application model or on stand-ins. What they cannot see is the
packages as they ship, started together: the AppHost package finding a dev server, building and
starting a head, the client package finding the API in the environment it was given, and the
telemetry reaching the dashboard. `testing/AspireE2E` and `build/test-scripts/aspire-e2e.py` cover
that, in the `Aspire_E2E` stage of the pipeline.

**The sample.** `testing/AspireE2E/AspireE2E.sln` holds an AppHost, an API and a probe app.

- `AspireE2E.AppHost` adds the API on fixed ports, the app with `AddUnoProject`, and one head per
  entry of `E2E_HEADS` (the desktop head so far), each with a reference to the API and three
  values of its own: a loopback address that is not a service, an external address, and an alias
  of the API's endpoint. It also writes each resource's log and every state change to files, so a
  run leaves them behind, up to the last lines a resource writes as the AppHost stops. The API's
  ports are set in code and the dashboard's addresses come from the script, since
  `launchSettings.json` files are not checked in.
- `AspireE2E.Api` records what it saw of every request and serves it at `/e2e/state`.
- `AspireE2E.App` runs a battery of calls at start, posts the result to the API (`/e2e/report`)
  and writes it to its console, then sends a heartbeat every three seconds. The records the app
  and the API exchange, the bodies the probe sends and the key of the API's hit counts are in
  `Shared/Contracts.cs`, compiled into both.
- The app's `appsettings.development.json` gives the API an address on port 1, where nothing
  listens. The app loads it in the Development environment the AppHost sets, so every call that
  gets through proves that the addresses the AppHost passes win over the app's own configuration.
- The sample has its own solution file because the AppHost takes the dev server of the nearest
  solution above the app: without one it would be the repository's.

The probe is a superset of what the desktop head runs: it also has the checks `T40` to `T46`, which
only a head whose calls go through the dev server relay runs, the client without resilience handler
that `T45` uses, and the API's `/e2e/reset`, which the test script of a relayed head calls before
the battery of a restarted app. The Android emulator head of
[unoplatform/uno.extensions#3342](https://github.com/unoplatform/uno.extensions/issues/3342) is the
only one that runs them. The app's Debug build sets the Development environment itself on Android
only, as the Uno template does: the AppHost does not write `DOTNET_ENVIRONMENT` into an app.

**Packed packages only.** The sample has no project reference into `src/`. Its
`Directory.Build.props` reads `PackedPackages.props`, which the script writes and which is not
checked in: the run's inputs, that is the version under test, the folder of the packages and the
heads under test (`AspireE2EHeads`). The version goes to `UnoExtensionsVersion`, from which the
Uno SDK takes every implicit `Uno.Extensions` package, and to the two Aspire packages. The app adds
the target framework of a head that needs a workload of its own (Android) only when
`AspireE2EHeads` names it. The script also writes the sample's `NuGet.config`, not checked in
either: the repository's feeds, and the folder of the packages as the only source, through package
source mapping, of each package it holds, so a feed that has a package of the same id and version
is never used for it. Files and not command-line properties, because the AppHost builds the head
itself and the dev server loads the app's project. A build without them fails with a message that
names the script. The script checks in each project's restored assets that every package the folder
holds was taken at that version, and refuses a version the NuGet cache holds with other content:
NuGet takes a version it has already extracted, whatever the sources say.

The sample is in no solution filter, so the package build does not compile it, and none of its
assemblies is named `*.Tests.dll` or `*.AotTests.dll`, so the package stage's test run does not
pick it up. A new advisory of one of its packages is a warning, not an error, so it does not fail
the run.

**The script** is the same on the build agent and on a developer machine (Linux and macOS):

```bash
# The packages of the Packages stage, or any folder of packed packages
python3 build/test-scripts/aspire-e2e.py --packages <folder> --trust-dev-certificate

# Pack this checkout first, under a version never used before
python3 build/test-scripts/aspire-e2e.py --pack 255.255.255.255-e2e.1 --packages <new folder>
```

It needs the .NET 10 SDK with `dnx`, the Aspire CLI of the AppHost's Aspire version, a trusted
development certificate and, on Linux, a display (`xvfb-run`). The five ports come from
`ASPIRE_E2E_DASHBOARD_PORT`, `ASPIRE_E2E_OTLP_PORT`, `ASPIRE_E2E_RESOURCE_PORT`,
`ASPIRE_E2E_API_HTTP_PORT` and `ASPIRE_E2E_API_HTTPS_PORT`; one that is not given is a free port.
The script:

1. finds the packages (or packs them, refusing a version or a folder already used), writes
   `PackedPackages.props` and `NuGet.config`, and builds the sample;
2. downloads the dev server's CLI, so that the two minutes the AppHost gives the dev server to
   register are not spent on it;
3. starts the AppHost's assembly, so the process it started is the AppHost itself, without
   `DOTNET_ENVIRONMENT`, which the head would inherit, and waits for the head's report at the API.
   It stops waiting as soon as the AppHost exits, the API or the dev server ends, the head ends, or
   the app writes that it cannot go on (`E2E|STARTUP|FAIL`, `E2E|PROBE|FAIL`, `E2E|REPORT|FAIL`),
   which it quotes with the 20 lines after it. At a timeout it gives the last state of each
   resource and the check that began and did not end;
4. runs the checks below, each recorded on its own, so one failure, or a bug of one check, does
   not hide the others;
5. stops everything, in every case: a failed check, an exception, the time limit (`--timeout`,
   30 minutes by default) and a signal all end in the same clean-up, which stops the AppHost and
   then ends, by process id, whatever the run started and is still there. Should the run not end 3
   minutes after its time limit, a watchdog cleans up, writes the summary and exits with 124.

Only processes of the run are ended: the AppHost, the processes that name it as the one they watch
(the orchestrator, the dev server), and their children. The API takes the process ids the app
reports from a request header, unauthenticated, so the script adopts a reported id only when it is
in that tree or its command line holds the project folder of this checkout's API or app (not the
AppHost's, nor the sample of another checkout), and never its own process, one of its ancestors or
the first process. A head whose app runs elsewhere (an emulator) is marked `host_process: False`
and its id never reaches the process checks.

Logs go to `--output`: each step's log (the build's log and binary log, the dev server CLI's, the
Aspire CLI's calls), the AppHost's log, one log per resource, the resource states, the report, the
API's state, the traces and logs read from the dashboard, and a summary. The report carries only
the variables the checks compare, by name. The exit code is 0 when every check passed, 1 when one
failed, 2 when the run could not start, 124 at the time limit, and 128 plus the signal's number
when a signal ended the run. `--fail-check T05` makes the probe fail that check, which proves that a
failed check fails the run.

**The checks**, for the desktop head:

| Check | What it proves |
| --- | --- |
| The sample builds against the packed packages | Every package of the folder is restored at the version under test. |
| The battery of calls | The 34 checks `T00` to `T33` all ran and passed; none may be not applicable. See below. |
| No call needed another attempt | The first call (`T00`), the report and the heartbeats got through the first time: on a head that calls the API on the same machine, a retry hides what would otherwise fail. Read from the head's log once that check passed, and from the heartbeat failures the API recorded. |
| What the app received | The app's own environment holds the API's two addresses, the three values of the AppHost unchanged, `OTEL_SERVICE_NAME` as the head's name, an OTLP endpoint, `DOTNET_ENVIRONMENT` as the AppHost set it, and no relay id. |
| What is written into the app | Nothing: the desktop head has a process environment, so `obj/uno-aspire` has no values file. |
| The head's log | The build's output and the app's console reach the head's log on the dashboard. |
| The dev server | The `uno-devserver` resource is `Running`; the process and port the AppHost reports using are a process of the run listening on that port, and the port the head was started with. |
| Telemetry on the dashboard | The app's traces are on the dashboard with the API's span as the child of the app's, and the app's logs are there. Read with `aspire otel`. |
| Stopping the head closes the app | After `aspire resource app-desktop stop`, the app's process, which the report must name, is gone and its heartbeat has stopped. |
| The head starts again | After `aspire resource app-desktop start`, a new process of the app calls the API. |
| Stopping the AppHost stops everything | After `aspire stop`, the AppHost has exited with 0 and so has every process of the run: the orchestrator, the dev server, the API and the app. |
| Nothing is left in the app | No `.proj` file in `obj/uno-aspire`. For the desktop head this cannot fail; it is in place for the heads that write one. |

The battery covers the typed, Kiota, Refit and plain `IHttpClientFactory` clients, the
`https+http` and `http` logical addresses, methods, headers, status codes, retries (a GET that gets
503 is sent four times, a POST once), redirects, bodies up to 17 MB, chunked and streamed bodies,
cookies, 20 and 40 calls at once, cancellation, the 10 s attempt timeout, and the trace context.
Each check asserts on the desktop head what it can see there, which is at times what the platform
handler does rather than the relay:

| Check | On the desktop head |
| --- | --- |
| `T04` HEAD | The `Content-Length` the API states, 4321, reaches the app. |
| `T09`, `T10` redirects | The handler follows them to the path asked for. A foreign `Location` is left to the relayed heads, which pass it on as it is. |
| `T22` gzip | The API compresses without being asked and the handler leaves the body as it came: decompressed in the app, it is the API's text. |
| `T27` cookies | Both `Set-Cookie` headers reach the app, a `Cookie` header set by the app reaches the API, and the handler sends the API's cookies back. |

The content of the values file and the relayed checks `T40` to `T46` need a head without a process
environment whose calls go through the dev server: see *The Android emulator head* below. Not
covered yet: Hot Reload, which needs an edit of the app's source during the run and a way to tell
a late update from a lost one; and whether the app connects to the dev server, which its log does
not show at the level the sample runs it.

**The circuit breaker.** The typed client's standard resilience handler opens its circuit when a
tenth of at least 100 calls fail within 30 seconds, and a call refused by an open circuit would
fail a check that has nothing to do with it. On a head that calls the API directly the battery
provokes seven handled failures (`T07` one 500, `T08` five 503, `T30` one timeout). Before `T31`
the battery has made about 70 calls, under the 100 the circuit needs; with the 40 calls of `T31`
it has made about 110, of which the seven are under a tenth. On a slower machine fewer calls fall
within one 30-second window, which keeps it further from opening. The 31-second pause before `T40`
stays in the relayed part of the battery, where the provoked failures are over a tenth.

The report is the one call the run depends on, so the app sends it again, up to five times six
seconds apart, which is longer than the five seconds a circuit stays open. On the desktop head that
retry fails the run (see above); it is there for the relayed heads.

**Aspire versions.** The sample's AppHost is on Aspire 17.0.0, so the test covers the AppHost
package, which is built against Aspire 13.6.5, running on 17.0.0. Aspire 17 takes its orchestrator
and its dashboard from the Aspire CLI's bundle, so the CLI of the same version must be installed;
the script fails when the two differ, or when the AppHost's `Aspire.Hosting.AppHost` reference is
of another version than its SDK. There is no second run on 13.6.5: the version is part of the
AppHost project's SDK reference, which cannot be a property, and a second AppHost project is not
worth what it would add while 17 is the version new apps get.

**The stage.** `Aspire_E2E` depends on `Determine_Changes` and `Packages`, and downloads the
`.nupkg` files of the `NuGet_Packages` artifact, so the test runs against the packages that would
be published and nothing is built twice. It runs on every build that is not a pull request, and on
a pull request that changes the Aspire, Http or Hosting packages, the package versions
(`src/Directory.Packages.props`), `global.json`, the sample, the script, the Aspire end-to-end
stages or the templates their jobs run, or whose diff cannot be read (`aspireChanges` in
`stage-determine-changes.yml`): it starts a real
AppHost, which unrelated pull requests do not need. No publishing stage depends on it, so it does
not gate publishing. The job runs on Linux: it installs the .NET SDK and the Aspire CLI of the
template's `AspireCliVersion`, unpacks the CLI's bundle with `aspire setup` in the same retried
step, runs the script under `xvfb-run` with `--trust-dev-certificate` and `--timeout 1800`, and
publishes the output folder in every case, one artifact per attempt. Its timeout, 60 minutes, is
above the script's own, which is the one that cleans up.

**Another head** is four changes:

1. an entry in the script's `HEADS` table: the resource's name, the name the probe reports under,
   whether its calls are relayed, the checks expected, the checks that may be not applicable, the
   values file expected, whether it starts with the AppHost, whether its app is a process of
   this machine (`host_process`), where the app runs and how the script reaches it (`device`:
   `None` on this machine, `android-adb` on an emulator through adb, whose system log is the
   app's log), whether stopping the head ends the app (`stop_closes_app`), and how long a start
   of the head may take (`start_timeout`, `None` for the default). A device kind other than these
   needs a driver of its own in the script (finding the device, the app's processes, the app's
   log); only a head with an app log runs the nightly checks that read it, dev server loss and the
   lease;
2. a case in the AppHost's `Program.cs`;
3. its target framework in the app's project, added when `AspireE2EHeads` names the head if its
   build needs a workload of its own;
4. its platform files under the app's `Platforms` folder, and its name in the probe's
   `Probe.Head`.

The API, and the checks of the report, the telemetry, the stops and the clean-up do not depend on
the head.

#### The Android emulator head

Issue [unoplatform/uno.extensions#3342](https://github.com/unoplatform/uno.extensions/issues/3342).
The same sample, script and probe, with `--head android`: the AppHost adds
`AddAndroidEmulator()`, so the app's calls to the API and its telemetry go through the dev server
relay. It is the only head that relays today: the iOS simulator calls the host directly, and the
device heads of lot 8 are not in the sample.

```bash
python3 build/test-scripts/aspire-e2e.py --packages <folder> --head android \
  --android-emulator emulator-5554 [--nightly]
```

- **The emulator is not the run's.** The script needs a running emulator and takes it from
  `--android-emulator`, from `ASPIRE_E2E_ANDROID_EMULATOR`, or as the only `emulator-<port>` that
  `adb devices` lists; it never lists a phone. The AppHost pins the head to it (`WithDevice`), so
  the head never asks which target to use. The run leaves the emulator running and the app
  installed, closed. Booting and stopping the emulator are the CI wrapper's.
- **The app's Android build only where it is tested.** The app adds `net10.0-android` when
  `PackedPackages.props` names the head (`AspireE2EHeads`), so the desktop run needs no Android
  workload. The manifest has no cleartext or network security setting: the app opens no connection
  to the API.
- **No display.** On Linux the desktop head needs `xvfb-run`; the emulator head does not, since the
  app draws on the emulator, and the script does not ask for one.
- **Processes.** The head is `host_process: False`: the app's process id is the emulator's, must be
  a valid id, and is checked with `adb shell pidof`, never against the machine's process table nor
  adopted as a process of the run. adb's server serves every device of the machine and outlives
  whoever started it, so it is never counted as a process of the run either.
- **Clean-up.** Besides the desktop head's, and even when the run ends before the AppHost starts:
  the app is closed on the emulator (it stays installed), the dev servers the script started are
  stopped by their process, and so is its reader of the emulator's log.
- **Logs.** The emulator's system log from the start of the run (`logcat.log`), beside the files of a
  desktop run.

**What it checks, besides the desktop head's checks.**

| Check | What it proves |
| --- | --- |
| The battery of calls | `T00` to `T33` and the relayed checks `T40` to `T46`, all through the relay: a placeholder the AppHost did not list is refused (`T40`), so is a listed host under the other scheme (`T41`), a `Host` header the app sets is not forwarded (`T42`), a synchronous `Send` (`T43`), a client outside the factory cannot resolve a placeholder (`T44`), bodies of exactly 16 MB pass and one byte more does not, both ways (`T46`). `T31` sends 40 calls at once to a barrier at the API, which holds them until 32 are held at once: exactly 32 are answered, all of them held at the barrier, and the other 8 are refused with the relay's message (see below). `T45`, a call the dev server gives up on after 100 s, runs nightly only. |
| What the app received | The API's addresses are placeholders under `.uno-relay.invalid`, the alias keeps its path and query on the placeholder, the loopback value that is not a service does not reach the app, no value holds `localhost`, `127.0.0.1`, `[::1]`, `10.0.2.2` or the machine's own address, no URL names a host that is neither a placeholder nor the expected external one (`example.com`), the app has a relay id for its calls and one for its telemetry, and no OTLP endpoint. Two reported names that differ only by case fail the check, since one would hide the other. The probe reports these variables whatever the case of their names, which the AppHost writes in upper case for Android. `DOTNET_ENVIRONMENT` is not compared: the AppHost writes no such variable into the app, whose Debug build runs in Development by itself (`App.xaml.cs`), which the report's environment shows. |
| What is written into the app | `net10.0-android.v1.values.proj` in `obj/uno-aspire`, read item by item: no name but those the AppHost is expected to write (any other fails, an `OTEL_EXPORTER_OTLP*` name or a value holding `x-otlp-api-key` first), no two names that differ only by case, no address of the host or of no placeholder, and a relay id that is a bare GUID. An expected name the file lacks is reported by the check of what the app received; a name the list lacks, such as a new variable from an Aspire upgrade, fails the run until it is added to the list, since a value baked into the app that nothing checks is what this check is for. |
| The relay file | The AppHost's file for that id maps each placeholder to the API's own address on the host, nothing else, and only its owner can read it. |
| Telemetry on the dashboard | As for the desktop head; the app's spans and logs reach the dashboard through the dev server. |
| Stopping the head | `dotnet run` deploys and stays attached; stopping the head ends it and leaves the app running on the emulator. The script records which, and does not fail on it. |
| The head starts again | A new process of the app calls the API, deployed again. |
| Stopping the AppHost stops everything | As for the desktop head, and the head's relay file is removed. |
| Nothing is left in the app | No `.proj` file in `obj/uno-aspire`: here the head did write one. |

**Nightly only** (`--nightly`), for the checks that take minutes:

| Check | What it proves |
| --- | --- |
| `T45` | The dev server gives up on a call after 100 s, the app gets an `HttpRequestException` after 98 to 106 s, and the API sees the request aborted. |
| The battery of the restarted app | The app started again runs the whole battery again and passes. The script resets the API's records (`POST /e2e/reset`) before the start, since checks such as `T08` and `T12` count the API's hits, which would otherwise add up across both launches. |
| Dev server loss | Two rounds, while the AppHost runs: the script kills the dev server this AppHost started (checked by its `--ppid`), waits for three failed heartbeats in the app's log, and starts a dev server on the same port itself, as a developer would: the AppHost's `uno-devserver` resource does not start one again. Once the replacement listens, the script writes a line into the emulator's log, on the emulator's clock, which splits the round's failed beats into those that failed before it listened and those that failed after (by when they failed, since a beat waits up to 5 s for a connection and the first one through the replacement may have started before it listened). A round ends at the app's first heartbeat answered again, as its log says, and not at the first one the API sees: the API can get a beat whose answer the app then loses. Every failed beat must be an `HttpRequestException` saying the dev server is not connected or that its connection closed before the answer arrived, in under 9 s; the relay's time limit and the dev server's refusals fail the round, and the app must relay again within 5 minutes of the replacement listening. For each failed beat, `loss.json` records whether the API received it (by the app's process id and the beat's number); a failed beat the API received is reported as a warning on the run, and does not fail it yet (see below). `loss.json` is written after every round, and also when a round ends half-way (`recovered: false`). A manual run on Windows saw a `TimeoutRejectedException` after 10 s instead on 2 kills of 4; each nightly run counts it again. No wait of a round watches the run's dependencies, which fail as soon as `uno-devserver` ends: here it ends on purpose. |
| The lease | After the AppHost stops and removes its relay file, the app (relaunched if it ended) is refused for want of a lease by a dev server on the port it knows, which the script starts. The AppHost then starts again and starts the head for an emulator that does not run: the start writes a new relay id into the values file and a relay file for it, whose build then fails to deploy, while the app of the first start keeps running with its old id. The new id must differ from the old one, its relay file must exist and pass the relay file's checks, the old id's file must stay removed, and the old app's calls must still be refused for want of a lease, with no call of the app at the API of the second start and no call failing otherwise. What this covers is a removed relay file; a lease that expires because an AppHost stopped renewing it is the unit tests'. The AppHost's second start is then stopped like the first, and its values file and relay file must be gone. |

**Per pull request or nightly.** On a developer machine with the emulator already booted, the
per-PR run takes 3 to 4.5 minutes, of which the battery takes 70 to 90 s; the nightly run takes
9 to 10 minutes: `T45`'s 100 s in each battery, a second deploy and battery, two loss rounds and
the lease. The CI job also provisions and boots an emulator. Dev server loss and the lease are also
the checks most likely to vary between runs, which a nightly schedule shows over time without
failing a pull request that did not cause it.

**A failed beat the API received.** In every dev server loss round of the manual runs, the first
heartbeat through the replacement dev server failed within about 2 s with
"the dev server connection that carried the request closed before its answer arrived", although
the API had received it, and the next one went through. The relay's rule above is that a request
the service ran is never reported failed for a connection that closed before it was sent; this
request was sent on the new connection, which did not close: the client reports that it reconnects
from inside the send, and the relay takes that as the loss of a request it had already marked as sent
([#3348](https://github.com/unoplatform/uno.extensions/issues/3348)). The nightly run counts these
beats and warns on them rather than failing, until that is fixed.

**`T31` and the relay's slots.** `T31` proves the relay's limit of 32 calls of one app at once
with a barrier at the API. Its 40 calls go to `POST /e2e/barrier`, under a group the probe makes up
for each run of the check. The API holds each call of the group until 32 are held at once, keeps
them held 1 s longer, then releases them together; a call that arrives past the 32nd goes straight
through. When fewer than 32 arrive, it releases them 5 s after the first, and `T31` fails, saying
how many were held at once. Each answer says whether that call was held, whether the barrier was
full when it released, and how long the API held it.

- On the relayed head, the relay's 32 slots are all taken by calls held at the barrier, so the
  other 8 are refused at once with the relay's message ("already relays 32"). The check asks for
  exactly that: 32 answered, all of them held at a full barrier, none past it, 8 refused, no other
  failure. A relay with fewer slots never fills the barrier and fails it; a relay with more answers
  more than 32 and refuses fewer than 8.
- On the desktop head, with no relay, the barrier fills with 32 calls and the other 8 pass straight
  through: all 40 answered, none refused.
- What no longer depends on timing: when each call reaches the API, up to the 5 s hold, and how
  many are answered, which an exact count of an earlier version (32 answered, 8 refused, with a 4 s
  delay) and a peak of calls at once after it both did. A run on a loaded machine had got 31
  answers and 9 refusals; another, at a load average of 95 to 211, got answers 13 to 26 s late.
- What is still assumed: the 32 calls reach the API within 5 s of the first; the 8 others reach the
  dev server within 1 s of the 32nd reaching the API, which they were sent with; each call's answer
  comes back within the client's 10 s attempt timeout, which the 5 s hold leaves room for; and no
  slot of the relay is still taken when `T31` starts. `T30`'s abandoned call frees its slot as its
  call to the service is cancelled (`HttpRelayForwarder.Cancel`, then the `finally` of
  `ForwardAsync`), and `T30` ends only once the API saw that abort; a slot freed later than that
  would fill the barrier with 31 and fail the check. The 31 answers of the loaded run above fit
  that case, which the check now reports as such rather than as a count. A pause before `T31` was
  tried and is not kept.

**Watching the app on the emulator.** Every wait while the app should run also checks, through
adb, that the emulator still answers (`adb get-state`), and that the app's process, once its start
line is in the log, still runs: a crash fails the run at once with the app's and the runtime's lines
from `logcat.log`, instead of when the wait times out. The start line counted is the first after a
line the script writes into the emulator's log when the wait begins, so a line of an earlier start
or run is never taken. An `AndroidRuntime` or tombstone line naming the app's package fails it even
before its start line. One `pidof` that does not answer is not enough: the process must be missing
twice in a row. When the reader of the emulator's log (`adb logcat`) ends, the waits that read the
app's log fail rather than wait on a file that no longer grows. A failed run's summary adds the
emulator's `adb get-state` and the last 80 lines of `logcat.log` about the app or a crash, and the
logs of the AppHost's second start and of the last dev server the script started.

**Settings come from the arguments.** `E2E_SLOW_CHECKS`, `E2E_FAIL_CHECK` and the AppHost's other
settings are removed from the environment the script passes on and set only from its arguments, so
a value left in a developer's shell does not reach the AppHost. The probe runs `T45` only for `1`
or `true`.

**What the run had.** `summary.txt` ends with the machine's cores, load average and memory, and the
emulator's cores and memory, as the battery starts; a call of `T31` whose time beyond the API's
hold, or a transfer of `T46`, took over half the client's 10 s attempt timeout is reported as a
warning, which shows a loaded agent before the checks fail.

**The CI job.** `build/ci/stage-aspire-e2e-android.yml`, on `ubuntu-24.04` with KVM, through
`build/test-scripts/aspire-e2e-android.sh`: the app builds with the agent's Android SDK, installed
by `uno-check`, and the Android workload 36.1.135, to which the job moves the `36.0.0-rc.2` that
`uno-check` 1.34.1 installs for the other lanes: an older workload than 36.1.118 builds the app
without the AppHost's values (`UNOASPIRE102`), which the script reports at once. The emulator and its system image (API 34, x86_64, 2 cores and 2048 MB) go into
an SDK of their own. Provisioning, creating the AVD (checked with `emulator -list-avds`), booting
and stopping the emulator are `build/test-scripts/android-emulator.sh`'s, which the runtime-test
lanes source too: a failure there exits with 3 and an error on the run, saying whether the emulator
died or did not boot in time, with the last 200 lines of its log. The helper's process id is the
emulator's own (the shell it starts in execs it), and the Aspire wrapper starts it in a session of its own
(`setsid`, which execs it in turn), so an emulator that acknowledges `emu kill` but does not exit
is killed after 30 s, with its process group. The helper sets no limit on `sdkmanager` by default,
which the runtime-test lanes keep; the wrapper gives it 20 minutes, and the download of the
command-line tools 3 attempts of 3 minutes. The emulator refuses an SDK folder without `platform-tools`
and runs the `adb` it finds there, so the wrapper links the agent's `platform-tools` into the
emulator's SDK rather than installing a second `adb`. The boot's own `logcat` is saved
before the test clears the log. The steps both Aspire jobs run before their test (the output folder
created first, the .NET SDK, the canary update, the packages, the Aspire CLI with `aspire setup` in
the retried install step) are `build/ci/templates/aspire-e2e-prerequisites.yml`'s, which holds the
Aspire CLI version. The output folder is published red or green as one artifact per attempt, with
the emulator's system log (`logcat.log`) and the emulator's own log. The builds of the run reuse no
MSBuild node or compiler server (`MSBUILDDISABLENODEREUSE`, `UseSharedCompilation`).

- The step runs the wrapper under `exec`, and the wrapper runs the script in the background and
  passes TERM and INT on to it, so a cancelled job still stops the AppHost and writes the summary,
  and the wrapper's exit trap still stops the emulator. The script writes `summary.txt` as soon as
  it is interrupted, before its clean-up. The job gives the step 4 minutes before the agent's
  second signal and 1 more before it kills it (`PROCESS_SIGINT_TIMEOUT`, `PROCESS_SIGTERM_TIMEOUT`,
  pipeline variables the agent reads as knobs), which covers the script's clean-up (up to about 3
  minutes) and the emulator's stop (up to about 1), and 8 before it ends the job
  (`cancelTimeoutInMinutes`), which leaves about 3 for publishing the logs.
- The budget at each limit: the command-line tools' download about 9.5 minutes, `sdkmanager` 20, the
  boot 10, the script's time limit 45 (60 nightly) and its watchdog's 3, the emulator's stop 1:
  88.5 minutes (103.5), which leaves 31.5 (46.5) of the job's 120 (150) for the steps before the
  wrapper, `uno-check` with the Android SDK first, and the logs.
- In `.azure-pipelines.yml`, the stage `Aspire_E2E_Android` runs on the same changes as the
  desktop stage (`aspireChanges`) and on every build that is not a pull request. An emulator is half an hour of an
  agent, which pull requests that do not touch Aspire do not pay. On `main` it overlaps the nightly
  run on purpose: the run of each merge names the commit that broke the test.
- `build/ci/aspire-e2e-nightly.yml` is a pipeline of its own, scheduled daily on `main` even with no
  new commit. It builds and signs no package: it runs the same job with `--nightly` against the
  `NuGet_Packages` artifact of the latest run of the `uno.extensions` pipeline on `main`
  (definition 112) tagged `nuget-packages-published`. The Packages job of that pipeline adds the
  tag as its last step, on a build that is not a pull request, once its packages were built,
  tested and published (`stage-build-packages.yml`); the download takes failed and partially
  succeeded runs too, so a red stage elsewhere in a run does not decide which packages the nightly
  tests, and a run that built no packages (documentation only) has no tag. The nightly fails when
  that run finished over 7 days ago, naming the run, its date and its commit: `main` has then
  published no packages for a week. A run that cannot be read fails it too; packages built from
  another commit than the one checked out are an information line, since that is most nights. It
  runs only once it is registered in Azure DevOps, and finds packages only once a run of `main` has
  added the tag.

**Aspire versions.** As for the desktop head: Aspire 17.0.0 for the AppHost and the CLI, with the
AppHost package built against 13.6.5. No run covers an AppHost on 13.6.5.

**Not covered.** An iOS build that carries a relay id, and the device heads, wait for lot 8 in the
sample. Hot Reload over the relay, as for the desktop head.

### Mobile target picker (all four mobile heads)

At Start, enumerate only the head's target kind. Select a single candidate automatically; when several are eligible, offer an Aspire dashboard choice before building or writing a relay lease. List running emulators and booted simulators first, so the target already in use is the top choice. The Android emulator head also offers installed AVDs that are not running; selecting one starts it (quick boot from its snapshot when it has one), waits up to three minutes for `sys.boot_completed`, and leaves it running when the head or the AppHost stops. While a selection is pending, a second Start or Restart of the same head is refused rather than opening a second picker. The head's log says when selection begins and names the chosen emulator or simulator; a physical device is not named, since its serial or UDID identifies a person's hardware. No candidates, canceled or invalid choices must never launch an arbitrary target. Non-interactive ambiguous starts must give pinning guidance. A configured device ID, emulator serial or simulator name/UDID bypasses the picker. Reevaluate an implicit selection at every Start; never let selection for one head affect another. Preserve physical-device build isolation and relay defaults.
