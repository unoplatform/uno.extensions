#!/usr/bin/env python3
"""End-to-end test of Uno.Extensions.Aspire: a real AppHost, a real dev server, a real app.

Starts the AppHost of testing/AspireE2E against PACKED Uno.Extensions packages, waits for the
report the probe app posts to the API, and fails on any failed check. It then reads the app's
telemetry from the dashboard, stops the head and the AppHost, and checks that nothing is left
running. See specs/027-aspire-support/spec.md, "End-to-end test".

The same script runs on a CI agent and on a developer machine (Linux and macOS):

    # CI: the packages the package stage built
    python3 build/test-scripts/aspire-e2e.py --packages <folder of .nupkg> --trust-dev-certificate

    # Locally: pack this checkout first, under a version never used before
    python3 build/test-scripts/aspire-e2e.py --pack 255.255.255.255-e2e.1 --packages <new folder>

It needs a .NET 10 SDK with `dnx` (the AppHost starts the dev server through it), the Aspire
CLI of the AppHost's Aspire version (Aspire 17 takes its orchestrator and dashboard from the
CLI's bundle), a trusted ASP.NET Core development certificate and, on Linux, for the desktop
head, a display: run it under `xvfb-run` where there is none. The android head needs a booted
emulator and the Android workload: see `--android-emulator` and `--nightly`.

Ports come from ASPIRE_E2E_DASHBOARD_PORT, ASPIRE_E2E_OTLP_PORT, ASPIRE_E2E_RESOURCE_PORT,
ASPIRE_E2E_API_HTTP_PORT and ASPIRE_E2E_API_HTTPS_PORT; a port not given is a free one.

Exit code: 0 when every check passed, 1 when one failed, 2 when the run could not start,
124 when the time limit was reached, 128 plus the signal's number when a signal ended the run.
"""

import argparse
import base64
import datetime
import functools
import hashlib
import json
import os
import re
import shlex
import shutil
import signal
import socket
import subprocess
import sys
import threading
import time
import traceback
import urllib.error
import urllib.parse
import urllib.request
from pathlib import Path
from xml.etree import ElementTree
from xml.sax.saxutils import escape

REPO = Path(__file__).resolve().parents[2]
SAMPLE = REPO / "testing" / "AspireE2E"
SOLUTION = SAMPLE / "AspireE2E.sln"
APPHOST_PROJECT = SAMPLE / "AspireE2E.AppHost" / "AspireE2E.AppHost.csproj"
APPHOST_ASSEMBLY = SAMPLE / "AspireE2E.AppHost" / "bin" / "Debug" / "net10.0" / "AspireE2E.AppHost.dll"
APP_PROJECT = SAMPLE / "AspireE2E.App" / "AspireE2E.App.csproj"
# Where the AppHost writes the environment of a head that has no process environment.
VALUES_FOLDER = SAMPLE / "AspireE2E.App" / "obj" / "uno-aspire"
PACKED_PACKAGES_PROPS = SAMPLE / "PackedPackages.props"
PACKAGE_SOLUTION = REPO / "Uno.Extensions-packageonly.slnf"

NUGET_CONFIG = SAMPLE / "NuGet.config"
ROOT_NUGET_CONFIG = REPO / "NuGet.config"

HOSTING_PACKAGE = "Uno.Extensions.Aspire.Hosting"
CLIENT_PACKAGE = "Uno.Extensions.Aspire"
DEV_SERVER_RESOURCE = "uno-devserver"
API_RESOURCE = "api"
# The key of the folder of the packages under test in the sample's NuGet.config.
PACKED_SOURCE = "packed"
# What the command line of a process of this checkout's app, or API, holds: the project's folder, with the separator, so
# neither the AppHost's folder (AspireE2E.AppHost) nor the sample of another checkout matches.
APP_PROCESS_MARKER = str(SAMPLE / "AspireE2E.App") + os.sep
API_PROCESS_MARKER = str(SAMPLE / "AspireE2E.Api") + os.sep

# The checks every head runs, and the ones only a head that calls through the dev server relay runs.
DIRECT_CHECKS = [f"T{number:02d}" for number in range(0, 34)]
RELAYED_CHECKS = [f"T{number:02d}" for number in range(40, 47)]
# Run by the probe with --nightly only: a call the dev server gives up on after 100 s.
SLOW_CHECKS = {"T45"}
# The AppHost's settings this script sets (AspireE2E.AppHost/Settings.cs): never taken from the caller's environment.
APPHOST_SETTINGS = ("E2E_SLOW_CHECKS", "E2E_FAIL_CHECK", "E2E_ANDROID_EMULATOR", "E2E_HEADS", "E2E_LOG_DIR")

# The Android app's ApplicationId, in AspireE2E.App.csproj.
ANDROID_PACKAGE = "uno.extensions.aspiree2e"

# Copied from the product: keep in step with the source each one names.
# What every placeholder host ends with: ServiceRelayFile.PlaceholderSuffix, src/Uno.Extensions.Aspire.DevServer/ServiceRelayFile.cs.
PLACEHOLDER_SUFFIX = ".uno-relay.invalid"
# The API's placeholders: BakedEnvironment.PlaceholderHost, src/Uno.Extensions.Aspire.Hosting/BakedEnvironment.cs, turns the
# endpoint api__https__0 into api-https-0.
API_HTTPS_PLACEHOLDER = f"https://api-https-0{PLACEHOLDER_SUFFIX}"
API_HTTP_PLACEHOLDER = f"http://api-http-0{PLACEHOLDER_SUFFIX}"
# The item of a values file: BakedEnvironment.CreateValues, src/Uno.Extensions.Aspire.Hosting/BakedEnvironment.cs.
VALUES_ITEM = "_UnoAspireEnvironment"
# The relay's refusal of an app whose lease is gone: HttpRelayForwarder.SendAsync,
# src/Uno.Extensions.Aspire.DevServer/HttpRelayForwarder.cs.
LEASE_REFUSED = "lease is missing or expired"
# The app's two failures when the dev server is gone: DevServerHttpRelayClient's NotConnected and ConnectionLost,
# src/Uno.Extensions.Aspire/DevServerHttpRelayClient.cs. The relay's time limit and the dev server's refusals name the
# dev server too, and are not among them.
DEV_SERVER_GONE = ("is not connected", "closed before its answer arrived")

# The host names a relayed app must never get, besides this machine's own addresses (see host_addresses()).
HOST_ADDRESSES = ("localhost", "127.0.0.1", "[::1]", "10.0.2.2")
# Hosts outside the machine a value may name: E2E_EXTERNAL, set by the AppHost's Program.cs.
EXTERNAL_HOSTS = {"example.com"}
# The names the AppHost writes into a relayed app, in upper case (BakedEnvironment), besides the conditional ones of
# values_names(). Anything else, an OTLP endpoint or header first, fails the run.
RELAYED_VALUES = {
    "API_HTTP", "API_HTTPS", "E2E_ALIAS", "E2E_EXTERNAL", "OTEL_RESOURCE_ATTRIBUTES", "OTEL_SERVICE_NAME",
    "SERVICES__API__HTTPS__0", "SERVICES__API__HTTP__0", "UNO_ASPIRE_HTTP_RELAY", "UNO_ASPIRE_TELEMETRY_RELAY"}
# What carries the dashboard's credentials: never in what an app gets.
OTLP_SECRETS = ("OTEL_EXPORTER_OTLP", "x-otlp-api-key")

# What adb's server runs as: it outlives whoever started it and serves every device of the machine, so it is never the run's.
ADB_SERVER_MARKER = "fork-server"
# The app's crash, in the emulator's log: AndroidRuntime's "Process: <package>, PID: <pid>", and the tombstone's header.
APP_CRASHED = (f"Process: {ANDROID_PACKAGE},", f">>> {ANDROID_PACKAGE} <<<")
# What starts the lines the script writes into the emulator's log (log_on_emulator()).
SCRIPT_MARK = "E2E-SCRIPT|"
# What the app's lines on the emulator's log are searched for when it failed: its package, the runtime's crash lines.
FATAL_PATTERN = re.compile(rf"{re.escape(ANDROID_PACKAGE)}|AndroidRuntime|FATAL|monodroid|DEBUG.*Abort message|E2E")
# A line of `adb logcat -v threadtime`: date, time, process id, thread id, level, tag, message.
LOGCAT_LINE = re.compile(r"^(\d\d-\d\d) (\d\d):(\d\d):(\d\d\.\d+)\s+(\d+)\s+\d+\s+\w\s+[^:]*?:\s?(.*)$")

# What the script expects of each head. Another head is four changes: an entry here; a case in the AppHost's
# Program.cs; its target framework in the app's project file, added when AspireE2EHeads (written by this script into
# PackedPackages.props) names the head, so an agent without its workload still builds the others; and its platform
# files under the app's Platforms folder, with its name in the probe's Probe.Head. A head on a device kind other than
# the ones `device` names needs a driver for it too: see find_device(), app_pids() and the app's log.
HEADS = {
    "desktop": {
        # The name of the head in the AppHost, and the one the probe reports itself under.
        "resource": "app-desktop",
        "report": "desktop",
        "relayed": False,
        "checks": DIRECT_CHECKS,
        # The checks that may report N/A on this head: none, each asserts something of a direct head.
        "not_applicable": set(),
        # Starts with the AppHost. A head with explicit start is started through the Aspire CLI.
        "explicit_start": False,
        # Gets a process environment: nothing is written into the app's obj folder.
        "values_file": None,
        # The app is a process of this machine: the id it reports is checked, and ended with the run. A head whose app
        # runs elsewhere (an emulator) sets False: its id is not this machine's and never reaches the process checks.
        "host_process": True,
        # Where the app runs and how the script reaches it: None, on this machine (no adb; on Linux, a display);
        # "android-adb", on the emulator --android-emulator names, through adb, whose system log is the app's log. Only a
        # head with an app log runs the nightly checks that read it: dev server loss and the lease.
        "device": None,
        # Stopping the head ends the app's process.
        "stop_closes_app": True,
        # How long `aspire resource <head> start` may take: None is RESTART_TIMEOUT.
        "start_timeout": None,
    },
    "android": {
        "resource": "app-android",
        "report": "android",
        # Gets placeholders and a relay id: every call to the API goes through the dev server.
        "relayed": True,
        "checks": DIRECT_CHECKS + RELAYED_CHECKS,
        "not_applicable": set(),
        "explicit_start": True,
        "values_file": "net10.0-android.v1.values.proj",
        # The app runs on the emulator --android-emulator names: its process id is the emulator's, not this machine's.
        "host_process": False,
        "device": "android-adb",
        # `dotnet run` deploys and stays attached; stopping it leaves the app running on the emulator.
        "stop_closes_app": False,
        # The first start builds and deploys the app.
        "start_timeout": 900,
    },
}

# The files a run writes into its output folder, next to the `resources` folder of the AppHost's logs, and the dev servers'
# devserver-<n>.log. Not the CI wrapper's emulator.log and logcat-boot.log, written before the run.
OUTPUT_FILES = (
    "pack.log", "build.log", "build.binlog", "dev-certs.log", "devserver-cli.log", "aspire-cli.log", "apphost.log",
    "state.json", "report.txt", "traces.json", "logs.json", "summary.txt",
    # The emulator head's, and --nightly's: the AppHost's second start logs into `resources-2`.
    "logcat.log", "report-restarted.json", "loss.json", "lease.txt", "apphost-2.log")

# States of a resource that mean it ended: a head in one of them will not report, and the run cannot go on without the API
# or the dev server.
ENDED_STATES = ("FailedToStart", "Finished", "Exited", "RuntimeUnhealthy")

# What the app writes to its console when it cannot go on: the run fails at once, with the lines that follow.
APP_FAILURE_MARKERS = ("E2E|STARTUP|FAIL|", "E2E|PROBE|FAIL|", "E2E|REPORT|FAIL|")
# What the app writes when a call needed another attempt. Never expected of a head that calls the API on this machine.
APP_RETRY_MARKERS = ("E2E|T00|RETRY|", "E2E|REPORT|RETRY|", "E2E-HB|FAIL|")

# Seconds.
# The API is built with the AppHost and starts first: a cold agent took about a minute in manual runs.
API_TIMEOUT = 300
# The head builds the app, then runs the battery: a cold build took up to 3 minutes, the battery takes about 30 s on a
# direct head and up to 8 minutes of T00 on a relayed one.
REPORT_TIMEOUT = 900
# The AppHost forwards the app's console a moment after the app wrote it: up to a few seconds in manual runs.
HEAD_LOG_TIMEOUT = 30
# The app exports its telemetry every second; the dashboard lists it within seconds.
TELEMETRY_TIMEOUT = 120
# A stop ends the app within a second or two; the orchestrator's own clean-up takes up to about 20 s.
STOP_TIMEOUT = 60
# A restart builds the app again, incrementally: about 5 s here, more on a cold agent.
RESTART_TIMEOUT = 300
# The Aspire CLI's commands answer within seconds; its first run unpacks a notice.
CLI_TIMEOUT = 120
# The sample's first build restores Uno and Aspire on a fresh agent.
BUILD_TIMEOUT = 1200
# --pack builds the whole package-only solution.
PACK_TIMEOUT = 2400
# What the watchdog gives the run past its time limit before it ends it: the clean-up takes up to about 2 minutes.
WATCHDOG_MARGIN = 180
# How long the head's log is given to show a failure marker once the head ended: the log lags the state.
FAILURE_LOG_WAIT = 5
# The lines quoted after a failure marker: an exception's stack.
FAILURE_LINES = 20
# A manual run saw the app relay again 21 to about 125 s after a dev server was back on its port.
LOSS_RECOVERY_TIMEOUT = 300
# Kills of the dev server per run: a manual run saw a timeout instead of the documented failure on 2 kills of 4.
LOSS_ROUNDS = 2
# The documented wait of a beat for a dev server connection is 5 s, under the resilience handler's 10 s attempt.
LOSS_BEAT_LIMIT = 9
# A relaunched app's first refusals are T00's retries, logged every tenth attempt about a second apart: three take
# about 25 s once the app started. Heartbeats come every 3 s.
LEASE_REFUSALS = 3
LEASE_WAIT = 60
LEASE_RELAUNCHED_WAIT = 120
# The attempt timeout of the app's resilience handler, which T31's calls and each transfer of T46 must stay under: a
# warning when one takes half of it.
ATTEMPT_BUDGET = 10
# adb commands the watches run every few seconds: an emulator that stopped answering must not stall them.
ADB_PROBE_TIMEOUT = 10
# The app's and the runtime's lines quoted when the app failed on the emulator.
FATAL_LINES = 40
SUMMARY_FATAL_LINES = 80


