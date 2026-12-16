# Sourced by the scripts that run an Android emulator on a Linux CI agent: android-emulator-runtime-tests.sh and
# aspire-e2e-android.sh. Provisions an SDK of its own with the emulator and a system image, creates an AVD, boots the
# emulator and stops it. Each choice below comes from a build of the runtime-test lanes, named where it matters.
#
# The caller sets, before calling any function:
#   EMULATOR_SDK        the SDK root that gets the cmdline-tools, the emulator and the system image
#   EMULATOR_AVD_HOME   where the AVD is created and looked for
#   EMULATOR_ADB        the adb the emulator is reached with
#   EMULATOR_LOG        the emulator's own log
#   EMULATOR_PORT       its console port (default 5554): its serial is emulator-<port>
#   EMULATOR_BOOT_TIMEOUT     seconds (default 600)
#   EMULATOR_INSTALL_TIMEOUT  seconds sdkmanager has to install the packages (default: no limit but the job's; on a clean
#                             agent it downloads the system image, which in build 227603 took most of an hour)
#   EMULATOR_DOWNLOAD_MAX_TIME, EMULATOR_DOWNLOAD_RETRIES  curl's limit per attempt (default 300 s) and its retries (default
#                             3) for the cmdline-tools
#   EMULATOR_OWN_SESSION      1 to start the emulator in a session of its own, so stopping it ends qemu, its child, too
#
# No trap is installed here: the caller's EXIT trap calls emulator_stop, with whatever else it stops. A failure to provision
# or boot exits with 3, with an error the pipeline shows.

EMULATOR_PORT="${EMULATOR_PORT:-5554}"
EMULATOR_BOOT_TIMEOUT="${EMULATOR_BOOT_TIMEOUT:-600}"
EMULATOR_INSTALL_TIMEOUT="${EMULATOR_INSTALL_TIMEOUT:-}"
EMULATOR_DOWNLOAD_MAX_TIME="${EMULATOR_DOWNLOAD_MAX_TIME:-300}"
EMULATOR_DOWNLOAD_RETRIES="${EMULATOR_DOWNLOAD_RETRIES:-3}"
EMULATOR_SERIAL="emulator-${EMULATOR_PORT}"
EMULATOR_PID=""
# adb commands that only ask something: an emulator that stopped answering must not stall the script.
EMULATOR_PROBE_TIMEOUT=10
EMULATOR_FAILED=3

emulator_fail() {
  echo "ERROR: $1" >&2
  if [[ -n "${TF_BUILD:-}" ]]; then
    echo "##vso[task.logissue type=error]Android emulator: $1"
  fi
  exit "${EMULATOR_FAILED}"
}

# The emulator's own tools, on the emulator SDK and AVD folder only: avdmanager and the emulator each fall back through
# their own list of AVD folders, and in build 228835 they disagreed ("Unknown AVD name"). Both honour ANDROID_AVD_HOME.
emulator_in_sdk() {
  ANDROID_HOME="${EMULATOR_SDK}" ANDROID_SDK_ROOT="${EMULATOR_SDK}" ANDROID_AVD_HOME="${EMULATOR_AVD_HOME}" "$@"
}

