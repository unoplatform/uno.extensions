#!/bin/bash
# Run Uno.Extensions runtime tests on an Android emulator.
#
# Ported from Studio Live's build/test-scripts/android-emulator-runtime-tests.sh, which in turn
# mirrors uno core's android-run-skia-runtime-tests.sh. Mechanism:
#   * `adb shell am start -e <key> <value>` passes intent extras. MainActivity.OnCreate bridges the
#     UITEST_RUNTIME_* keys into Environment.SetEnvironmentVariable before base.OnCreate, so the
#     managed code sees them as process env vars (Android has no way to set them directly).
#   * The result file lives in the app's external-storage scratch dir; we poll with `adb shell test
#     -e`, then `adb pull` it.
#   * We deliberately do NOT set UNO_RUNTIME_TESTS_RUN_TESTS. That would wake the Uno engine's
#     embedded-runner ModuleInitializer, which hooks Console.CancelKeyPress - fine here but broken
#     on iOS, and keeping both mobile heads on one mechanism is worth more than the shortcut.
set -euo pipefail
IFS=$'\n\t'

: "${BUILD_SOURCESDIRECTORY:?BUILD_SOURCESDIRECTORY is required}"
: "${RuntimeTestsArtifactPath:?RuntimeTestsArtifactPath is required}"

AVD_NAME="${AVD_NAME:-uno-extensions-rt-avd}"
AVD_IMAGE="${AVD_IMAGE:-system-images;android-34;default;x86_64}"
AVD_DEVICE="${AVD_DEVICE:-pixel_6}"
EMULATOR_BOOT_TIMEOUT="${EMULATOR_BOOT_TIMEOUT:-600}"
RUN_TIMEOUT_SECONDS="${RUN_TIMEOUT_SECONDS:-1800}"
# Hot-reload tests need a DevServer next to the emulator; only the hot-reload lane (DEV_SERVER_PORT
# set, see stage-runtime-tests-mobile-hotreload.yml) provides one.
TEST_FILTER="${TEST_FILTER:-!_HotReload}"
# PACKAGE_NAME is intentionally not defaulted - it is read from the APK below, so the script
# survives an ApplicationId change in the csproj. Override only to launch a sibling package.

build_root="${BUILD_SOURCESDIRECTORY}/build"
results_dir="${build_root}/android-runtime-tests"
logs_dir="${results_dir}/logs"
emulator_log="${logs_dir}/emulator.log"
logcat_log="${logs_dir}/logcat.log"
timestamp="$(date +%Y%m%d%H%M%S)"
results_path="${results_dir}/android-runtime-tests-results.xml"

mkdir -p "${results_dir}" "${logs_dir}"

# The signed APK specifically: `dotnet publish` emits both, and `adb install` rejects the
# unsigned one with INSTALL_PARSE_FAILED_NO_CERTIFICATES (build 228844). A single find with
# `-name '*-Signed.apk' -o -name '*.apk'` does not express a preference - it returns whichever
# the directory walk reaches first - so the two candidates are searched in order.
apk_path="$(find "${RuntimeTestsArtifactPath}" -maxdepth 6 -type f -name '*-Signed.apk' -print | head -n 1 || true)"
if [[ -z "${apk_path}" ]]; then
  echo "ERROR: no signed APK (*-Signed.apk) found under ${RuntimeTestsArtifactPath}" >&2
  echo "APKs present:" >&2
  find "${RuntimeTestsArtifactPath}" -maxdepth 6 -type f -name '*.apk' >&2 || true
  exit 1
fi
echo "Using APK: ${apk_path}"

# Provision a writable SDK under the build dir. The hosted ubuntu image ships an SDK with only
# versioned cmdline-tools/<ver>/bin, not cmdline-tools/latest/bin, so a generic PATH export finds
# nothing. Owning our own location keeps this self-contained. The emulator, its SDK and AVD are
# android-emulator.sh's, shared with the Aspire end-to-end lane.
export ANDROID_HOME="${build_root}/android-sdk"
export ANDROID_SDK_ROOT="${ANDROID_HOME}"
export ANDROID_AVD_HOME="${build_root}/android-avd"
export PATH="${ANDROID_HOME}/platform-tools:${ANDROID_HOME}/emulator:${ANDROID_HOME}/cmdline-tools/latest/bin:${PATH}"

