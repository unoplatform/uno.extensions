---
uid: Uno.Extensions.Aspire.Overview
---
# Aspire

[Aspire](https://aspire.dev) runs every part of a solution with one command: the API, its database, and the app that calls them. It tells each part where the others are, and it collects their logs, traces and metrics in one dashboard.

An Uno Platform app runs on several platforms from one project, and some of those platforms do not behave like an ordinary .NET process. This page explains how Uno.Extensions connects an Uno app to Aspire, and what changes on each target platform. To set it up, follow [How-To: Run an app with its backend under Aspire](xref:Uno.Extensions.Aspire.HowToAspire).

> [!NOTE]
> The AppHost API is experimental (`UNOASPIRE001`). The head API covers desktop, WebAssembly, the Android emulator, the iOS simulator and physical Android and iOS devices. Mac Catalyst and Windows (WinAppSDK) have no heads. Physical-device registration uses the name-first, optional-ID contract specified in lot 8. Dashboard runs verified GET/POST, logs and traces on USB phones, with explicit IDs and with name-only implicit selection; a zero-argument hardware run and Wi-Fi deployment have not been smoke-tested.

## Why an Uno app needs an integration

Three things stop an Uno app from joining an Aspire solution on its own:

1. **The AppHost cannot add the app.** Aspire's `AddProject` rejects a project that targets several frameworks, which every Uno app does.
2. **The app cannot use Aspire's service defaults.** The `ServiceDefaults` project Aspire generates depends on ASP.NET Core, which an Uno app cannot reference. Without it the app has no service discovery, no resilience and no telemetry in the dashboard.
3. **The environment does not reach every platform.** Aspire tells each part where the others are through environment variables on the process it starts. A browser has no process environment, and an Android or iOS app does not inherit the environment of the command that deploys it.

## The pieces

| Piece | Where it runs | What it does |
|---|---|---|
| `Uno.Extensions.Aspire` | In the app | `UseAspire()`: service discovery, resilience and OpenTelemetry on the app's host. Ships the build logic that writes Aspire's values into the app, and the bridge to the dev server. |
| `Uno.Extensions.Aspire.Hosting` | In the AppHost | `AddUnoProject()` and one method per platform (`AddDesktop()`, `AddWebAssembly()`, …). Builds and runs each platform as a resource, and delivers its environment. |
| Dev server add-in | In the Uno dev server | Ships inside `Uno.Extensions.Aspire`. Forwards the app's telemetry to the dashboard, and mobile heads' relayed API calls to the services. |
| `uno-devserver` | On your machine | The Uno dev server, for Hot Reload. The AppHost reuses the one already running for the solution, an IDE's for example, or starts one. |

Each platform the AppHost runs is called a **head**: `app-desktop`, `app-wasm`, `app-android`, `app-ios`, `app-android-device` and `app-ios-device` for an app named `app`. Give device heads distinct names to run multiple phones from the same project.

```mermaid
flowchart TB
    subgraph Head["A head of the Uno app"]
        App["App<br/>UseAspire()"]
    end
    subgraph Machine["Your machine"]
        AppHost["Aspire AppHost<br/>Uno.Extensions.Aspire.Hosting"]
        DevServer["uno-devserver<br/>Hot Reload and the Aspire add-in"]
        Files[("Values written into the app<br/>Relay files in your profile")]
        Dashboard["Aspire dashboard"]
        Api["API<br/>https://localhost:7123"]
    end
    AppHost -->|"builds and runs"| App
    AppHost -->|"starts or reuses"| DevServer
    AppHost -->|"writes"| Files
    App <-->|"dev server connection:<br/>Hot Reload, telemetry, relayed calls"| DevServer
    App -->|"API calls"| Api
    DevServer -->|"reads"| Files
    DevServer -->|"telemetry, with the dashboard key"| Dashboard
    DevServer -.->|"Mobile loopback API calls"| Api
```

## Code

The app calls `UseAspire()` on its host and names the API by the logical name the AppHost gives it:

```csharp
// App.xaml.cs
var appBuilder = this.CreateBuilder(args)
    .Configure(host => host
        .UseConfiguration(configure: config => config.EmbeddedSource<App>())
        .UseAspire()
        .UseHttp((context, services) => services
            .AddKiotaClient<MyApiClient>(context, name: "MyApi")));
```

```json
{
  "MyApi": {
    "Url": "https+http://api"
  }
}
```

The AppHost adds the app by the path of its project, then one head per platform. References are declared per head, because the address a head can use differs per platform:

```csharp
// AppHost Program.cs
var api = builder.AddProject<Projects.MyApp_Api>("api");

var app = builder.AddUnoProject("app", "../MyApp/MyApp.csproj");

app.AddDesktop().WithReference(api).WaitFor(api);
var wasm = app.AddWebAssembly().WithReference(api).WaitFor(api);
app.AddAndroidEmulator().WithReference(api).WaitFor(api);
app.AddiOSSimulator().WithReference(api).WaitFor(api);

// The browser calls the API from the WebAssembly head's origin.
api.WithEnvironment("Cors__Origin", wasm.GetEndpoint("http"));
```

`AddUnoProject` starts nothing by itself: only the heads appear in the dashboard. The AppHost has no `ProjectReference` to the app.

## How a head starts

Every head runs `dotnet run` on the app's project for one target framework. The desktop head starts with the AppHost. The other heads start when you start them from the dashboard, so a run does not build every platform. Physical-device heads require an eligible connected phone.

All four mobile heads — Android emulator, iOS simulator, physical Android and physical iOS — select targets at Start. Without a pin, the only eligible target is selected automatically; multiple eligible targets open a picker in the Aspire dashboard. No eligible targets, a canceled or invalid choice, or unavailable dashboard interaction when a choice is required stops the start safely, before building or writing a relay lease. No arbitrary target is launched and there is no console prompt. Each Start reevaluates implicit selection for that head. An explicit pin bypasses the picker; an unavailable pinned target fails rather than falling back.

```mermaid
sequenceDiagram
    participant You
    participant AppHost
    participant DevServer as uno-devserver
    participant Build as dotnet build
    participant Head as dotnet run
    AppHost->>DevServer: start or reuse, read its port
    You->>AppHost: start the head
    AppHost->>AppHost: write the relay files and the values file
    AppHost->>DevServer: wait for the port (Waiting for dev server)
    AppHost->>AppHost: take the app's build lock (Queued)
    AppHost->>Build: build one target framework with the dev server port (Building)
    Build-->>AppHost: built
    AppHost->>Head: run with --no-build
    Head->>DevServer: the app connects for Hot Reload
```

- **One build at a time.** The heads share the project's `obj` folder, and two builds of it at once fail. So the AppHost builds each head under a lock held per app, then runs it with `--no-build`. The build output is in the head's console log.
- **The dev server port** reaches the build as `-p:UnoRemoteControlPort=<port>`, the property an IDE sets. The Uno.Sdk turns it into the address the app connects to, so every head gets Hot Reload with or without an IDE.
- **The environment.** Aspire's variables are set on `dotnet run`. The desktop app inherits them. The other heads get theirs written into the app before the build, see below.
- **Stopping** an emulator or simulator head ends its app. For a physical-device head, stopping ends the AppHost launch tooling; it does not guarantee that the app terminates on the phone.

## How the app finds its services

The app's endpoint keeps a logical address, `https+http://api`. Service discovery replaces the host on each request with the address Aspire passes for the service `api`, in a variable such as `services__api__https__0`. `https+http` means "use `https` when the service has it, otherwise `http`".

`UseAspire()` adds a configuration source holding these variables after every other source. For a service Aspire passes addresses for, those are its only addresses: they hide that service's section in the app's settings files. A `services` section in a settings file is only a fallback, for when the app runs without the AppHost.

## How the environment reaches each head

```mermaid
flowchart TB
    AppHost["AppHost resolves the head's environment"]
    AppHost -->|"desktop"| Process["Process environment of dotnet run"]
    AppHost -->|"WebAssembly, emulator, simulator"| Values["obj/uno-aspire/#lt;target framework#gt;.v1.values.proj"]
    AppHost -->|"physical devices"| Scoped["Head-scoped build and environment"]
    Scoped --> Logic
    Values --> Logic["Build logic of Uno.Extensions.Aspire<br/>Debug builds only"]
    Logic -->|"WebAssembly"| Wasm["WasmShellMonoEnvironment<br/>bootstrapper configuration"]
    Logic -->|"Android"| Android["RuntimeEnvironmentVariable<br/>environment file in the APK"]
    Logic -->|"iOS"| Ios["Bundler environment variables<br/>compiled into the app"]
```

For WebAssembly, Android and iOS, the AppHost writes the head's values into the app's own `obj/uno-aspire` folder before the build. The build logic of `Uno.Extensions.Aspire` reads them and hands them to the platform. For WebAssembly, emulator and simulator heads, an ordinary IDE Debug build can read the per-target-framework values while the AppHost runs. Physical-device builds and environments are scoped to the selected head: an ordinary IDE build does not automatically receive a phone head's values.

- **What is written.** The AppHost writes the head's environment, including service addresses and values added with `.WithEnvironment(...)`. Anyone who opens the page or unpacks the app can read these values: don't add secrets. The dashboard's API key is never written into the app.
- **Debug builds only.** Release builds, optimized builds and publishes never read the file.
- **Only while the AppHost runs.** The AppHost renews the file every minute and removes it when it stops. A build removes a file nobody renewed for five minutes, which a killed AppHost leaves, with warning `UNOASPIRE103`.
- **The platform decides the address.** The AppHost rewrites each address for where the head runs, see [Platforms](#platforms).

## The dev server

The dev server does three jobs for an app under Aspire. The app reaches all of them over the one connection Hot Reload already uses.

```mermaid
flowchart LR
    subgraph App["Uno app, Debug build"]
        HRClient["Hot Reload client"]
        Telemetry["Telemetry queue"]
        Relay["DevServerHttpHandler<br/>Android and iOS builds"]
    end
    subgraph DevServer["uno-devserver"]
        HR["Hot Reload"]
        TProc["Telemetry processor"]
        HProc["HTTP relay processor"]
    end
    Dashboard["Aspire dashboard"]
    Api["API"]
    HRClient <--> HR
    Telemetry -->|"OTLP exports"| TProc
    Relay <-->|"request and response frames"| HProc
    TProc -->|"gRPC or HTTP, with the dashboard key"| Dashboard
    HProc -->|"https on your machine"| Api
```

- **Which dev server.** The AppHost runs the `uno.devserver` tool of the app's Uno version, in the folder of the app's solution. The tool reuses the dev server already running for the solution, an IDE's for example, or starts one that stops with the AppHost. It is the `uno-devserver` resource in the dashboard.
- **The add-in.** The Aspire processors ship in `Uno.Extensions.Aspire`. A Debug build of the app compiles a small bridge that asks the dev server to load them, on each connection. A dev server an IDE started loads them too.
- **Turning it off.** `Uno__DevServer__Enabled=false` in the AppHost's environment adds no dev server. The heads then build with the port an IDE wrote for the project, if any. The desktop head sends its telemetry straight to the dashboard, and the WebAssembly, Android and iOS heads send none.

> [!IMPORTANT]
> The dev server accepts connections on every network interface, over an unencrypted connection, as one started by an IDE does. Use `Uno__DevServer__Enabled=false` when that is not acceptable, for example on an untrusted network.

### Telemetry through the dev server

The dashboard's OTLP endpoint speaks gRPC, which a browser cannot, and listens on your machine's loopback, which an emulator cannot reach. The WebAssembly, Android and iOS heads send their telemetry over the dev server connection, and the add-in forwards it. Desktop sends it directly to the dashboard.

```mermaid
sequenceDiagram
    participant App as App (Debug build)
    participant DevServer as uno-devserver add-in
    participant Files as Telemetry relay file
    participant Dashboard as Aspire dashboard
    App->>App: queue the OTLP export, return at once
    App->>DevServer: export frame with the head's relay id
    DevServer->>Files: read the endpoint and key for that relay id
    DevServer->>Dashboard: post the export with the dashboard key
```

- **Relay id.** Each head gets a new relay id for every AppHost run. Before the head builds, the AppHost writes the dashboard's endpoint, protocol and key for that id into a file in your user profile, readable by you only. The app holds the id, never the key.
- **Queue.** The app never waits for the dev server: exports wait in a queue of up to 4 MB while it is not connected, and the oldest are dropped past that.
- **Under the head's name.** The app gets `OTEL_SERVICE_NAME` and the resource attributes the dashboard knows the head by, so its logs, traces and metrics appear under the head.
- **Only in Development.** The AppHost sets `DOTNET_ENVIRONMENT=Development` on every head. An app started without the AppHost, or a released app, exports nothing.

### API calls through the dev server

The Android emulator and physical Android and iOS heads call loopback HTTP and HTTPS services through their dev server connection. No Android cleartext policy, service relay setting, or certificate installation is required. The dev server validates the API's certificate.

```mermaid
sequenceDiagram
    participant Client as HttpClient in the app
    participant Handler as DevServerHttpHandler
    participant DevServer as uno-devserver add-in
    participant Files as Services relay file
    participant Api as API on your machine
    Client->>Handler: GET https://api-https-0.uno-relay.invalid/items
    Note over Client,Handler: resilience, discovery and authentication handlers run first
    Handler->>DevServer: request frame with the relay id
    DevServer->>Files: look the placeholder up
    DevServer->>Api: GET https://localhost:7123/items
    Api-->>DevServer: 200 OK
    DevServer-->>Handler: response frame
    Handler-->>Client: 200 OK
```

- **Placeholders.** The AppHost writes a placeholder address for each relayed loopback service endpoint, such as `https://api-https-0.uno-relay.invalid`, instead of a direct address. A placeholder never resolves on the network, so an app without the relay fails on the name instead of calling another machine.
- **Allow-list.** The add-in calls only the addresses the AppHost listed for that relay id, in a file in your user profile. The app never names the real address.
- **Only Android and iOS apps have it.** Only those apps can run where your machine's loopback is not theirs. Their Debug builds compile the relay. Every other app, and every optimized build, leaves it out. The Android emulator and physical-device heads get placeholders for referenced loopback services; non-loopback endpoints remain direct. The standard iOS simulator path is unchanged.
- **Limits.** A call needs the dev server connection; there is no cleartext fallback. Bodies of up to 16 MB, sent whole: streams, server-sent events, WebSockets and SignalR do not go through. The relay does not support gRPC (including unary calls) or HTTP/2-only endpoints. It bypasses the platform's cookie container; only explicit cookie headers are carried. Only clients from `IHttpClientFactory` use it: a WebView, the browser of a sign-in or a `new HttpClient()` cannot resolve a placeholder.

## Platforms

| | Desktop | WebAssembly | Android emulator | iOS simulator |
|---|---|---|---|---|
| AppHost method | `AddDesktop()` | `AddWebAssembly()` | `AddAndroidEmulator()` | `AddiOSSimulator()` |
| Starts | With the AppHost | From the dashboard | From the dashboard | From the dashboard |
| Runs | `dotnet run` | `dotnet run`, served on the head's `http` endpoint | `dotnet run`, targeting the selected emulator serial | `dotnet run -p:Device=<udid>`, on the selected simulator |
| Gets its environment | From the process | Written into the bootstrapper configuration | Written into the APK's environment file | Compiled into the app by the bundler |
| Reaches your machine at | `localhost` | `localhost`, from the browser | Dev server connection | `localhost` |
| Service addresses | As Aspire passes them | As Aspire passes them | Local HTTP(S) through the dev server; remote endpoints direct | `http` only |
| Setup in the API | None | A CORS policy for the head's origin | None | None |
| Setup in the app | None | None | None for relayed APIs | Local networking in App Transport Security, if blocked |
| Telemetry | Straight to the dashboard | Through the dev server; logs only | Through the dev server | Through the dev server |
| AppHost runs on | Any OS | Any OS | Any OS, with the Android SDK | macOS, with Xcode |
| Build warnings | None | `UNOASPIRE101`, `UNOASPIRE103` | Same, plus `UNOASPIRE102` | Same, plus `UNOASPIRE104` |

### Desktop

The desktop app is an ordinary process: it inherits the environment of `dotnet run`, service addresses included, and calls the API on `localhost` with whatever scheme the API offers.

```mermaid
flowchart LR
    AppHost["AppHost"] -->|"process environment"| App["Desktop app"]
    App -->|"https or http, localhost"| Api["API"]
    App -->|"Hot Reload"| DevServer["uno-devserver"]
    App -->|"OTLP"| Dashboard["Dashboard"]
```

It is the only head that can hold the dashboard's key, as every process Aspire starts does. With a dev server, its telemetry still goes through the dev server, like the other heads. Launch profiles apply to this head only (`WithLaunchProfile`), and their variables override the ones Aspire passes.

### WebAssembly

The head's `dotnet run` serves the app on an `http` endpoint the AppHost owns, and its health check turns healthy once the page is served. The browser has no process environment, so the service addresses are written into the bootstrapper configuration when the app is built.

```mermaid
flowchart LR
    AppHost["AppHost"] -->|"values file, Debug builds"| Build["App build"]
    Build --> Page["Page in the browser"]
    Page -->|"https or http, localhost, CORS"| Api["API"]
    Page -->|"logs and traces"| DevServer["uno-devserver"]
    DevServer --> Dashboard["Dashboard"]
```

- The browser calls the API directly, from another origin, so the API needs a CORS policy. The AppHost passes the head's origin to the API, and the API allows that origin only.
- If the API offers `https`, the browser must trust your machine's development certificate (`dotnet dev-certs https --trust`).
- A browser exports logs and traces, not metrics. The OpenTelemetry code is trimmed from a Release build.

### Android emulator

An Android app does not inherit the environment of the command that deploys it, so the addresses are written into the APK's environment file when it is built.

```mermaid
flowchart LR
    AppHost["AppHost"] -->|"values file, Debug builds"| Build["APK build"]
    Build --> App["App on the emulator"]
    App -->|"API calls and telemetry"| DevServer["uno-devserver"]
    DevServer --> Dashboard["Dashboard"]
    DevServer -->|"HTTP or HTTPS"| Api["Local API"]
```

- The picker offers running Android emulators and installed Android Virtual Devices (AVDs); selecting a stopped AVD starts it before deployment. Use `AddAndroidEmulator().WithDevice("emulator-5554")` to pin a running emulator by its exact `adb devices` serial. This pin is not an AVD name.
- The emulator's factory-created clients call local services through the [HTTP relay](#api-calls-through-the-dev-server). The service addresses in the APK are placeholders, not loopback aliases. Endpoints on other machines keep their addresses.
- Variable names are written in upper case, because the Android runtime drops lowercase ones. Configuration keys ignore case, so the app reads them as usual.

### iOS simulator

An iOS app does not inherit the environment of the command that starts it either, so the addresses are compiled into the app by the bundler, as `--setenv` in `MtouchExtraArgs` does. An app your IDE starts gets them too.

```mermaid
flowchart LR
    AppHost["AppHost on macOS"] -->|"values file, Debug builds"| Build["App build"]
    Build --> App["App on the simulator"]
    App -->|"http, localhost"| Api["API"]
    App -->|"telemetry"| DevServer["uno-devserver"]
    DevServer --> Dashboard["Dashboard"]
```

- The simulator shares your machine's loopback, so addresses keep `localhost`, but over `http` only: the simulator does not trust your development certificate either. It needs no relay.
- `AddiOSSimulator()` selects among eligible available simulators using the dashboard picker rules above. Use `AddiOSSimulator().WithDevice(nameOrUdid)` to pin a simulator by name or UDID.
- A value with a backslash cannot be written: the bundler writes values into C source without escaping them.

### Physical Android and iOS devices

Use `AddAndroidDevice([ResourceName] string? name = null, string? deviceId = null)` or `AddiOSDevice([ResourceName] string? name = null, string? deviceId = null)`. Their default names are `<app>-android-device` and `<app>-ios-device`. Both take the resource name first: `AddAndroidDevice()` / `AddiOSDevice()` use default names; `AddAndroidDevice("phone")` / `AddiOSDevice("phone")` change only the name. Use `deviceId:` to pin hardware, for example `AddAndroidDevice(deviceId: androidSerial)` or `AddiOSDevice(deviceId: iosUdid)`. Multiple device heads require distinct names, with references and environment configured independently on each. Pin IDs when each head must consistently target a particular phone.

- Without an ID, the only eligible physical phone is selected automatically; multiple eligible phones prompt in the Aspire dashboard. Zero eligible phones, cancellation, or unavailable interaction when a choice is required stops startup safely. Android implicit selection is USB-only and excludes emulators and paired Wi-Fi targets. Pin the exact `adb devices` identifier with `deviceId:` for paired Wi-Fi. Android never applies the emulator flag `AdbTarget=-e`.
- iOS selects among eligible physical phones when the ID is omitted; an explicit ID is a hardware UDID, not a simulator identifier or name. The AppHost runs on macOS with Xcode; the phone must be paired, trusted, in Developer Mode, and covered by the app's signing and provisioning configuration.
- These are explicit-start, run-only heads, excluded from deployment manifests. Their builds and baked environment belong to the selected head, with no automatic injection into ordinary IDE builds.
- The phone must reach the Uno dev server. Referenced loopback HTTP(S) services and OTLP use its relay; non-loopback services stay direct. No cleartext policy or emulator address rewrite is added. The relay's existing protocol limits and network trust boundary still apply.
- Stop ends the AppHost launch tooling, without promising termination of the installed app on physical hardware.

Keep device IDs in local configuration rather than shared source, and do not log secrets or include them in client environment values. See [physical-device setup](xref:Uno.Extensions.Aspire.HowToAspire#physical-android-and-ios-devices).

## Resilience and Kiota

`UseAspire()` adds the standard resilience handler to every `HttpClient` from `IHttpClientFactory`: a 10-second attempt timeout, a 30-second total timeout, three retries for safe methods only, and a circuit breaker. `POST`, `PUT`, `PATCH` and `DELETE` are never retried. Kiota clients turn their own retry handler off, so only one layer retries. See [Resilience](xref:Uno.Extensions.Aspire.HowToAspire#resilience) in the how-to to change the defaults or opt a client out.

## Reference

### AppHost settings

| Setting | Default | Effect |
|---|---|---|
| `Uno:DevServer:Enabled` | `true` | `false` adds no dev server: Hot Reload works only through an IDE's dev server, the desktop head sends its telemetry straight to the dashboard, and the other heads send none. The Android emulator and physical-device heads cannot start with referenced loopback services. |

Set it in the AppHost's environment, such as `Uno__DevServer__Enabled=false`, or in its `appsettings.json`.

### Files

| File | Written by | Read by | Holds |
|---|---|---|---|
| `obj/uno-aspire/<target framework>.v1.values.proj` in the app's project folder | AppHost, before a WebAssembly, emulator or simulator head builds | The app's Debug build | The variables written into the app; physical-device heads require separate head-scoped build/environment delivery |
| `telemetry/<relay id>.v1.json` under `Uno Platform/Aspire` in your local application data | AppHost, before a head builds | Dev server add-in | The dashboard's endpoint, protocol and key |
| `services/<relay id>.v1.json` in the same folder | AppHost, when the relay is on | Dev server add-in | Each placeholder and the address it stands for |

The AppHost renews every file each minute and removes it when it stops.

### Diagnostics

| Code | Where | Meaning |
|---|---|---|
| `UNOASPIRE001` | AppHost compile | The AppHost API is experimental. Add it to `NoWarn` to use the API. |
| `UNOASPIRE101` | App build | The AppHost wrote the values in a format this version does not read. Use the same version of both packages. |
| `UNOASPIRE102` | Android build | The Android workload did not write the values into the app. Update the workload. |
| `UNOASPIRE103` | App build | The values were not renewed for five minutes, so the AppHost appears to have stopped. They were removed. |
| `UNOASPIRE104` | iOS build | The iOS workload did not pass the values to the bundler. Update the workload. |

## See also

- [How-To: Run an app with its backend under Aspire](xref:Uno.Extensions.Aspire.HowToAspire)
- [How-To: Create a Kiota Client](xref:Uno.Extensions.Http.HowToKiota)
- [How-To: Configure with endpoint options](xref:Uno.Extensions.Http.HowToEndpointOptions)
- [Aspire documentation](https://aspire.dev)