class Failure(Exception):
    """The run cannot go on."""


class TimeLimit(Failure):
    """The overall time limit was reached."""


class Interrupted(TimeLimit):
    """A signal asked the run to end: it stops as at the time limit, at once."""

    def __init__(self, number):
        super().__init__(f"interrupted by signal {number}")
        self.number = number


def log(message=""):
    print(message, flush=True)


def issue(kind, text):
    """An error or warning the pipeline shows on the run's page: one line, so a multi-line text is joined."""
    if os.environ.get("TF_BUILD"):
        log(f"##vso[task.logissue type={kind}]Aspire end-to-end: {' | '.join(str(text).splitlines())}")


def step(title):
    log()
    log(f"=== {title}")


class Run:
    def __init__(self, arguments):
        self.arguments = arguments
        self.head = HEADS[arguments.head]
        self.output = Path(arguments.output).resolve()
        # The logs of the AppHost's resources: those of its first start, and those of the start running now.
        self.first_resource_logs = self.output / "resources"
        self.resource_logs = self.first_resource_logs
        self.apphost_runs = 0
        self.started = time.monotonic()
        # The clean-up runs once, from the run's end or from the watchdog.
        self.clean_up_lock = threading.Lock()
        self.cleaned_up = False
        self.deadline = self.started + arguments.timeout
        self.results = []
        self.apphost = None
        self.apphost_log = None
        self.owned = {}
        self.version = None
        self.packages = None
        self.ports = {}
        # The Android emulator head: the emulator, adb, its log, and what the relay checks learn on the way.
        self.emulator = None
        self.adb_path = None
        self.logcat = None
        # The app's process on the emulator the waits watch: learnt from the app's start line in its log, from the offset
        # where the watch began, or from the app's report.
        self.app_watch = None
        self.app_watches = 0
        self.app_watch_marker = None
        self.app_watch_seen = False
        self.watched_app = None
        self.app_missing = 0
        self.relay_id = None
        self.dev_server_port = None
        self.dev_servers = []
        self.dev_server_host = None
        self.restarted_process = None
        # What the machine and the emulator had at the start of the battery, for summary.txt.
        self.machine = []
        self.environment = dict(os.environ)
        # The AppHost's settings come from the arguments only: a variable left in the caller's environment, E2E_SLOW_CHECKS
        # for example, would otherwise reach the AppHost through its configuration.
        for name in APPHOST_SETTINGS:
            self.environment.pop(name, None)
        # The CLIs must not ask anything nor report usage from a test run.
        self.environment.update({
            "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
            "DOTNET_NOLOGO": "1",
            "ASPIRE_CLI_TELEMETRY_OPTOUT": "true",
            # The checks read English output of the CLIs ("Build succeeded.").
            "DOTNET_CLI_UI_LANGUAGE": "en",
        })

    # ----- results -------------------------------------------------------------------------

    def record(self, name, passed, detail=""):
        self.results.append((name, passed, detail))
        log(f"[{'PASS' if passed else 'FAIL'}] {name}{': ' + detail if detail else ''}")
        if not passed:
            issue("error", f"{name}: {detail}")

    def check(self, name, action):
        """Runs one check; a failure, or a bug of the check itself, is recorded and the run goes on to the next check."""
        try:
            detail = action()
        except TimeLimit:
            raise
        except Failure as failure:
            self.record(name, False, str(failure))
            return False
        except Exception:  # noqa: BLE001 - a bug of one check must not hide the others
            self.record(name, False, f"the check itself failed:\n{traceback.format_exc().rstrip()}")
            return False
        self.record(name, True, detail or "")
        return True

    # ----- time ----------------------------------------------------------------------------

    def remaining(self):
        left = self.deadline - time.monotonic()
        if left <= 0:
            raise TimeLimit(f"the time limit of {self.arguments.timeout} s was reached")
        return left

    def wait_for(self, what, condition, timeout, interval=2, watch=None, states=None):
        """
        Polls until the condition returns something; `watch` raises when waiting is pointless, and `states` describes, at the
        timeout, what was waited on.
        """
        end = time.monotonic() + min(timeout, self.remaining())
        while True:
            value = condition()
            if value:
                return value
            if watch is not None:
                watch()
            if time.monotonic() >= end:
                self.remaining()
                raise Failure(f"{what}: not within {timeout} s{f' (last states: {states()})' if states else ''}")
            time.sleep(interval)

    # ----- processes -----------------------------------------------------------------------

    def execute(self, command, log_name=None, timeout=CLI_TIMEOUT, cwd=None, check=True, append=False):
        """
        Runs a command to its end. Its output goes to a log file of the output folder as it comes when one is named (after
        what the file holds when appending), and is returned in `stdout` either way.
        """
        timeout = min(timeout, self.remaining())
        command = [str(part) for part in command]
        path = self.output / log_name if log_name else None
        try:
            if path is None:
                completed = subprocess.run(
                    command, cwd=str(cwd or REPO), env=self.environment,
                    stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, errors="replace", timeout=timeout)
            else:
                with path.open("ab" if append else "wb") as file:
                    file.write(f"$ {' '.join(command)}\n".encode())
                    file.flush()
                    start = file.tell()
                    try:
                        completed = subprocess.run(
                            command, cwd=str(cwd or REPO), env=self.environment, stdout=file, stderr=subprocess.STDOUT, timeout=timeout)
                    finally:
                        file.flush()
                completed.stdout = read_from(path, start)
        except subprocess.TimeoutExpired:
            if path is not None:
                log(f"--- last lines of {log_name}\n{tail(read_from(path, start), 20)}")
            self.remaining()
            raise Failure(f"`{preview(command)}` did not end within {int(timeout)} s{f': see {log_name}' if log_name else ''}")
        except FileNotFoundError:
            raise Failure(f"`{command[0]}` was not found on the PATH")
        if check and completed.returncode != 0:
            if path is not None:
                log(f"--- last lines of {log_name}\n{tail(completed.stdout, 20)}")
            where = f"see {log_name}" if log_name else tail(completed.stdout, 15)
            raise Failure(f"`{preview(command)}` exited with {completed.returncode}: {where}")
        return completed

    def aspire(self, *command, timeout=CLI_TIMEOUT, check=True):
        return self.execute(
            ["aspire", *command, "--apphost", APPHOST_PROJECT, "--non-interactive", "--nologo"],
            log_name="aspire-cli.log", append=True, timeout=timeout, cwd=SAMPLE, check=check)

    def run_tree(self, table):
        """The AppHost, the processes that name it as the one they watch, and all their children; and how many each rule found."""
        apphost = self.apphost.pid
        roots, found = {apphost}, {"orchestrator": 0, "dev server": 0}
        for pid, (_, command) in table.items():
            # The orchestrator detaches from the AppHost and watches it; the dev server does the same.
            for rule, option in (("orchestrator", "--monitor"), ("dev server", "--ppid")):
                if f"{option} {apphost} " in command + " ":
                    roots.add(pid)
                    found[rule] += 1
        return roots | descendants(table, roots), found

    def adoptable(self, pid, table, tree):
        """
        Whether a process id the API reported may be ended as one of the run's. The API takes it unauthenticated from a
        request header: only an id of the run's process tree, or of a process of this checkout's app or API, is taken, and
        never this script, one of its ancestors or the system's first process.
        """
        if type(pid) is not int or pid <= 1 or pid not in table or pid in ancestors(table, os.getpid()):
            return False
        return pid in tree or any(marker in table[pid][1] for marker in (APP_PROCESS_MARKER, API_PROCESS_MARKER))

    def snapshot_owned(self, *reported, require_orchestrator=False):
        """Adds the processes of this run to the ones the clean-up ends, by id: the run's tree and the ids reported for it."""
        if self.apphost is None:
            return
        table = process_table()
        tree, found = self.run_tree(table)
        adopted, refused = set(), []
        for pid in reported:
            if pid is None or pid in tree:
                continue
            if self.adoptable(pid, table, tree):
                adopted |= {pid} | descendants(table, {pid})
            else:
                refused.append(pid)
        log(f"Processes of the run: {len(tree)} in the AppHost's tree ({found['orchestrator']} orchestrator, "
            f"{found['dev server']} dev server), {len(adopted)} adopted from reported ids, refused: {refused or 'none'}")
        if require_orchestrator and self.apphost.poll() is None and not found["orchestrator"]:
            raise Failure(f"no process names the AppHost ({self.apphost.pid}) with --monitor: the orchestrator was not found")
        for pid in tree | adopted:
            if pid in table and pid != os.getpid() and ADB_SERVER_MARKER not in table[pid][1]:
                self.owned[pid] = table[pid][1]

    def still_running(self):
        table = process_table()
        return {pid: command for pid, command in self.owned.items() if pid in table and table[pid][1] == command}

    # ----- steps ---------------------------------------------------------------------------

    def prepare_output(self):
        self.output.mkdir(parents=True, exist_ok=True)
        # Only what an earlier run of this script wrote: the folder may hold anything else.
        shutil.rmtree(self.first_resource_logs, ignore_errors=True)
        shutil.rmtree(self.output / "resources-2", ignore_errors=True)
        for name in OUTPUT_FILES:
            (self.output / name).unlink(missing_ok=True)
        for path in self.output.glob("devserver-*.log"):
            if path.name != "devserver-cli.log":
                path.unlink()

    def check_tools(self):
        step("Tools")
        for tool, why in (("dotnet", "the .NET 10 SDK"), ("dnx", "the .NET 10 SDK: the AppHost starts the dev server through dnx")):
            if shutil.which(tool) is None:
                raise Failure(f"`{tool}` is not on the PATH ({why})")
        log(f"dotnet SDK {self.execute(['dotnet', '--version']).stdout.strip()}")

        project = APPHOST_PROJECT.read_text()
        sdk = re.search(r'Sdk="Aspire\.AppHost\.Sdk/([^"]+)"', project)
        aspire_version = sdk.group(1) if sdk else "unknown"
        hosting = re.search(r'<PackageReference Include="Aspire\.Hosting\.AppHost" Version="([^"]+)"', project)
        if not hosting or hosting.group(1) != aspire_version:
            raise Failure(
                f"{APPHOST_PROJECT.name} references Aspire.Hosting.AppHost {hosting.group(1) if hosting else '(none)'} with the "
                f"Aspire.AppHost.Sdk {aspire_version}: the two and the Aspire CLI go together")
        if shutil.which("aspire") is None:
            raise Failure(
                f"the Aspire CLI is not on the PATH. The AppHost is on Aspire {aspire_version}, which takes its orchestrator "
                f"and dashboard from the CLI: dotnet tool install -g Aspire.Cli --version {aspire_version}")
        # The version is looked for in the output: a first run of the CLI may print a notice with it.
        printed = self.execute(["aspire", "--version"]).stdout
        found = re.search(r"^\s*(\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?)(?:\+\S*)?\s*$", printed, re.MULTILINE)
        cli_version = found.group(1) if found else f"unknown ({tail(printed, 2)})"
        log(f"Aspire: the AppHost is on {aspire_version}, the CLI is {cli_version}")
        if cli_version != aspire_version:
            raise Failure(
                f"the Aspire CLI is {cli_version} and the AppHost is on Aspire {aspire_version}: the run would use the "
                f"orchestrator and dashboard of another version. Install the CLI of version {aspire_version}.")

        # The desktop head is a window: without a display server it ends at start. The app of an emulator head draws on
        # the emulator, which needs no display of this machine.
        if self.head["device"] is None and sys.platform == "linux" and not (self.environment.get("DISPLAY") or self.environment.get("WAYLAND_DISPLAY")):
            raise Failure("no display (DISPLAY is not set): run the script under `xvfb-run --auto-servernum`")

    def locate_packages(self):
        step("Packages")
        self.packages = Path(self.arguments.packages).resolve()
        if self.arguments.pack:
            self.pack(self.arguments.pack)

        # A downloaded build artifact may hold the packages in a folder of its own. The version starts with a digit, so a
        # package whose id only starts like the hosting package's (Uno.Extensions.Aspire.Hosting.Something) is not taken.
        pattern = re.compile(rf"{re.escape(HOSTING_PACKAGE)}\.(\d+(?:\.\d+){{2,3}}(?:[-+][0-9A-Za-z.+-]+)?)\.nupkg")
        hosting = sorted(path for path in self.packages.rglob(f"{HOSTING_PACKAGE}.*.nupkg") if pattern.fullmatch(path.name))
        if len(hosting) != 1:
            raise Failure(f"{self.packages} holds {len(hosting)} {HOSTING_PACKAGE} packages, expected one")
        self.packages = hosting[0].parent
        self.version = pattern.fullmatch(hosting[0].name).group(1)
        if not (self.packages / f"{CLIENT_PACKAGE}.{self.version}.nupkg").is_file():
            raise Failure(f"{self.packages} has no {CLIENT_PACKAGE} {self.version}")
        log(f"Uno.Extensions {self.version} from {self.packages}")

        # NuGet takes a version it already extracted from its cache, whatever the folder holds.
        cache = nuget_cache()
        for package in sorted(self.packages.glob(f"*.{self.version}.nupkg")):
            identifier = package_id(package, self.version)
            cached = cache / identifier / self.version.lower() / f"{identifier}.{self.version.lower()}.nupkg.sha512"
            if cached.is_file() and cached.read_text().strip() != base64.b64encode(hashlib.sha512(package.read_bytes()).digest()).decode():
                raise Failure(
                    f"{identifier} {self.version} is in the NuGet cache ({cache}) with other content than {package.name}: "
                    "the run would test the cached one. Pack under a version never used before.")

        PACKED_PACKAGES_PROPS.write_text(
            "<Project>\n"
            "\t<!-- Written by build/test-scripts/aspire-e2e.py. Not checked in. -->\n"
            "\t<PropertyGroup>\n"
            f"\t\t<AspireE2EPackageVersion>{escape(self.version)}</AspireE2EPackageVersion>\n"
            f"\t\t<AspireE2EPackageSource>{escape(str(self.packages))}</AspireE2EPackageSource>\n"
            # The heads under test: the app adds the target framework of a head that needs a workload of its own.
            f"\t\t<AspireE2EHeads>{escape(self.arguments.head)}</AspireE2EHeads>\n"
            "\t</PropertyGroup>\n"
            "</Project>\n")
        self.write_nuget_config()

    def write_nuget_config(self):
        """
        The sample's NuGet.config: the repository's feeds, and the folder of the packages under test as the only source
        of each package it holds, so a feed that has a package of the same name and version is never used for it.
        """
        feeds = [(source.get("key"), source.get("value")) for source in ElementTree.parse(ROOT_NUGET_CONFIG).getroot().iter("add")
                 if source.get("key") and (source.get("value") or "").startswith("https://")]
        if not feeds:
            raise Failure(f"no https package source in {ROOT_NUGET_CONFIG.relative_to(REPO)}")
        packed = sorted(package_id(package, self.version) for package in self.packages.glob(f"*.{self.version}.nupkg"))
        lines = [
            '<?xml version="1.0" encoding="utf-8"?>',
            "<!-- Written by build/test-scripts/aspire-e2e.py. Not checked in. -->",
            "<configuration>",
            "\t<packageSources>",
            "\t\t<clear />",
            f'\t\t<add key="{PACKED_SOURCE}" value="{attribute(str(self.packages))}" />',
            *(f'\t\t<add key="{attribute(key)}" value="{attribute(value)}" />' for key, value in feeds),
            "\t</packageSources>",
            "\t<packageSourceMapping>",
            f'\t\t<packageSource key="{PACKED_SOURCE}">',
            *(f'\t\t\t<package pattern="{attribute(identifier)}" />' for identifier in packed),
            "\t\t</packageSource>",
            *(line for key, _ in feeds for line in (
                f'\t\t<packageSource key="{attribute(key)}">', '\t\t\t<package pattern="*" />', "\t\t</packageSource>")),
            "\t</packageSourceMapping>",
            "</configuration>",
        ]
        NUGET_CONFIG.write_text("\n".join(lines) + "\n")
        log(f"{NUGET_CONFIG.relative_to(REPO)}: {len(packed)} packages from {PACKED_SOURCE} only, the rest from {[key for key, _ in feeds]}")

    def pack(self, version):
        cache = nuget_cache()
        if self.packages.exists() and any(self.packages.glob("*.nupkg")):
            raise Failure(f"--pack: {self.packages} already holds packages. Give a new folder.")
        if (cache / CLIENT_PACKAGE.lower() / version.lower()).exists():
            raise Failure(f"--pack: {version} is already in the NuGet cache ({cache}). Give a version never used before.")
        self.packages.mkdir(parents=True, exist_ok=True)
        log(f"Packing {PACKAGE_SOLUTION.name} as {version}")
        self.execute(
            ["dotnet", "build", PACKAGE_SOLUTION, "-c", "Release", "-v:m",
             f"-p:PackageOutputPath={self.packages}", f"-p:PackageVersion={version}"],
            log_name="pack.log", timeout=PACK_TIMEOUT)

    def build(self):
        step("Build")
        # A values file a killed run left: after five minutes the app's build removes it with warning UNOASPIRE103, which
        # the sample treats as an error. Only this sample's own obj folder, which no other AppHost writes to.
        for stale in values_files():
            log(f"Removing {stale.relative_to(SAMPLE)}, left by an earlier run")
            stale.unlink()
        self.execute(
            ["dotnet", "build", SOLUTION, "-c", "Debug", "-v:m", f"-bl:{self.output / 'build.binlog'}"],
            log_name="build.log", timeout=BUILD_TIMEOUT)
        self.check("the sample builds against the packed packages", self.packed_packages_are_used)

    def packed_packages_are_used(self):
        packed = {package_id(package, self.version) for package in self.packages.glob(f"*.{self.version}.nupkg")}
        used = 0
        for project, required in ((APP_PROJECT, CLIENT_PACKAGE), (APPHOST_PROJECT, HOSTING_PACKAGE)):
            libraries = json.loads((project.parent / "obj" / "project.assets.json").read_text())["libraries"]
            versions = {name.split("/")[0].lower(): name.split("/")[1] for name in libraries}
            if versions.get(required.lower()) != self.version:
                raise Failure(f"{project.name} restored {required} {versions.get(required.lower())}, not {self.version}")
            other = {name: version for name, version in versions.items() if name in packed and version != self.version}
            if other:
                raise Failure(f"{project.name} restored other versions of packed packages: {other}")
            used += sum(1 for name in versions if name in packed)
        return f"{used} package references at {self.version}"

    def check_certificate(self):
        step("Development certificate")
        if self.execute(["dotnet", "dev-certs", "https", "--check", "--trust"], check=False).returncode == 0:
            log("A trusted ASP.NET Core development certificate is present.")
            return
        if not self.arguments.trust_dev_certificate:
            raise Failure(
                "no trusted ASP.NET Core development certificate: the app calls the API over https. Run "
                "`dotnet dev-certs https --trust`, or pass --trust-dev-certificate to let this script do it.")
        # On Linux, the command returns an error when one of several trust stores cannot be written,
        # with the certificate trusted for .NET: the battery's first call is what tells.
        trusted = self.execute(["dotnet", "dev-certs", "https", "--trust"], log_name="dev-certs.log", check=False)
        log(f"dotnet dev-certs https --trust exited with {trusted.returncode}")

    def warm_dev_server_cli(self):
        """The AppHost gives the dev server two minutes to register: the download of its CLI is taken out of them."""
        step("Dev server CLI")
        printed = self.execute(["dotnet", "msbuild", APP_PROJECT, "-getProperty:UnoVersion", "-nologo"]).stdout.strip().splitlines()
        uno_version = printed[-1].strip() if printed else ""
        if not re.fullmatch(r"\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?", uno_version):
            raise Failure(f"the app's UnoVersion could not be read: `dotnet msbuild -getProperty:UnoVersion` printed '{uno_version}'")
        self.execute(["dnx", "-y", f"uno.devserver@{uno_version}", "disco", "--json"], log_name="devserver-cli.log", timeout=600, cwd=SAMPLE)
        log(f"uno.devserver {uno_version} is available")

    def find_device(self):
        """The running emulator the Android head deploys to. Never a phone: only `emulator-<port>` serials are listed."""
        if self.head["device"] != "android-adb":
            return
        step("Emulator")
        android_home = os.environ.get("ANDROID_HOME") or os.environ.get("ANDROID_SDK_ROOT")
        candidates = [shutil.which("adb"), str(Path(android_home) / "platform-tools" / "adb") if android_home else None]
        self.adb_path = next((path for path in candidates if path and Path(path).is_file()), None)
        if self.adb_path is None:
            raise Failure("adb was found neither on the PATH nor under ANDROID_HOME/platform-tools")
        # Started here, before the AppHost: a server started by the head's build would count as a process of the run.
        self.execute([self.adb_path, "start-server"])
        listed = self.execute([self.adb_path, "devices"]).stdout.splitlines()
        running = [line.split()[0] for line in listed if line.startswith("emulator-") and line.split()[1:2] == ["device"]]
        serial = self.arguments.android_emulator or os.environ.get("ASPIRE_E2E_ANDROID_EMULATOR")
        if serial:
            if serial not in running:
                raise Failure(f"{serial} is not a running emulator; running: {running or 'none'}")
        elif len(running) != 1:
            raise Failure(f"{len(running)} emulators run ({running}): boot one, or name it with --android-emulator")
        else:
            serial = running[0]
        self.emulator = serial
        if self.adb("shell", "getprop", "sys.boot_completed").stdout.strip() != "1":
            raise Failure(f"{serial} has not finished booting")
        properties = [self.adb("shell", "getprop", name).stdout.strip() for name in ("ro.build.version.release", "ro.build.version.sdk", "ro.product.cpu.abi")]
        log(f"Emulator {serial}: Android {properties[0]} (API {properties[1]}), {properties[2]}")

        # The emulator's own log, from now on: the app's console, and its calls once its head or the AppHost stopped.
        self.adb("logcat", "-c", check=False)
        self.logcat = subprocess.Popen(
            [self.adb_path, "-s", serial, "logcat", "-v", "threadtime"],
            stdout=(self.output / "logcat.log").open("w"), stderr=subprocess.STDOUT)
        # The first app that starts from now on is the one the battery's wait watches.
        self.watch_app_from_now()

    def adb(self, *command, timeout=CLI_TIMEOUT, check=True):
        return self.execute([self.adb_path, "-s", self.emulator, *command], timeout=timeout, check=check)

    def app_pids(self):
        """The processes of the app on the emulator; None when adb did not say (an error, or no answer in time)."""
        try:
            listed = self.adb("shell", "pidof", ANDROID_PACKAGE, timeout=ADB_PROBE_TIMEOUT, check=False)
        except Failure:
            return None
        words = listed.stdout.split()
        # pidof exits with 1 and prints nothing when no process has the name; anything else is adb's own trouble.
        if not all(word.isdigit() for word in words) or listed.returncode not in (0, 1) or (listed.returncode == 1 and words):
            return None
        return [int(pid) for pid in words]

    def device_must_run(self):
        """The emulator still answers adb: without it, no wait on the app can end well."""
        if self.emulator is None:
            return
        state = self.adb("get-state", timeout=ADB_PROBE_TIMEOUT, check=False).stdout.strip()
        if state != "device":
            raise Failure(f"the emulator {self.emulator} is gone (adb get-state: {tail(state, 1) or 'no answer'}): see emulator.log")

    def log_on_emulator(self, message):
        """Writes a line of the script into the emulator's log, on the emulator's clock: where something began, for the app's lines."""
        try:
            # adb shell joins its arguments into one command line for the device's shell: quoted, the message is one word.
            written = self.adb("shell", "log", "-t", "E2E-SCRIPT", shlex.quote(message), timeout=ADB_PROBE_TIMEOUT, check=False)
        except Failure as problem:
            written = None
            log(f"WARNING: the line '{message}' was not written into the emulator's log: {problem}")
        if written is not None and written.returncode != 0:
            log(f"WARNING: the line '{message}' was not written into the emulator's log: {tail(written.stdout, 2)}")

    def watch_app_from_now(self):
        """
        Waits from now on watch the app whose start line follows the script's line written here: never one of an earlier
        start or run, whose lines the log may still hold.
        """
        if self.emulator is None:
            return
        self.app_watches += 1
        self.app_watch = self.logcat_tail(self.logcat_size())
        self.app_watch_marker = f"{SCRIPT_MARK}WATCH|{self.app_watches}"
        self.app_watch_seen = False
        self.watched_app, self.app_missing = None, 0
        self.log_on_emulator(self.app_watch_marker)

    def watch_app(self, pid):
        """Waits from now on watch this process of the app."""
        self.app_watch, self.watched_app, self.app_missing = None, pid, 0

    def app_must_run(self):
        """
        On the emulator, the app's process, once seen, must still run, and the emulator with it: a crash then fails the
        wait at once, with the runtime's lines, instead of when the wait times out. A crash line of the app fails it even
        before its start line.
        """
        if self.head["device"] != "android-adb" or self.emulator is None:
            return
        self.device_must_run()
        if self.app_watch is not None:
            for entry in logcat_entries(self.app_watch.lines()):
                if self.app_watch_marker in entry["message"]:
                    self.app_watch_seen = True
                elif self.app_watch_seen and "E2E|START|" in entry["message"]:
                    self.watched_app, self.app_missing = entry["pid"], 0
                elif self.app_watch_seen and any(crash in entry["message"] for crash in APP_CRASHED):
                    raise Failure(f"the app crashed on the emulator: see logcat.log\n{self.fatal_lines(FATAL_LINES)}")
        if self.watched_app is None:
            return
        pids = self.app_pids()
        if pids is None:
            return
        # Twice in a row: one answer of adb is not enough to call the app gone.
        self.app_missing = 0 if self.watched_app in pids else self.app_missing + 1
        if self.app_missing >= 2:
            raise Failure(
                f"the app exited on the emulator (process {self.watched_app}): see logcat.log\n{self.fatal_lines(FATAL_LINES)}")

    def fatal_lines(self, count):
        """The last lines of the emulator's log about the app or a crash: what a failure on the emulator quotes."""
        path = self.output / "logcat.log"
        if not path.is_file():
            return "(no logcat.log)"
        lines = [line for line in path.read_text(errors="replace").splitlines() if FATAL_PATTERN.search(line)]
        return "\n".join(lines[-count:]) or "(no line of the app or of a crash in logcat.log)"

    def start_apphost(self, device=None):
        """Starts the AppHost, again for a later start, which logs beside the first. `device`: the emulator its head deploys to."""
        self.apphost_runs += 1
        run = self.apphost_runs
        step("AppHost" if run == 1 else f"AppHost, start {run}")
        # A later start keeps the ports of the first: the app knows the dev server's, and the checks the API's.
        if not self.ports:
            variables = (("dashboard", "ASPIRE_E2E_DASHBOARD_PORT"), ("otlp", "ASPIRE_E2E_OTLP_PORT"), ("resource", "ASPIRE_E2E_RESOURCE_PORT"),
                         ("http", "ASPIRE_E2E_API_HTTP_PORT"), ("https", "ASPIRE_E2E_API_HTTPS_PORT"))
            free = iter(free_ports(sum(1 for _, variable in variables if not os.environ.get(variable))))
            for name, variable in variables:
                self.ports[name] = int(os.environ[variable]) if os.environ.get(variable) else next(free)
        log(f"Ports: {self.ports}")
        # The waits and checks from now on read this start's resources.
        self.resource_logs = self.first_resource_logs if run == 1 else self.output / f"resources-{run}"

        environment = dict(self.environment)
        # The head inherits the AppHost's environment: without DOTNET_ENVIRONMENT there, the Development the app reports is
        # the one the AppHost sets on the head, which the checks compare.
        environment.pop("DOTNET_ENVIRONMENT", None)
        environment.update({
            # launchSettings.json is not checked in: what a launch profile would set, but DOTNET_ENVIRONMENT. The head
            # inherits ASPNETCORE_ENVIRONMENT too, which Uno's host does not read: it takes its environment from DOTNET_.
            "ASPNETCORE_ENVIRONMENT": "Development",
            "ASPNETCORE_URLS": f"http://localhost:{self.ports['dashboard']}",
            "ASPIRE_DASHBOARD_OTLP_ENDPOINT_URL": f"http://localhost:{self.ports['otlp']}",
            "ASPIRE_RESOURCE_SERVICE_ENDPOINT_URL": f"http://localhost:{self.ports['resource']}",
            "ASPIRE_ALLOW_UNSECURED_TRANSPORT": "true",
            # Read by the sample's AppHost.
            "E2E_API_HTTP_PORT": str(self.ports["http"]),
            "E2E_API_HTTPS_PORT": str(self.ports["https"]),
            "E2E_HEADS": self.arguments.head,
            # A later start logs beside the first, whose logs the summary still shows.
            "E2E_LOG_DIR": str(self.resource_logs),
        })
        if self.arguments.fail_check:
            environment["E2E_FAIL_CHECK"] = self.arguments.fail_check
        if device or self.emulator:
            environment["E2E_ANDROID_EMULATOR"] = device or self.emulator
        if self.arguments.nightly:
            environment["E2E_SLOW_CHECKS"] = "true"

        # The assembly and not `dotnet run`: the process this script starts is the AppHost itself.
        if self.apphost_log is not None:
            self.apphost_log.close()
        self.apphost_log = (self.output / ("apphost.log" if run == 1 else f"apphost-{run}.log")).open("w")
        self.apphost = subprocess.Popen(
            ["dotnet", str(APPHOST_ASSEMBLY)], cwd=str(APPHOST_PROJECT.parent), env=environment,
            stdout=self.apphost_log, stderr=subprocess.STDOUT)
        log(f"AppHost started: process {self.apphost.pid}")

    def start_timeout(self):
        return self.head["start_timeout"] or RESTART_TIMEOUT

    def api(self, path):
        return f"http://localhost:{self.ports['http']}{path}"

    def state(self):
        with urllib.request.urlopen(self.api(f"/e2e/state?head={self.head['report']}"), timeout=15) as response:
            return json.loads(response.read().decode("utf-8"))

    def try_state(self):
        try:
            return self.state()
        except (urllib.error.URLError, OSError, ValueError):
            return None

    def resource_states(self, resource):
        states = self.resource_logs / "resource-states.log"
        if not states.is_file():
            return []
        lines = [line.split(" ", 2) for line in states.read_text(errors="replace").splitlines()]
        return [line[2] for line in lines if len(line) == 3 and line[1] == resource]

    def resource_log(self, resource):
        path = self.resource_logs / f"{resource}.log"
        return path.read_text(errors="replace") if path.is_file() else ""

    def head_log(self):
        return self.resource_log(self.head["resource"])

    def last_state(self, resource):
        states = self.resource_states(resource)
        return states[-1] if states else "no state yet"

    def states_text(self):
        """The last state of each resource the head depends on, and of the head: for a message about a wait."""
        return ", ".join(f"{resource} {self.last_state(resource)}" for resource in (API_RESOURCE, DEV_SERVER_RESOURCE, self.head["resource"]))

    def apphost_must_run(self):
        if self.apphost.poll() is not None:
            raise Failure(f"the AppHost exited with {self.apphost.returncode}: see {self.apphost_log_name()}")

    def apphost_log_name(self):
        return "apphost.log" if self.apphost_runs <= 1 else f"apphost-{self.apphost_runs}.log"

    def dependencies_must_run(self):
        """The AppHost, the API and the dev server: when one of them is gone, the head will not report."""
        self.apphost_must_run()
        for resource in (API_RESOURCE, DEV_SERVER_RESOURCE):
            state = self.last_state(resource)
            if state.split(" ")[0] in ENDED_STATES:
                raise Failure(f"the resource {resource} ended ({state}): see {self.resource_logs.name}/{resource}.log")

    def app_failure(self):
        """The first line of the head's log where the app says it cannot go on, with the lines after it; None if there is none."""
        lines = self.head_log().splitlines()
        for index, line in enumerate(lines):
            if any(marker in line for marker in APP_FAILURE_MARKERS):
                return "\n".join(lines[index:index + 1 + FAILURE_LINES])
        return None

    def head_must_run(self):
        self.dependencies_must_run()
        # The app was built without the AppHost's values, so it can only call addresses it does not have: say why at once.
        unwritten = re.search(r"warning UNOASPIRE102:[^\n]*", self.head_log())
        if unwritten:
            raise Failure(f"the head built the app without the AppHost's values (resources/{self.head['resource']}.log): "
                          f"{unwritten.group(0)}")
        self.app_must_run()
        # Before the head's state: the app writes the line, then ends, and the line reaches the log after the state changed.
        failure = self.app_failure()
        if failure is None:
            state = self.last_state(self.head["resource"])
            if state.split(" ")[0] not in ENDED_STATES:
                if re.search(r"UntrustedRoot|PartialChain|RemoteCertificate(NameMismatch|ChainErrors)|remote certificate is invalid", self.head_log()):
                    raise Failure("the app does not trust the API's development certificate: see the head's log")
                return
            end = time.monotonic() + FAILURE_LOG_WAIT
            while failure is None and time.monotonic() < end:
                time.sleep(1)
                failure = self.app_failure()
            if failure is None:
                raise Failure(f"the head {self.head['resource']} ended ({state}): see resources/{self.head['resource']}.log")
        raise Failure(f"the app cannot go on (resources/{self.head['resource']}.log):\n{failure}")

    def wait_for_report(self):
        step("Battery")
        self.wait_for("the API", self.try_state, API_TIMEOUT, watch=self.dependencies_must_run, states=self.states_text)
        log(f"The API answers on {self.api('')}")
        self.record_machine()
        if self.head["explicit_start"]:
            started = time.monotonic()
            self.aspire("resource", self.head["resource"], "start", timeout=self.start_timeout())
            log(f"`aspire resource {self.head['resource']} start` returned after {time.monotonic() - started:.0f} s")

        def report():
            state = self.try_state()
            return state if state and state["reports"].get(self.head["report"]) else None

        try:
            state = self.wait_for(
                "the report of the head", report, self.arguments.report_timeout, watch=self.head_must_run, states=self.states_text)
        except TimeLimit:
            raise
        except Failure as failure:
            raise Failure(f"{failure}; {self.battery_progress()}")

        (self.output / "state.json").write_text(json.dumps(state, indent=2))
        return state["reports"][self.head["report"]]

    def record_machine(self):
        """What the agent and the emulator have, as the battery starts: a slow run is read against it."""
        lines = [f"machine: {os.cpu_count()} cores, load average {' '.join(f'{load:.2f}' for load in os.getloadavg())}"]
        if sys.platform == "linux":
            memory = self.execute(["free", "-m"], check=False).stdout.strip().splitlines()
            lines += [f"machine: {line}" for line in memory[:2]]
        elif sys.platform == "darwin":
            memory = self.execute(["sysctl", "-n", "hw.memsize"], check=False).stdout.strip()
            lines.append(f"machine: {int(memory) // 1048576 if memory.isdigit() else memory} MB of memory")
        if self.emulator is not None:
            guest = self.adb("shell", "cat /proc/meminfo; nproc", timeout=ADB_PROBE_TIMEOUT, check=False).stdout.splitlines()
            total = next((line.split(":", 1)[1].strip() for line in guest if line.startswith("MemTotal:")), "unknown")
            cores = next((line.strip() for line in reversed(guest) if line.strip().isdigit()), "unknown")
            lines.append(f"emulator: {cores} cores, MemTotal {total}")
        self.machine = lines
        log("\n".join(lines))

    def battery_progress(self):
        """What the head's own log says of how far the battery got."""
        head_log = self.head_log()
        if "E2E|SUMMARY|" in head_log:
            return "the battery ended but its report did not reach the API"
        if "E2E|START|" in head_log:
            begun = re.findall(r"E2E\|(T\d\d)\|BEGIN\|", head_log)
            ended = set(re.findall(r"E2E\|(T\d\d)\|(?:PASS|FAIL|NA)\|", head_log))
            running = [check for check in begun if check not in ended]
            return (f"the battery started and did not end; {len(ended)} checks ended, "
                    f"{'still running: ' + running[-1] if running else 'none running'}")
        return f"the app never started its battery; state of the head: {self.last_state(self.head['resource'])}"

    def print_report(self, report):
        lines = [
            f"{report.get('head')} run {report.get('run')}: relayed={report.get('relayed')} environment={report.get('environment')} "
            f"{report.get('runtime')} on {report.get('os')}; {report.get('passed')} passed, failed {report.get('failed')}, {report.get('seconds')} s"]
        for result in report.get("results", []):
            lines.append(f"  {result['id']} {result['outcome']:<4} {result['seconds']:>6} s  {result['name']} :: {result['detail']}")
        lines.append("  variables:")
        for name, value in sorted((report.get("variables") or {}).items()):
            lines.append(f"    {name}={value}")
        (self.output / "report.txt").write_text("\n".join(lines) + "\n")
        log("\n".join(lines))

    def battery_passed(self, report):
        outcomes = {result["id"]: result for result in report.get("results", [])}
        problems = []
        if report.get("head") != self.head["report"] or report.get("relayed") != self.head["relayed"]:
            problems.append(f"the report is of head '{report.get('head')}', relayed={report.get('relayed')}")
        if report.get("environment") != "Development":
            problems.append(f"the app ran in the '{report.get('environment')}' environment, not Development")
        checks = [check for check in self.head["checks"] if self.arguments.nightly or check not in SLOW_CHECKS]
        # As a set: the probe runs its checks in its own order (T46 before T45), not in the order of their numbers.
        if set(outcomes) != set(checks) or len(outcomes) != len(report.get("results", [])):
            missing = [check for check in checks if check not in outcomes]
            extra = [check for check in outcomes if check not in checks]
            problems.append(f"the checks are not the expected ones: missing {missing}, unexpected {extra}")
        for identifier, result in outcomes.items():
            if result["outcome"] == "PASS" or (result["outcome"] == "NA" and identifier in self.head["not_applicable"]):
                continue
            problems.append(f"{identifier} {result['outcome']} ({result['name']}): {result['detail']}")
        if problems:
            raise Failure("; ".join(problems))
        not_applicable = [identifier for identifier, result in outcomes.items() if result["outcome"] == "NA"]
        self.warn_on_budgets(outcomes)
        return f"{report.get('passed')} passed, 0 failed, not applicable: {not_applicable or 'none'}, in {report.get('seconds')} s"

    def warn_on_budgets(self, outcomes):
        """
        A warning, not a failure, when a call of T31 or a transfer of T46 took half the attempt timeout it must stay under:
        a loaded agent shows there first, before the checks fail. For T31, the time beyond the API's hold, which the
        barrier sets and which is no sign of load.
        """
        spent = []
        if "T31" in outcomes and self.head["relayed"]:
            spent += [("a call of T31, beyond the API's hold,", float(seconds))
                      for seconds in re.findall(r"at most ([\d.]+)s beyond the hold", outcomes["T31"]["detail"])]
        if "T46" in outcomes:
            spent += [("a transfer of T46", float(seconds)) for seconds in re.findall(r"in ([\d.]+)s", outcomes["T46"]["detail"])]
        for what, seconds in spent:
            if seconds > ATTEMPT_BUDGET / 2:
                message = f"{what} took {seconds:.1f} s, over half the {ATTEMPT_BUDGET} s attempt timeout: the agent may be too loaded"
                log(f"WARNING: {message}")
                issue("warning", message)

    def app_received(self, report):
        """What the AppHost gave the app, read from the app's own environment."""
        reported = report.get("variables") or {}
        variables = {name.lower(): value for name, value in reported.items()}
        if len(variables) != len(reported):
            raise Failure(f"the app reports names that differ only by case, which would hide one value: {sorted(reported)}")
        https = f"https://localhost:{self.ports['https']}"
        expected = {
            "e2e_external": "https://example.com/api?x=1",
            "otel_service_name": self.head["resource"],
        }
        if not self.head["relayed"]:
            expected.update({
                "services__api__https__0": https,
                "services__api__http__0": f"http://localhost:{self.ports['http']}",
                "e2e_loopback": "http://localhost:9999/unrelated",
                "e2e_alias": f"{https}/e2e/echo/alias?x=1",
            })
        else:
            # Placeholders and the relay id only: the app can reach no address of the host.
            expected.update({
                "services__api__https__0": API_HTTPS_PLACEHOLDER,
                "services__api__http__0": API_HTTP_PLACEHOLDER,
                "e2e_alias": f"{API_HTTPS_PLACEHOLDER}/e2e/echo/alias?x=1",
            })
        problems = [f"{name} is '{variables.get(name)}', expected '{value}'" for name, value in expected.items() if variables.get(name) != value]
        if self.head["relayed"]:
            if "e2e_loopback" in variables:
                problems.append("E2E_LOOPBACK, a loopback address of no referenced service, reached the app")
            leaks = [f"{name}={value}" for name, value in variables.items() if leaks_an_address(value)]
            if leaks:
                problems.append(f"an address of the host, or of no placeholder, reached the app: {leaks}")
            # Its telemetry goes through the dev server too: the app gets no OTLP endpoint, which would carry the dashboard's key.
            if variables.get("otel_exporter_otlp_endpoint") or "uno_aspire_telemetry_relay" not in variables:
                problems.append("the app has an OTLP endpoint, or no telemetry relay id")
        elif not variables.get("otel_exporter_otlp_endpoint"):
            problems.append("no OTEL_EXPORTER_OTLP_ENDPOINT")
        # A head with a process environment runs in the environment the AppHost set on it; a head whose environment is
        # written into the app does not get this variable (the AppHost keeps it for the head's process).
        if self.head["values_file"] is None and variables.get("dotnet_environment") != "Development":
            problems.append(f"DOTNET_ENVIRONMENT is '{variables.get('dotnet_environment')}', expected 'Development' as the AppHost sets it")
        if self.head["relayed"] != ("uno_aspire_http_relay" in variables):
            problems.append(f"UNO_ASPIRE_HTTP_RELAY is {'missing' if self.head['relayed'] else 'set on a head that calls the API directly'}")
        if problems:
            raise Failure("; ".join(problems))
        if self.head["relayed"]:
            return f"{len(expected)} values as the AppHost set them, placeholders and relay ids only, no address of the host"
        return f"{len(expected)} values as the AppHost set them, OTLP endpoint present"

    def values_file(self):
        written = sorted(str(path.relative_to(VALUES_FOLDER)) for path in values_files())
        if self.head["values_file"] is None:
            if written:
                raise Failure(f"a head with a process environment wrote into the app: {written}")
            return "nothing written into the app's obj folder: the head has a process environment"
        if self.head["values_file"] not in written:
            raise Failure(f"{self.head['values_file']} is not in {VALUES_FOLDER}: {written}")
        if not self.head["relayed"]:
            return f"{self.head['values_file']} written"

        # What the app's build bakes in, read from the file rather than from the app: the relay id in full, and every value.
        values = self.relayed_values()
        self.relay_id = values["UNO_ASPIRE_HTTP_RELAY"]
        placeholders = sorted(name for name, value in values.items() if PLACEHOLDER_SUFFIX in value)
        return (f"{self.head['values_file']} written: {len(values)} values, all expected, placeholders in {placeholders}, no "
                "address of the host, no OTLP endpoint or key")

    def values_names(self):
        """The names the AppHost writes into a relayed app for this run."""
        return RELAYED_VALUES | ({"E2E_SLOW_CHECKS"} if self.arguments.nightly else set()) | ({"E2E_FAIL_CHECK"} if self.arguments.fail_check else set())

    def relayed_values(self):
        """
        The values file of a relayed head, checked item by item: no name outside the expected ones, and nothing that leaks.
        A missing value is app_received()'s to report, from what the app got; a name outside the list fails, as a value
        baked into an app that nothing here checks would.
        """
        values = read_values_file(VALUES_FOLDER / self.head["values_file"])
        names = {name.upper() for name in values}
        if len(names) != len(values):
            raise Failure(f"{self.head['values_file']} holds names that differ only by case: {sorted(values)}")
        secrets = [name for name, value in values.items()
                   if name.upper().startswith(OTLP_SECRETS[0]) or OTLP_SECRETS[1] in value.lower()]
        if secrets:
            raise Failure(f"an OTLP endpoint or key is written into the app, in: {secrets}")
        unexpected = names - self.values_names()
        if unexpected:
            raise Failure(f"{self.head['values_file']} holds names outside the expected ones: {sorted(unexpected)}")
        if "UNO_ASPIRE_HTTP_RELAY" not in values:
            raise Failure(f"{self.head['values_file']} holds no UNO_ASPIRE_HTTP_RELAY, the head's relay id")
        leaks = [name for name, value in values.items() if leaks_an_address(value)]
        if leaks:
            raise Failure(f"values with an address of the host, or of no placeholder, are written into the app: {leaks}")
        if not re.fullmatch(r"[0-9a-f]{32}", values["UNO_ASPIRE_HTTP_RELAY"]):
            raise Failure(f"UNO_ASPIRE_HTTP_RELAY is not a bare GUID in {self.head['values_file']}")
        return values

    def relay_file(self, relay_id=None):
        """The AppHost's side of the relay: the placeholders the head may call and the addresses they stand for."""
        relay_id = relay_id or self.relay_id
        if relay_id is None:
            raise Failure("no relay id: see the check of what is written into the app")
        path = relay_path(relay_id)
        if not path.is_file():
            raise Failure(f"no relay file for the head's relay id in {relay_folder()}")
        if path.stat().st_mode & 0o077:
            raise Failure(f"the relay file is readable by others: mode {oct(path.stat().st_mode & 0o777)}")
        parsed = json.loads(path.read_text())
        services = next((value for name, value in parsed.items() if name.lower() == "services"), None) or {}
        expected = {
            API_HTTPS_PLACEHOLDER: f"https://localhost:{self.ports['https']}",
            API_HTTP_PLACEHOLDER: f"http://localhost:{self.ports['http']}",
        }
        if {origin: target.rstrip("/") for origin, target in services.items()} != expected:
            raise Failure(f"the relay file lists {services}, expected {expected}")
        return f"{len(services)} placeholders, each for the API's own address on the host"

    def head_log_shows_the_app(self):
        # The build's output, then the app's console: its start, the end of its battery, the report accepted by the API.
        expected = ("Build succeeded.", "E2E|START|", "E2E|SUMMARY|", "E2E|REPORT|2")

        def missing():
            head_log = self.head_log()
            return [line for line in expected if line not in head_log]

        # The AppHost forwards the app's console a moment after the app wrote it: the report can be at the API first.
        try:
            self.wait_for("the head's log", lambda: not missing(), HEAD_LOG_TIMEOUT, interval=1, watch=self.app_must_run)
        except TimeLimit:
            raise
        except Failure:
            raise Failure(f"{missing()} not in the head's log (resources/{self.head['resource']}.log) within {HEAD_LOG_TIMEOUT} s")
        return "the build and the app's console output are in the head's log"

    def no_retry_on_a_direct_head(self):
        """
        A head that calls the API on this machine has no reason to try a call twice: its first call, its report and its
        heartbeats all get through the first time. A retry there hides what would otherwise fail.
        """
        retries = [line.strip() for line in self.head_log().splitlines() if any(marker in line for marker in APP_RETRY_MARKERS)]
        if retries:
            raise Failure(f"{len(retries)} calls of the app needed another attempt: " + " / ".join(retries[:5]))
        # The log is forwarded with a delay; the API has every heartbeat failure the app reported.
        state = self.try_state()
        if state is None:
            raise Failure("the API's state could not be read: the app's heartbeats are not checked")
        beats = (state.get("heartbeats") or {}).get(self.head["report"]) or {}
        if beats.get("allFailures"):
            raise Failure(f"{len(beats['allFailures'])} heartbeats of the app failed: {beats['allFailures'][:5]}")
        return "the first call, the report and the heartbeats so far got through the first time"

    def dev_server_runs(self):
        states = self.resource_states(DEV_SERVER_RESOURCE)
        if not states or states[-1] != "Running":
            raise Failure(f"the dev server is not running: states {states or 'none'}; see resources/{DEV_SERVER_RESOURCE}.log")
        # What the AppHost says of the dev server it uses, and what it gave the head.
        used = re.findall(r"Using the dev server of .*: process (\d+), port (\d+)\.", self.resource_log(DEV_SERVER_RESOURCE))
        if not used:
            raise Failure(f"resources/{DEV_SERVER_RESOURCE}.log does not name the dev server's process and port")
        process, port = (int(value) for value in used[-1])
        given = set(re.findall(r"-p:UnoRemoteControlPort=(\d+)", self.head_log()))
        if given != {str(port)}:
            raise Failure(f"the head was started with the dev server port(s) {sorted(given) or 'none'}, not {port}")
        table = process_table()
        tree, _ = self.run_tree(table)
        command = table.get(process, (0, ""))[1]
        if process not in tree or f"--httpPort {port} " not in command + " ":
            raise Failure(f"process {process} is not a dev server of this AppHost on port {port}: {command[:160] or 'not running'}")
        return f"process {process} of the run listens on port {port}, the port the head was given"

    def telemetry_reached_the_dashboard(self):
        resource = self.head["resource"]
        last = {"traces": "none read", "logs": "none read"}

        def exported():
            traces = self.aspire("otel", "traces", resource, "--format", "json", "-n", "200", check=False)
            logs = self.aspire("otel", "logs", resource, "--format", "json", "-n", "50", check=False)
            (self.output / "traces.json").write_text(traces.stdout)
            (self.output / "logs.json").write_text(logs.stdout)
            parsed_traces, parsed_logs = json_array(traces.stdout), json_array(logs.stdout)
            if parsed_traces is None or parsed_logs is None:
                last["traces"] = tail(traces.stdout, 3)
                return None
            linked = 0
            for trace in parsed_traces:
                spans = trace.get("spans", [])
                app_spans = {span.get("spanId") for span in spans if span.get("source") == resource}
                if any(span.get("parentSpanId") in app_spans and str(span.get("source", "")).startswith("api") for span in spans):
                    linked += 1
            app_logs = [entry for entry in parsed_logs if entry.get("resourceName") == resource]
            last["traces"] = f"{len(parsed_traces)} traces of the app, {linked} with the API's span as child"
            last["logs"] = f"{len(app_logs)} log entries of the app"
            return (len(parsed_traces), linked, len(app_logs)) if linked and app_logs else None

        try:
            traces, linked, logs = self.wait_for("the app's telemetry on the dashboard", exported, TELEMETRY_TIMEOUT, interval=5, watch=self.app_must_run)
        except TimeLimit:
            raise
        except Failure as failure:
            raise Failure(f"{failure} ({last['traces']}; {last['logs']})")
        return f"of the last {traces} traces of the app, {linked} have the API's span as child; {logs} log entries read"

    def app_process(self):
        state = self.try_state()
        return (state or {}).get("processes", {}).get(self.head["report"])

    def app_process_of(self, process, origin):
        """
        The id of the app's process, as the app reported it: required, and for an app of this machine, a running process of
        the sample's app. Without it the stop and restart checks would prove nothing.
        """
        if type(process) is not int or process <= 1:
            raise Failure(f"{origin} gives no valid process id of the app: {process!r}")
        if self.head["host_process"]:
            command = process_table().get(process, (0, ""))[1]
            if APP_PROCESS_MARKER not in command:
                raise Failure(f"process {process}, which {origin} gives, is not this checkout's app: {command[:160] or 'not running'}")
        return process

    def heartbeat(self):
        state = self.try_state()
        return ((state or {}).get("heartbeats", {}).get(self.head["report"]) or {}).get("n")

    def app_runs(self, process):
        """Whether the app's process runs: on this machine, or on the emulator, whose process ids are its own."""
        if self.head["device"] == "android-adb":
            # Unknown (adb did not answer) counts as running: a wait for the app's end goes on.
            pids = self.app_pids()
            return pids is None or process in pids
        return process in process_table()

    def stopping_the_head_closes_the_app(self, process):
        process = self.app_process_of(process, "the report")
        first = self.heartbeat()
        self.wait_for("a heartbeat of the app", lambda: (self.heartbeat() or 0) > (first or 0), 30, interval=1, watch=self.app_must_run)
        if self.head["host_process"]:
            self.snapshot_owned(process)
        self.aspire("resource", self.head["resource"], "stop")
        if not self.head["stop_closes_app"]:
            # Nothing promises more for this head than the end of the head itself: report what became of the app.
            ended = self.wait_for(
                "the end of the head", lambda: next((state for state in self.resource_states(self.head["resource"])[-1:] if state.split(" ")[0] in ENDED_STATES), None),
                STOP_TIMEOUT, interval=1)
            return f"the head ended ({ended}); the app is {'left running' if self.app_runs(process) else 'gone'} on the emulator"
        self.wait_for(f"the end of the app (process {process})", lambda: not self.app_runs(process), STOP_TIMEOUT, interval=1)
        stopped = self.heartbeat()
        time.sleep(8)
        if self.heartbeat() != stopped:
            raise Failure("the app's heartbeat went on after its head stopped")
        states = self.resource_states(self.head["resource"])
        return f"process {process} ended, no heartbeat after number {stopped}; head: {states[-1] if states else 'unknown'}"

    def the_head_starts_again(self, previous, reset=False):
        if reset:
            # The API counts the calls of every launch together: the restarted battery's checks that count them (T08,
            # T12) need the first launch's taken away. Its report, already checked, goes too.
            request = urllib.request.Request(self.api("/e2e/reset"), data=b"", method="POST")
            with urllib.request.urlopen(request, timeout=15) as response:
                log(f"POST /e2e/reset: {response.status}")
        # The app started from now on is the one the waits watch: the deploy replaces the one the stop left running.
        self.watch_app_from_now()
        self.aspire("resource", self.head["resource"], "start", timeout=self.start_timeout())
        # A relayed app's first call may wait minutes for its dev server connection (T00): as long as its first report.
        process = self.wait_for(
            "a call of the restarted app", lambda: self.app_process() if self.app_process() not in (None, previous) else None,
            self.arguments.report_timeout if self.head["relayed"] else RESTART_TIMEOUT, watch=self.head_must_run)
        process = self.app_process_of(process, "the restarted app's calls")
        if self.head["host_process"]:
            self.snapshot_owned(process)
        self.restarted_process = process
        return f"the app runs again as process {process}"

    def battery_of_the_restarted_app(self):
        """With --nightly: the restarted app runs its battery again, after a fresh deploy, and reports it."""
        def report():
            state = self.try_state()
            found = ((state or {}).get("reports") or {}).get(self.head["report"])
            return found if found and found.get("processId") == self.restarted_process else None

        found = self.wait_for("the report of the restarted app", report, self.arguments.report_timeout, watch=self.head_must_run)
        (self.output / "report-restarted.json").write_text(json.dumps(found, indent=2))
        return self.battery_passed(found)

    def dev_server_loss(self):
        """
        With --nightly, on a head whose app log the script reads: the dev server dies, and the app's calls fail with the
        message that names it; a dev server this script starts on the same port relays them again (the AppHost's
        uno-devserver resource does not start one again). Several rounds: a manual run saw a timeout instead, at times.
        Each round's beats are read from the app's own log and split where the replacement listens, which the script
        writes into that log: the beats that failed after it are counted apart. Whether the API received each failed beat
        is recorded too.
        No wait here may watch the dependencies (head_must_run, dependencies_must_run): the AppHost's dev server is gone
        on purpose.
        """
        found = re.findall(r"process (\d+), port (\d+)\.", self.resource_log(DEV_SERVER_RESOURCE))
        if not found:
            raise Failure(f"the dev server's process and port are not in resources/{DEV_SERVER_RESOURCE}.log")
        process, self.dev_server_port = (int(value) for value in found[-1])
        command = process_table().get(process, (0, ""))[1]
        # Only the dev server this AppHost started, never one of another solution or session.
        if f"--ppid {self.apphost.pid} " not in command + " ":
            raise Failure(f"process {process} is not the dev server of this AppHost: {command[:160]}")
        # Before the first kill: a round's recovery is timed from the replacement's start, which must not wait on MSBuild.
        self.resolve_dev_server_host()

        rounds = []
        try:
            for number in range(1, LOSS_ROUNDS + 1):
                process = self.loss_round(number, process, rounds)
        finally:
            (self.output / "loss.json").write_text(json.dumps(rounds, indent=2))

        problems, summaries, lost = [], [], []
        for loss in rounds:
            failures = loss["beforeRecovery"] + loss["afterRecovery"]
            for failure in failures:
                documented = failure["type"] == "HttpRequestException" and any(text in failure["message"] for text in DEV_SERVER_GONE)
                if not documented or failure["seconds"] >= LOSS_BEAT_LIMIT:
                    problems.append(f"round {loss['round']}, beat {failure['n']}: {failure['type']} after {failure['seconds']} s: {failure['message']}")
            if loss["unparsed"]:
                problems.append(f"round {loss['round']}: {len(loss['unparsed'])} failed beats the script cannot read: {loss['unparsed'][0]}")
            if not failures:
                problems.append(f"round {loss['round']}: the app reported no failed beat")
            # Every failed beat the API received, wherever it falls: one that started in the moment between the replacement
            # listening and the script's line saying so counts before recovery, and is shown too.
            lost += [f"round {loss['round']}, beat {failure['n']} ({bucket})" for bucket, side in (("after recovery", "afterRecovery"), ("before recovery", "beforeRecovery"))
                     for failure in loss[side] if failure["apiReceived"]]
            summaries.append(
                f"round {loss['round']}: before the replacement listened {failure_kinds(loss['beforeRecovery'])}, after it "
                f"{failure_kinds(loss['afterRecovery'])}, relayed again after {loss['recoverySeconds']} s")
        if lost:
            # Observed in every round so far, and no issue has been filed for it yet: the spec says a call the service ran is
            # never reported failed because a connection closed. Counted, and shown on the run's page, without failing the
            # run yet.
            message = (f"{len(lost)} failed beats of the app were received by the API, their answers lost ({', '.join(lost)}): "
                       "see loss.json")
            log(f"WARNING: {message}")
            issue("warning", message)
        if problems:
            raise Failure("; ".join(problems[:6]) + f" ({len(problems)} in all; see loss.json)")
        return (f"every failed beat an HttpRequestException saying the dev server is gone, in under {LOSS_BEAT_LIMIT} s; {len(lost)} "
                f"failed although the API received them: {'; '.join(summaries)}")

    def loss_round(self, number, process, rounds):
        """One round of dev server loss, recorded in `rounds` as it goes; returns the process of the replacement."""
        last = self.heartbeat() or 0
        self.wait_for("a heartbeat of the app", lambda: (self.heartbeat() or 0) > last, 30, interval=1, watch=self.app_must_run)
        record = {"round": number, "killedAfterBeat": self.heartbeat(), "recovered": False, "listeningAt": None,
                  "recoverySeconds": None, "beforeRecovery": [], "afterRecovery": [], "unparsed": []}
        rounds.append(record)
        marker = f"{SCRIPT_MARK}LOSS|{number}|a dev server listens again"
        beats = LossBeats(marker)
        app_log = self.logcat_tail(self.logcat_size())
        try:
            log(f"Loss, round {number}: ending the dev server (process {process}) after heartbeat {record['killedAfterBeat']}")
            os.kill(process, signal.SIGKILL)
            # Three beats, from the app's own log: the API cannot see them while the app cannot reach it.
            self.wait_for(
                "three failed beats of the app", lambda: beats.read(app_log.lines()) and len(beats.failures) >= 3, 90,
                interval=2, watch=self.app_must_run, states=beats.kinds)
            process = self.start_dev_server(self.dev_server_port)
            # Into the app's log, on the emulator's clock: the beats that fail after this line failed with the replacement up.
            self.log_on_emulator(marker)
            beats.read(app_log.lines(), listening=True)
            # The round ends when the app got an answer again, which its log says: the API may see a beat whose answer
            # the app then loses.
            self.wait_for(
                "a heartbeat through the new dev server, answered", lambda: beats.read(app_log.lines()) and beats.recovered,
                LOSS_RECOVERY_TIMEOUT, interval=2, watch=self.app_must_run, states=beats.kinds)
            record["recovered"] = True
        finally:
            beats.read(app_log.lines())
            received = self.beats_at_api()
            for failure in beats.failures:
                failure["apiReceived"] = (failure["pid"], failure["n"]) in received if received is not None else None
                record["afterRecovery" if beats.after(failure) else "beforeRecovery"].append(failure)
            record["unparsed"] = beats.unparsed
            # How many heartbeats of the run the API received: shows that the join on (process, n) above found them.
            record["beatsAtApi"] = len(received) if received is not None else None
            record["listeningAt"] = beats.listening["time"] if beats.listening else None
            record["recoverySeconds"] = beats.recovery_seconds()
            (self.output / "loss.json").write_text(json.dumps(rounds, indent=2))
        log(f"Loss, round {number}: relayed again {record['recoverySeconds']} s after a dev server listened; failed beats "
            f"before {failure_kinds(record['beforeRecovery'])}, after {failure_kinds(record['afterRecovery'])}")
        return process

    def beats_at_api(self):
        """The (process, n) of every heartbeat the API received, or None when it does not answer."""
        try:
            with urllib.request.urlopen(self.api(f"/e2e/state?head={self.head['report']}&hits=true"), timeout=30) as response:
                hits = json.loads(response.read().decode("utf-8")).get("hits") or []
        except (urllib.error.URLError, OSError, ValueError):
            return None
        received = set()
        for hit in hits:
            number = urllib.parse.parse_qs(hit.get("query", "").lstrip("?")).get("n", [""])[0]
            if hit.get("test") == "HB" and number.isdigit() and str(hit.get("process", "")).isdigit():
                received.add((int(hit["process"]), int(number)))
        return received

    def lease(self):
        """
        With --nightly, on a head whose app log the script reads, after the AppHost stopped and removed its relay file: the
        app's calls are refused for want of a lease by a dev server on the port the app knows. The AppHost then starts
        again and starts the head for an emulator that does not run: its build writes a new relay id and file into the
        app's obj folder and the AppHost's, its deploy fails, and the app of the first start keeps running with its old
        id, whose calls must still be refused and reach no API. What is checked is a removed relay file; one the AppHost
        stopped renewing for 5 minutes (an expired lease) is the unit tests'.
        """
        if self.relay_id is None or self.dev_server_port is None:
            raise Failure("needs the relay id and the dev server's port of the first AppHost")
        if not any(server.poll() is None for server in self.dev_servers):
            self.start_dev_server(self.dev_server_port)
        app_log = self.logcat_tail(self.logcat_size())
        relaunched = self.app_pids() == []
        if relaunched:
            # The app as the stopped run built it: launched by hand, it carries the stopped run's relay id.
            resolved = self.adb("shell", "cmd", "package", "resolve-activity", "--brief", ANDROID_PACKAGE, check=False).stdout.strip().splitlines()
            if not resolved or "/" not in resolved[-1]:
                raise Failure(f"the app is not running and its activity was not found on the emulator: {tail(chr(10).join(resolved), 3) or 'no output'}")
            self.adb("shell", "am", "start", "-n", resolved[-1])
            log(f"The app was not running after the AppHost stopped: launched {resolved[-1]}")
        old = self.wait_for("the app's process on the emulator", lambda: (self.app_pids() or [])[:1], 30)[0]
        self.watch_app(old)
        calls = LeaseCalls(old)
        new_id = None
        try:
            # A relaunched app's first refusals are T00's retries: its heartbeat starts only once its battery ended.
            self.wait_for(
                f"{LEASE_REFUSALS} calls refused for want of a lease, the AppHost stopped",
                lambda: calls.read(app_log.lines(), "stopped") and len(calls.refused["stopped"]) >= LEASE_REFUSALS,
                LEASE_RELAUNCHED_WAIT if relaunched else LEASE_WAIT, watch=self.app_must_run, states=calls.counts)

            self.start_apphost(device=self.unused_emulator_serial())
            # The AppHost only: the first start's resources are not this one's.
            self.wait_for("the API of the second start", self.try_state, API_TIMEOUT, watch=self.apphost_must_run)
            reached = self.app_calls_at_api()
            if reached:
                raise Failure(f"a call of the app reached the API of the second start before its head started: {reached}")
            started = self.aspire("resource", self.head["resource"], "start", timeout=self.start_timeout(), check=False)
            log(f"`aspire resource {self.head['resource']} start` on the second start exited with {started.returncode}")
            new_id = self.wait_for(
                "a new relay id in the values file of the second start", self.new_relay_id, self.start_timeout(),
                watch=self.apphost_must_run, states=self.states_text)
            self.relay_file(new_id)
            if relay_path(self.relay_id).exists():
                raise Failure("the relay file of the first start's relay id is back")

            # Read from here: the new relay file exists, and the old app still runs (app_must_run).
            app_log = self.logcat_tail(self.logcat_size())
            self.wait_for(
                f"{LEASE_REFUSALS} calls refused for want of a lease, with the new relay file of the second start",
                lambda: calls.read(app_log.lines(), "restarted") and len(calls.refused["restarted"]) >= LEASE_REFUSALS,
                LEASE_RELAUNCHED_WAIT if relaunched else LEASE_WAIT, watch=lambda: (self.apphost_must_run(), self.app_must_run()),
                states=calls.counts)
            reached = self.app_calls_at_api()
            if reached:
                raise Failure(f"a call of the app with the first start's relay id reached the API of the second start: {reached}")
            if calls.others:
                raise Failure(f"calls of the app failed otherwise than for want of a lease: {calls.others[:3]}")
            head = self.last_state(self.head["resource"])
        finally:
            (self.output / "lease.txt").write_text("\n".join(calls.lines) + "\n")
        stop = self.stopping_the_apphost_stops_everything()
        left = [str(path.relative_to(SAMPLE)) for path in values_files()] + (["the relay file of the second start"] if relay_path(new_id).exists() else [])
        if left:
            raise Failure(f"left after the second start stopped: {left}")
        return (f"{len(calls.refused['stopped'])} calls refused with the AppHost stopped{' (the app relaunched)' if relaunched else ''}, "
                f"{len(calls.refused['restarted'])} while the second start's relay file for a new id existed (its head: {head}), no "
                f"call of the app at its API; second start: {stop}, its relay file and values file removed")

    def new_relay_id(self):
        """The relay id of the values file a later start wrote, once it differs from the first start's."""
        path = VALUES_FOLDER / self.head["values_file"]
        if not path.is_file():
            return None
        try:
            relay = read_values_file(path).get("UNO_ASPIRE_HTTP_RELAY", "")
        except ElementTree.ParseError:
            return None
        return relay if re.fullmatch(r"[0-9a-f]{32}", relay) and relay != self.relay_id else None

    def app_calls_at_api(self):
        state = self.state()
        return {name: count for name, count in state.get("hitCounts", {}).items() if name.startswith(f"{self.head['report']}|")}

    def unused_emulator_serial(self):
        """The serial of an emulator that does not run: a head pinned to it builds, then fails to deploy."""
        listed = self.execute([self.adb_path, "devices"]).stdout
        return next(f"emulator-{port}" for port in range(5554, 5684, 2) if f"emulator-{port}" not in listed)

    def resolve_dev_server_host(self):
        """The dev server's host, as the app's build resolves it for the solution."""
        if self.dev_server_host is None:
            target_framework = self.head["values_file"].split(".v1.")[0]
            properties = self.execute(["dotnet", "msbuild", APP_PROJECT, "-nologo", "-t:GetRemoteControlHostPath", f"-p:TargetFramework={target_framework}"]).stdout
            found = re.search(r"<RemoteControlHostPath>(.+?)</RemoteControlHostPath>", properties)
            if not found or not Path(found.group(1)).is_file():
                raise Failure(f"the dev server host was not found: {tail(properties, 3)}")
            self.dev_server_host = Path(found.group(1))
        return self.dev_server_host

    def start_dev_server(self, port):
        """A dev server on the port the app knows, as a developer restarts one: its host, with the sample's solution."""
        host = self.resolve_dev_server_host()
        name = f"devserver-{len(self.dev_servers) + 1}.log"
        server = subprocess.Popen(
            # --ppid: it ends with this script, and outlives the AppHost for the lease check.
            ["dotnet", str(host), "--httpPort", str(port), "--ppid", str(os.getpid()), "--solution", str(SOLUTION)],
            cwd=str(host.parent), env=self.environment, stdout=(self.output / name).open("w"), stderr=subprocess.STDOUT)
        self.dev_servers.append(server)

        def listens():
            if server.poll() is not None:
                raise Failure(f"the dev server exited with {server.returncode}: see {name}")
            try:
                with socket.create_connection(("127.0.0.1", port), timeout=2):
                    return True
            except OSError:
                return False

        self.wait_for(f"a dev server on port {port}", listens, 60, interval=1)
        log(f"Dev server started on port {port}: process {server.pid}")
        return server.pid

    def logcat_size(self):
        path = self.output / "logcat.log"
        return path.stat().st_size if path.is_file() else 0

    def logcat_tail(self, offset):
        """The emulator's log from an offset on, read as it grows, while its reader runs."""
        return LogTail(self.output / "logcat.log", offset, alive=self.logcat_reader_must_run)

    def logcat_reader_must_run(self):
        if self.logcat is not None and self.logcat.poll() is not None:
            self.device_must_run()
            raise Failure(f"the reader of the emulator's log (adb logcat) ended with {self.logcat.returncode}: see logcat.log")

    def stopping_the_apphost_stops_everything(self):
        state = self.try_state() or {}
        reported = [state.get("apiProcess")] + ([self.app_process()] if self.head["host_process"] else [])
        self.snapshot_owned(*reported, require_orchestrator=True)
        owned = dict(self.owned)
        stopped = self.aspire("stop", check=False)
        try:
            self.apphost.wait(timeout=min(STOP_TIMEOUT, self.remaining()))
        except subprocess.TimeoutExpired:
            raise Failure(f"the AppHost still runs {STOP_TIMEOUT} s after `aspire stop` (exit code {stopped.returncode}): {tail(stopped.stdout, 3)}")
        self.wait_for_the_end_of_owned(STOP_TIMEOUT)
        # What `aspire stop` leads to: the AppHost ends as asked, with 0.
        if self.apphost.returncode != 0:
            raise Failure(f"the AppHost exited with {self.apphost.returncode} after `aspire stop`; all {len(owned)} processes of the run ended")
        return f"the AppHost exited with 0; all {len(owned)} processes of the run ended"

    def wait_for_the_end_of_owned(self, timeout):
        """Waits for the processes of the run to end; raises with the ones that did not."""
        try:
            self.wait_for("the end of the run's processes", lambda: not self.still_running(), timeout, interval=1)
        except TimeLimit:
            raise
        except Failure:
            raise Failure("left running: " + "; ".join(f"{pid} {command[:120]}" for pid, command in self.still_running().items()))

    def nothing_left_in_the_app(self):
        left = sorted(str(path.relative_to(VALUES_FOLDER)) for path in values_files())
        if left:
            raise Failure(f"left in {VALUES_FOLDER}: {left}")
        if not self.head["relayed"]:
            return "no .proj file in obj/uno-aspire"
        if self.relay_id is None:
            raise Failure("no relay id to look for: see the check of what is written into the app")
        # Only this run's file: the folder is shared with every other AppHost of the machine's user.
        if relay_path(self.relay_id).exists():
            raise Failure("the relay file of the head is left after the AppHost stopped")
        return "no .proj file in obj/uno-aspire, and the head's relay file is removed"

    # ----- the run -------------------------------------------------------------------------

    def run(self):
        self.prepare_output()
        self.check_tools()
        self.locate_packages()
        self.build()
        self.check_certificate()
        self.warm_dev_server_cli()
        self.find_device()
        self.start_apphost()

        report = self.wait_for_report()
        self.print_report(report)
        step("Checks")
        self.check("the battery of calls", lambda: self.battery_passed(report))
        self.check("what the app received", lambda: self.app_received(report))
        self.check("what is written into the app", self.values_file)
        if self.head["relayed"]:
            self.check("the relay file", self.relay_file)
        # After the head's log, which waits for the app's lines to be forwarded: an empty log has no retry line.
        if self.check("the head's log", self.head_log_shows_the_app) and not self.head["relayed"]:
            self.check("no call needed another attempt", self.no_retry_on_a_direct_head)
        self.check("the dev server", self.dev_server_runs)
        self.check("telemetry on the dashboard", self.telemetry_reached_the_dashboard)

        # The slow checks of a relayed head, for a nightly run: see specs/027-aspire-support/spec.md, "End-to-end test".
        # Dev server loss and the lease read the app's own log, which only a head on an adb device gives the script.
        nightly = self.arguments.nightly and self.head["relayed"]
        reads_app_log = nightly and self.head["device"] == "android-adb"
        process = report.get("processId")
        if self.head["device"] is not None and type(process) is int:
            self.watch_app(process)
        if self.check("stopping the head closes the app" if self.head["stop_closes_app"] else "stopping the head",
                      lambda: self.stopping_the_head_closes_the_app(process)):
            if self.check("the head starts again", lambda: self.the_head_starts_again(process, reset=nightly)) and nightly:
                self.check("the battery of the restarted app", self.battery_of_the_restarted_app)
        if reads_app_log:
            # While the AppHost runs: it keeps the relay file, which the replacement dev server reads.
            self.check("dev server loss", self.dev_server_loss)
        self.check("stopping the AppHost stops everything", self.stopping_the_apphost_stops_everything)
        self.check("nothing is left in the app", self.nothing_left_in_the_app)
        if reads_app_log:
            self.check("the lease", self.lease)

    def clean_up(self, wait=None):
        """
        Stops what the run started, whatever state it is in, once: from the run's end or from the watchdog, which waits for
        a clean-up under way at most `wait` seconds. Never raises.
        """
        if not self.clean_up_lock.acquire(timeout=-1 if wait is None else wait):
            log("A clean-up is under way and did not end in time.")
            return
        try:
            if self.cleaned_up:
                return
            self.cleaned_up = True
            # Each step on its own: one that fails must not keep the next from running. The run's tree is read before the
            # AppHost stops: once it is gone, the app and the API are no longer its descendants. The emulator head's steps
            # run with or without an AppHost: its log reader starts before it.
            steps = []
            if self.apphost is not None:
                steps += [("listing the run's processes", self.snapshot_owned),
                          ("stopping the AppHost", self.stop_apphost),
                          ("ending what the run left", self.end_leftovers)]
            steps += [("stopping the dev servers the run started", self.stop_dev_servers),
                      ("closing the app on the emulator", self.close_emulator_app)]
            for what, action in steps:
                try:
                    action()
                except Exception as problem:  # noqa: BLE001 - the summary and the exit code still follow
                    log(f"Clean-up, {what}: {problem!r}")
            if self.apphost_log is not None:
                self.apphost_log.close()
        finally:
            self.clean_up_lock.release()

    def stop_apphost(self):
        terminate(self.apphost, "the AppHost")

    def stop_dev_servers(self):
        """The dev servers this script started, by their process: each is the host itself, with no child of its own."""
        for server in self.dev_servers:
            terminate(server, "the dev server this run started")

    def close_emulator_app(self):
        """
        The emulator is not the run's: only the app is closed, and it stays installed. Not through self.adb, whose time
        limit has passed when the run ends on it. Then the emulator's log reader, this script's own adb client, whatever
        became of the app.
        """
        try:
            if self.emulator is not None:
                subprocess.run([self.adb_path, "-s", self.emulator, "shell", "am", "force-stop", ANDROID_PACKAGE],
                               stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=30, check=False)
        except (OSError, subprocess.SubprocessError) as problem:
            log(f"Clean-up, closing the app on the emulator: {problem!r}")
        terminate(self.logcat, "the reader of the emulator's log", wait=10)

    def end_leftovers(self):
        # The orchestrator and the dev server end by themselves once the AppHost is gone.
        end = time.monotonic() + 30
        while self.still_running() and time.monotonic() < end:
            time.sleep(1)
        for wanted in (signal.SIGTERM, signal.SIGKILL):
            running = self.still_running()
            if not running:
                break
            protected = ancestors(process_table(), os.getpid())
            for pid, command in running.items():
                if pid <= 1 or pid in protected:
                    continue
                log(f"Ending a process the run left: {pid} {command[:120]}")
                try:
                    os.kill(pid, wanted)
                except OSError:
                    pass  # it ended in the meantime
            time.sleep(2)

    def summary_lines(self, problem):
        lines = [f"{'PASS' if passed else 'FAIL'}  {name}{': ' + detail if detail else ''}" for name, passed, detail in self.results]
        if problem:
            lines.append(f"FAIL  {problem}")
        failed = bool(problem) or any(not passed for _, passed, _ in self.results)
        lines.append(f"{'FAILED' if failed else 'PASSED'} in {int(time.monotonic() - self.started)} s; head {self.arguments.head}, Uno.Extensions {self.version or '(not found)'}")
        return lines + self.machine, failed

    def write_summary(self, problem):
        """summary.txt as things stand: written again by summary(), and first, at an interruption, before the clean-up."""
        lines, failed = self.summary_lines(problem)
        try:
            (self.output / "summary.txt").write_text("\n".join(lines) + "\n")
        except OSError as error:
            log(f"summary.txt was not written: {error}")
        return lines, failed

    def summary(self, problem):
        """Prints and writes the results; returns whether the run failed."""
        step("Summary")
        lines, failed = self.write_summary(problem)
        log("\n".join(lines))
        if failed:
            names = ["apphost.log", f"resources/{self.head['resource']}.log", f"resources/{DEV_SERVER_RESOURCE}.log",
                     f"resources/{API_RESOURCE}.log"]
            if self.apphost_runs > 1:
                names += [self.apphost_log_name()] + [f"{self.resource_logs.name}/{resource}.log" for resource in (self.head["resource"], DEV_SERVER_RESOURCE)]
            servers = sorted(self.output.glob("devserver-[0-9]*.log"), key=lambda path: int(path.stem.split("-")[1]))
            names += [servers[-1].name] if servers else []
            for name in names:
                path = self.output / name
                if path.is_file():
                    log(f"\n--- last lines of {name}")
                    log(tail(path.read_text(errors="replace"), 40))
            if self.emulator is not None:
                try:
                    state = subprocess.run([self.adb_path, "-s", self.emulator, "get-state"], stdout=subprocess.PIPE,
                                           stderr=subprocess.STDOUT, text=True, errors="replace", timeout=ADB_PROBE_TIMEOUT,
                                           check=False).stdout.strip() or "no answer"
                except (subprocess.TimeoutExpired, OSError) as problem:
                    state = f"no answer ({type(problem).__name__})"
                log(f"\n--- the emulator: adb get-state: {state}")
                log(f"--- logcat.log, the app's and the runtime's lines (last {SUMMARY_FATAL_LINES})")
                log(self.fatal_lines(SUMMARY_FATAL_LINES))
        log(f"\nLogs: {self.output}")
        return failed


