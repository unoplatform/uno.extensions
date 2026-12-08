# Aspire for Uno and .NET MAUI: what happens after `WithReference`?

**Scope, 2026-12-08.** Historical Uno source baseline: `8a48a4714` (`dev/sb/aspire-api-relay`), with `origin/main` then at `013e9c13d`. That snapshot had four heads and an optional HTTP service relay; the telemetry relay was already on its base. The current working-tree contract supersedes those historical defaults as described below. For MAUI, this compares the [Aspire reference][aspire-doc], the [.NET MAUI 10 guide][learn], and [`microsoft/aspire` at `424abe26`][maui-src]. Upstream `main` is implementation evidence, not a promise about the preview package in the Learn example. This is a docs/source analysis, not a new device run or benchmark.

**Working-tree update after the comparison.** The implementation below was reviewed at the pinned commit, where the API relay was optional. The subsequent Android change replaces that design: referenced local HTTP(S) services now use the DevServer relay by default and exclusively, without a `RelayServices` switch, `10.0.2.2` fallback, or Android cleartext policy. Non-loopback services are still direct. Lot 8 now specifies first-class physical heads: `AddAndroidDevice(string serial, string? name = null)` and `AddiOSDevice(string udid, string? name = null)`, defaulting to `<app>-android-device` and `<app>-ios-device`. The comparison below reflects that contract, not a claim of completed implementation or new device verification. Historical phone GET/POST evidence remains unchanged. Use the [current how-to][uno-howto] for setup and [spec][uno-spec] for acceptance checks.

**Conclusion at the pinned revision.** Both integrations let application code call `https+http://api`. They differ in *who opens the connection*. MAUI's documented mobile setup gives the app a real HTTPS Dev Tunnel URL. Uno normally gives it a directly reachable address; on this branch an Android app can instead hand an HTTP request to the Uno DevServer, which calls the API on its behalf. These choices are equivalent for some JSON API calls, but not for a browser sign-in, a streamed response, an offline development session, or an app running on someone else's phone.

## 1. What a developer installs and runs

| | Uno | MAUI |
|---|---|---|
| AppHost | `Uno.Extensions.Aspire.Hosting`, built against Aspire.Hosting 13.6.5; the Uno guide reports testing with 13.6.5 and 17. API marked `UNOASPIRE001`. | `Aspire.Hosting.Maui` (`aspire add maui`). Both guides label it preview, require .NET 10+ and Aspire 13+, and qualify Visual Studio 2026 support. |
| App | `Aspire` UnoFeature where the SDK supports it, otherwise the `Uno.Extensions.Aspire` package. `UseAspire()` on `IHostBuilder`. No ASP.NET Core shared framework needed. | Generate `maui-aspire-servicedefaults`, reference that project **from the MAUI app**, call `AddServiceDefaults()` on `MauiAppBuilder`. This is editable application source, not client behavior supplied by `Aspire.Hosting.Maui`. |
| Project registration | `AddUnoProject(name, csprojPath)` creates a logical parent; only its platform heads run. Attach references, waits and environment to a head. | `AddMauiProject(name, csprojPath)` also creates a logical parent outside the visible resource model. Add one or more named platform targets, with their own references. |
| Ownership | Uno can update behavior across consumers in a package; options and factory hooks are the supported customization points. Keep the Uno client/Kiota packages aligned. | A team can change the generated defaults directly. Updating the hosting package does not update a project's previously generated client code. |

For example, with `api` already registered in the AppHost:

```csharp
// Uno: default Android route is direct HTTP. The optional relay is an AppHost setting.
var uno = builder.AddUnoProject("app", "../App/App.csproj");
uno.AddAndroidEmulator().WithReference(api).WaitFor(api);
```

```csharp
// MAUI: advertise a real tunnel URL under the API's service name.
var tunnel = builder.AddDevTunnel("api-tunnel")
    .WithAnonymousAccess()
    .WithReference(api.GetEndpoint("https"));
var maui = builder.AddMauiProject("app", "../App/App.csproj");
maui.AddAndroidEmulator()
    .WithReference(api, tunnel)  // application requests
    .WithOtlpDevTunnel();        // logs, traces and metrics, not application requests
```

The two MAUI tunnel calls are independent. `WithOtlpDevTunnel()` alone will not make the API reachable. `WithReference(api, tunnel)` uses the **generic Aspire Dev Tunnels integration**, not a MAUI HTTP handler: it injects the matching tunnel port's endpoint under the original service's discovery key. Nor does `WithAnonymousAccess()` authenticate the API; it allows callers through the **tunnel** without tunnel authentication. See the [reference implementation][tunnel-ref] and [complete AppHost example][maui-apphost].

