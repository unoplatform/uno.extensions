#!/bin/bash
# Runs the Aspire end-to-end test (build/test-scripts/aspire-e2e.py) with the Android emulator head on a Linux CI agent:
# provisions an emulator, boots it, runs the test against it, and stops it. See build/ci/stage-aspire-e2e-android.yml.
#
# The emulator part follows android-emulator-runtime-tests.sh, whose comments give the build numbers behind each choice.
# One difference: the app is built during the test, by the sample and by the AppHost, so ANDROID_HOME stays the agent's
# SDK, which has the platforms and build tools the build needs. The emulator and its system image go into an SDK of their
# own, which only the emulator's own commands see.
#
# Arguments are passed to aspire-e2e.py, after the ones this script sets: --nightly, for example.
set -euo pipefail
IFS=$'\n\t'

: "${BUILD_SOURCESDIRECTORY:?BUILD_SOURCESDIRECTORY is required}"
: "${ASPIRE_E2E_PACKAGES:?ASPIRE_E2E_PACKAGES is required: the folder of the packed Uno.Extensions packages}"
: "${ANDROID_HOME:?ANDROID_HOME is required: the agent SDK the app builds with}"

AVD_NAME="${AVD_NAME:-uno-extensions-aspire-avd}"
AVD_IMAGE="${AVD_IMAGE:-system-images;android-34;default;x86_64}"
AVD_DEVICE="${AVD_DEVICE:-pixel_6}"
EMULATOR_PORT="${EMULATOR_PORT:-5554}"
EMULATOR_BOOT_TIMEOUT="${EMULATOR_BOOT_TIMEOUT:-600}"
OUTPUT="${ASPIRE_E2E_OUTPUT:-${BUILD_SOURCESDIRECTORY}/artifacts/aspire-e2e-android}"

build_root="${BUILD_SOURCESDIRECTORY}/build"
emulator_sdk="${build_root}/android-emulator-sdk"
avd_home="${build_root}/android-emulator-avd"
emulator_log="${OUTPUT}/emulator.log"
serial="emulator-${EMULATOR_PORT}"
mkdir -p "${OUTPUT}" "${avd_home}" "${emulator_sdk}/cmdline-tools"

# The agent's adb: the one the Android build and `dotnet run` use. Two adb versions would restart each other's server.
adb="${ANDROID_HOME}/platform-tools/adb"
if [[ ! -x "${adb}" ]]; then
  echo "ERROR: no adb at ${adb}." >&2
  exit 1
fi
export PATH="${ANDROID_HOME}/platform-tools:${PATH}"

if [[ ! -x "${emulator_sdk}/cmdline-tools/latest/bin/sdkmanager" ]]; then
  echo "Provisioning Android cmdline-tools under ${emulator_sdk}..."
  cmdline_tools_zip="commandlinetools-linux-11076708_latest.zip"
  tmp_zip="$(mktemp -d)/${cmdline_tools_zip}"
  curl -fsSL "https://dl.google.com/android/repository/${cmdline_tools_zip}" -o "${tmp_zip}"
  unzip -q "${tmp_zip}" -d "${emulator_sdk}/cmdline-tools"
  rm -f "${tmp_zip}"
  mv "${emulator_sdk}/cmdline-tools/cmdline-tools" "${emulator_sdk}/cmdline-tools/latest"
fi

# The emulator's own commands, on the emulator SDK and AVD folder only.
in_emulator_sdk() {
  ANDROID_HOME="${emulator_sdk}" ANDROID_SDK_ROOT="${emulator_sdk}" ANDROID_AVD_HOME="${avd_home}" "$@"
}

sdkmanager="${emulator_sdk}/cmdline-tools/latest/bin/sdkmanager"
yes | in_emulator_sdk "${sdkmanager}" --sdk_root="${emulator_sdk}" --licenses >/dev/null 2>&1 || true
echo "Installing the emulator and ${AVD_IMAGE}..."
date -u +"  start: %H:%M:%SZ"
in_emulator_sdk "${sdkmanager}" --sdk_root="${emulator_sdk}" --install "${AVD_IMAGE}" "emulator" "platform-tools"
date -u +"  done:  %H:%M:%SZ"
echo "no" | in_emulator_sdk "${emulator_sdk}/cmdline-tools/latest/bin/avdmanager" create avd -n "${AVD_NAME}" -k "${AVD_IMAGE}" --device "${AVD_DEVICE}" --force

"${adb}" start-server

EMULATOR_PID=""
cleanup() {
  if [[ -n "${EMULATOR_PID}" ]]; then
    "${adb}" -s "${serial}" emu kill 2>/dev/null || true
    for _ in $(seq 1 30); do
      kill -0 "${EMULATOR_PID}" 2>/dev/null || break
      sleep 1
    done
    # Its own process group (setsid below): qemu, a child of the launcher, goes with it.
    kill -9 -- "-${EMULATOR_PID}" 2>/dev/null || true
    wait "${EMULATOR_PID}" 2>/dev/null || true
  fi
}
trap cleanup EXIT

ANDROID_HOME="${emulator_sdk}" ANDROID_SDK_ROOT="${emulator_sdk}" ANDROID_AVD_HOME="${avd_home}" \
  setsid "${emulator_sdk}/emulator/emulator" -avd "${AVD_NAME}" \
  -no-window -no-audio -no-boot-anim \
  -no-snapshot -wipe-data \
  -no-metrics \
  -gpu swiftshader_indirect \
  -accel on \
  -port "${EMULATOR_PORT}" \
  >"${emulator_log}" 2>&1 \
  < /dev/null &
EMULATOR_PID=$!
echo "Emulator starting (pid=${EMULATOR_PID}, log=${emulator_log})"

echo "Waiting for the emulator to boot (timeout=${EMULATOR_BOOT_TIMEOUT}s)..."
SECONDS=0
while [[ "$("${adb}" -s "${serial}" shell getprop sys.boot_completed 2>/dev/null | tr -d '\r')" != "1" ]]; do
  if ! kill -0 "${EMULATOR_PID}" 2>/dev/null || [[ ${SECONDS} -ge ${EMULATOR_BOOT_TIMEOUT} ]]; then
    echo "ERROR: the emulator did not boot within ${SECONDS}s." >&2
    tail -n 200 "${emulator_log}" >&2 || true
    exit 1
  fi
  sleep 2
done
echo "Emulator booted in ${SECONDS}s."

# In the background, not exec'd: the EXIT trap must still stop the emulator. A signal the agent sends this script (it runs
# under exec) is passed on to the test, which then stops the AppHost and writes its summary before this script ends.
python3 "${BUILD_SOURCESDIRECTORY}/build/test-scripts/aspire-e2e.py" \
  --packages "${ASPIRE_E2E_PACKAGES}" \
  --head android \
  --android-emulator "${serial}" \
  --output "${OUTPUT}" \
  --trust-dev-certificate \
  "$@" &
TEST_PID=$!
signalled=0
trap 'signalled=1; kill -TERM "${TEST_PID}" 2>/dev/null || true' TERM
trap 'signalled=1; kill -INT "${TEST_PID}" 2>/dev/null || true' INT

# A trapped signal ends `wait` early: wait again until the test itself has ended, and take its exit code.
while true; do
  signalled=0
  status=0
  wait "${TEST_PID}" || status=$?
  [[ "${signalled}" == 1 ]] || break
done
exit "${status}"