def terminate(process, what, wait=20):
    """Ends a process this script started, if it still runs: asked first, then killed."""
    if process is None or process.poll() is not None:
        return
    log(f"Stopping {what} (process {process.pid})")
    process.terminate()
    try:
        process.wait(timeout=wait)
    except subprocess.TimeoutExpired:
        process.kill()
        process.wait(timeout=10)


def process_table():
    """Every process: id -> (parent id, command line)."""
    listed = subprocess.run(["ps", "-eww", "-o", "pid=,ppid=,args="], stdout=subprocess.PIPE, text=True, errors="replace", timeout=30).stdout
    table = {}
    for line in listed.splitlines():
        parts = line.strip().split(None, 2)
        if len(parts) >= 2 and parts[0].isdigit() and parts[1].isdigit():
            table[int(parts[0])] = (int(parts[1]), parts[2] if len(parts) > 2 else "")
    return table


def ancestors(table, pid):
    """The process and every parent of it up to the first process."""
    found = set()
    while pid in table and pid not in found:
        found.add(pid)
        pid = table[pid][0]
    return found


def descendants(table, roots):
    found, pending = set(), list(roots)
    while pending:
        parent = pending.pop()
        for pid, (ppid, _) in table.items():
            if ppid == parent and pid not in found:
                found.add(pid)
                pending.append(pid)
    return found