## 2. Which heads actually run?

| Target | Uno branch | MAUI |
|---|---|---|
| Windows / macOS desktop | `AddDesktop()` is the Uno **Skia desktop** target, including on Linux. Starts with the AppHost; direct host network. Not a WinAppSDK or Mac Catalyst head. | `AddWindowsDevice()` and `AddMacCatalystDevice()` are distinct native targets on the appropriate hosts. Direct host network. Explicit start, even for desktop. No corresponding Linux desktop head in this integration. |
| Browser | `AddWebAssembly()` is explicit-start; AppHost supplies an HTTP endpoint and a `/` health check. Browser calls the API directly; API must allow the head's origin via CORS, and browser must trust the cert if using HTTPS. A healthy page does not prove the API call succeeded. | No browser/WASM resource in `Aspire.Hosting.Maui`. A MAUI Blazor Hybrid or WebView app remains a native app, not the equivalent of a browser head. |
| Android emulator | `AddAndroidEmulator()` expects a running emulator and selects it with `AdbTarget=-e`. Referenced loopback HTTP(S) uses the DevServer relay exclusively; non-loopback endpoints stay direct. The earlier mixed-device ambiguity is historical evidence, not the current selection contract. | `AddAndroidEmulator(name, emulatorId)` can target an adb serial. On upstream `main`, implicit selection enumerates AVDs, prompts if needed, and can start the selected AVD. The no-ID path in [v17.0.1][maui-tag-android] and v13.6.5 instead sets `AdbTarget=-e`. |
| iOS simulator | `AddiOSSimulator()` on macOS/Xcode, normally one booted simulator; `WithDevice(nameOrUdid)` for selection. Local HTTP stays `localhost`; local HTTPS is omitted. No HTTP service relay here. | `AddiOSSimulator(name, simulatorId)`; `main` can select among installed simulators. Docs use the same HTTPS tunnel pattern as for devices. That is a supported topology, not proof that an iOS simulator cannot reach host loopback. |
| Physical Android / iOS | **Lot 8 contract:** `AddAndroidDevice(serial, name)` / `AddiOSDevice(udid, name)` with optional names and multiple distinct named heads. Android uses the serial from `adb devices`, including paired Wi-Fi. iOS uses a hardware UDID on macOS/Xcode with signing, provisioning, trust and Developer Mode. Relay transport evidence predates these APIs; full orchestration verification remains open. | **First-class resources:** `AddAndroidDevice(name, deviceId)` and `AddiOSDevice(name, deviceId)`; usual device connectivity, signing and provisioning still apply. Multiple named targets can share one project. |

**Launch, stop, and debugging.** Uno heads are [`ExecutableResource` subclasses][uno-head]; the [builder extensions][uno-builder] implement the per-head launch and OTLP choices. Uno serializes builds per app to protect the shared `obj`, reports waiting/queued/building, then runs `dotnet run -f <tfm> --no-build`. It starts or reuses the solution's `uno-devserver` for Hot Reload and gives the build its port. Hot Reload is not debugger attachment. Ordinary IDE rebuilds can consume the existing WebAssembly/emulator/simulator environment; physical heads require scoped builds and do not automatically inject their environment into ordinary IDE builds. Device heads are explicit-start and run-only. Stopping them ends AppHost launch tooling, without guaranteeing app termination on hardware. For iOS simulator cleanup Uno separately terminates the launched bundle by UDID and evaluated `ApplicationId`; stopping the launcher alone is not sufficient.

MAUI uses **`ProjectResource` subclasses with launch metadata**, not a plain `AddProject` of the multi-target app. It also serializes builds per project, supports canceling a queued/building resource and exposes build output. Its [platform helper][maui-platform] and [build lifecycle][maui-queue] hand off to Aspire's orchestrator (DCP) using `dotnet build --no-restore /t:Run`. Non-Android skips redundant build work; Android keeps SDK deploy/fast-deploy work and can show **Finished** when that short-lived process exits even though the app is still running. `main` checks workload/SDK/Xcode prerequisites, carries target-specific debug metadata, and the [VS Code extension][maui-debug] hands it to the MAUI debugger. This is materially different from Uno's CLI plus IDE-rebuild workflow; it is not a guarantee about every IDE or package version.

## 3. How `api` reaches the client

