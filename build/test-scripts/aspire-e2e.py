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
import hashlib
import json
import os
import re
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

# The Android app's ApplicationId, in AspireE2E.App.csproj.
ANDROID_PACKAGE = "uno.extensions.aspiree2e"
# What every placeholder host ends with, and the host names a relayed app must never get.
PLACEHOLDER_SUFFIX = ".uno-relay.invalid"
HOST_ADDRESSES = ("localhost", "127.0.0.1", "[::1]", "10.0.2.2")
# The messages of the app and of the dev server add-in, in Uno.Extensions.Aspire.
NAMES_THE_DEV_SERVER = "dev server"
LEASE_REFUSED = "lease is missing or expired"
# What adb's server runs as: it outlives whoever started it and serves every device of the machine, so it is never the run's.
ADB_SERVER_MARKER = "fork-server"

# What the script expects of each head. Another head is four changes: an entry here; a case in the AppHost's
# Program.cs; its target framework in the app's project file, added when AspireE2EHeads (written by this script into
# PackedPackages.props) names the head, so an agent without its workload still builds the others; and its platform
# files under the app's Platforms folder, with its name in the probe's Probe.Head.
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
        # Runs on no emulator: needs no adb, and on Linux a display.
        "emulator": False,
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
        "emulator": True,
        # `dotnet run` deploys and stays attached; stopping it leaves the app running on the emulator.
        "stop_closes_app": False,
        # The first start builds and deploys the app.
        "start_timeout": 900,
    },
}