def free_ports(count):
    """Free ports of the loopback, each held until all are chosen, so no two are the same."""
    probes = []
    try:
        for _ in range(count):
            probe = socket.socket(socket.AF_INET, socket.SOCK_STREAM)
            probes.append(probe)
            probe.bind(("127.0.0.1", 0))
        return [probe.getsockname()[1] for probe in probes]
    finally:
        for probe in probes:
            probe.close()


def json_array(text):
    """The JSON array a CLI wrote, which other lines may precede or follow; None when there is none."""
    decoder = json.JSONDecoder()
    for start in re.finditer(r"^\s*\[", text, re.MULTILINE):
        try:
            parsed, _ = decoder.raw_decode(text, start.end() - 1)
        except ValueError:
            continue
        if isinstance(parsed, list):
            return parsed
    return None


def nuget_cache():
    """NuGet's global packages folder."""
    return Path(os.environ.get("NUGET_PACKAGES") or Path.home() / ".nuget" / "packages")


def values_files():
    """The values files the AppHost wrote into the app's obj folder."""
    return sorted(VALUES_FOLDER.rglob("*.proj")) if VALUES_FOLDER.is_dir() else []


def package_id(package, version):
    """The id of a .nupkg file of the given version, as NuGet writes it in lower case."""
    return package.name[:-len(f".{version}.nupkg")].lower()