`https+http://api` is a logical URI, not DNS and not TLS negotiation. .NET service discovery on a **factory-created client** chooses an advertised endpoint, preferring HTTPS. The AppHost has to arrange both delivery of the discovery values and network reachability. Getting one right does not fix the other.

| Where the app runs | Uno delivers the values via | MAUI delivers the values via |
|---|---|---|
| Desktop | Process environment. An explicitly selected desktop launch profile can override it. | Host process/launch environment for Windows and Catalyst. |
| Android | Emulator: AppHost writes `obj/uno-aspire/<tfm>.v1.values.proj`; `buildTransitive` feeds upper-case `RuntimeEnvironmentVariable` items to the APK. Physical heads require separate head-scoped builds and environment, with no ordinary IDE automatic injection. | AppHost generates a **resource-specific temporary `.targets` file**, injected via `CustomAfterMicrosoftCommonTargets`. It writes upper-case entries to `__aspire_environment__.txt` and adds it as `AndroidEnvironment`. |
| iOS | Simulator: per-TFM values feed `_BundlerEnvironmentVariables` **into the app**, including IDE simulator builds. Physical heads require their own scoped hardware build/environment; ordinary IDE device builds do not consume them. Simulator behavior is unchanged. | Generated targets provide `MlaunchEnvironmentVariables` **to the launcher**. Do not assume the same values survive opening the app later from its icon. |
| Browser | Same values file; `WasmShellMonoEnvironment` ends up in public bootstrapper configuration. | No equivalent. |

MAUI regenerates mobile targets when its launch arguments are reevaluated so a restart picks up new endpoints. Uno makes ordinary IDE Debug builds of WebAssembly/emulator/simulator targets pick up the last environment for that TFM while the AppHost is alive. Physical-device heads instead require isolation of builds, artifacts and environment per named head, so one phone cannot consume another head's settings and ordinary IDE builds receive no automatic phone injection. Its lease renews every minute and expires after five. The reader excludes optimized, non-Debug and publishing builds. This prevents *new* publish builds from consuming the file; it does not sanitize an existing artifact copied by `publish --no-build`. Treat all browser/APK/bundled values and build logs as readable by anyone who has them. Do not put backend secrets in client `.WithEnvironment(...)` values or log secrets in either design. Keep machine-specific device IDs in local configuration. See [Uno build targets][uno-targets] and [MAUI environment helper][maui-env].

Uno also addresses a configuration bug that ordinary key precedence would not fix. Suppose embedded settings declare `services:api:https:0` but Aspire injects **only** `services__api__http__0` for Android. Merging the keys leaves stale HTTPS preferred. Uno's [service address provider][uno-address] replaces the **whole named service's section**, leaving unrelated services alone. Without an injected service the settings remain a standalone fallback. A literal base URL bypasses this logical naming scheme. The [MAUI client template][maui-template] registers standard service discovery; it does not implement Uno's section replacement.

## 4. Same Android request: current routing and historical transport

Assume the API exposes both localhost HTTP and HTTPS. The application issues `GET https+http://api/items`.

1. **Historical Uno default at `8a48a4714` (superseded):** discovery selects `http://10.0.2.2:<http-port>/items`. The app's normal handler reaches the host directly. A scoped Android cleartext policy is needed; an API redirect to a local, untrusted HTTPS cert defeats the setup. With only loopback HTTPS there is no usable injected direct endpoint. This rule is about *loopback*: the code does not strip HTTPS from arbitrary remote services.
2. **Current Uno relay route:** The AppHost replaces eligible referenced loopback HTTP(S) service origins with placeholders; there is no opt-in switch or direct loopback fallback. Non-loopback addresses remain direct. The innermost factory handler intercepts e.g. `https://api-https-0.uno-relay.invalid/items`, after resilience/discovery/auth handlers have run. It sends a correlated request over the Hot Reload connection. The DevServer add-in looks up the origin in that head's current allow-list, calls `https://localhost:<https-port>/items` using host certificate trust, and sends the response back. Unrelated addresses use the app's normal handler. A disconnected configured relay **fails**; it does not silently downgrade to direct HTTP. The Android emulator and lot 8 physical Android/iOS heads provision placeholders independently of whether OTLP is configured. The standard iOS simulator retains its direct HTTP path.
3. **MAUI documented mobile setup:** discovery selects a real HTTPS URL supplied by `WithReference(api, tunnel)`. The app's normal HTTP transport connects to the Dev Tunnels service; the host side forwards to the chosen API endpoint. No Uno-style bridge and no device trust of the workstation's development cert are needed. The developer needs the Dev Tunnel CLI, sign-in and service connectivity. Only the endpoints put on the tunnel are advertised. Desktop does not need this detour.