EMULATOR_SDK="${ANDROID_HOME}"
EMULATOR_AVD_HOME="${ANDROID_AVD_HOME}"
EMULATOR_ADB="${ANDROID_HOME}/platform-tools/adb"
EMULATOR_LOG="${emulator_log}"
EMULATOR_PORT=5554
source "${BUILD_SOURCESDIRECTORY}/build/test-scripts/android-emulator.sh"

# build-tools: aapt, which reads the package name and launcher activity from the APK below.
emulator_provision "${AVD_IMAGE}" "platform-tools" "emulator" "build-tools;34.0.0"
emulator_create_avd "${AVD_NAME}" "${AVD_IMAGE}" "${AVD_DEVICE}"

# Read package name + launcher activity from the APK so the script stays in sync with whatever
# ApplicationId the csproj produced.
aapt_path="$(find "${ANDROID_HOME}/build-tools" -maxdepth 2 -type f -name aapt -print 2>/dev/null | sort | tail -n 1 || true)"
if [[ -z "${aapt_path}" ]]; then
  echo "ERROR: aapt not found under ${ANDROID_HOME}/build-tools" >&2
  exit 1
fi
badging="$("${aapt_path}" dump badging "${apk_path}" 2>/dev/null || true)"
if [[ -z "${PACKAGE_NAME:-}" ]]; then
  PACKAGE_NAME="$(printf '%s\n' "${badging}" | awk -F"'" '/^package: / {print $2; exit}')"
  if [[ -z "${PACKAGE_NAME}" ]]; then
    echo "ERROR: could not read package name from ${apk_path}" >&2
    exit 1
  fi
fi
launcher_activity="$(printf '%s\n' "${badging}" | awk -F"'" '/launchable-activity/ {print $2; exit}')"
if [[ -z "${launcher_activity}" ]]; then
  echo "ERROR: could not resolve launcher activity from ${apk_path}" >&2
  exit 1
fi
echo "Package name: ${PACKAGE_NAME}"
echo "Launcher activity: ${launcher_activity}"
device_result_base="/storage/emulated/0/Android/data/${PACKAGE_NAME}/files/uno-extensions-rt-${timestamp}"

adb start-server

LOGCAT_PID=""

cleanup() {
  if [[ -n "${LOGCAT_PID}" ]]; then
    kill "${LOGCAT_PID}" 2>/dev/null || true
    wait "${LOGCAT_PID}" 2>/dev/null || true
  fi
  if [[ -n "${EMULATOR_PID}" ]]; then
    emulator_stop
    # qemu is a child of the `emulator` launcher: kill it by name too.
    pkill -9 -f "qemu-system.*${AVD_NAME}" 2>/dev/null || true
  fi
}
trap cleanup EXIT

emulator_start "${AVD_NAME}"
emulator_wait_for_boot

adb logcat -c || true
adb logcat >"${logcat_log}" 2>&1 &
LOGCAT_PID=$!

adb install -r "${apk_path}"

# Hot-reload lane only (DEV_SERVER_PORT set): the app reaches the DevServer on its own 127.0.0.1,
# which adb reverse maps onto the host's. The extra makes [RunsInSecondaryApp] classes run in-process
# instead of being skipped.
secondary_app_extras=()
if [[ -n "${DEV_SERVER_PORT:-}" ]]; then
  source "${BUILD_SOURCESDIRECTORY}/build/test-scripts/dev-server.sh"
  start_dev_server "${logs_dir}/devserver.log"
  adb reverse "tcp:${DEV_SERVER_PORT}" "tcp:${DEV_SERVER_PORT}"
  secondary_app_extras=(-e UITEST_RUNTIME_IS_SECONDARY_APP true)
fi

# Needed on pre-scoped-storage API levels to write the result file; no-op on newer ones.
adb shell pm grant "${PACKAGE_NAME}" android.permission.WRITE_EXTERNAL_STORAGE 2>/dev/null || true
adb shell pm grant "${PACKAGE_NAME}" android.permission.READ_EXTERNAL_STORAGE 2>/dev/null || true

# Each ';'-separated entry of TEST_FILTERS runs in a fresh app process (TEST_FILTER is the
# single-run default), and the NUnit documents are merged. The hot-reload lane needs this: on
# desktop the engine gives every [RunsInSecondaryApp] class its own app, while ~100 deltas piled
# into one Mono process end in BadImageFormatException for every later test.
IFS=';' read -r -a test_filters <<<"${TEST_FILTERS:-${TEST_FILTER}}"