def attribute(value):
    """A value escaped for an XML attribute between double quotes."""
    return escape(value, {'"': "&quot;"})


def read_from(path, offset):
    """A file's text from a byte offset."""
    with path.open("rb") as file:
        file.seek(offset)
        return file.read().decode("utf-8", errors="replace")


def preview(command):
    """The start of a command line, for a message."""
    return " ".join(str(part) for part in command[:4]) + (" ..." if len(command) > 4 else "")


def tail(text, lines):
    return "\n".join((text or "").splitlines()[-lines:])


def read_values_file(path):
    """The name and value pairs of a values file the AppHost wrote, its MSBuild escapes undone."""
    items = ElementTree.parse(path).getroot().iter(VALUES_ITEM)
    return {item.get("Include"): urllib.parse.unquote(item.get("Value") or "") for item in items}


def relay_folder():
    """Where the AppHost writes its relay files, as the add-in reads them: ServiceRelayFile.Folder, .NET's local application data."""
    if sys.platform == "darwin":
        base = Path.home() / "Library" / "Application Support"
    else:
        base = Path(os.environ.get("XDG_DATA_HOME") or Path.home() / ".local" / "share")
    return base / "Uno Platform" / "Aspire" / "services"


def relay_path(relay_id):
    """The relay file of a relay id: ServiceRelayFile.PathOf."""
    return relay_folder() / f"{relay_id}.v1.json"