| Practical question | Uno HTTP relay | MAUI Dev Tunnel route |
|---|---|---|
| Can a WebView, system sign-in browser, native image loader, or `new HttpClient()` use the resolved address? | No. `.uno-relay.invalid` deliberately does not resolve. Only asynchronous requests through the instrumented factory pipeline can use it. | The resolved address is real HTTPS and can be given to another component. That component does **not** automatically resolve `https+http://api`; auth callback registration, cookies, CORS and provider rules still apply. |
| What about uploads, streaming or cookies? | Whole request and response bodies, **16 MiB each**. No streaming, SSE, WebSockets, SignalR, gRPC (even unary), or HTTP/2-only endpoints. Explicit cookie headers pass; the platform cookie jar is bypassed. Redirects are returned to the caller rather than followed by the add-in. | Not subject to those *Uno relay* limits. Normal client/tunnel protocol support, size limits and timeouts still apply; a real URL is not evidence every protocol works end-to-end. |
| What if the connection is slow? | Up to 5 s waiting for DevServer connection per attempt, with retry policy outside that; a 105 s upper wait bound even without HTTP timeouts. The historical opt-in prototype recorded an emulator taking minutes to connect; that evidence remains relevant to diagnostics, but opt-in is no longer the contract. | Depends on the tunnel service, network and developer sign-in. The client does not need a Hot Reload connection to make its API request. |
| Where is the trust boundary? | No public cloud endpoint required. The DevServer listens on network interfaces and uses unencrypted `ws://` in the documented setup. The HTTPS leg starts **at the host**. Headers/bodies on a device's Wi-Fi leg are not protected by that HTTPS. The per-head expiring allow-list restricts destinations; it does not encrypt traffic or replace backend auth. | Device connects to a public HTTPS endpoint. The example explicitly allows anonymous **tunnel** access; API-level authorization still matters. This exchanges local network exposure for external ingress and dependence on a hosted service. |

The [client handler][uno-handler], [host forwarder][uno-forwarder] and [AppHost address transformation][uno-bake] show why making the Uno relay more transparent isn't just a matter of implementing a few more headers. It forwards **HTTP messages**, not a socket or a device-reachable origin.

## 5. Resilience and observability

**Retries affect correctness.** Both clients add the Microsoft standard resilience handler and discovery to factory defaults. Uno additionally calls `DisableForUnsafeHttpMethods()` and coordinates with `AddKiotaClient` so Kiota's inner retries do not re-send a `POST` the outer handler declined to retry. Uno's documented defaults are 10 s per attempt, 30 s total and up to three retries of eligible requests, plus a circuit breaker; options can change or remove the policy. Removing resilience on a single Kiota client does not automatically restore Kiota retries. The MAUI template uses `AddStandardResilienceHandler()` with **no explicit unsafe-method exclusion or Kiota coordination**. It is editable; do not infer the Uno retry guarantee from the common API name. See [Uno registration][uno-client], [Kiota integration][uno-kiota], and the [actual MAUI template][maui-template].

**Telemetry is a separate path from API traffic.**

| | Uno | MAUI |
|---|---|---|
| When it activates | By default requires the **Development host environment** and either a usable relay or OTLP endpoint. Plain discovery/resilience do not need the dashboard. `UseTelemetry` and `ExportTelemetryInAllEnvironments` are separate options. Environment gating for the exporter is not the same as MSBuild Debug gating for the bridge/values file. | Template registers logging, HTTP tracing and HTTP/runtime metrics, and initializes OTel providers with `IMauiInitializeService`. Adds the exporter when `OTEL_EXPORTER_OTLP_ENDPOINT` is present; no equivalent Development-only test in the template. `Microsoft.Maui` sources/meters are optional, commented examples. |
| Desktop | `AddDesktop()` uses `WithOtlpExporter()` **directly**, including with DevServer enabled. The desktop process can receive the dashboard key. | Standard OTLP exporter to the dashboard from Windows/Catalyst. |
| Mobile | DevServer bridge queues OTLP/HTTP protobuf without blocking on connection; bounded 4 MiB queue, oldest dropped. Host add-in forwards to dashboard via gRPC or HTTP/protobuf using host-side headers/key. The mobile app gets a relay ID and resource identity, not the dashboard key. Turning off the managed DevServer removes this automatic mobile telemetry route. Android emulator and physical heads with loopback service references then fail startup; reachable non-loopback services remain direct. | `WithOtlpDevTunnel()` builds a synthetic local dashboard endpoint and one shared OTLP tunnel **per MAUI project**, then injects the tunnel endpoint/protocol into opted-in targets. Prefers OTLP/HTTP when available, otherwise gRPC. Standard Aspire exporter configuration is still applied to the client; do not assume Uno's host-only credential boundary. The tunnel forwards OTLP traffic, not the dashboard UI. |
| Browser | Relay only. Code registers logs **and traces**, but metrics are deliberately absent (no periodic background reader). Browser logs reaching the dashboard are verified in the Uno spec; browser traces **are not**. | Not applicable. |

