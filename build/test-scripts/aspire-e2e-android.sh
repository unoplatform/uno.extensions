#!/bin/bash
# Runs the Aspire end-to-end test (build/test-scripts/aspire-e2e.py) with the Android emulator head on a Linux CI agent:
# provisions an emulator, boots it, runs the test against it, and stops it. See build/ci/stage-aspire-e2e-android.yml.
# Not run on CI yet: its emulator part is android-emulator.sh, which the runtime-test lanes run; the rest was tried on
# macOS with stand-ins for the emulator's tools and the test.
#
# The app is built during the test, by the sample and by the AppHost, so ANDROID_HOME stays the agent's SDK, which has
# the platforms and build tools the build needs. The emulator and its system image go into an SDK of their own, which
# only the emulator's own commands see.
#
# Arguments are passed to aspire-e2e.py, after the ones this script sets: --nightly, for example. Exit code: the test's
# (see aspire-e2e.py), or 3 when the emulator could not be provisioned or booted.
set -euo pipefail
IFS=$'\n\t'

: "${BUILD_SOURCESDIRECTORY:?BUILD_SOURCESDIRECTORY is required}"
: "${ASPIRE_E2E_PACKAGES:?ASPIRE_E2E_PACKAGES is required: the folder of the packed Uno.Extensions packages}"
: "${ANDROID_HOME:?ANDROID_HOME is required: the agent SDK the app builds with}"

AVD_NAME="${AVD_NAME:-uno-extensions-aspire-avd}"
AVD_IMAGE="${AVD_IMAGE:-system-images;android-34;default;x86_64}"
AVD_DEVICE="${AVD_DEVICE:-pixel_6}"
# The emulator's size, set rather than left to the device profile and the agent: the battery's timings (T31, T46) are
# read against it. ubuntu-24.04 agents have 4 cores and 16 GB.
EMULATOR_CORES="${EMULATOR_CORES:-2}"
EMULATOR_MEMORY_MB="${EMULATOR_MEMORY_MB:-2048}"
OUTPUT="${ASPIRE_E2E_OUTPUT:-${BUILD_SOURCESDIRECTORY}/artifacts/aspire-e2e-android}"

build_root="${BUILD_SOURCESDIRECTORY}/build"
mkdir -p "${OUTPUT}"

# The agent's adb: the one the Android build and `dotnet run` use. Two adb versions would restart each other's server.
adb="${ANDROID_HOME}/platform-tools/adb"
export PATH="${ANDROID_HOME}/platform-tools:${PATH}"

EMULATOR_SDK="${build_root}/android-emulator-sdk"
EMULATOR_AVD_HOME="${build_root}/android-emulator-avd"
EMULATOR_ADB="${adb}"
EMULATOR_LOG="${OUTPUT}/emulator.log"
EMULATOR_PORT="${EMULATOR_PORT:-5554}"
EMULATOR_OWN_SESSION=1
# Limits that fit the job's budget: see the arithmetic in build/ci/stage-aspire-e2e-android.yml. The helper's own
# defaults (no limit on sdkmanager) are the runtime-test lanes'.
EMULATOR_INSTALL_TIMEOUT="${EMULATOR_INSTALL_TIMEOUT:-1200}"
EMULATOR_DOWNLOAD_MAX_TIME="${EMULATOR_DOWNLOAD_MAX_TIME:-180}"
EMULATOR_DOWNLOAD_RETRIES="${EMULATOR_DOWNLOAD_RETRIES:-2}"
source "${BUILD_SOURCESDIRECTORY}/build/test-scripts/android-emulator.sh"

if [[ ! -x "${adb}" ]]; then
  emulator_fail "no adb at ${adb}: the agent's Android SDK (ANDROID_HOME) has no platform-tools"
fi

# Set once the test ran: a failed boot prints the emulator's log itself.
status=""
cleanup() {
  # A test that failed is read first from the job's log: the emulator's own lines go with it.
  if [[ -n "${status}" && "${status}" != 0 && -f "${EMULATOR_LOG}" ]]; then
    echo "----- ${EMULATOR_LOG} (last 200 lines) -----" >&2
    tail -n 200 "${EMULATOR_LOG}" >&2 || true
    echo "----- end emulator log -----" >&2
  fi
  emulator_stop
}
trap cleanup EXIT

# The emulator takes a folder as its SDK only when it holds platform-tools (without, it ends with "Broken AVD system
# path"), and it runs the adb it finds there; the emulator package does not bring platform-tools. The agent's are linked
# in rather than installed, so the one adb on the agent, the one PATH and EMULATOR_ADB name, is also the emulator's.
mkdir -p "${EMULATOR_SDK}"
ln -sfn "${ANDROID_HOME}/platform-tools" "${EMULATOR_SDK}/platform-tools"
emulator_provision "${AVD_IMAGE}" "emulator"
emulator_create_avd "${AVD_NAME}" "${AVD_IMAGE}" "${AVD_DEVICE}"

"${adb}" start-server
emulator_start "${AVD_NAME}" -cores "${EMULATOR_CORES}" -memory "${EMULATOR_MEMORY_MB}"
emulator_wait_for_boot

# The boot's own log, before the test clears it to read the app's: a slow or failing boot is read here.
timeout 60 "${adb}" -s "${EMULATOR_SERIAL}" logcat -d >"${OUTPUT}/logcat-boot.log" 2>&1 || true

# In the background, not exec'd: the EXIT trap must still stop the emulator. A signal the agent sends this script (it runs
# under exec) is passed on to the test, which then stops the AppHost and writes its summary before this script ends.
python3 "${BUILD_SOURCESDIRECTORY}/build/test-scripts/aspire-e2e.py" \
  --packages "${ASPIRE_E2E_PACKAGES}" \
  --head android \
  --android-emulator "${EMULATOR_SERIAL}" \
  --output "${OUTPUT}" \
  --trust-dev-certificate \
  "$@" &
TEST_PID=$!
signalled=0
trap 'signalled=1; kill -TERM "${TEST_PID}" 2>/dev/null || true' TERM
trap 'signalled=1; kill -INT "${TEST_PID}" 2>/dev/null || true' INT

# A trapped signal ends `wait` early, with 128 plus its number, while the test still runs: wait again until the test
# itself has ended, and exit with its own code, not the signal's.
result=""
while [[ -z "${result}" ]]; do
  signalled=0
  code=0
  wait "${TEST_PID}" || code=$?
  if [[ "${signalled}" == 1 ]] && kill -0 "${TEST_PID}" 2>/dev/null; then
    continue
  fi
  if [[ "${signalled}" == 1 ]]; then
    # The test ended about when the signal came: its own code, if `wait` has not given it yet.
    again=0
    wait "${TEST_PID}" 2>/dev/null || again=$?
    if [[ "${again}" != 127 ]]; then
      code="${again}"
    fi
  fi
  result="${code}"
done
status="${result}"
exit "${status}"