@functools.lru_cache(maxsize=1)
def host_addresses():
    """The names and addresses of this machine a relayed app must never get: the loopback ones, and its own address."""
    found = list(HOST_ADDRESSES)
    try:
        # A UDP socket's connect sends nothing: it only picks the interface, whose address is the machine's own.
        with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as probe:
            probe.connect(("192.0.2.1", 9))
            address = probe.getsockname()[0]
        if address not in ("0.0.0.0", "127.0.0.1"):
            found.append(address)
    except OSError:
        pass
    return tuple(found)


def leaks_an_address(value):
    """Whether a value names this machine, or holds an address that is neither a placeholder nor an expected external host."""
    lowered = value.lower()
    if any(address in lowered for address in host_addresses()):
        return True
    for url in re.findall(r"[a-z][a-z0-9+.-]*://[^\s,;'\"]+", lowered):
        host = urllib.parse.urlsplit(url).hostname or ""
        if not (host.endswith(PLACEHOLDER_SUFFIX) or host in EXTERNAL_HOSTS):
            return True
    return False


class LogTail:
    """The lines a growing log file gets after an offset, each read once; `alive` raises when the file stopped growing for good."""

    def __init__(self, path, offset, alive=None):
        self.path, self.offset, self.alive, self.rest = path, offset, alive, b""

    def lines(self):
        if self.alive is not None:
            self.alive()
        if not self.path.is_file():
            return []
        with self.path.open("rb") as file:
            file.seek(self.offset)
            data = file.read()
        self.offset += len(data)
        *complete, self.rest = (self.rest + data).split(b"\n")
        return [line.decode("utf-8", errors="replace").rstrip("\r") for line in complete]


