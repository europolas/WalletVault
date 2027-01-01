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
# Older hosted avdmanager releases can write target=android-0 for 37.x,
# disabling direct memory and crashing SurfaceFlinger before installation.
tools="$ANDROID_HOME/cmdline-tools/latest"
if ! grep -Fxq 'Pkg.Revision=23.0' "$tools/source.properties"; then
  "$tools/bin/sdkmanager" "cmdline-tools;23.0"
  tools="$ANDROID_HOME/cmdline-tools/23.0"
fi
avdmanager="$tools/bin/avdmanager"
test -x "$avdmanager"
# Run the same signed APK and test companion on Android 11, 14, 15, 16 and 17.
# Each subshell owns its device and shuts it down before the next test.
test_android_api() (
  local api="$1" port="$2"
  local target="android-${3:-$api}"
  local image="system-images;$target;google_apis;x86_64"
  echo "Testing WalletVault on Android API $api"
  "$tools/bin/sdkmanager" "emulator" "platform-tools" "$image"
  export ANDROID_AVD_HOME="$RUNNER_TEMP/wv-avd-$api"
  mkdir -m 700 "$ANDROID_AVD_HOME"
  local features=() memory=3072
  if (( api == 37 )); then
    memory=4096
    features=(-feature GLDirectMem)
  fi
  echo no | "$avdmanager" create avd --name test_protection -k "$image" -d pixel_4
  grep -Fx "target=$target" "$ANDROID_AVD_HOME/test_protection.ini"
  # Keep a single AVD and SDK image at a time. Smaller hosted runners
  # cannot reserve three large userdata partitions alongside their OS images.
  df -h "$RUNNER_TEMP"
  # SDK tools on hosted images can default to a tiny /data partition.
  # Size this disposable AVD before the first boot, when userdata is created.
  local config="$ANDROID_AVD_HOME/test_protection.avd/config.ini"
  test -s "$config"
  sed -i '/^disk[.]dataPartition[.]size[[:space:]]*=/d' "$config"
  echo 'disk.dataPartition.size=8192M' >>"$config"
  # Exercise the soft keyboard on a touch-only phone even when the host has a keyboard.
  sed -i '/^hw[.]keyboard[[:space:]]*=/d' "$config"
  echo 'hw.keyboard=no' >>"$config"
  if (( api >= 34 && api <= 36 )); then
    # Limit SwiftShader work on two-core runners while keeping the Pixel 4
    # layout close to 393 x 829 dp on the smaller framebuffer.
    sed -i -E '/^hw[.]lcd[.](height|width|density)[[:space:]]*=/d' "$config"
    printf '%s\n' hw.lcd.width=720 hw.lcd.height=1520 hw.lcd.density=294 >>"$config"
  fi
  emulator -avd test_protection -port "$port" -accel on -cores 2 -memory "$memory" \
    -no-window -no-snapshot -no-boot-anim -no-audio -no-metrics -gpu swiftshader "${features[@]}" \
    -camera-back none -camera-front none >"$RUNNER_TEMP/wv-avd-$api.log" 2>&1 &
  pid=$!
  device() { timeout 90 adb -s "emulator-$port" "$@"; }
  cleanup() {
    local result=$?
    if (( result != 0 )); then
      tail -40 "$RUNNER_TEMP/wv-avd-$api.log" || true
      df -h "$RUNNER_TEMP" || true
      if timeout 10 adb -s "emulator-$port" get-state 2>/dev/null | grep -qx device; then
        device shell dumpsys window | grep -E 'mCurrentFocus=|mFocusedApp=' || true
        device logcat -b crash -d -t 60 || true
        device shell cat /proc/meminfo | head -8 || true
      fi
    fi
    if kill -0 "$pid" 2>/dev/null; then
      timeout 15 adb -s "emulator-$port" emu kill || kill "$pid" || true
    fi
  }
  trap cleanup EXIT
  # Allow slow cold starts but fail promptly if the emulator exits.
  for attempt in {1..36}; do
    kill -0 "$pid" || { echo "::error::API $api emulator exited during startup"; exit 1; }
    if timeout 5 adb -s "emulator-$port" wait-for-device; then break; fi
    if (( attempt == 36 )); then
      echo "::error::Timed out waiting for Android API $api to connect to adb"
      exit 1
    fi
  done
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
  fi
  install_apk "$apk/debug/app-debug.apk"
  install_apk "$apk/androidTest/debug/app-debug-androidTest.apk"
  reboot_guest() {
    local attempt boot_count next_boot ui previous_ui="" ready=0
    boot_count=$(device shell settings get global boot_count | tr -d '\r')
    [[ "$boot_count" =~ ^[0-9]+$ ]]
    device reboot
    for attempt in {1..100}; do
      if ! timeout 5 adb -s "emulator-$port" wait-for-device; then continue; fi
      next_boot=$(device shell settings get global boot_count | tr -d '\r' || true)
      ui=$(device shell pidof com.android.systemui | tr -d '\r' || true)
      if [[ "$next_boot" =~ ^[0-9]+$ && "$next_boot" -gt "$boot_count" && "$ui" =~ ^[0-9]+$ && "$ui" == "$previous_ui" ]] &&
         device shell getprop sys.boot_completed | tr -d '\r' | grep -qx 1 &&
         device shell cmd activity get-started-user-state 0 | tr -d '\r' | grep -qx RUNNING_UNLOCKED; then
        ready=$((ready + 1))
        if (( ready == 6 )); then break; fi
      else
        ready=0
      fi
      previous_ui=$ui
      sleep 3
    done
    (( ready == 6 )) || { echo "::error::API $api System UI did not settle after boot"; exit 1; }
  }
  prepare_input() {
    device shell input keyevent KEYCODE_WAKEUP
    device shell wm dismiss-keyguard
    device shell settings put secure show_ime_with_hard_keyboard 1
    # The user can unlock before the default input method is registered on first boot.
    local attempt ime
    for attempt in {1..30}; do
      ime=$(device shell settings get secure default_input_method | tr -d '\r')
      if [[ "$ime" == */* ]] && device shell ime list -s | tr -d '\r' | grep -Fxq "$ime"; then
        break
      fi
      if (( attempt == 30 )); then
        echo "::error::No enabled default keyboard on API $api"
        exit 1
      fi
      sleep 2
    done
  }
  # On a cold, CPU-constrained emulator the System UI process can stay
  # alive while its ANR dialog blocks input. Only recover that specific
  # OS failure, on this disposable AVD, before any instrumentation runs.
  local focus startup stage attempt stable required foreground=0
  for startup in 1 2 3; do
    if (( startup > 1 || (api >= 34 && api <= 36) )); then reboot_guest; fi
    prepare_input
    # Confirm the launcher settles before opening the app. A slow start
    # or an app failure must not trigger the System UI recovery path.
    device shell input keyevent KEYCODE_HOME
    for stage in home wallet; do
      if [[ "$stage" == wallet ]]; then
        device shell am start -n lt.walletvault.phone/.MainActivity
      fi
      stable=0
      required=5
      if [[ "$stage" == home && "$api" == 34 ]]; then required=12; fi
      for attempt in {1..45}; do
        focus=$(device shell dumpsys window | grep 'mCurrentFocus=' || true)
        if [[ "$focus" == *"Application Not Responding: com.android.systemui}"* ]]; then
          echo "::warning::System UI blocked $stage on API $api (boot $startup). No tests have run."
          continue 3
        fi
        if [[ "$focus" == *"Application Not Responding:"* || "$focus" == *"Application Error:"* ]]; then
          echo "::error::Unexpected dialog on API $api ($focus)"
          exit 1
        fi
        if [[ ( "$stage" == home && "$focus" == *"launcher"* ) ||
              ( "$stage" == wallet && "$focus" == *"lt.walletvault.phone/"* ) ]]; then
          stable=$((stable + 1))
          if (( stable == required )); then break; fi
        else
          stable=0
        fi
        sleep 2
      done
      (( stable == required )) || { echo "::error::No stable $stage on API $api ($focus)"; exit 1; }
    done
    foreground=1
    break
  done
  (( foreground == 1 )) || {
    echo "::error::System UI repeatedly blocked API $api"
    exit 1
  }
  # The actual WalletVault test is always invoked exactly once.
  device shell am instrument -w -r lt.walletvault.phone.test/lt.walletvault.phone.AddressProtectionInstrumentation | tee "$RUNNER_TEMP/address-result-$api"
  grep -qF 'PASS Address Protection' "$RUNNER_TEMP/address-result-$api"
  grep -qF 'INSTRUMENTATION_CODE: -1' "$RUNNER_TEMP/address-result-$api"
  # Release the previous system image and userdata before the next download.
  # Wait for the process to release its locks before using the SDK tools.
  device emu kill
  timeout 45 tail --pid="$pid" -f /dev/null
  wait "$pid" || true
  trap - EXIT
  "$avdmanager" delete avd -n test_protection
  "$tools/bin/sdkmanager" --uninstall "$image"
  df -h "$RUNNER_TEMP"
)
test_android_api 30 5572
test_android_api 34 5576
test_android_api 35 5574
test_android_api 36 5578
test_android_api 37 5580 37.0
