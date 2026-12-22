---
uid: Uno.Extensions.Aspire.HowToAspire
---
# How-To: Run an app with its backend under Aspire

[Aspire](https://aspire.dev) starts every part of a solution with one command and tells each part where the others are. This guide adds an Uno Platform desktop app to an Aspire AppHost, next to the API it calls.

The `Uno.Extensions.Aspire` package gives the app the client half of Aspire's service defaults:

* **Service discovery**: the app calls the API by a logical name, and Aspire supplies the real address.
* **Resilience**: timeouts, retries and a circuit breaker on every `HttpClient`.
* **Telemetry**: the app's HTTP calls and logs appear in the Aspire dashboard.

For how the pieces fit together and what differs per platform, see the [Aspire overview](xref:Uno.Extensions.Aspire.Overview).

## Step-by-Step Guide

> [!IMPORTANT]
> This guide assumes you used the template wizard or `dotnet new unoapp` to create your solution, with the `Http` UnoFeature, and that the solution already has an Aspire AppHost project that starts your API.

The steps cover the **desktop** target. For the browser, the Android emulator and the iOS simulator, see [WebAssembly](#webassembly), [Android emulator](#android-emulator) and [iOS simulator](#ios-simulator).

> [!TIP]
> For a new solution, the `-aspire` option of `dotnet new unoapp`, offered as **Aspire** in the template wizard, creates the AppHost project and does steps 1 to 4 for you. Add `-server` for an API that the AppHost starts.
>
> The option needs the desktop or WebAssembly platform: without either, no AppHost is created. The AppHost also gets the Android emulator and the iOS simulator (on macOS) when those platforms are selected.
>
> The steps below add Aspire to an existing solution.

### 1. Installation

* Add the `Aspire` feature to the `UnoFeatures` of the app project:

    ```xml
    <UnoFeatures>
        Http;
        Aspire;
    </UnoFeatures>
    ```

    With an Uno.Sdk that does not have the `Aspire` feature yet, add the package instead, at the same version as the other `Uno.Extensions` packages: an older `Uno.Extensions.Http.Kiota` does not turn its own retries off, see [Kiota clients](#kiota-clients).

    ```xml
    <ItemGroup>
        <PackageReference Include="Uno.Extensions.Aspire" />
    </ItemGroup>
    ```

### 2. Enable Aspire in the app

* Call `UseAspire()` on the host builder in `App.xaml.cs`:

    ```csharp
    protected override async void OnLaunched(LaunchActivatedEventArgs args)
    {
        var appBuilder = this.CreateBuilder(args)
            .Configure(host => host
                .UseConfiguration(configure: config => config.EmbeddedSource<App>())
                .UseAspire()
                .UseHttp((context, services) => services
                    .AddKiotaClient<MyApiClient>(context, name: "MyApi")));
        ...
    }
    ```

    The order of `UseAspire()` and `UseHttp()` does not matter. `UseAspire()` is the app's counterpart of the `AddServiceDefaults()` call in an Aspire service.

### 3. Point the endpoint at the logical name

* In `appsettings.json`, use the name the AppHost gives the API, here `api`:

    ```json
    {
      "MyApi": {
        "Url": "https+http://api"
      }
    }
    ```

    `https+http` means "use https when the API exposes it, otherwise http".

> [!IMPORTANT]
> Use the logical form in **every** settings file the desktop app loads under the AppHost, including `appsettings.development.json`. A real address in any of them is used as is: the address from Aspire is ignored, and nothing reports it.
>
> For a published app, set a real `https://` address in the production settings file. A logical name that nothing resolves is called as is, and the request fails with a name resolution error for the host `api`.

### 4. Add the app to the AppHost

Aspire's `AddProject` does not accept a project that targets several frameworks. The `Uno.Extensions.Aspire.Hosting` package adds the app by its path and runs one target of it.

* Add the package to the **AppHost** project, not to the app:

    ```xml
    <ItemGroup>
        <PackageReference Include="Uno.Extensions.Aspire.Hosting" />
    </ItemGroup>
    ```

    It needs Aspire 13.6.5 or later, and is tested with 13.6.5 and 17. The API is experimental. Add `UNOASPIRE001` to the AppHost's `NoWarn` to use it.

* In the AppHost's `Program.cs`:

    ```csharp
    var api = builder.AddProject<Projects.MyApp_Api>("api");

    builder.AddUnoProject("app", "../MyApp/MyApp.csproj")
        .AddDesktop()
        .WithReference(api)
        .WaitFor(api);
    ```

  * `AddUnoProject` takes the path of the app's project, relative to the AppHost folder.
  * `AddDesktop()` adds the resource `app-desktop`, which runs the project's desktop target, for example `net10.0-desktop`, and sends its telemetry to the dashboard.
  * `WithReference(api)` passes the API's address to the app.

* The target framework comes from the project file. When the project computes its target frameworks from properties, the AppHost's .NET version is used. To choose another one or a launch profile, add `.WithTargetFramework("net9.0-desktop")` or `.WithLaunchProfile("MyApp (Desktop)")`. Launch profiles are for the desktop head only. Environment variables of a launch profile override the ones Aspire passes, the API's address and the telemetry endpoint included.

* Arguments added with `.WithArgs(...)` reach `dotnet run`. The ones that change the build, properties (`-p:Name=Value`), the configuration (`-c Release`), the runtime, architecture and OS, also reach the build that runs before the head starts. A Release head gets no address written into it.

* Do not add a `ProjectReference` from the AppHost to the app.

### 5. Run it

* Run the AppHost:

    ```bash
    dotnet run --project MyApp.AppHost
    ```

    The dashboard opens, the API starts, and the app starts once the API is ready. Each head is built before it starts: it shows as **Building**, or as **Queued** while another head of the app builds, since heads share the project's `obj` folder. Its build output is in its console log.

* Hot Reload works with or without an IDE. The heads use the dev server an IDE already runs for the solution, or the AppHost starts one with the `uno.devserver` tool when the first head starts. It is the `uno-devserver` resource in the dashboard. A head shows **Waiting for dev server** until it is ready.
* The dev server accepts connections from your network, and on Windows its first start can ask to add a firewall rule. To run without it, for example offline or in CI, set `Uno__DevServer__Enabled=false` in the AppHost's environment, or `"Uno": { "DevServer": { "Enabled": false } }` in its `appsettings.json`.

### If the app does not start

* A build error stops the head. The build output is in its console log in the dashboard.
* A message that the project does not target the head's framework names the ones it does. Set one with `WithTargetFramework`.
* Failed requests of `app-desktop` to a `localhost` port that is not the API are Hot Reload looking for a dev server. The `uno-devserver` resource gives the reason none is available.
* The values Aspire passes are also visible to the app's build. Do not share a binary log of a build started by the AppHost.

## WebAssembly

A browser has no process environment, so the address of the API is written into the app when it is built. The `Uno.Extensions.Aspire` package from step 1 does this; the app's project needs no other change.

* Add the head in the AppHost's `Program.cs`, and tell the API which origin the browser calls from:

    ```csharp
    var app = builder.AddUnoProject("app", "../MyApp/MyApp.csproj");

    app.AddDesktop().WithReference(api).WaitFor(api);

    var wasm = app.AddWebAssembly().WithReference(api).WaitFor(api);

    api.WithEnvironment("Cors__Origin", wasm.GetEndpoint("http"));
    ```

* In the API, allow that origin and no other. `UseCors` needs the CORS services, so register them before the app is built:

    ```csharp
    builder.Services.AddCors();

    var app = builder.Build();

    if (app.Configuration["Cors:Origin"] is { } origin)
    {
        app.UseCors(policy => policy.WithOrigins(origin).AllowAnyHeader().AllowAnyMethod());
    }
    ```

    The API then allows no cross-origin call when it runs without the AppHost.

* Start `app-wasm` from the dashboard. It does not start with the AppHost, so a run does not build every head. Once it is healthy, open its URL.

What to know:

* Every variable set on the head reaches the app: the addresses of referenced services, and anything added with `.WithEnvironment`. Anyone who opens the page can read them, so give the head no secret; its log warns when a value holds one. The dashboard's key is never passed. A variable with a quote (`"`) or a backslash (`\`) in its value cannot be passed: it is left out, and the log warns. A service address that cannot be passed stops the head instead.
* If the API exposes `https`, the app uses it, and the browser has to trust the API's development certificate.
* The app's logs reach the dashboard through the dev server, in Debug builds. Traces from the browser have not been verified, and metrics are not exported.
* The address is in every Debug build of the WebAssembly target made while the AppHost runs, including the ones your IDE makes. Release builds and publishes never carry it.
* The AppHost keeps the address in the app's `obj/uno-aspire` folder and removes it when it stops. A build that uses it lists the names in its output.

### If the WebAssembly app cannot reach the API

* **CORS error in the browser console:** the API does not allow the head's origin. Check that the AppHost passes `Cors__Origin` and that the API reads it.
* **Certificate error:** the browser does not trust the API's development certificate. Run `dotnet dev-certs https --trust`.
* **The app calls `api` by name, or calls nothing:** the address is not in the app. Read the head's log: a warning says when the app does not reference `Uno.Extensions.Aspire`.
* **Build warning `UNOASPIRE103`, saying the file was removed:** an AppHost that was killed instead of stopped, as an IDE's stop does, left its addresses in `obj/uno-aspire`. A running AppHost renews them every minute; once they are five minutes old, the next build removes them and the app gets no address from Aspire. Start the head from a running AppHost again. If the AppHost was only paused in a debugger, or the machine slept, it writes them again within a minute, for the next build.
* **Build warning `UNOASPIRE101`:** the AppHost wrote the values in a format this version of `Uno.Extensions.Aspire` does not read. Update both packages to the same version.
* **Publishing:** do not publish with `--no-build` after a build started by the AppHost. That copies the development address into the output.

## Mobile target selection

All four mobile heads (`AddAndroidEmulator()`, `AddiOSSimulator()`, `AddAndroidDevice()` and `AddiOSDevice()`) select a target when you start the head. Without a pin, the only eligible target is selected automatically; multiple eligible targets prompt in the **Aspire dashboard**. Running emulators and booted simulators are listed first. Canceling the picker leaves the head in its previous state. For a new head this is **Not started**; click **Start** to choose again. Canceling **Restart** leaves the running head alone. No build or relay setup begins until selection succeeds. An invalid choice, no eligible targets, or unavailable interaction when a choice is required is a command error. There is no console prompt or arbitrary-target fallback. Implicit selection is reevaluated independently for each head on every Start. While a head is selecting its target, including while a stopped emulator boots, another **Start** or **Restart** of that head is refused.

Pinning a target bypasses the picker. If the pinned target is unavailable, startup fails rather than selecting another target. Use the emulator/simulator `WithDevice(...)` examples below or the physical head's optional `deviceId:` argument for unattended starts.

## Android emulator

An Android app does not inherit the environment of the command that deploys it, so the address of the API is written into the app when it is built, as for WebAssembly. The `Uno.Extensions.Aspire` package from step 1 does this.

* Make a running Android emulator or an installed Android Virtual Device (AVD) available. The picker offers both running emulators and installed AVDs; selecting a stopped AVD starts it before deployment.
* Add the head in the AppHost's `Program.cs`:

    ```csharp
    app.AddAndroidEmulator().WithReference(api).WaitFor(api);
    ```

    To pin a **running emulator serial**, use this registration instead:

    ```csharp
    app.AddAndroidEmulator().WithDevice("emulator-5554")
        .WithReference(api).WaitFor(api);
    ```

    Use the exact serial from `adb devices`, not an AVD name. Select an installed AVD through the dashboard to start it.

* Keep the Uno dev server enabled (the default). Local HTTP and HTTPS services use its relay; do **not** add an Android cleartext policy or install the host's development certificate for them. Remove any manifest exception added solely for the old emulator route.

* Start `app-android` from the dashboard. The first start builds and deploys the app, which takes a few minutes. Stopping the head closes the app on the emulator.

What to know:

* `https+http://api` prefers the API's HTTPS endpoint, including when the API only offers HTTPS. The emulator receives a placeholder; the dev server opens the actual HTTP or HTTPS connection on your machine. Endpoints outside your machine's loopback stay direct.
* The variable names are written in upper case, because Android drops lowercase ones. Configuration keys ignore case, so the app reads them as usual.
* As for WebAssembly, anyone who unpacks the APK can read its baked values.
* The app's telemetry reaches the dashboard through the dev server, in Debug builds.
* As for WebAssembly, the address is in every Debug build made while the AppHost runs, and in no Release build or publish.
* It needs the Android workload 36.1.118 or later, which writes these values into the app; an older one gives build warning `UNOASPIRE102`.

### How the Android relay works

Local `services__*` addresses and matching endpoint aliases are written as `.uno-relay.invalid` placeholders. They are never replaced by a cleartext fallback. A Debug app needs the Uno dev server bridge and `UseAspire()` to call them. A custom loopback URL that does not match a referenced service is not exposed by the relay. If the AppHost disables the dev server, use an endpoint the emulator can reach directly instead.

* When the app is not connected to the dev server, each attempt of a call fails after 5 seconds with a message that names the dev server. A `GET` is retried by the resilience handler, so it takes longer to fail. Even when the app disables its HTTP timeouts, the relay stops waiting after 105 seconds.
* It carries requests and responses of up to 16 MB, whole. Streamed responses, server-sent events, WebSockets and SignalR do not go through it. gRPC (including unary calls) and HTTP/2-only endpoints are not supported.
* Relayed requests bypass the platform cookie container. Explicit `Cookie` and `Set-Cookie` headers pass through, but authentication that relies on the container does not work through the relay.
* Only clients from `IHttpClientFactory` use it, which the clients of `UseHttp` are. A WebView, the browser of a sign-in or a client created with `new HttpClient()` cannot resolve the address.
* A redirect is not followed for the app: the app gets the `3xx` response. Kiota clients follow it themselves.
* The calls cross the dev server connection unencrypted until the dev server supports TLS. For an emulator they never leave your machine.

### If the Android app cannot reach the API

* **Target selection stops startup:** check running emulators with `adb devices` and installed AVDs with `emulator -list-avds`. With multiple eligible targets, choose one in the Aspire dashboard or pin a running serial with `WithDevice(...)`. A canceled picker, unavailable interaction, or unavailable pin does not launch another emulator.
* **Build warning `UNOASPIRE102`, saying the SDK did not write the environment:** update the Android workload, `dotnet workload update`.
* **The build output has no `Uno.Extensions.Aspire: the app's build gets these values from the running Aspire AppHost` line:** the app does not reference `Uno.Extensions.Aspire`; the head's log warns about it too.
* **A call fails saying the dev server is not connected**: the app has not reached its dev server yet. Check the `uno-devserver` resource in the dashboard, and wait for Hot Reload to connect in the app.
* **A call fails saying the dev server has no such service**: the app was built in an earlier AppHost run. Start the head from the dashboard again.

## iOS simulator

An iOS app does not inherit the environment of the command that starts it either, so the address of the API is written into the app when it is built. The `Uno.Extensions.Aspire` package from step 1 does this. The AppHost has to run on a Mac with Xcode.

* Make an eligible iOS simulator available in Xcode. The only eligible simulator is selected automatically; multiple eligible simulators prompt in the Aspire dashboard.
* Add the head in the AppHost's `Program.cs`:

    ```csharp
    app.AddiOSSimulator().WithReference(api).WaitFor(api);
    ```

    To pin a simulator, use `AddiOSSimulator().WithDevice(nameOrUdid)`, for example:

    ```csharp
    app.AddiOSSimulator().WithDevice("iPhone 17")
        .WithReference(api).WaitFor(api);
    ```

    `xcrun simctl list devices available` lists the names and UDIDs on this Mac. A name must identify an eligible simulator on the current Mac; a UDID identifies that Mac's simulator.

* Start `app-ios` from the dashboard. The first start builds the app, which takes a few minutes. Stopping the head, or the AppHost, closes the app on the simulator.

What to know:

* An address on your machine, a service's or any other, reaches the app unchanged, since the simulator shares your machine's `localhost`, but over `http` only: the simulator does not trust your machine's development certificate, so `https+http://api` resolves to `http`.
* As for WebAssembly, every variable set on the head reaches the app, and anyone who unpacks the app can read them. A variable with a backslash in its value is left out, and the log warns.
* The app's telemetry reaches the dashboard through the dev server, in Debug builds. Its HTTP calls show as traces only when the endpoint sets `UseNativeHandler = false`: the native iOS handler skips .NET's HTTP tracing. The `ApiClient:UseNativeHandler` setting is read only when the app passes no `EndpointOptions`.
* The iOS workload has to match Xcode: a 26.x workload needs Xcode 26, and with a newer Xcode it refuses to build (`requires Xcode 26.0`).
* The head sends the app's output to its log, through the run's `_MlaunchStandardOutputPath` and `_MlaunchStandardErrorPath` properties. To write it to a file instead, set `StandardOutputPath` or `StandardErrorPath` in the app's project or with `WithArgs("-p:StandardErrorPath=<file>")` (iOS workload 27.2 or later; with an older one, use the `_Mlaunch` name in `WithArgs`). An `_Mlaunch` name set in the app's project has no effect: the head's wins. The dashboard marks every line of the app as an error, since its log arrives on `stderr`. The system log cuts a console entry at about 32 KB; the telemetry carries it whole.
* As for WebAssembly, the address is in every Debug build for a simulator made while the AppHost runs, and in no ordinary IDE device build, Release build or publish. Physical-device heads use their own scoped environment: on a device, `localhost` is the device itself. It replaces a variable of the same name set with `--setenv` in `MtouchExtraArgs`.

### If the iOS app cannot reach the API

* **Build warning `UNOASPIRE104`, saying the SDK did not pass the environment to the bundler:** update the iOS workload, `dotnet workload update`.
* **Target selection stops startup:** check `xcrun simctl list devices available`. With multiple eligible simulators, choose one in the Aspire dashboard or pin one with `WithDevice(nameOrUdid)`. No eligible simulator, cancellation, or unavailable interaction when a choice is required stops startup safely.
* **The head stops right away, saying it found no simulator with the name you gave:** `xcrun simctl list devices available` lists the ones on this Mac. A simulator of a runtime Xcode no longer has is not one of them.
* **The head's log warns that the app gets no address for a service:** the API offers only `https` on your machine. Give it an `http` endpoint.
* **The API answers with a redirect to `https`:** it calls `UseHttpsRedirection()`. Skip that call in Development, or the simulator ends on the untrusted certificate.
* **The build output has no `Uno.Extensions.Aspire: the app's build gets these values from the running Aspire AppHost` line:** the app does not reference `Uno.Extensions.Aspire`; the head's log warns about it too.
* **The head's log warns that stopping it will leave the app running:** the warning says why. Most often the project sets no `ApplicationId`, for example when the bundle identifier is only in `Info.plist`: set `ApplicationId` in the project.
* **The app's log says App Transport Security blocked the request:** allow local networking in `Info.plist` with `NSAppTransportSecurity` / `NSAllowsLocalNetworking`.
* **The app freezes while the head still shows as running:** a log entry over 8 KB blocked the app's output. Update `Uno.Extensions.Aspire.Hosting`. If it still freezes, [report it](https://github.com/unoplatform/uno.extensions/issues): the iOS workload may no longer read the `_Mlaunch` properties.

## Physical Android and iOS devices

Register a physical device with `AddAndroidDevice([ResourceName] string? name = null, string? deviceId = null)` or `AddiOSDevice([ResourceName] string? name = null, string? deviceId = null)`. The ID is optional: omit it for automatic selection of the only eligible phone or a dashboard choice among multiple eligible phones. A single positional string names the resource; it is **not** a device ID.

Choose one registration form per phone:

```csharp
// No arguments: default resource name, automatic selection or dashboard picker.
app.AddAndroidDevice().WithReference(api).WaitFor(api);
app.AddiOSDevice().WithReference(api).WaitFor(api);

// Alternatively, name only: same selection, custom dashboard resource name.
app.AddAndroidDevice("android-phone").WithReference(api).WaitFor(api);
app.AddiOSDevice("ios-phone").WithReference(api).WaitFor(api);
```

The default names are `app-android-device` and `app-ios-device` for a project registered as `app`. Without an ID, the only eligible physical phone is selected automatically; multiple eligible phones prompt in the Aspire dashboard. No eligible phones, cancellation, or unavailable dashboard interaction when a choice is required stops startup safely. Android implicit selection is **USB-only** and excludes emulators and paired Wi-Fi targets. To use a paired Wi-Fi Android phone, pin its exact `adb devices` identifier with `deviceId:`. iOS implicit selection considers physical devices, not simulators.

For multiple phone heads, give each head a distinct resource name. Pin an explicit ID to bind each head to a particular phone and bypass the picker. Keep machine-specific IDs in local AppHost configuration (for example, environment variables `Devices__AndroidSerial` and `Devices__iOSUdid`) rather than committing them:

```csharp
var androidSerial = builder.Configuration["Devices:AndroidSerial"]
    ?? throw new InvalidOperationException("Configure Devices:AndroidSerial.");
var iosUdid = builder.Configuration["Devices:iOSUdid"]
    ?? throw new InvalidOperationException("Configure Devices:iOSUdid.");

app.AddAndroidDevice(name: "android-phone", deviceId: androidSerial)
    .WithReference(api).WaitFor(api);
app.AddiOSDevice(name: "ios-phone", deviceId: iosUdid)
    .WithReference(api).WaitFor(api);

// To pin a phone while keeping the default resource name:
// app.AddAndroidDevice(deviceId: androidSerial);
// app.AddiOSDevice(deviceId: iosUdid);
```

Add only the heads you intend to use. Android requires the Android SDK and an authorized device listed by `adb devices`. Device launch must not use the emulator flag `AdbTarget=-e`.

iOS requires macOS, Xcode, a paired and trusted phone with Developer Mode enabled, and valid signing/provisioning for the app and device. Use the physical hardware UDID shown by Xcode's Devices and Simulators window, not a simulator UDID. Simulator selection is separate: use `AddiOSSimulator().WithDevice(nameOrUdid)` to pin a simulator.

Start each phone head explicitly in the dashboard. These heads are run-only and are excluded from deployment manifests. The phone build and baked environment are scoped to that head; two named heads can have different service references and environment without overwriting each other's settings. Ordinary IDE builds do not automatically consume a device head's environment.

The phone must be able to reach the Uno dev server over the selected network or paired-device connection. USB or Wi-Fi deployment alone does not prove that connection works. Referenced loopback HTTP(S) services and OTLP go through the dev server relay; non-loopback services keep their direct addresses. Do not add a cleartext policy, an emulator flag or a loopback alias for this route. Keep the dev server enabled for relayed services: there is no direct loopback fallback. The [relay limits](#android-emulator) still apply, and host-side HTTPS does not encrypt an unencrypted dev server connection.

Stopping the head or AppHost ends its launch tooling. It does **not** guarantee termination of the app on the physical phone; close it on the device when needed. Do not log secrets, tokens or environment values, and never put backend secrets into the inspectable client environment.

## Debugging the app

The heads are processes the AppHost starts; your IDE does not attach to them. To debug the app, keep the AppHost running for the backend and start the app from your IDE:

* **Desktop:** the app reads the address from the environment or from a `services` section, see below.
* **WebAssembly, Android emulator and iOS simulator:** a Debug build reads the address the AppHost wrote, once the head has been started from the dashboard in this AppHost run. Stop the head, then start the app from your IDE.

Physical-device heads do not automatically inject their environment into ordinary IDE builds. Debugging a separately built phone app requires deliberate configuration for that app; Hot Reload connectivity is not debugger attachment.

## Running the app without the AppHost

Nothing supplies the address, so give it yourself, in a `services` section of a settings file:

```json
{
  "services": {
    "api": {
      "http": [ "http://localhost:5171" ]
    }
  }
}
```

or in the environment before starting the app:

```bash
# bash
export services__api__http__0=http://localhost:5171
```

```powershell
# PowerShell
$env:services__api__http__0 = "http://localhost:5171"
```

Under the AppHost, the addresses Aspire passes for a service replace that service's section, so the section can stay.

## Limits

* The head contract covers desktop, WebAssembly, the Android emulator, the iOS simulator and physical Android/iOS devices. There are no heads for Mac Catalyst or Windows (WinAppSDK). Device heads are run-only; stopping their launch tooling does not guarantee the app stops on physical hardware.
* The AppHost API is experimental (`UNOASPIRE001`).

## Resilience

`UseAspire()` adds the [standard resilience handler](https://learn.microsoft.com/dotnet/core/resilience/http-resilience) to every `HttpClient` the app creates through `IHttpClientFactory`, including clients that call other services.

| Default | Value |
|---|---|
| Timeout for one attempt | 10 seconds |
| Timeout for the whole request | 30 seconds |
| Retries | 3, for `GET` and other safe methods only |
| Circuit breaker | Opens when 10% of at least 100 calls in 30 seconds fail, for 5 seconds |

`POST`, `PUT`, `PATCH` and `DELETE` are never retried: a retried `POST` could create a duplicate.

A call that times out throws `Polly.Timeout.TimeoutRejectedException`, and a call made while the circuit is open throws `Polly.CircuitBreaker.BrokenCircuitException`. Neither is an `HttpRequestException`, so check your `catch` blocks.

To change a value for every client, or to turn the resilience handler or the telemetry off, pass options:

```csharp
.UseAspire(options =>
{
    options.ConfigureResilience = resilience => resilience.AttemptTimeout.Timeout = TimeSpan.FromSeconds(20);
    // options.UseResilience = false;
    // options.UseTelemetry = false;
})
```

With the resilience handler off, Kiota clients keep their own retries.

Each call to `UseAspire` changes the same options, in order, so a call with options after a library's own call to `UseAspire()` still applies.

### Opt a client out

The timeouts run until the response headers arrive, so a large upload or a slow endpoint will exceed them. Remove the handler for that client:

```csharp
.UseHttp((context, services) => services
    .AddKiotaClient<UploadClient>(
        context,
        name: "Uploads",
#pragma warning disable EXTEXP0001 // RemoveAllResilienceHandlers is still marked experimental
        configure: (builder, _) => builder.RemoveAllResilienceHandlers()))
#pragma warning restore EXTEXP0001
```

### Kiota clients

Kiota has its own retry handler. With `UseAspire()`, `AddKiotaClient` turns it off so the resilience handler is the only one that retries.

* To keep Kiota's retries, register your own `RetryHandlerOption` in the container. Yours is used. Kiota also retries `POST`, so both layers then retry.
* A Kiota client that removes the resilience handler has no retries, unless you register a `RetryHandlerOption`.

## Telemetry

Telemetry is exported only when the app runs in the Development environment, which the AppHost sets on every head, and has somewhere to send it:

* A WebAssembly, Android or iOS head started by the AppHost with a dev server sends its telemetry through the dev server, which forwards it to the dashboard, in Debug builds. The dashboard's key stays on your machine.
* Otherwise the app sends it to the OTLP endpoint it is given (`OTEL_EXPORTER_OTLP_ENDPOINT`), which `AddDesktop()` does.

An app started any other way registers no exporter and no instrumentation.

A released app exports nothing, even when an OTLP endpoint appears in its configuration. To export from every environment, set `options.ExportTelemetryInAllEnvironments = true`; the app then sends its logs, traces and metrics to whatever endpoint that variable or a settings file names.

* Traces and metrics cover `HttpClient` calls; logs come from `ILogger`.
* A WebAssembly app exports logs, only in Debug builds. Its traces have not been verified, and it exports no metrics.
* `UseAspire()` owns the OTLP exporter. Do not register a second one.
* Batches are sent every few seconds. The last one is sent only if the app stops its host, so closing the window usually loses it.

## See also

* [How-To: Create a Kiota Client](xref:Uno.Extensions.Http.HowToKiota)
* [How-To: Configure with endpoint options](xref:Uno.Extensions.Http.HowToEndpointOptions)