# Installs the cmdline-tools if needed, then the SDK packages given as arguments.
emulator_provision() {
  local sdkmanager="${EMULATOR_SDK}/cmdline-tools/latest/bin/sdkmanager"
  if [[ ! -x "${sdkmanager}" ]]; then
    echo "Provisioning Android cmdline-tools under ${EMULATOR_SDK}..."
    mkdir -p "${EMULATOR_SDK}/cmdline-tools"
    local zip_name="commandlinetools-linux-11076708_latest.zip"
    local tmp_dir
    tmp_dir="$(mktemp -d)"
    curl -fsSL --retry "${EMULATOR_DOWNLOAD_RETRIES}" --retry-delay 10 --max-time "${EMULATOR_DOWNLOAD_MAX_TIME}" "https://dl.google.com/android/repository/${zip_name}" -o "${tmp_dir}/${zip_name}" \
      || emulator_fail "the Android cmdline-tools could not be downloaded"
    unzip -q "${tmp_dir}/${zip_name}" -d "${EMULATOR_SDK}/cmdline-tools" || emulator_fail "the Android cmdline-tools could not be unpacked"
    rm -rf "${tmp_dir}"
    # The zip extracts to cmdline-tools/cmdline-tools/...; sdkmanager expects cmdline-tools/latest/.
    mv "${EMULATOR_SDK}/cmdline-tools/cmdline-tools" "${EMULATOR_SDK}/cmdline-tools/latest"
  fi

  yes | emulator_in_sdk "${sdkmanager}" --sdk_root="${EMULATOR_SDK}" --licenses >/dev/null 2>&1 || true

  # Not silenced: on a clean agent this step dominates the job's wall clock. When the job hit its timeout in build 227603
  # the log showed nothing between "Provisioning" and "Emulator starting", which made a slow download look like a hang.
  # Joined with spaces whatever the caller's IFS (the callers set IFS to a newline and a tab).
  local IFS=' '
  echo "Installing Android SDK packages: $* (this is the slow step on a clean agent)..."
  date -u +"  start: %H:%M:%SZ"
  local status=0 limit=()
  if [[ -n "${EMULATOR_INSTALL_TIMEOUT}" ]]; then
    limit=(timeout "${EMULATOR_INSTALL_TIMEOUT}")
  fi
  emulator_in_sdk ${limit[@]+"${limit[@]}"} "${sdkmanager}" --sdk_root="${EMULATOR_SDK}" --install "$@" || status=$?
  date -u +"  done:  %H:%M:%SZ"
  if [[ -n "${EMULATOR_INSTALL_TIMEOUT}" && "${status}" == 124 ]]; then
    emulator_fail "sdkmanager did not install the emulator's packages within ${EMULATOR_INSTALL_TIMEOUT}s"
  elif [[ "${status}" != 0 ]]; then
    emulator_fail "sdkmanager could not install the emulator's packages (exit ${status})"
  fi
}

# Creates the AVD $1 from the system image $2 for the device profile $3, and checks that the emulator sees it.
emulator_create_avd() {
  local name="$1" image="$2" device="$3"
  mkdir -p "${EMULATOR_AVD_HOME}"
  # Output is not discarded: avdmanager reports "success" on stdout but also reports several real problems there while
  # still exiting 0, which is how the location mismatch of build 228835 stayed invisible for two builds.
  echo "no" | emulator_in_sdk "${EMULATOR_SDK}/cmdline-tools/latest/bin/avdmanager" create avd -n "${name}" -k "${image}" --device "${device}" --force \
    || emulator_fail "avdmanager could not create ${name}"

  if ! emulator_in_sdk "${EMULATOR_SDK}/emulator/emulator" -list-avds | grep -qx "${name}"; then
    echo "ANDROID_AVD_HOME=${EMULATOR_AVD_HOME}" >&2
    echo "emulator -list-avds:" >&2
    emulator_in_sdk "${EMULATOR_SDK}/emulator/emulator" -list-avds >&2 || true
    find "${EMULATOR_AVD_HOME}" "${HOME}/.android/avd" -maxdepth 1 2>/dev/null >&2 || true
    emulator_fail "${name} was created but the emulator cannot see it"
  fi
  echo "AVD ${name} ready in ${EMULATOR_AVD_HOME}."
}