Because the Uno HTTP relay bypasses the primary transport, it creates a client span and propagates trace context itself. Receiving `traceparent` at the backend and seeing a connected trace in the dashboard are different assertions. For **direct iOS** the Uno how-to also notes that HTTP spans can depend on using the managed rather than native handler. [Uno telemetry registration][uno-client] · [Uno host-side credential handling][uno-otlp] · [MAUI OTLP tunnel implementation][maui-otlp].

## 6. Where the guides and the code disagree

- **MAUI project references:** Learn tells the reader to add an AppHost project reference to the MAUI app; the Aspire reference explicitly warns against that ordinary reference because of incompatible TFMs. For this setup use `AddMauiProject(name, path)` for the app. The **app → MAUI service-defaults project** reference is correct and separate. Treat any ordinary backend project reference according to that backend's registration model.
- **MAUI automatic tunnels:** Learn's “automatically configured” describes what Aspire manages *after* declaring the API tunnel and opting into OTLP. Declaring `AddAndroidEmulator()` alone does not publish your API. Likewise, the guide's headings “requires Dev Tunnels” describe the documented localhost development setup, not a requirement to tunnel an already reachable, trusted HTTPS API.
- **MAUI versions:** The [Aspire reference][aspire-doc] says TypeScript AppHost support is not available; upstream has exported MAUI APIs and [polyglot fixtures][maui-polyglot]. The two-builder tunnel-reference overload is explicitly not exported. Do not promise the entire C# walkthrough in another language or a given package on the strength of `main`. The Android picker difference above is another concrete reason to pin the source revision.
- **Uno desktop/WASM telemetry:** One paragraph in the [Uno overview][uno-overview] says desktop relays with DevServer enabled; `AddDesktop()` has no baked environment and is never given the normal telemetry relay ID. **Direct OTLP** matches the code. For WASM the overview alternates between “logs only” and “logs and traces”; **logs verified, traces configured but unverified, metrics absent** reconciles the code, [how-to][uno-howto] and [spec][uno-spec].
- **Physical Uno devices:** The [spec][uno-spec] records successful GET/POST on an Android emulator, a Pixel (modified launch args, Wi-Fi) and an iPhone (manual build and environment, paired-device tunnel). Those runs predate the first-class device API contract and prove message transport only. Lot 8 now specifies selection, head-scoped builds/environment and launch; complete public-API verification remains open. Stop ends launch tooling and does not promise hardware app termination. Device Refit/Kiota, real authentication, and the relay span visible in the dashboard are explicitly unproven. The [branch verification log][uno-progress] distinguishes previous device work from later regression and package-backed compile checks.

## 7. What I would adopt for Uno

1. **Keep direct as the default** for desktop, browser and simulator where it meets the need. The browser head and a working no-cloud development path are real differentiators. Use the relay as the exclusive loopback service path for Android emulator and physical-device heads, on a trusted network and for bounded factory-based API calls; do not present it as general mobile HTTPS.
2. **Verify the lot 8 physical-device contract through its public APIs.** Named heads, Android serial / hardware iOS UDID, actionable prerequisite diagnostics, explicit start and run-only behavior now have a specified contract. Phone builds and environments must be head-scoped, without ordinary IDE automatic injection. The historical phone experiments reduce transport uncertainty but do not establish these lifecycle guarantees; stop owns launch tooling, not guaranteed app termination.
3. **For WebViews, browser sign-in or streaming, offer a real endpoint rather than expanding the message protocol.** The cheapest experiment is generic Aspire `WithReference(api, tunnel)` on an Uno mobile head: its constraint is `IResourceWithEnvironment`, and the current relay transform preserves non-loopback endpoints as direct addresses. No relay-off switch is needed for those URLs. Verify a generated app's injected URL, backend auth, WebView redirect, and a streamed response before documenting support. It is a candidate, not a tested feature. A trusted local reverse proxy would retain the no-cloud property, but requires a device-reachable listener and a certificate the device trusts.
4. **Make failures diagnosable by hop.** Document how to distinguish “no discovery value”, “cleartext/certificate rejected”, “DevServer not connected”, and “API reached but OTLP missing”. Correct the telemetry support table and add a checked-in end-to-end sample or smoke test. A first API response, a forwarded log and one correlated client/backend span prove different things; measure them separately.