def logcat_entries(lines):
    """The lines of `adb logcat -v threadtime` that parse: time, seconds since the start of its year, process id, message."""
    entries = []
    for line in lines:
        found = LOGCAT_LINE.match(line)
        if not found:
            continue
        month_day, hours, minutes, seconds, pid, message = found.groups()
        month, day = (int(part) for part in month_day.split("-"))
        # A leap year, so 02-29 parses; a run that crosses a new year is not compared across it.
        days = (datetime.date(2000, month, day) - datetime.date(2000, 1, 1)).days
        entries.append({
            "time": f"{month_day} {hours}:{minutes}:{seconds}",
            "seconds": days * 86400 + int(hours) * 3600 + int(minutes) * 60 + float(seconds),
            "pid": int(pid), "message": message, "line": line})
    return entries


# What the app logs of a heartbeat that failed (Probe.RunForeverAsync), with the seconds in the invariant culture.
BEAT_FAILURE = re.compile(r"E2E-HB\|FAIL\|n=(\d+)\|(\d+(?:\.\d+)?)s\|([^|]+)\|(.*)")
BEAT_FAILURE_MARKER = "E2E-HB|FAIL|"
# What the app logs of a first call that failed (T00), every tenth attempt.
FIRST_CALL_RETRY = "E2E|T00|RETRY|"
UNPARSED = "unparsed"