# Starts the AVD $1 in the background, headless; further arguments are passed to the emulator. EMULATOR_PID is the
# emulator's own process: the subshell execs it (or setsid, which execs it in turn), so stopping it by its id, or its
# session's process group by the same id, reaches the emulator and not a shell above it. setsid execs without forking
# because a background process of a script is no process group leader (a script runs without job control).
emulator_start() {
  local name="$1"
  shift
  local session=()
  if [[ "${EMULATOR_OWN_SESSION:-0}" == 1 ]]; then
    session=(setsid)
  fi
  (
    export ANDROID_HOME="${EMULATOR_SDK}" ANDROID_SDK_ROOT="${EMULATOR_SDK}" ANDROID_AVD_HOME="${EMULATOR_AVD_HOME}"
    exec ${session[@]+"${session[@]}"} "${EMULATOR_SDK}/emulator/emulator" -avd "${name}" \
      -no-window -no-audio -no-boot-anim \
      -no-snapshot -wipe-data \
      -no-metrics \
      -gpu swiftshader_indirect \
      -accel on \
      -port "${EMULATOR_PORT}" \
      "$@"
  ) >"${EMULATOR_LOG}" 2>&1 </dev/null &
  EMULATOR_PID=$!
  echo "Emulator starting (pid=${EMULATOR_PID}, log=${EMULATOR_LOG})"
}

emulator_boot_failed() {
  echo "----- ${EMULATOR_LOG} (last 200 lines) -----" >&2
  tail -n 200 "${EMULATOR_LOG}" >&2 || true
  echo "----- end emulator log -----" >&2
  emulator_fail "$1"
}

# Waits for the emulator to finish booting. `adb wait-for-device` blocks forever when the emulator never registers: in
# build 228812 that turned a dead emulator into the full job timeout, and a cancelled job skips even the artifact step,
# so the emulator's log, the only place the reason appears, was never published. This wait is bounded, notices the
# emulator dying, says which of the two happened, and prints that log inline.
emulator_wait_for_boot() {
  echo "Waiting for the emulator to boot (timeout=${EMULATOR_BOOT_TIMEOUT}s)..."
  SECONDS=0
  while true; do
    if ! kill -0 "${EMULATOR_PID}" 2>/dev/null; then
      emulator_boot_failed "the emulator process exited after ${SECONDS}s without booting"
    fi
    if [[ ${SECONDS} -ge ${EMULATOR_BOOT_TIMEOUT} ]]; then
      emulator_boot_failed "the emulator did not boot within ${EMULATOR_BOOT_TIMEOUT}s"
    fi
    if [[ "$(timeout "${EMULATOR_PROBE_TIMEOUT}" "${EMULATOR_ADB}" -s "${EMULATOR_SERIAL}" shell getprop sys.boot_completed 2>/dev/null | tr -d '\r')" == "1" ]]; then
      break
    fi
    sleep 2
  done
  echo "Emulator booted in ${SECONDS}s."

  # Stop animations racing the tests.
  local setting
  for setting in window_animation_scale transition_animation_scale animator_duration_scale; do
    timeout "${EMULATOR_PROBE_TIMEOUT}" "${EMULATOR_ADB}" -s "${EMULATOR_SERIAL}" shell settings put global "${setting}" 0 || true
  done
}

# Stops the emulator started by emulator_start, if any. Bounded: in build 239767 the emulator acknowledged `emu kill` but
# never exited, and an unbounded `wait` held a green 2-minute run for 98 minutes.
emulator_stop() {
  if [[ -z "${EMULATOR_PID}" ]]; then
    return 0
  fi
  timeout 30 "${EMULATOR_ADB}" -s "${EMULATOR_SERIAL}" emu kill 2>/dev/null || true
  local _
  for _ in $(seq 1 30); do
    kill -0 "${EMULATOR_PID}" 2>/dev/null || break
    sleep 1
  done
  if kill -0 "${EMULATOR_PID}" 2>/dev/null; then
    echo "Emulator still running 30s after 'emu kill'; killing it."
    kill -9 "${EMULATOR_PID}" 2>/dev/null || true
  fi
  # In a session of its own, the emulator leads its process group: qemu, a child of the launcher, goes with it.
  if [[ "${EMULATOR_OWN_SESSION:-0}" == 1 ]]; then
    kill -9 -- "-${EMULATOR_PID}" 2>/dev/null || true
  fi
  wait "${EMULATOR_PID}" 2>/dev/null || true
  EMULATOR_PID=""
}