[aspire-doc]: https://aspire.dev/integrations/dotnet/maui/
[learn]: https://learn.microsoft.com/en-us/dotnet/maui/data-cloud/aspire-integration?view=net-maui-10.0
[maui-src]: https://github.com/microsoft/aspire/tree/424abe26d361d29a054616e653d14feb70fcb5a2/src/Aspire.Hosting.Maui
[maui-apphost]: https://github.com/microsoft/aspire/blob/424abe26d361d29a054616e653d14feb70fcb5a2/playground/AspireWithMaui/AspireWithMaui.AppHost/AppHost.cs
[tunnel-ref]: https://github.com/microsoft/aspire/blob/424abe26d361d29a054616e653d14feb70fcb5a2/src/Aspire.Hosting.DevTunnels/DevTunnelResourceBuilderExtensions.cs#L482-L560
[maui-platform]: https://github.com/microsoft/aspire/blob/424abe26d361d29a054616e653d14feb70fcb5a2/src/Aspire.Hosting.Maui/MauiPlatformHelper.cs
[maui-queue]: https://github.com/microsoft/aspire/blob/424abe26d361d29a054616e653d14feb70fcb5a2/src/Aspire.Hosting.Maui/Lifecycle/MauiBuildQueueEventSubscriber.cs
[maui-debug]: https://github.com/microsoft/aspire/blob/424abe26d361d29a054616e653d14feb70fcb5a2/extension/src/debugger/languages/maui.ts
[maui-tag-android]: https://github.com/microsoft/aspire/blob/v17.0.1/src/Aspire.Hosting.Maui/MauiAndroidExtensions.cs
[maui-env]: https://github.com/microsoft/aspire/blob/424abe26d361d29a054616e653d14feb70fcb5a2/src/Aspire.Hosting.Maui/Utilities/MauiEnvironmentHelper.cs
[maui-template]: https://github.com/dotnet/maui/blob/0cb90c710095e153faf4f84f7e6f2e1fd9eab268/src/Templates/src/templates/maui-aspire-servicedefaults/Extensions.cs
[maui-otlp]: https://github.com/microsoft/aspire/blob/424abe26d361d29a054616e653d14feb70fcb5a2/src/Aspire.Hosting.Maui/MauiOtlpExtensions.cs
[maui-polyglot]: https://github.com/microsoft/aspire/tree/424abe26d361d29a054616e653d14feb70fcb5a2/tests/PolyglotAppHosts/Aspire.Hosting.Maui
[uno-builder]: ../../src/Uno.Extensions.Aspire.Hosting/UnoProjectBuilderExtensions.cs
[uno-head]: ../../src/Uno.Extensions.Aspire.Hosting/UnoHeadResource.cs
[uno-targets]: ../../src/Uno.Extensions.Aspire/buildTransitive/Uno.Extensions.Aspire.targets
[uno-address]: ../../src/Uno.Extensions.Aspire/ServiceAddresses.cs
[uno-handler]: ../../src/Uno.Extensions.Aspire/DevServerHttpHandler.cs
[uno-bake]: ../../src/Uno.Extensions.Aspire.Hosting/BakedEnvironment.cs
[uno-forwarder]: ../../src/Uno.Extensions.Aspire.DevServer/HttpRelayForwarder.cs
[uno-client]: ../../src/Uno.Extensions.Aspire/HostBuilderExtensions.cs
[uno-kiota]: ../../src/Uno.Extensions.Http.Kiota/ServiceCollectionExtensions.cs
[uno-otlp]: ../../src/Uno.Extensions.Aspire.Hosting/TelemetryRelay.cs
[uno-overview]: ../../doc/Learn/Aspire/AspireOverview.md
[uno-howto]: ../../doc/Learn/Aspire/HowTo-Aspire.md
[uno-spec]: spec.md
[uno-progress]: progress.md