def beat_failure(message):
    """A failed heartbeat of the app's log: None when the line is not one, UNPARSED when it is one the script cannot read."""
    if BEAT_FAILURE_MARKER not in message:
        return None
    found = BEAT_FAILURE.search(message)
    if not found:
        return UNPARSED
    return {"n": int(found[1]), "seconds": float(found[2]), "type": found[3], "message": found[4].strip()}


def failure_kinds(failures):
    kinds = {}
    for failure in failures:
        kinds[failure["type"]] = kinds.get(failure["type"], 0) + 1
    return kinds or "none"


class LossBeats:
    """
    A dev server loss round, from the app's log as it grows: the failed beats, where the replacement dev server listens
    (the script's line in that log), and the first beat answered again. Times are seconds since the start of the year, on
    the emulator's clock.
    """

    def __init__(self, marker):
        self.marker = marker
        self.failures, self.unparsed = [], []
        self.listening = None
        self.read_after_listening = False
        self.recovered = None

    def read(self, lines, listening=False):
        for entry in logcat_entries(lines):
            beat = beat_failure(entry["message"])
            if self.marker in entry["message"]:
                self.listening = entry
            elif beat == UNPARSED:
                self.unparsed.append(entry["line"])
            elif beat is not None:
                beat.update(pid=entry["pid"], loggedAt=entry["time"], loggedSeconds=entry["seconds"],
                            startedSeconds=round(entry["seconds"] - beat["seconds"], 3),
                            readAfterListening=self.read_after_listening)
                self.failures.append(beat)
            elif self.recovered is None and "E2E-HB|RECOVERED|" in entry["message"]:
                self.recovered = entry
        self.read_after_listening = self.read_after_listening or listening
        return True

    def after(self, failure):
        """
        Whether a beat failed once the replacement listened: by the emulator's clock, or, without the script's line, by the
        order it was read in. By when it failed, not when it started: a beat waits up to 5 s for a connection, so the first
        one through the replacement may have started before it listened.
        """
        if self.listening is not None:
            return failure["loggedSeconds"] >= self.listening["seconds"]
        return failure["readAfterListening"]

    def recovery_seconds(self):
        if self.recovered is None or self.listening is None:
            return None
        return round(self.recovered["seconds"] - self.listening["seconds"], 1)

    def kinds(self):
        return f"failed beats: {failure_kinds(self.failures)}, unparsed: {len(self.unparsed)}, answered again: {self.recovered is not None}"


class LeaseCalls:
    """The calls of one process of the app that failed, from its log, in the windows of the lease check."""

    def __init__(self, pid):
        self.pid = pid
        self.refused = {"stopped": [], "restarted": []}
        self.others, self.lines = [], []

    def read(self, lines, window):
        for entry in logcat_entries(lines):
            message = entry["message"]
            if entry["pid"] != self.pid or (beat_failure(message) is None and FIRST_CALL_RETRY not in message):
                continue
            self.lines.append(entry["line"])
            (self.refused[window] if LEASE_REFUSED in message else self.others).append(message)
        return True

    def counts(self):
        return (f"refused with the AppHost stopped: {len(self.refused['stopped'])}, with its second start: "
                f"{len(self.refused['restarted'])}, failed otherwise: {len(self.others)}")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--packages", required=True, help="the folder of the packed Uno.Extensions packages (.nupkg) to test")
    parser.add_argument("--pack", metavar="VERSION", help="pack this checkout as VERSION into the --packages folder first")
    parser.add_argument("--head", choices=sorted(HEADS), default="desktop", help="the head of the app to test (default: desktop)")
    parser.add_argument("--output", default=str(REPO / "artifacts" / "aspire-e2e"), help="where the logs go (default: artifacts/aspire-e2e)")
    parser.add_argument("--timeout", type=int, default=1800, help="the time limit of the whole run, in seconds (default: 1800)")
    parser.add_argument("--report-timeout", type=int, default=REPORT_TIMEOUT, help=f"how long the head has to report, in seconds (default: {REPORT_TIMEOUT})")
    parser.add_argument("--trust-dev-certificate", action="store_true", help="trust the ASP.NET Core development certificate when it is not: for CI agents")
    parser.add_argument("--fail-check", metavar="ID", help="make the probe fail this check (T05, for example): proves that the run goes red")
    parser.add_argument("--android-emulator", metavar="SERIAL",
                        help="the running emulator the android head deploys to (emulator-5554, for example; default: "
                             "ASPIRE_E2E_ANDROID_EMULATOR, or the only one running)")
    parser.add_argument("--nightly", action="store_true",
                        help="also run the slow checks of a relayed head: the 100 s wait (T45), the battery of the restarted "
                             "app, dev server loss and the lease")
    arguments = parser.parse_args()

    run = Run(arguments)

    def interrupted(number, _frame):
        raise Interrupted(number)

    signal.signal(signal.SIGTERM, interrupted)
    signal.signal(signal.SIGINT, interrupted)

    # Should the checks of the deadline be bypassed by a call that does not return: the last resort.
    def last_resort():
        problem = f"the run did not end {WATCHDOG_MARGIN} s after its time limit of {arguments.timeout} s: ended by its watchdog"
        log(problem)
        issue("error", problem)
        run.clean_up(wait=60)
        run.summary(problem)
        os._exit(124)

    watchdog = threading.Timer(arguments.timeout + WATCHDOG_MARGIN, last_resort)
    watchdog.daemon = True
    watchdog.start()

    problem, code = None, 0
    try:
        run.run()
    except Interrupted as interruption:
        problem, code = str(interruption), 128 + interruption.number
        # First, and with no second signal in the way: a cancelled job may not give the clean-up all the time it needs.
        signal.signal(signal.SIGTERM, signal.SIG_IGN)
        signal.signal(signal.SIGINT, signal.SIG_IGN)
        run.write_summary(problem)
    except TimeLimit as limit:
        problem, code = str(limit), 124
    except Failure as failure:
        problem, code = str(failure), 1 if run.apphost is not None else 2
    except Exception:  # noqa: BLE001 - reported as a failed run, after the clean-up
        problem, code = f"the script itself failed:\n{traceback.format_exc().rstrip()}", 1
    finally:
        # A second signal must not end the clean-up half-way.
        signal.signal(signal.SIGTERM, signal.SIG_IGN)
        signal.signal(signal.SIGINT, signal.SIG_IGN)
        run.clean_up()

    if problem:
        issue("error", problem)
    failed = run.summary(problem)
    watchdog.cancel()
    sys.exit(code if code else (1 if failed else 0))


if __name__ == "__main__":
    main()
