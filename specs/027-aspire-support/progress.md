# 027 - Aspire support: progress

Lots 1 to 6 are tracked by their pull requests (#3309, #3310, #3311, #3317, #3321). This file
tracks lot 7, *API calls through the dev server*, on branch `dev/sb/aspire-api-relay`, stacked on
`dev/ks/aspire-telemetry` (#3321).

## Lot 7 plan

Spec

- [x] Section *API calls through the dev server* in `spec.md`, lots 7 and 8, tests, out of scope.
- [x] *Proven and unproven* filled in.

Dev server add-in (`Uno.Extensions.Aspire.DevServer`)

- [x] Frames: `HttpRelayRequest`, `HttpRelayCancel`, `HttpRelayResponse`.
- [x] Relay file: `ServiceRelayFile` (placeholder origin to real address), shared with the AppHost.
- [x] `HttpRelayForwarder`: allow-list lookup, forward, `Location` rewrite, limits, no header or body
      in logs.
- [x] `HttpRelayProcessor`: answers through `IRemoteControlServer.SendFrame`, one at a time.
- [x] Tests: `Given_HttpRelayForwarder`, `Given_HttpRelayProcessor`.

Proof on a real dev server (Uno 7.0.29 and 7.1.0-dev.634)

- [x] The processor gets the connection's `IRemoteControlServer` from its constructor.
- [x] A response frame written by the dev server reads back with System.Text.Json (body, headers).
- [x] The bridge compiles against `Uno.WinUI.DevServer`, warnings as errors.
- [x] `FrameReceived` fires for a scope no client processor is registered for: the emulator run
      got its answers this way.

App (`Uno.Extensions.Aspire`)

- [x] `DevServerHttpRelay`: the hook the bridge registers, and the pending requests.
- [x] `DevServerHttpHandler`, added innermost through an `IHttpMessageHandlerBuilderFilter`, only
      when the AppHost gave the app a placeholder.
- [x] `ServiceAddresses` picks the relayed addresses when the relay is available.
- [x] Span and trace context on a relayed request; the source added to the exported traces.
- [x] Bridge: sends request and cancel frames, passes response frames and disconnections.
- [x] Tests: `Given_DevServerHttpHandler`, `Given_Aspire_HttpRelay`.

AppHost (`Uno.Extensions.Aspire.Hosting`)

- [x] Setting `Uno:DevServer:RelayServices`, off by default.
- [x] Android emulator head: relayed variables beside the direct ones, the relay file, its lease.
- [x] Tests: `Given_AndroidEmulatorHead` additions, `Given_ServiceRelay`.

Docs and checks

- [x] `doc/Learn/Aspire/HowTo-Aspire.md`: the setting and what it changes for the Android head.
- [x] Release build of `Uno.Extensions-packageonly.slnf`: 0 errors; 1536 warnings, none in an Aspire
      project. The count was not compared with the base branch.
- [x] `Uno.Extensions.Aspire.Tests`: 106 passed.
- [x] `Uno.Extensions.Aspire.Hosting.Tests`: 134 passed, 1 failed:
      `Given_AppBuildLogic.When_AppIsBuiltWhileTheHeadRuns_Then_TheBuildCarriesTheValues`, on macOS,
      with and without this lot (a `\` in a value comes back as `/`).
- [x] Run on a generated sample: the Android emulator head called the API over `https` through the
      dev server, with `Uno__DevServer__RelayServices=true` and no network security configuration.
      First `GET` and `POST` answered in 1.7 s; see *Proven and unproven* in `spec.md`.
- [x] Run on a physical Android device (Pixel 10 Pro, API 37) over Wi-Fi, the head's run arguments
      changed to `--device <serial>` in the test AppHost: first `GET` and `POST` answered in 2.0 s.
- [x] Run on a physical iOS device (iPhone 14, iOS 26.6) over macOS's device tunnel, built by hand with the
      AppHost's values as `--setenv` and the dev server port: first `GET` and `POST` answered in 1.3 s.
- [ ] `/review-panel`, before the commit.

Open, outside this lot

- The emulator's slow dev server connection (lot 6), which keeps the setting off by default. Not
  tried: `-p:UnoRemoteControlHost=10.0.2.2` on the emulator head's build.
- The emulator head does not start when a device is attached too: `dotnet run` asks for `--device`
  and `-p:AdbTarget=-e` does not answer it. Found on the device run; not fixed in this lot.
- Lot 8: heads for physical Android and iOS devices. The iOS simulator head is in the stack below this lot.
- With Carl: the certificate of a dev server that serves TLS and how a device trusts it; whether an
  add-in can open listeners, for the reverse proxy that would cover WebViews, sign-in and streams.

## Review

*To write when the lot is done.*

## Restack onto the iOS base

The relay builds on the base's shared DevServer discovery and keeps the iOS simulator lifecycle and
environment rules. The HTTP relay id is baked independently of the dashboard's telemetry destination.
The bridge compile check compiles the mobile relay along with the telemetry bridge.

## PR #3326 review follow-up

- [x] Inventory open GitHub threads against the current head and group by root cause.
- [x] Lock down header forwarding, lease expiry and removal, and diagnostic redaction.
- [x] Bound caller waits and verify cancellation during an in-progress send; document the limits of per-relay serialization.
- [x] Consolidate wire contracts; validate `HEAD`, bounded request buffering, and one-time bridge registration.
- [x] Document cookie and HTTP version limits; verify response disposal before dismissing bot threads.
- [x] Run Release Aspire suites, the bridge compile check and a package-backed build matrix.
- Reply to each reviewed thread and resolve it after pushing the fixes.

### Decisions

Keep HTTP relay correctness and the allow-list lifetime in this PR. Cookie-container emulation is
out of scope: a relayed request bypasses the platform transport, and copying cookies requires a
platform-specific design with origin and redirect coverage. Keep the per-relay gates only where
the DevServer transport requires serialized WebSocket writes; they don't serialize other scopes.

### Review and validation

- Eight regression cases failed before the fixes. Final Release suites: 126 client tests and 191
  hosting tests passed; four hosting tests skipped. The bridge compile check and a generated app's
  Debug/Release compilation using the packaged targets passed on Android, iOS and desktop. No
  on-device run was performed.
- The package-only solution restore with all platform heads disabled fails in the MAUI Skia
  runtime project with `MSB4181` on the prior head as well. The Aspire package itself packed and
  compiled in the generated app.
- The review panel flagged normal disconnect noise and unclear stale-lease diagnostics; both were
  addressed. The first registration wins, unrelated scopes do not share the HTTP send gates, and
  missing relay files stay revoked until the head starts again.

## Uno and MAUI architecture comparison (2026-12-08)

- [x] Trace discovery, launch, environment delivery and telemetry in the Uno branch.
- [x] Cross-check both MAUI guides against the Aspire hosting implementation and playground client.
- [x] Record the [comparison](maui-comparison.md), distinguishing documented support, source behavior and device experiments; check source links.

Review: checked the report’s references against local source, upstream files and the pinned Aspire Git tree. Compared the Android no-ID path with the v13.6.5 and v17.0.1 tags. Documentation only; no build, device or dashboard test was run for this comparison.

## Replace Android loopback service discovery with the DevServer relay

- [x] Reproduce the no-flag Android service address and alias contract in the hosting suite.
- [x] Make local Android service endpoints relay-only; keep external endpoints direct and other heads unchanged.
- [x] Update setup guidance and clarify physical device relay vs. orchestration evidence.
- [x] Verify client, hosting, and build-target behaviors.

Review: the Android build-output regression failed with the old loopback address before the fix and passed with only relay placeholders and the relay id. Release suites: 126 client tests passed; 186 hosting tests passed, four skipped. The package-only Release build completed with 1,531 warnings and no errors; not a warning-free build. No new physical-device run was performed.

## Physical Android and iOS heads (stacked on #3326)

- [x] Add explicit physical targets without changing emulator or simulator selection.
- [x] Scope build artifacts, relay leases and baked environment to each device head; verify simulator and ordinary IDE builds cannot consume phone values.
- [x] Test CLI arguments, service/telemetry configuration, build/publish gates and error cases.
- [x] Document pairing, signing, connectivity, shutdown behavior and verification limits; publish the stacked draft PR.

Review: Release suites passed (230 hosting, four platform skips; 126 client). The package-only Release build had zero errors and 1,531 warnings, the same count as the parent control. Android ARM64 SDK smoke build included the isolated value in `__environment__.txt`. USB deployment, launch and in-app scoped environment passed on a Pixel and iPhone via each real pre-start event and resolved run command. A separate dashboard run verified both heads: backend GET and POST with per-device markers, structured OTLP logs, and GET/POST traces. Dashboard Stop ended each launcher with code 143; both apps continued running on hardware. See the [lot 8 verification boundaries](spec.md#physical-device-heads-lot-8) and [stacked draft PR](https://github.com/unoplatform/uno.extensions/pull/3337).

## Align device registration with MAUI

- [x] Cover parameterless, name-only and explicitly pinned device registrations.
- [x] Make selection optional, keep physical and virtual targets distinct, and update examples.
- [x] Verify both device paths on hardware and update the stacked PR.

Review: The Release hosting suite passed 269 tests (four platform skips); the client suite passed 126. Package-only Release build: zero errors, 1,531 warnings, as on the parent. From the dashboard, name-only registrations selected the USB Pixel (with an emulator online) and the paired iPhone, without a prompt. The loopback-only backend received fresh marked GET/POST requests and matching bodies from both. Both resources emitted success logs and GET/POST traces. No Stop action was requested for this run.

## Dashboard target selection for every mobile head

- [x] Discover eligible Android/iOS targets separately for emulator, simulator and physical heads.
- [x] Resolve at Start: honor a pin, auto-select one, prompt for multiple, stop on cancel, zero or invalid choice.
- [x] Exercise dashboard choices, run the hosting regressions, document scope, and update #3337 without stopping the user's AppHost.

Review: A separate Aspire 13.6.5 dashboard offered 36 real Xcode simulators. Cancel produced no build; selecting the second simulator passed its UDID through `Device` and `_DeviceName`. In the same harness, two authorized Android phone fixtures and two running emulator fixtures produced separate pickers; the selected second serial reached the guarded SDK build in each case. The probe intentionally stopped before deployment. Multiple physical iPhones and cold AVD boot were covered with deterministic discovery/tooling tests, not live hardware. The original dashboard and phone apps were not restarted.

### Canceling a mobile Start

- [x] Reproduce the resource state on cancellation and locate the Aspire lifecycle boundary.
- [x] Distinguish a dismissed picker from discovery or build failure; keep Start available for a retry.
- [x] Verify state and retry in a separate dashboard session before updating the PR.

Review: The old DCP log showed `Failed to start resource` for `OperationCanceledException` after Cancel. Verified on Aspire 13.6.5 with the real command service, DCP, Xcode simulator discovery and scripted interaction answers: cancellation returned `Canceled`, the resource remained `NotStarted`, and the build marker was absent. A confirmed retry reached the guarded SDK build with two prompts total across both attempts. The separate headless dashboard run observed Not started; its full retry sequence was inconclusive because Fluent UI intermittently failed to focus the choice dialog. Start/Restart regressions passed; Release hosting tests: 316 passed, four platform skips. Incremental package-only Release build: no errors or warnings.

## Large log entries on the iOS simulator head ([#3340](https://github.com/unoplatform/uno.extensions/issues/3340))

- [x] Reproduce the freeze under the AppHost and with a plain `dotnet run`, with and without a terminal.
- [x] Find what does not read the app's output: a standalone FIFO test, the app's and `simctl`'s stacks.
- [x] Red test on the head's run arguments, then the output paths in `AddiOSSimulator`.
- [x] Run the packed fix on a simulator: large entries, Stop, a second start, Hot Reload, telemetry.
- [x] Record the cause, the 8,192-byte threshold and the system log's 32 KB limit in `spec.md`.

Review: see *iOS simulator* in `spec.md` for the cause. The three argument tests failed before the
change and pass after it; they run on every OS. With the packed head on a simulator (macOS 27.2,
Xcode 27.2, the 27.2 pack), entries of 10,000 and 20,000 characters and every heartbeat after them
reached `aspire logs`; the 200,000-character one arrived cut at 32,719 characters, and whole in
the telemetry. Stop closed the app, a second start ran, a XAML and a C# change reached the app, and
stopping the AppHost left no process. Older packs and Xcode versions were not run. Nothing was
changed for the physical iOS head.

### Review follow-up

- [x] Settle with a standalone project whether a property set in a target wins over a `-p:` one.
- [x] Set only the internal names, so a path the app or the AppHost sets wins; test the decision.
- [x] Check every user override on the 27.2 pack with `dotnet run` and under the AppHost.
- [x] Try the 26.0 pack; check the app exiting by itself, the bytes and streams the head relays.
- [x] Correct the spec: what happens without the internal names, how to recognize the freeze.

Review: a property set inside a target wins over a `-p:` one, and of two `-p:` values the last
wins; with the four properties, a `StandardErrorPath` in the app's project lost to the head's. With
the internal pair only, a public path given in the project or with `WithArgs`, and an internal one
given with `WithArgs`, reached mlaunch's `--stderr` and received the app's entries, through
`dotnet run` and under the AppHost. Hosting tests 327 passed / 5 skipped, client tests 126 passed
(Release, macOS); the public-name tests failed before the change. With the repacked head: 10,000
and 20,000-character entries whole, a second start, Hot Reload, telemetry, the app exiting by
itself (head *Finished*, exit code 0) and the AppHost stop. The 26.0 pack computed the same
`--stdout`/`--stderr`, but could not run with Xcode 27.2. The pty adds `\r`, which the head's log
does not show; log entries were on `stderr` before and still are.

Physical iOS head, not changed: one manual run, not through the AppHost's device head, of a device
build launched with `devicectl … --console` and `OS_ACTIVITY_DT_MODE=YES` passed entries of 10,000
and 20,000 characters without freezing. That is one check, not a proof for the head.

## End-to-end test in CI: a real AppHost with the desktop head

Issue [unoplatform/uno.extensions#3341](https://github.com/unoplatform/uno.extensions/issues/3341). Design in [End-to-end test with a real AppHost](spec.md#end-to-end-test-with-a-real-apphost).

- [x] Import the manual test's sample as `testing/AspireE2E`: the desktop head, no device, signing or machine setting, its own solution, packed packages only.
- [x] One script, `build/test-scripts/aspire-e2e.py`, for the build agent and a developer machine: packages, build, AppHost, report, checks, stop, logs, clean-up, time limit.
- [x] Type the JSON the probe and the API exchange (`Shared/Contracts.cs`, source-generated context).
- [x] Stage `Aspire_E2E` after `Packages`, on its `NuGet_Packages` artifact.
- [x] Keep it out of the package build and its test run.
- [x] Run it here: three passes in a row, a deliberate failure, the time limit, a signal, a checkout with nothing but the committed files.
- [x] Apply the review panel's findings: process ids, reported variables, package sources, failing fast, checks that can fail, the stage's trigger and artifact, the sample's leftovers.
- [ ] First pipeline run, see below.

| Check of the issue | State | Why |
| --- | --- | --- |
| The battery of direct calls | In | `T00` to `T33`, read from the report the app posts to the API; none may be not applicable. |
| What is written into the app: head log | In | The build's output and the app's console lines are in the head's log. |
| What is written into the app: values file | Deferred to [unoplatform/uno.extensions#3342](https://github.com/unoplatform/uno.extensions/issues/3342) | The desktop head has a process environment and no values file. The run checks that none is written and reads the values from the app's own environment instead. |
| The app's spans and logs on the dashboard, the API's span as child | In | Read with `aspire otel traces` and `aspire otel logs`. |
| Stopping the head closes the app | In | The app's process id comes from its requests; the heartbeat stops. The head is then started again. |
| Stopping the AppHost leaves no `.proj` in `obj/uno-aspire` | In place, not exercised | It cannot fail for the desktop head, which writes none. The run also checks that every process of the run has ended. |
| Hot Reload | Deferred | Needs an edit of the app's source during the run and a way to tell a late update from a lost one; a flaky check is worse than none. |

Decisions

- **The later copy of the manual sample**, the one with the device heads: same app, API and probe as the earlier one, and an AppHost that is a superset. The AppHost has the desktop head only. The probe and the API keep what the Android emulator head of [unoplatform/uno.extensions#3342](https://github.com/unoplatform/uno.extensions/issues/3342) runs: the relayed checks `T40` to `T46`, the client without resilience handler, `/e2e/reset`, and the Development environment an Android Debug build sets itself. What neither head uses (WebAssembly CORS, iOS log filter and scheme, the heartbeat's commands, the Hot Reload label) was removed.
- **Process ids are checked before anything is ended**: the API takes them unauthenticated, so the clean-up ends only the AppHost's process tree and reported ids of the sample's own processes.
- **The packed folder is the only source of its packages**, through package source mapping in a `NuGet.config` the script writes, generated from the folder's ids: a pattern such as `Uno.Extensions.*` would also take packages this repository does not pack (`Uno.Extensions.Logging.WebAssembly.Console`).
- **A retry on the desktop head fails the run**: its calls go to the same machine, and in every run so far the first call, the report and the heartbeats got through the first time. A relayed head keeps its retries.
- **The stage runs on Aspire changes only** and on every build that is not a pull request, and gates no publishing.
- **The package stage's artifact, not a second pack**: the test runs against the packages that would be published, built on Windows for every target, and the job does not build the repository again. The script can still pack, for a developer machine.
- **A Python script** with the standard library only: the agents and macOS have Python 3, and the run needs timeouts, signals, JSON and process tables, which the stock `bash` of macOS does poorly.
- **The Aspire CLI** reads the telemetry, stops and starts the head and stops the AppHost: it is the public way in, and Aspire 17 needs it installed anyway.
- **Aspire 17.0.0 only**, see the spec.

Review: on macOS, with Aspire 17.0.0, the .NET SDK 10.0.401 and `uno.devserver` 7.0.29. Three runs in a row passed all 11 checks (73, 76 and 79 s; battery 33 passed, 0 failed, `T22` not applicable). A run with `--fail-check T05` exited with 1, with that check named and the ten others passing, and left nothing running. A run with a 45 s limit exited with 124 and one ended by `SIGTERM` (sent twice) with 143; both stopped the AppHost and left no process and no listening port. From a checkout holding only the committed files, the script packed the repository under a new version and passed (120 s, of which 37 s for the pack). Three bugs of the script were found by these runs and fixed: it expected the report to be answered with 200 where the API answers 204, it read the head's log before the AppHost had forwarded the app's last lines, and its pack step passed `-r` to `dotnet build`. `dotnet build Uno.Extensions-packageonly.slnf -c Release`: no error, 1,584 warnings, the same count as before the change, and no project of the sample in its log. Release suites: 126 client tests passed; 322 hosting tests passed, five skipped. Not run here: anything on Linux, the pipeline stage, and the path where the build has to set up the Aspire CLI's bundle.

Review after the panel: on macOS, with Aspire 17.0.0, `uno.devserver` 7.0.29 and the packages packed before the review (the `src/` tree has not changed since). On the final script, three runs in a row passed all 12 checks (81, 73 and 79 s; battery 34 passed, none failed, none not applicable); a run with `--fail-check T05` exited with 1 after 75 s, that check named and the eleven others passing; a run with a 45 s limit exited with 124. A run whose app throws at start (a temporary edit, reverted) exited with 1 after 36 s: the script stopped waiting 1.6 s after the app wrote `E2E|STARTUP|FAIL`, 3.2 s after the head was running, and quoted the exception. Each of them left no process of the run and no listening port. A run with the .NET SDK 10.0.101 of the pipeline, installed in a folder of its own, passed: the AppHost, the head and the dev server ran on it, and its `dnx`, with an empty package cache, downloaded the dev server's CLI and ran it. With an empty package cache, a restore of the AppHost took `Uno.Extensions.Aspire.Hosting` from the packed folder only, and failed when that folder was empty although another source held the package; a restore of the app took every packed package from the folder and `Uno.Extensions.Logging.WebAssembly.Console`, which this repository does not pack, from the feeds. The branches a passing run does not reach (refused process ids, including the AppHost's folder and another checkout's app; a check that raises; a step that fails or times out; a failure marker, an ended head, API or dev server; a hung battery; an unreadable `UnoVersion`; a retry on the direct head) were driven one by one with decoy processes and written logs: 28 of 28 behaved as intended. `dotnet build Uno.Extensions-packageonly.slnf -c Release`: no error, 1,584 warnings, as before the change, none in an Aspire project or the sample. Release suites: 126 client tests passed; 322 hosting tests passed, five skipped.

To watch on the first pipeline runs:

- The pipeline itself: Linux, `xvfb-run` and `DISPLAY`/`XAUTHORITY` reaching the head through the orchestrator, the agent's SDK (10.0.101, which passed here, see above), `aspire setup` on a fresh agent, trusting the development certificate on Linux, the artifact's layout, the stage's trigger (`aspireChanges`), the cold dev server registration within the AppHost's two minutes.
- Timing on a slower agent: the windows of `T28` (8 s for 20 calls), `T29` and `T30` (the abort and the 10 s timeout), and the circuit breaker's margin.
- Cancelling the job: whether the agent's signal reaches the script through `xvfb-run`, so it stops the AppHost and publishes the logs.
- The first run on `main`, where the packages are signed: whether the sample restores them from the folder as it does unsigned ones.

## End-to-end test in CI: the dev server relay on an Android emulator

Issue [unoplatform/uno.extensions#3342](https://github.com/unoplatform/uno.extensions/issues/3342), on top of the desktop head's test. Design in [The Android emulator head](spec.md#the-android-emulator-head).

- [x] The Android emulator head in the sample: `AddAndroidEmulator()` pinned to the run's emulator, `net10.0-android` only when the run tests that head.
- [x] `--head android` and `--android-emulator` in the script: what the app received, the values file, the relay file, processes on the emulator through adb, the emulator's system log; no display needed on Linux.
- [x] `--nightly`: `T45`, the battery of the restarted app (after `POST /e2e/reset`), two rounds of dev server loss, the lease.
- [x] Stage `Aspire_E2E_Android` after `Packages`, on Aspire changes and every build that is not a pull request; wrapper `aspire-e2e-android.sh` that provisions and boots the emulator.
- [x] Nightly pipeline `aspire-e2e-nightly.yml`.
- [x] Run it here: two per-PR passes in a row, a nightly pass, a deliberate failure.
- [x] Rebase onto the reviewed desktop test ([unoplatform/uno.extensions#3346](https://github.com/unoplatform/uno.extensions/pull/3346)), align the stage with its conventions, and run it all again, with the desktop head.
- [x] Apply the review panel's findings (see "Review findings" below) and run it all again.
- [x] Apply the second review's findings (see "Second review" below) and run it all again.
- [ ] Register `aspire-e2e-nightly.yml` as a pipeline in Azure DevOps, with what it needs:
  - [ ] A YAML pipeline in the project of the `uno.extensions` pipeline (definition 112), on `build/ci/aspire-e2e-nightly.yml`, default branch `main`.
  - [ ] Its build service may read the runs and artifacts of definition 112 (View builds): it downloads `NuGet_Packages` of main's latest run tagged `nuget-packages-published` and reads that run's commit and end. No variable group, secret or service connection.
  - [ ] A run of definition 112 on `main` with the tagging step merged: until one has added the tag, the nightly finds no run to download from and fails.
  - [ ] A notification subscription for its failed runs, to whoever owns the Aspire packages: a scheduled run that fails tells no pull request author.
- [ ] First pipeline runs: Linux with KVM, the emulator the wrapper provisions, the agent's Android SDK and workload, timings, a cancelled run.
  - Run 253761 (pull request #3347): every runtime-test lane passed with the shared emulator helper, and so did the desktop end-to-end stage with the shared prerequisites. The Android stage failed: `uno-check` 1.34.1 installs the Android workload `36.0.0-rc.2.332`, which built the app without the AppHost's values (`UNOASPIRE102`), so the app called no address it knew; with that workload `dotnet run` also returned once the app started, and the head ended. The job now moves the Android manifest to 36.1.135, and the script fails at once on `UNOASPIRE102`.
  - Runs 253762 and 253764: the workload update failed with "Inadequate permissions": `uno-check` leaves the job's SDK folder `metadata` owned by root, and the job runs as the agent user. The step now takes ownership of the job's own SDK folder when it cannot write there.
  - Run 253770: the Android stage passed with the 36.1.135 workload, all 12 checks in 450 s; the battery passed 40 of 40, and `T31` answered 32 from a full barrier and refused 8. The desktop stage and every runtime-test lane passed too, after one retry of `Packages` for the flaky MVUX selection tests.

| Check of the issue | State | Why |
| --- | --- | --- |
| The full relayed battery `T00` to `T46` | In, but `T45` nightly | 40 checks on every run; `T45` waits 100 s. |
| The app gets placeholders and the relay id only, no loopback address | In | Read from the report (the app's environment), from the values file item by item, and from the relay file; `T32` checks it in the app too. |
| 16 MB bodies | In | `T46`, both ways, and one byte more refused. |
| 32 requests at once | In | `T31`: a barrier at the API holds the calls until 32 are held at once; exactly 32 answered from a full barrier, 8 refused with the relay's message, nothing else. |
| An unlisted service | In | `T40`, and `T41` for a listed host under the other scheme. |
| The 100 s wait | Nightly | `T45`. |
| The app's spans and logs on the dashboard, the API's span as child | In | Through the dev server; read with `aspire otel`. |
| The lease | Nightly | A removed relay file: refused with the AppHost stopped, and still refused while a second AppHost start has written a new relay id and file. The dev server is started by the script, not by the AppHost. An expired lease is the unit tests'. |
| Dev server loss | Nightly | Two rounds per run, the replacement dev server started by the script, not by the AppHost's `uno-devserver` resource; every failed beat must be the documented `HttpRequestException` in under 9 s, so the `TimeoutRejectedException` seen on Windows fails the run and is counted. Failed beats the API received are counted apart and warned on: a relay bug, [#3348](https://github.com/unoplatform/uno.extensions/issues/3348). |
| The battery of the restarted app | Nightly | A second deploy and battery; not asked by the issue. |
| An iOS build that carries a relay id, the device heads | Deferred | Lot 8: the sample has no device head yet. |
| Hot Reload over the relay | Deferred | As for the desktop head. |
| Aspire 13.6.5 | Deferred | As for the desktop head: one AppHost, on 17.0.0. |

Decisions

- **Per pull request: everything but the slow checks**; the nightly run adds the 100 s wait, the restarted battery, dev server loss and the lease, which together take minutes and are the most likely to vary for reasons outside the change.
- **A stage of its own, on Aspire changes only** for pull requests: an emulator costs an agent for half an hour.
- **The emulator is not the script's.** The script needs one running and names it on every command; the CI wrapper boots and stops it. A phone attached to the same machine is never listed nor used.
- **The packages of the Packages stage**, downloaded as the desktop job does; the nightly pipeline takes those of main's latest run tagged `nuget-packages-published` instead, so it builds and signs nothing, and fails when that run is over 7 days old.
- **`T31` checks the limit with a barrier at the API**, which holds the calls until 32 are held at once: exactly 32 answered and 8 refused, no longer a matter of when each call arrives; no pause after `T30`. See the spec, "`T31` and the relay's slots".
- **On top of the reviewed desktop script** ([unoplatform/uno.extensions#3346](https://github.com/unoplatform/uno.extensions/pull/3346)): the android head is `host_process: False`, so its process ids only need to be valid and are checked through adb; the Development check of the app's environment applies only to a head with a process environment; no wait of a dev server loss round or of the lease watches the dependencies, whose dev server is down on purpose; the AppHost's second start keeps the first one's ports; the emulator head's clean-up runs even when no AppHost started.

Review: on macOS (Apple silicon) with an Android 16 (API 36, arm64) emulator, Aspire 17.0.0, the .NET SDK 10.0.401 and `uno.devserver` 7.0.29, against packages packed from this branch, on a machine shared with other sessions (load average sampled every 15 s).

- Before the rebase: two per-PR runs and a nightly run passed with a 3 s pause before `T31`; one earlier nightly run had failed on `T31` alone (31 answers, 9 refusals, no timeout, load average up to about 45), and a run of a previous session had failed it with timeouts at a load average of 95 to 211.
- After the rebase onto the reviewed desktop test, the first per-PR run failed `T32` and the check of what the app received: the probe's new exact-name list of reported variables missed `SERVICES__API__HTTPS__0`, which the AppHost writes in upper case for an Android head (`BakedEnvironment`), on Android's case-sensitive environment. The probe now matches the names whatever their case. Every other check of that run passed, among them the desktop test's newer ones: the dev server port given to the head, and the AppHost's exit code 0 after `aspire stop`.
- On the final tree, packed once under a new version: two per-PR runs in a row passed all 12 checks (179 s and 178 s; battery 40 passed in 72 and 74 s, `T31` 32 answered and 8 refused in 4.2 s with no pause after `T30`; load average up to 16 and 17). A nightly run passed all 15 (551 s; both batteries 41 passed in 170 and 173 s, `T45` after 100.1 s; two loss rounds of four failed beats each, relayed again after 7.6 and 9.0 s; the lease refused 3 beats with the AppHost stopped and 3 after it started again, and the second AppHost exited with 0). A run with `--fail-check T05` exited with 1 after 178 s, `T05` the only failure and the 11 other checks passing; afterwards the five ports were free, no process of the sample was left, `obj/uno-aspire` was empty, the app was not running on the emulator and no `adb logcat` reader was left. The desktop head passed its 12 checks (77 s; battery 34 passed in 26 s).
- An Android restore of the sample under the `NuGet.config` the script writes, into an empty package folder, took all 18 packed packages from the packed folder only, 291 packages from nuget.org and 17 from the Uno feed, with the `net10.0-android` target.
- The CI wrapper's signal handling, tried with a stand-in for the test: under `exec`, a TERM or INT reaches the test, which finishes its clean-up before the wrapper's exit trap runs, and the wrapper exits with the test's code (143, 130).
- Observation, not a fixed defect: in every dev server loss round so far (four before the rebase, two after), the first heartbeat after the dev server came back failed within about 2 s (1.8 to 2.6 s) with "the dev server connection that carried the request closed before its answer arrived", and the next one went through. In the two rounds where the script still read the API, the API had received that beat: a POST the service ran was seen as failed by the app. The cause is not known; it may come from the dev server the script starts by hand. It meets the documented failure (an `HttpRequestException` naming the dev server). The other failed beats were `HttpRequestException`s saying the dev server is not connected, after 5.1 s; no `TimeoutRejectedException` in six rounds.
- Not run here: Linux, the CI wrapper itself (`bash -n`, and its signal handling with a stand-in), the x86_64 API 34 image it provisions, the pipeline stages and the nightly pipeline.

Review findings: a panel of seven reviewers. What changed, beyond the spec's account of each check:

- **The nightly pipeline builds no package.** It ran the Packages stage, which needs the signing secrets, signs every night and runs the whole unit-test suite; it now downloads `NuGet_Packages` of a run of main (`templates/aspire-e2e-prerequisites.yml`, `PackageSource: main`); which run, and what it fails on, changed in the second review (below).
- **One emulator helper.** `android-emulator.sh` is sourced by the runtime-test lanes and the Aspire wrapper, whose copy had lost the `emulator -list-avds` check of `specs/lessons.md`. The runtime-test lanes keep their steps; they now exit with 3 on a provisioning or boot failure. The 40-minute cap on `sdkmanager` this added was removed again in the second review.
- **Dev server loss** splits each round where the replacement listens, records whether the API received each failed beat, and warns on one it received; **the lease** now also proves that a second AppHost's new relay id leaves the old app refused; **`T31`** checked the API's peak instead of an exact count (a barrier since the second review); the waits on the app fail at once when it crashes or the emulator goes away; settings such as `E2E_SLOW_CHECKS` come from the arguments only; the values file was to hold exactly the expected names (none outside them since the second review).
- **Shared steps.** The two Aspire jobs share their prerequisites, with the Aspire CLI version in one place; the desktop job's steps and their order are unchanged.
- **Cancelling.** The Android job sets `PROCESS_SIGINT_TIMEOUT` and `PROCESS_SIGTERM_TIMEOUT`: agent knobs read from pipeline variables by the handler of the Bash task, whose task forwards the signal to its script; the script writes its summary as soon as it is interrupted.

Runs after the review, on the same machine and emulator, against the same packed packages (the only change under `src/` is a comment):

- Android, per pull request, twice in a row: 12 of 12 each (215 s and 182 s; battery 40 passed in 72 and 74 s; `T31` 32 answered, 8 refused, a peak of 32 at the API, in 4.2 and 4.3 s; `T46` transfers 2.8 to 3.2 s, no warning; load average up to 15).
- Android, nightly: 15 of 15 (597 s; batteries 41 passed in 174 and 173 s; the lease about 1.5 minutes, the second start's head failing to deploy to the emulator that does not run, as intended). Loss rounds: three failed beats before the replacement listened in each round, all "not connected" after about 5.1 s; after it, one per round: round 1 "not connected" after 5.07 s (the app had not reconnected yet), round 2 "the dev server connection that carried the request closed before its answer arrived" after 2.54 s, which the API had received, reported as a warning. Relayed again 6.0 and 4.7 s after the replacement listened. An earlier nightly pass of the same tree, before the split went by when a beat failed rather than when it started, passed too, with one received-but-failed beat per round (1.79 and 1.77 s).
- `--fail-check T05`: exit 1 after 185 s, `T05` the only failure; afterwards the five ports free, no process of the sample left, `obj/uno-aspire` empty, the app not running, no `adb logcat` reader left. The failed summary showed `adb get-state` and the app's and runtime's `logcat` lines.
- A crash forced on purpose (a temporary `Environment.FailFast` 15 s after the battery started, reverted): the run failed during the battery with "the app crashed on the emulator" and the tombstone's lines inline, and its summary was written 16 s after the crash, the AppHost's stop included; 88 s in all, the build included.
- Desktop head: 12 of 12 (77 s; battery 34 passed in 27 s; `T31` all 40 answered, a peak of 40 at the API).
- The CI wrapper and the runtime-test script, with stand-ins for the SDK tools, adb and the test: success, a failed test (emulator log printed), an emulator that dies (exit 3, "process exited"), an AVD the emulator cannot see (exit 3), an `sdkmanager` failure (exit 3), and TERM and INT passed on to the test, whose exit code the wrapper keeps.
- Not run here: Linux with KVM, the helper's provisioning against Google's servers, the pipeline stages and templates, the nightly pipeline and its download of main's packages, and a cancelled job.

Second review: a panel of seven reviewers on the fix commits. What changed:

- **The emulator's process id.** `emulator_start` recorded the id of a bash process above the emulator, so the hard kill of an emulator that acknowledges `emu kill` but does not exit (build 239767) hit that process and, in the Aspire wrapper's own session, no process group; only the runtime-test lanes' `pkill` by name saved them. That process now execs the emulator, or `setsid`, which execs it in turn.
- **No `sdkmanager` limit by default** in the shared helper, which the runtime-test lanes keep (build 227603 provisioned for about an hour); the Aspire wrapper sets 20 minutes, and 3 attempts of 3 minutes for the command-line tools, which the Android stage's budget comment adds up.
- **No second adb.** The emulator refuses an SDK folder without `platform-tools` ("Broken AVD system path", tried here with a copy of the emulator) and runs the `adb` it finds there; the wrapper links the agent's `platform-tools` into the emulator's SDK instead of installing them.
- **The nightly's packages** come from the latest run of main tagged `nuget-packages-published`, which the Packages job adds once it has published them, failed and partially succeeded runs included; the nightly fails when that run is over 7 days old.
- **`T31` holds its calls at a barrier at the API** (see the spec); the budget warning compares a call's time beyond the API's hold. The values file may hold no name outside the expected ones, and may lack some. The Aspire stages also run on a change to the emulator helper or the shared prerequisites. A cancel gives the job 8 minutes.
- Not done: checking the command-line tools' SHA-256. No official SHA-256 was found for the zip the helper pins (`commandlinetools-linux-11076708_latest.zip`): Google's download page, as read here, links only the unversioned `latest` zip and gives no checksum for it.

Runs of the second review, on the same machine and emulator, against the same packed packages (nothing under `src/` changed). The Android runs are at `8cc555d37`, whose code is that of `2b26c653d`; the desktop run at `2b26c653d`; the stand-ins at `b95956735`, whose scripts are those of `2b26c653d`:

- Android, per pull request, twice in a row: 12 of 12 each (202 s and 179 s; battery 40 passed in 73.9 and 72.9 s; `T31` 32 answered from a full barrier, 8 refused, none past it, in 1.3 s, at most 0.3 and 0.2 s beyond the hold; `T46` transfers 2.9 to 3.2 s, no warning; load average up to 19 and 12).
- Android, nightly: 15 of 15 (593 s; batteries 41 passed in 174.7 and 171.5 s, `T31` passing in both with a barrier of its own; `T45` after 100.1 s; each loss round three failed beats before the replacement listened and one after, relayed again after 4.5 and 3.5 s; the one after was received by the API in both rounds and warned on; the lease refused 3 beats with the AppHost stopped and 3 after it started again; load average up to 17).
- `--fail-check T05`: exit 1 after 177 s, `T05` the only failure and the 11 other checks passing; afterwards the five ports were free, no process of the sample was left, `obj/uno-aspire` was empty and the app was not running on the emulator.
- Desktop head: 12 of 12 (76 s; battery 34 passed in 24.5 s; `T31` all 40 answered, 32 held at the barrier and 8 past it).
- Stand-ins, on macOS: a stand-in emulator with a child, started by the helper, had the process id the helper recorded, with and without a session of its own; a normal stop ended both; one that ignores the stop was killed after 30 s, its child with it in a session of its own and left behind without one (the runtime-test lanes' `pkill` case). The helper of `cad9852f4` recorded another id, and left the hung stand-in and its child running. The wrapper with stand-ins: success (exit 0), a failed test (1, the emulator's log printed), an emulator that dies (3), an AVD the emulator cannot see (3), with `sdkmanager` under a 1,200 s limit. The runtime-test script with stand-ins: success (0, its results validated), a failed test (1), an emulator that dies (3), an AVD the emulator cannot see (3), with `sdkmanager` under no limit. The nightly's package step, with a stand-in `curl`: fresh run, other commit, stale run (exit 1), unreadable run and unreadable answer (warning, exit 0).
- Not proven here: `setsid` of util-linux (macOS has none; the stand-in is Python's `os.setsid` and `exec`, so that it execs rather than forks is the script's reasoning, not a run), the real emulator's child processes on Linux, the tag step and the tagged download, which only a run of main and of the nightly can show.