# Launches the app with filter $1 and pulls its NUnit document to $2.
run_tests() {
  local filter="$1" local_result="$2"
  local device_result_file="${device_result_base}-${run_index}.xml"
  adb shell am force-stop "${PACKAGE_NAME}" || true

  # Base64 so the filter survives `am start -e` quoting rules.
  local encoded_filter
  encoded_filter="$(printf '%s' "${filter}" | base64 -w 0)"

  echo "Starting ${PACKAGE_NAME} (result=${device_result_file}, filter='${filter}')..."
  # No `monkey -p` fallback: monkey launches the activity but cannot forward -e extras, so the
  # in-app autostart would never see the result-file variable and this would wait out the full
  # timeout for a file that never appears. Failing fast surfaces the real cause.
  am_start_output="$(
    adb shell am start \
      -a android.intent.action.MAIN \
      -c android.intent.category.LAUNCHER \
      -e UITEST_RUNTIME_AUTOSTART_RESULT_FILE "${device_result_file}" \
      -e UITEST_RUNTIME_TESTS_FILTER "${encoded_filter}" \
      ${secondary_app_extras[@]+"${secondary_app_extras[@]}"} \
      -n "${PACKAGE_NAME}/${launcher_activity}" \
      2>&1
  )" || {
    echo "ERROR: am start failed for ${PACKAGE_NAME}/${launcher_activity}." >&2
    printf '%s\n' "${am_start_output:-}" >&2
    adb shell cmd package resolve-activity --brief "${PACKAGE_NAME}" >&2 || true
    exit 1
  }
  printf '%s\n' "${am_start_output}"

  local app_died=0
  echo "Waiting up to ${RUN_TIMEOUT_SECONDS}s for ${device_result_file}..."
  SECONDS=0
  while [[ ${SECONDS} -lt ${RUN_TIMEOUT_SECONDS} ]]; do
    if adb shell "[ -f \"${device_result_file}\" ] && echo found || true" 2>/dev/null | tr -d '\r' | grep -q '^found$'; then
      break
    fi
    sleep 5
    if ! adb shell ps 2>/dev/null | grep -q "${PACKAGE_NAME}"; then
      echo "App process is gone; breaking out of the wait loop."
      app_died=1
      break
    fi
  done

  if ! adb shell "[ -f \"${device_result_file}\" ] && echo found || true" 2>/dev/null | tr -d '\r' | grep -q '^found$'; then
    # Say which of the two exits happened. Reporting the timeout unconditionally described a
    # crash 11s after launch as a 30-minute wait (build 228848), which sends the next reader
    # looking at the wrong thing.
    if [[ "${app_died}" == "1" ]]; then
      echo "ERROR: the app exited after ${SECONDS}s without writing ${device_result_file}." >&2
    else
      echo "ERROR: ${device_result_file} did not appear within ${RUN_TIMEOUT_SECONDS}s." >&2
    fi
    # The app's own lines first: a startup abort (missing assemblies, a managed exception) shows
    # up here and is otherwise buried in several thousand lines of system boot chatter.
    echo "--- logcat, app + fatal lines ---" >&2
    grep -E "${PACKAGE_NAME}|monodroid|AndroidRuntime|FATAL|DEBUG.*Abort message" "${logcat_log}" 2>/dev/null | tail -n 80 >&2 || true
    echo "--- emulator log (tail) ---" >&2
    tail -n 200 "${emulator_log}" >&2 || true
    echo "--- logcat (tail) ---" >&2
    tail -n 400 "${logcat_log}" >&2 || true
    exit 1
  fi

  adb pull "${device_result_file}" "${local_result}"
  echo "Pulled ${device_result_file} -> ${local_result}"
}

result_parts=()
run_index=0
for filter in "${test_filters[@]}"; do
  run_index=$((run_index + 1))
  result_parts+=("${results_dir}/part-${run_index}.xml")
  run_tests "${filter}" "${results_dir}/part-${run_index}.xml"
done
python3 "${BUILD_SOURCESDIRECTORY}/build/test-scripts/merge-nunit-results.py" "${results_path}" "${result_parts[@]}"

RUNTIME_TEST_RESULTS="${results_path}" python3 "${BUILD_SOURCESDIRECTORY}/build/test-scripts/validate-runtime-test-results.py"
