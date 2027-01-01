#!/usr/bin/env bash
# Synthetic data in a new disposable GitHub runner. Do not select any other device.
set -euo pipefail
: "${ANDROID_HOME:?}" "${RUNNER_TEMP:?}"
[[ "${GITHUB_ACTIONS:-}" == true && "${WV_EMULATOR_RUNNER:-}" == github-hosted ]]
export PATH="$ANDROID_HOME/platform-tools:$ANDROID_HOME/emulator:$ANDROID_HOME/cmdline-tools/latest/bin:$PATH"
test -c /dev/kvm
sudo chgrp "$(id -gn)" /dev/kvm
sudo chmod g+rw /dev/kvm
# Build the test companion first. The runner needs space for the compressed
# image, the expanded system partition and a fresh userdata image together.
apps/android/gradlew -p apps/android --no-daemon --max-workers=1 --no-build-cache \
  -Pkotlin.incremental=false :app:assembleDebugAndroidTest
apk=apps/android/app/build/outputs/apk
test -s "$apk/debug/app-debug.apk"
test -s "$apk/androidTest/debug/app-debug-androidTest.apk"
[[ "$PWD" == "$GITHUB_WORKSPACE" && "$RUNNER_OS" == Linux && "$RUNNER_NAME" != "" ]]
df -h "$RUNNER_TEMP"
cargo clean --target-dir "$GITHUB_WORKSPACE/target"
# No further native build on this disposable machine. Remove the job's NDK
# and preinstalled hosted-runner toolchains that this Android test never uses.
if [[ "$ANDROID_HOME" == /usr/local/lib/android/sdk ]]; then
  sudo rm -rf -- /usr/local/lib/android/sdk/ndk /usr/share/dotnet /usr/local/.ghcup