# The files a run writes into its output folder, next to the `resources` folder of the AppHost's logs.
OUTPUT_FILES = (
    "pack.log", "build.log", "build.binlog", "dev-certs.log", "devserver-cli.log", "aspire-cli.log", "apphost.log",
    "state.json", "report.txt", "traces.json", "logs.json", "summary.txt",
    # The emulator head's, and --nightly's: the AppHost's second start logs into `resources-2`.
    "logcat.log", "report-restarted.json", "loss.json", "lease.txt", "apphost-2.log", "devserver-1.log", "devserver-2.log",
    "devserver-3.log")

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
        self.resource_logs = self.output / "resources"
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
        self.relay_id = None
        self.dev_server_port = None
        self.dev_servers = []
        self.dev_server_host = None
        self.restarted_process = None
        self.environment = dict(os.environ)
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
        shutil.rmtree(self.resource_logs, ignore_errors=True)
        shutil.rmtree(self.output / "resources-2", ignore_errors=True)
        for name in OUTPUT_FILES:
            (self.output / name).unlink(missing_ok=True)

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
        if not self.head["emulator"] and sys.platform == "linux" and not (self.environment.get("DISPLAY") or self.environment.get("WAYLAND_DISPLAY")):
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

    def find_emulator(self):
        """The running emulator the Android head deploys to. Never a phone: only `emulator-<port>` serials are listed."""
        if not self.head["emulator"]:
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

    def adb(self, *command, timeout=CLI_TIMEOUT, check=True):
        return self.execute([self.adb_path, "-s", self.emulator, *command], timeout=timeout, check=check)

    def start_apphost(self, run=1):
        step("AppHost" if run == 1 else f"AppHost, start {run}")
        # A later start keeps the ports of the first: the app knows the dev server's, and the checks the API's.
        if not self.ports:
            variables = (("dashboard", "ASPIRE_E2E_DASHBOARD_PORT"), ("otlp", "ASPIRE_E2E_OTLP_PORT"), ("resource", "ASPIRE_E2E_RESOURCE_PORT"),
                         ("http", "ASPIRE_E2E_API_HTTP_PORT"), ("https", "ASPIRE_E2E_API_HTTPS_PORT"))
            free = iter(free_ports(sum(1 for _, variable in variables if not os.environ.get(variable))))
            for name, variable in variables:
                self.ports[name] = int(os.environ[variable]) if os.environ.get(variable) else next(free)
        log(f"Ports: {self.ports}")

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
            # A later start logs beside the first, which the checks of the first still read.
            "E2E_LOG_DIR": str(self.resource_logs if run == 1 else self.output / f"resources-{run}"),
        })
        if self.arguments.fail_check:
            environment["E2E_FAIL_CHECK"] = self.arguments.fail_check
        if self.emulator:
            environment["E2E_ANDROID_EMULATOR"] = self.emulator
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
            raise Failure(f"the AppHost exited with {self.apphost.returncode}: see apphost.log")

    def dependencies_must_run(self):
        """The AppHost, the API and the dev server: when one of them is gone, the head will not report."""
        self.apphost_must_run()
        for resource in (API_RESOURCE, DEV_SERVER_RESOURCE):
            state = self.last_state(resource)
            if state.split(" ")[0] in ENDED_STATES:
                raise Failure(f"the resource {resource} ended ({state}): see resources/{resource}.log")

    def app_failure(self):
        """The first line of the head's log where the app says it cannot go on, with the lines after it; None if there is none."""
        lines = self.head_log().splitlines()
        for index, line in enumerate(lines):
            if any(marker in line for marker in APP_FAILURE_MARKERS):
                return "\n".join(lines[index:index + 1 + FAILURE_LINES])
        return None

    def head_must_run(self):
        self.dependencies_must_run()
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
        # The slow checks run with --nightly only.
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
        return f"{report.get('passed')} passed, 0 failed, not applicable: {not_applicable or 'none'}, in {report.get('seconds')} s"

    def app_received(self, report):
        """What the AppHost gave the app, read from the app's own environment."""
        variables = {name.lower(): value for name, value in (report.get("variables") or {}).items()}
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
                "services__api__https__0": f"https://api-https-0{PLACEHOLDER_SUFFIX}",
                "services__api__http__0": f"http://api-http-0{PLACEHOLDER_SUFFIX}",
                "e2e_alias": f"https://api-https-0{PLACEHOLDER_SUFFIX}/e2e/echo/alias?x=1",
            })
        problems = [f"{name} is '{variables.get(name)}', expected '{value}'" for name, value in expected.items() if variables.get(name) != value]
        if self.head["relayed"]:
            if "e2e_loopback" in variables:
                problems.append("E2E_LOOPBACK, a loopback address of no referenced service, reached the app")
            leaks = [f"{name}={value}" for name, value in variables.items() if any(host in value.lower() for host in HOST_ADDRESSES)]
            if leaks:
                problems.append(f"an address of the host reached the app: {leaks}")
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
        values = read_values_file(VALUES_FOLDER / self.head["values_file"])
        leaks = [name for name, value in values.items() if any(host in value.lower() for host in HOST_ADDRESSES)]
        if leaks:
            raise Failure(f"values with an address of the host are written into the app: {leaks}")
        relay = values.get("UNO_ASPIRE_HTTP_RELAY", "")
        if not re.fullmatch(r"[0-9a-f]{32}", relay):
            raise Failure(f"UNO_ASPIRE_HTTP_RELAY is not a bare GUID in {self.head['values_file']}")
        self.relay_id = relay
        placeholders = sorted(name for name, value in values.items() if PLACEHOLDER_SUFFIX in value)
        return f"{self.head['values_file']} written: {len(values)} values, placeholders in {placeholders}, no address of the host"

    def relay_file(self):
        """The AppHost's side of the relay: the placeholders the head may call and the addresses they stand for."""
        if self.relay_id is None:
            raise Failure("no relay id: see the check of what is written into the app")
        path = relay_folder() / f"{self.relay_id}.v1.json"
        if not path.is_file():
            raise Failure(f"no relay file for the head's relay id in {relay_folder()}")
        if sys.platform != "win32" and path.stat().st_mode & 0o077:
            raise Failure(f"the relay file is readable by others: mode {oct(path.stat().st_mode & 0o777)}")
        parsed = json.loads(path.read_text())
        services = next((value for name, value in parsed.items() if name.lower() == "services"), None) or {}
        expected = {
            f"https://api-https-0{PLACEHOLDER_SUFFIX}": f"https://localhost:{self.ports['https']}",
            f"http://api-http-0{PLACEHOLDER_SUFFIX}": f"http://localhost:{self.ports['http']}",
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
            self.wait_for("the head's log", lambda: not missing(), HEAD_LOG_TIMEOUT, interval=1)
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
            traces, linked, logs = self.wait_for("the app's telemetry on the dashboard", exported, TELEMETRY_TIMEOUT, interval=5)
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
        if self.head["emulator"]:
            return str(process) in self.adb("shell", "pidof", ANDROID_PACKAGE, check=False).stdout.split()
        return process in process_table()

    def stopping_the_head_closes_the_app(self, process):
        process = self.app_process_of(process, "the report")
        first = self.heartbeat()
        self.wait_for("a heartbeat of the app", lambda: (self.heartbeat() or 0) > (first or 0), 30, interval=1)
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
        self.aspire("resource", self.head["resource"], "start", timeout=self.start_timeout())
        process = self.wait_for(
            "a call of the restarted app", lambda: self.app_process() if self.app_process() not in (None, previous) else None,
            RESTART_TIMEOUT, watch=self.head_must_run)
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
        With --nightly, on a relayed head: the dev server dies, and the app's calls fail with the message that names it;
        a dev server started on the same port relays them again. Several rounds: a manual run saw a timeout instead, at
        times. Each round's failed beats are read from the app's own log, up to the first beat it got an answer to again.
        No wait here may watch the dependencies (head_must_run, dependencies_must_run): the AppHost's dev server is gone on
        purpose.
        """
        found = re.findall(r"process (\d+), port (\d+)\.", self.resource_log(DEV_SERVER_RESOURCE))
        if not found:
            raise Failure(f"the dev server's process and port are not in resources/{DEV_SERVER_RESOURCE}.log")
        process, self.dev_server_port = (int(value) for value in found[-1])
        command = process_table().get(process, (0, ""))[1]
        # Only the dev server this AppHost started, never one of another solution or session.
        if f"--ppid {self.apphost.pid} " not in command + " ":
            raise Failure(f"process {process} is not the dev server of this AppHost: {command[:160]}")

        rounds = []
        for number in range(1, LOSS_ROUNDS + 1):
            last = self.heartbeat() or 0
            self.wait_for("a heartbeat of the app", lambda: (self.heartbeat() or 0) > last, 30, interval=1)
            before = self.heartbeat()
            logcat_offset = self.logcat_size()
            log(f"Loss, round {number}: ending the dev server (process {process}) after heartbeat {before}")
            os.kill(process, signal.SIGKILL)
            # Three beats, from the app's own log: the API cannot see them while the app cannot reach it.
            self.wait_for("three failed beats of the app", lambda: len(failed_beats(self.logcat_text(logcat_offset))) >= 3, 90, interval=2)
            restarted = time.monotonic()
            process = self.start_dev_server(self.dev_server_port)
            # The round ends when the app got an answer again, which its log says: the API may see a beat whose answer
            # the app then loses (see specs/027-aspire-support/progress.md, the first beat after recovery).
            text = self.wait_for(
                "a heartbeat through the new dev server, answered", lambda: recovered(self.logcat_text(logcat_offset)),
                LOSS_RECOVERY_TIMEOUT, interval=2)
            recovery = time.monotonic() - restarted
            beats = failed_beats(text)
            rounds.append({"round": number, "recoverySeconds": round(recovery, 1), "failures": beats})
            log(f"Loss, round {number}: relayed again {recovery:.0f} s after a dev server was back; {len(beats)} failed beats")
        (self.output / "loss.json").write_text(json.dumps(rounds, indent=2))

        problems, summaries = [], []
        for loss in rounds:
            kinds = {}
            for failure in loss["failures"]:
                kinds[failure.get("type")] = kinds.get(failure.get("type"), 0) + 1
                documented = failure.get("type") == "HttpRequestException" and NAMES_THE_DEV_SERVER in failure.get("message", "")
                # The documented wait for a connection: 5 s, under the resilience handler's 10 s attempt.
                if not documented or failure.get("seconds", 0) >= 9:
                    problems.append(f"round {loss['round']}, beat {failure.get('n')}: {failure.get('type')} after {failure.get('seconds')} s: {failure.get('message')}")
            if not loss["failures"]:
                problems.append(f"round {loss['round']}: the app reported no failed beat")
            summaries.append(f"round {loss['round']}: {kinds}, relayed again after {loss['recoverySeconds']} s")
        if problems:
            raise Failure("; ".join(problems[:6]) + f" ({len(problems)} in all; see loss.json)")
        return f"every failed beat an HttpRequestException naming the dev server, in under 9 s: {'; '.join(summaries)}"

    def lease(self):
        """
        With --nightly, on a relayed head, after the AppHost stopped: the app's calls are refused for want of a lease, by a
        dev server on the port the app knows, and stay refused once the AppHost starts again, since its relay id is gone.
        """
        if self.relay_id is None or self.dev_server_port is None:
            raise Failure("needs the relay id and the dev server's port of the first AppHost")
        if not any(server.poll() is None for server in self.dev_servers):
            self.start_dev_server(self.dev_server_port)
        if not self.adb("shell", "pidof", ANDROID_PACKAGE, check=False).stdout.split():
            # The app as the stopped run built it: launched by hand, it carries the stopped run's relay id.
            activity = self.adb("shell", "cmd", "package", "resolve-activity", "--brief", ANDROID_PACKAGE).stdout.strip().splitlines()[-1]
            self.adb("shell", "am", "start", "-n", activity)
            log(f"The app was not running after the AppHost stopped: launched {activity}")

        def refused(offset):
            beats = failed_beats(self.logcat_text(offset))
            return beats if len([beat for beat in beats if LEASE_REFUSED in beat["message"]]) >= 3 else None

        stopped = self.logcat_size()
        beats = self.wait_for("three beats refused for want of a lease, the AppHost stopped", lambda: refused(stopped), 60, interval=2)
        others = [beat for beat in beats if LEASE_REFUSED not in beat["message"]]

        self.start_apphost(run=2)
        # The AppHost only: the resource states the dependency watch reads are the first start's.
        self.wait_for("the API of the second start", self.try_state, API_TIMEOUT, watch=self.apphost_must_run)
        restarted = self.logcat_size()
        beats_after = self.wait_for("three beats refused for want of a lease, the AppHost started again", lambda: refused(restarted), 60, interval=2)
        state = self.state()
        reached = {name: count for name, count in state.get("hitCounts", {}).items() if name.startswith(f"{self.head['report']}|")}
        (self.output / "lease.txt").write_text(self.logcat_text(stopped))
        if reached or state.get("heartbeats"):
            raise Failure(f"a call of the app reached the API of the second start: {reached}")
        if others:
            raise Failure(f"beats failed otherwise with the AppHost stopped: {others[:3]}")
        stop = self.stopping_the_apphost_stops_everything()
        return (f"{len(beats)} beats refused with the AppHost stopped, {len(beats_after)} once it started again, "
                f"no call of the app at its API; second start: {stop}")

    def start_dev_server(self, port):
        """A dev server on the port the app knows, as a developer restarts one: its host, with the sample's solution."""
        if self.dev_server_host is None:
            target_framework = self.head["values_file"].split(".v1.")[0]
            properties = self.execute(["dotnet", "msbuild", APP_PROJECT, "-nologo", "-t:GetRemoteControlHostPath", f"-p:TargetFramework={target_framework}"]).stdout
            found = re.search(r"<RemoteControlHostPath>(.+?)</RemoteControlHostPath>", properties)
            if not found or not Path(found.group(1)).is_file():
                raise Failure(f"the dev server host was not found: {tail(properties, 3)}")
            self.dev_server_host = Path(found.group(1))
        server = subprocess.Popen(
            # --ppid: it ends with this script, and outlives the AppHost for the lease check.
            ["dotnet", str(self.dev_server_host), "--httpPort", str(port), "--ppid", str(os.getpid()), "--solution", str(SOLUTION)],
            cwd=str(self.dev_server_host.parent), env=self.environment,
            stdout=(self.output / f"devserver-{len(self.dev_servers) + 1}.log").open("w"), stderr=subprocess.STDOUT)
        self.dev_servers.append(server)

        def listens():
            if server.poll() is not None:
                raise Failure(f"the dev server exited with {server.returncode}: see devserver-{len(self.dev_servers)}.log")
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

    def logcat_text(self, offset=0):
        return read_from(self.output / "logcat.log", offset)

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
        if self.relay_id is not None:
            # Only this run's file: the folder is shared with every other AppHost of the machine's user.
            if (relay_folder() / f"{self.relay_id}.v1.json").exists():
                raise Failure("the relay file of the head is left after the AppHost stopped")
            return "no .proj file in obj/uno-aspire, and the head's relay file is removed"
        return "no .proj file in obj/uno-aspire"

    # ----- the run -------------------------------------------------------------------------

    def run(self):
        self.prepare_output()
        self.check_tools()
        self.locate_packages()
        self.build()
        self.check_certificate()
        self.warm_dev_server_cli()
        self.find_emulator()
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
        nightly = self.arguments.nightly and self.head["relayed"]
        process = report.get("processId")
        if self.check("stopping the head closes the app" if self.head["stop_closes_app"] else "stopping the head",
                      lambda: self.stopping_the_head_closes_the_app(process)):
            if self.check("the head starts again", lambda: self.the_head_starts_again(process, reset=nightly)) and nightly:
                self.check("the battery of the restarted app", self.battery_of_the_restarted_app)
        if nightly:
            # While the AppHost runs: it keeps the relay file, which the replacement dev server reads.
            self.check("dev server loss", self.dev_server_loss)
        self.check("stopping the AppHost stops everything", self.stopping_the_apphost_stops_everything)
        self.check("nothing is left in the app", self.nothing_left_in_the_app)
        if nightly:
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
        if self.apphost.poll() is None:
            log(f"Stopping the AppHost (process {self.apphost.pid})")
            self.apphost.terminate()
            try:
                self.apphost.wait(timeout=20)
            except subprocess.TimeoutExpired:
                self.apphost.kill()
                self.apphost.wait(timeout=10)

    def stop_dev_servers(self):
        """The dev servers this script started, by their process: each is the host itself, with no child of its own."""
        for server in self.dev_servers:
            if server.poll() is None:
                log(f"Stopping the dev server this run started (process {server.pid})")
                server.terminate()
                try:
                    server.wait(timeout=20)
                except subprocess.TimeoutExpired:
                    server.kill()
                    server.wait(timeout=10)

    def close_emulator_app(self):
        """
        The emulator is not the run's: only the app is closed, and it stays installed. Not through self.adb, whose time
        limit has passed when the run ends on it. Then the emulator's log reader, this script's own adb client.
        """
        if self.emulator is not None:
            subprocess.run([self.adb_path, "-s", self.emulator, "shell", "am", "force-stop", ANDROID_PACKAGE],
                           stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=30, check=False)
        if self.logcat is not None and self.logcat.poll() is None:
            self.logcat.terminate()
            self.logcat.wait(timeout=10)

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

    def summary(self, problem):
        """Prints and writes the results; returns whether the run failed."""
        step("Summary")
        lines = [f"{'PASS' if passed else 'FAIL'}  {name}{': ' + detail if detail else ''}" for name, passed, detail in self.results]
        if problem:
            lines.append(f"FAIL  {problem}")
        failed = bool(problem) or any(not passed for _, passed, _ in self.results)
        lines.append(f"{'FAILED' if failed else 'PASSED'} in {int(time.monotonic() - self.started)} s; head {self.arguments.head}, Uno.Extensions {self.version or '(not found)'}")
        log("\n".join(lines))
        try:
            (self.output / "summary.txt").write_text("\n".join(lines) + "\n")
        except OSError as error:
            log(f"summary.txt was not written: {error}")
        if failed:
            for name in ("apphost.log", f"resources/{self.head['resource']}.log", f"resources/{DEV_SERVER_RESOURCE}.log",
                         f"resources/{API_RESOURCE}.log"):
                path = self.output / name
                if path.is_file():
                    log(f"\n--- last lines of {name}")
                    log(tail(path.read_text(errors="replace"), 40))
        log(f"\nLogs: {self.output}")
        return failed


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
    items = ElementTree.parse(path).getroot().iter("_UnoAspireEnvironment")
    return {item.get("Include"): urllib.parse.unquote(item.get("Value") or "") for item in items}


def relay_folder():
    """Where the AppHost writes its relay files: .NET's local application data folder, as the add-in reads it."""
    if sys.platform == "win32":
        base = Path(os.environ["LOCALAPPDATA"])
    elif sys.platform == "darwin":
        base = Path.home() / "Library" / "Application Support"
    else:
        base = Path(os.environ.get("XDG_DATA_HOME") or Path.home() / ".local" / "share")
    return base / "Uno Platform" / "Aspire" / "services"


def recovered(text):
    """The app's log up to its first heartbeat answered after failed ones, or None while there is none."""
    found = re.search(r"E2E-HB\|RECOVERED\|n=\d+", text)
    return text[:found.start()] if found else None


def failed_beats(text):
    """The heartbeats the app logged as failed: number, seconds, exception type and message."""
    return [
        {"n": int(match[0]), "seconds": float(match[1]), "type": match[2], "message": match[3].strip()}
        for match in re.findall(r"E2E-HB\|FAIL\|n=(\d+)\|([\d.]+)s\|([^|]+)\|(.*)", text)]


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