fi
df -h "$RUNNER_TEMP"
# Run the same signed APK and test companion on Android 14, 16 and 17.
# Each subshell owns its device and shuts it down before the next test.
test_android_api() (
  local api="$1" port="$2"
  local image="system-images;android-${3:-$api};google_apis;x86_64"
  echo "Testing WalletVault on Android API $api"
  "$ANDROID_HOME/cmdline-tools/latest/bin/sdkmanager" "emulator" "platform-tools" "$image"
  export ANDROID_AVD_HOME="$RUNNER_TEMP/wv-avd-$api"
  mkdir -m 700 "$ANDROID_AVD_HOME"
  local profile=() memory=3072 renderer=swiftshader
  if (( api == 37 )); then
    # Use a phone profile instead of the SDK's default 320x640 device.
    profile=(-d pixel_4)
    memory=4096
    renderer=swangle
  fi
  echo no | "$ANDROID_HOME/cmdline-tools/latest/bin/avdmanager" create avd --name test_protection -k "$image" "${profile[@]}"
  # SDK tools on hosted images can default to a tiny /data partition.
  # Size this disposable AVD before the first boot, when userdata is created.
  local config="$ANDROID_AVD_HOME/test_protection.avd/config.ini"
  test -s "$config"
  sed -i '/^disk[.]dataPartition[.]size[[:space:]]*=/d' "$config"
  echo 'disk.dataPartition.size=16384M' >>"$config"
  emulator -avd test_protection -port "$port" -accel on -cores 2 -memory "$memory" \
    -no-window -no-snapshot -no-boot-anim -no-audio -no-metrics -gpu "$renderer" \
    -camera-back none -camera-front none >"$RUNNER_TEMP/wv-avd-$api.log" 2>&1 &
  pid=$!
  device() { timeout 90 adb -s "emulator-$port" "$@"; }
  cleanup() {
    local result=$?
    if (( result != 0 )); then
      device logcat -b crash -d -t 60 || true
      device shell cat /proc/meminfo | head -8 || true
    fi
    if kill -0 "$pid" 2>/dev/null; then device emu kill || kill "$pid" || true; fi
  }
  trap cleanup EXIT
  trap 'tail -20 "$RUNNER_TEMP/wv-avd-$api.log"' ERR
  device wait-for-device
  for attempt in {1..100}; do
    if device shell getprop sys.boot_completed | tr -d '\r' | grep -qx 1; then break; fi
    sleep 3
  done
  [[ "$(device shell getprop sys.boot_completed | tr -d '\r')" == 1 ]]
  [[ "$(device shell getprop ro.build.version.sdk | tr -d '\r')" == "$api" ]]
  device shell input keyevent 82
  device shell getprop ro.build.version.sdk_full
  device shell getprop ro.product.cpu.abilist | tee "$RUNNER_TEMP/abi-$api"
  grep -qw arm64-v8a "$RUNNER_TEMP/abi-$api"
  # Android can report boot completion before the user volume is ready.
  local available
  for attempt in {1..30}; do
    available=$(device shell df -k /data | awk 'END {print $4}')
    if [[ "$available" =~ ^[0-9]+$ ]] && (( available >= 1048576 )); then break; fi
    sleep 2
  done
  device shell df -k /data
  [[ "$available" =~ ^[0-9]+$ ]] && (( available >= 1048576 )) || {
    echo "::error::Android API $api has less than 1 GiB available on /data"
    exit 1
  }
  # sys.boot_completed can precede user unlock and Package Manager readiness.
  for attempt in {1..60}; do
    if device shell cmd activity get-started-user-state 0 | tr -d '\r' | grep -qx RUNNING_UNLOCKED &&
       device shell pm path android | grep -q '^package:'; then
      break
    fi
    if (( attempt == 60 )); then
      echo "::error::User 0 or the package service is not ready on API $api"
      exit 1
    fi
    sleep 2
  done
  # Stage each APK before calling Package Manager. Avoid a broken stdin pipe
  # on new system images, and only retry transient device/storage errors.
  install_apk() {
    local attempt log="$RUNNER_TEMP/install-$api.log"
    for attempt in 1 2 3; do
      if device install --no-streaming -r -t "$1" 2>&1 | tee "$log" &&
         grep -q '^Success' "$log"; then
        return 0
      fi
      if (( attempt == 3 )) || ! grep -Eq 'Broken pipe|Requested internal only, but not enough space|Can.t find service: package|device offline' "$log"; then
        device shell df -k /data || true
        device logcat -d -t 100 -s PackageManager PackageInstaller StorageManagerService AndroidRuntime || true
        return 1
      fi
      sleep 10
    done
  }
  if (( api == 37 )); then
    # On API 37 the gesture bar can crash SurfaceFlinger in RegionSampling
    # (GoldfishMapper::readFromHost). Use standard three-button navigation
    # on this disposable AVD only. System UI and app checks remain enabled.
    local buttons=com.android.internal.systemui.navbar.threebutton
    for attempt in {1..12}; do
      if device shell cmd overlay enable-exclusive --user 0 --category "$buttons" &&
         device shell cmd overlay list --user 0 | tr -d '\r' | grep -Fx "[x] $buttons"; then
        break
      fi
      sleep 3
    done
    device shell cmd overlay list --user 0 | tr -d '\r' | grep navbar
    # First-boot services may restart even after the initial boot property.
    # Require a stable system_server before installing or starting tests.
    local previous="" current stable=0
    for attempt in {1..60}; do
      current=$(device shell pidof system_server | tr -d '\r' || true)
      if [[ "$current" =~ ^[0-9]+$ && "$current" == "$previous" ]] &&
         device shell cmd activity get-started-user-state 0 | tr -d '\r' | grep -qx RUNNING_UNLOCKED; then
        stable=$((stable + 1))
        if (( stable >= 6 )); then break; fi
      else
        stable=0
      fi
      previous=$current
      sleep 5
    done
    (( stable >= 6 )) || { echo "::error::Android 17 did not finish booting"; exit 1; }
    device shell cmd overlay list --user 0 | tr -d '\r' | grep -Fx "[x] $buttons"
  fi
  install_apk "$apk/debug/app-debug.apk"
  install_apk "$apk/androidTest/debug/app-debug-androidTest.apk"
  device shell am instrument -w -r lt.walletvault.phone.test/lt.walletvault.phone.AddressProtectionInstrumentation | tee "$RUNNER_TEMP/address-result-$api"
  grep -qF 'PASS Address Protection' "$RUNNER_TEMP/address-result-$api"
  grep -qF 'INSTRUMENTATION_CODE: -1' "$RUNNER_TEMP/address-result-$api"
)
test_android_api 34 5576
test_android_api 36 5578
test_android_api 37 5580 37.2
