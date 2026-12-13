#!/usr/bin/env bash
# Tests of scripts/install-phone.sh without a device: adb, dotnet, apksigner, aapt2 and keytool are stubs
# that log their calls and answer with the output set by each case.

set -uo pipefail

tests_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
script_under_test="$tests_dir/../install-phone.sh"

work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

passed=0
failed=0

OWNER_SHA="AA:11:22:33:44:55:66:77:88:99:AA:BB:CC:DD:EE:FF:00:11:22:33:44:55:66:77:88:99:AA:BB:CC:DD:EE:FF"
DOTNET_DEBUG_SHA="39:23:9C:6D:6E:0A:CC:F0:B2:A1:F7:C5:16:71:B7:C8:2C:01:14:35:0E:ED:02:57:06:F2:26:9D:C5:FA:45:4E"
DEBUG_SHA="DE:B6:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:00:01"
OTHER_SHA="0F:0F:0F:0F:0F:0F:0F:0F:0F:0F:0F:0F:0F:0F:0F:0F:0F:0F:0F:0F:0F:0F:0F:0F:0F:0F:0F:0F:0F:0F:0F:0F"

# Creates the sandbox: a fake repository with a copy of the script, fake HOME and the stub tools in $sandbox/bin.
make_sandbox() {
  sandbox="$(mktemp -d -p "$work")"
  mkdir -p "$sandbox/repo/scripts" "$sandbox/home/.android" "$sandbox/bin"
  cp "$script_under_test" "$sandbox/repo/scripts/install-phone.sh"
  : >"$sandbox/log"

  cat >"$sandbox/bin/adb" <<'EOF'
#!/usr/bin/env bash
echo "adb $*" >>"$STUB_LOG"
args=("$@")
if [ "${args[0]:-}" = "-s" ]; then args=("${args[@]:2}"); fi
case "${args[0]:-}" in
  devices)
    echo "List of devices attached"
    printf '%b' "${STUB_DEVICES-SER1\tdevice\n}"
    ;;
  shell)
    case "${args[1]:-} ${args[2]:-}" in
      "getprop ro.build.version.sdk") echo "${STUB_SDK:-35}" ;;
      "getprop ro.product.cpu.abilist") echo "${STUB_ABI:-arm64-v8a,armeabi-v7a,armeabi}" ;;
      "dumpsys package")
        if [ -n "${STUB_DUMPSYS_FAIL_AFTER_INSTALL:-}" ] && grep -q "install -r" "$STUB_LOG"; then exit 1; fi
        printf '%b' "${STUB_INSTALLED-    versionCode=100 minSdk=34 targetSdk=36\n    versionName=0.1.0\n}"
        ;;
    esac
    ;;
  install)
    printf '%b\n' "${STUB_INSTALL_OUT-Performing Streamed Install\nSuccess}"
    exit "${STUB_INSTALL_EXIT:-0}"
    ;;
esac
EOF

  cat >"$sandbox/bin/dotnet" <<'EOF'
#!/usr/bin/env bash
echo "dotnet $*" >>"$STUB_LOG"
[ -z "${STUB_DOTNET_FAIL:-}" ] || exit 1
publish=""
while [ $# -gt 0 ]; do
  if [ "$1" = "-o" ]; then publish="$2"; fi
  shift
done
[ -n "$publish" ] || { echo "stub dotnet: no -o" >&2; exit 1; }
mkdir -p "$publish"
: >"$publish/com.pocketmusic-Signed.apk"
EOF

  cat >"$sandbox/bin/apksigner" <<'EOF'
#!/usr/bin/env bash
echo "apksigner $*" >>"$STUB_LOG"
if [ -n "${STUB_APKSIGNER_FAIL:-}" ]; then echo "DOES NOT VERIFY" >&2; exit 1; fi
echo "Signer #1 certificate DN: CN=Test"
echo "Signer #1 certificate SHA-256 digest: $(printf '%s' "${STUB_APK_SHA:?}" | tr -d ':' | tr '[:upper:]' '[:lower:]')"
if [ -n "${STUB_APK_SHA2:-}" ]; then
  echo "Signer #2 certificate SHA-256 digest: $(printf '%s' "$STUB_APK_SHA2" | tr -d ':' | tr '[:upper:]' '[:lower:]')"
fi
EOF

  cat >"$sandbox/bin/aapt2" <<'EOF'
#!/usr/bin/env bash
echo "aapt2 $*" >>"$STUB_LOG"
if [ -n "${STUB_AAPT2_FAIL:-}" ]; then echo "error: failed to load apk" >&2; exit 1; fi
echo "package: name='${STUB_APK_PACKAGE:-com.pocketmusic}' versionCode='${STUB_APK_CODE:-200}' versionName='${STUB_APK_NAME:-0.2.0}' compileSdkVersion='36'"
EOF

  cat >"$sandbox/bin/keytool" <<'EOF'
#!/usr/bin/env bash
echo "keytool $*" >>"$STUB_LOG"
case "$*" in
  *pocketmusic-release.keystore*) sha="$STUB_OWNER_SHA" ;;
  *Xamarin*debug.keystore*) sha="$STUB_DOTNET_DEBUG_SHA" ;;
  *debug.keystore*) sha="$STUB_DEBUG_SHA" ;;
  *) exit 1 ;;
esac
echo "Certificate fingerprints:"
echo "	 SHA1: 00:00"
echo "	 SHA256: $sha"
EOF

  chmod +x "$sandbox"/bin/*

  # Environment of the script under test.
  export HOME="$sandbox/home"
  export STUB_LOG="$sandbox/log"
  export ANDROID_SDK_ROOT="$sandbox/no-sdk"
  export ADB="$sandbox/bin/adb" DOTNET="$sandbox/bin/dotnet" APKSIGNER="$sandbox/bin/apksigner"
  export AAPT2="$sandbox/bin/aapt2" KEYTOOL="$sandbox/bin/keytool"
  export STUB_OWNER_SHA="$OWNER_SHA" STUB_DEBUG_SHA="$DEBUG_SHA" STUB_DOTNET_DEBUG_SHA="$DOTNET_DEBUG_SHA" STUB_APK_SHA="$OWNER_SHA"
  unset ANDROID_SERIAL STUB_DEVICES STUB_SDK STUB_ABI STUB_INSTALLED STUB_INSTALL_OUT STUB_INSTALL_EXIT
  unset STUB_DOTNET_FAIL STUB_APKSIGNER_FAIL STUB_APK_CODE STUB_APK_NAME STUB_APK_SHA2 STUB_AAPT2_FAIL STUB_APK_PACKAGE STUB_DUMPSYS_FAIL_AFTER_INSTALL
}

with_keys() {
  : >"$sandbox/home/.android/pocketmusic-release.keystore"
  echo "secret" >"$sandbox/home/.android/pocketmusic-release.pass"
}

with_debug_key() {
  : >"$sandbox/home/.android/debug.keystore"
}

# The keystore .NET for Android signs debug builds with.
with_dotnet_debug_key() {
  mkdir -p "$sandbox/home/.local/share/Xamarin/Mono for Android"
  : >"$sandbox/home/.local/share/Xamarin/Mono for Android/debug.keystore"
}

# Runs the script in the sandbox; the exit code is in $status, the combined output in $output.
run_script() {
  output="$(bash "$sandbox/repo/scripts/install-phone.sh" "$@" 2>&1)"
  status=$?
}

check() {
  local description="$1" condition="$2"
  if eval "$condition"; then
    return 0
  fi
  echo "  FAILED: $description (condition: $condition)"
  case_failed=1
  return 0
}

called() {
  grep -q -- "$1" "$sandbox/log"
}

run_case() {
  local name="$1"
  case_failed=0
  "$name"
  if [ "$case_failed" -eq 0 ]; then
    echo "ok   $name"
    passed=$((passed + 1))
  else
    echo "FAIL $name"
    echo "$output" | sed 's/^/     | /'
    failed=$((failed + 1))
  fi
}

# ---- Cases ----

case_owner_signature_installs_once() {
  make_sandbox; with_keys; with_debug_key
  run_script
  check "exit 0" '[ "$status" -eq 0 ]'
  check "reports the fingerprint" 'grep -qi "$(tr -d : <<<"$OWNER_SHA")" <<<"$output"'
  check "exactly one install -r" '[ "$(grep -c "install -r" "$sandbox/log")" -eq 1 ]'
  check "no -d and no -t" '! grep -qE "install .*(-d|-t)( |$)" "$sandbox/log"'
  check "no uninstall" '! called "uninstall"'
  check "built the app" 'called "dotnet publish src/PocketMusic.Android -c Release"'
}

case_apk_option_skips_the_build() {
  make_sandbox; with_keys
  : >"$sandbox/ready.apk"
  run_script --apk "$sandbox/ready.apk"
  check "exit 0" '[ "$status" -eq 0 ]'
  check "no build" '! called "dotnet"'
  check "installed" 'called "install -r"'
  check "installs a private copy, not the given path" '! called "install -r $sandbox/ready.apk"'
}

case_debug_signature_is_refused() {
  make_sandbox; with_debug_key
  export STUB_APK_SHA="$DEBUG_SHA"
  run_script
  check "exit 4" '[ "$status" -eq 4 ]'
  check "says debug key" 'grep -q "APK подписан отладочным ключом" <<<"$output"'
  check "names the owner key path" 'grep -q "pocketmusic-release.keystore" <<<"$output"'
  check "no install" '! called "install"'
}

case_debug_signature_with_owner_key_present_is_refused() {
  make_sandbox; with_keys; with_debug_key
  export STUB_APK_SHA="$DEBUG_SHA"
  run_script
  check "exit 4" '[ "$status" -eq 4 ]'
  check "says debug key" 'grep -q "APK подписан отладочным ключом" <<<"$output"'
  check "no install" '! called "install"'
}

case_dotnet_debug_signature_is_refused() {
  make_sandbox; with_dotnet_debug_key
  export STUB_APK_SHA="$DOTNET_DEBUG_SHA"
  run_script
  check "exit 4" '[ "$status" -eq 4 ]'
  check "says debug key" 'grep -q "APK подписан отладочным ключом" <<<"$output"'
  check "no install" '! called "install"'
}

case_foreign_key_is_refused() {
  make_sandbox; with_keys; with_debug_key
  export STUB_APK_SHA="$OTHER_SHA"
  run_script
  check "exit 4" '[ "$status" -eq 4 ]'
  check "shows the owner fingerprint" 'grep -qi "$(tr -d : <<<"$OWNER_SHA")" <<<"$output"'
  check "shows the apk fingerprint" 'grep -qi "$(tr -d : <<<"$OTHER_SHA")" <<<"$output"'
  check "no install" '! called "install"'
}

case_missing_owner_key_with_foreign_apk_is_refused() {
  make_sandbox
  export STUB_APK_SHA="$OTHER_SHA"
  run_script
  check "exit 4" '[ "$status" -eq 4 ]'
  check "names the owner key path" 'grep -q "pocketmusic-release.keystore" <<<"$output"'
  check "no install" '! called "install"'
}

case_second_signer_is_refused() {
  make_sandbox; with_keys
  export STUB_APK_SHA2="$OTHER_SHA"
  run_script
  check "exit 4" '[ "$status" -eq 4 ]'
  check "shows both signers" 'grep -qi "$(tr -d : <<<"$OTHER_SHA")" <<<"$output" && grep -qi "$(tr -d : <<<"$OWNER_SHA")" <<<"$output"'
  check "no install" '! called "install"'
}

case_second_signer_after_a_foreign_first_is_refused() {
  make_sandbox; with_keys
  export STUB_APK_SHA="$OTHER_SHA" STUB_APK_SHA2="$OWNER_SHA"
  run_script
  check "exit 4" '[ "$status" -eq 4 ]'
  check "no install" '! called "install"'
}

case_other_package_is_refused_before_adb_install() {
  make_sandbox; with_keys
  export STUB_APK_PACKAGE="com.example.other"
  : >"$sandbox/other.apk"
  run_script --apk "$sandbox/other.apk"
  check "exit 1" '[ "$status" -eq 1 ]'
  check "names the package" 'grep -q "com.example.other" <<<"$output"'
  check "no install" '! called "install"'
}

case_failed_metadata_extraction_is_refused() {
  make_sandbox; with_keys
  export STUB_AAPT2_FAIL=1
  : >"$sandbox/broken.apk"
  run_script --apk "$sandbox/broken.apk"
  check "exit 1" '[ "$status" -eq 1 ]'
  check "no install" '! called "install"'
}

case_failed_signature_check_is_refused() {
  make_sandbox; with_keys
  export STUB_APKSIGNER_FAIL=1
  run_script
  check "exit 4" '[ "$status" -eq 4 ]'
  check "no install" '! called "install"'
}

case_build_failure_stops_before_signature() {
  make_sandbox; with_keys
  export STUB_DOTNET_FAIL=1
  run_script
  check "exit 3" '[ "$status" -eq 3 ]'
  check "no signature check" '! called "apksigner"'
  check "no install" '! called "install"'
}

case_no_devices_stops_before_build() {
  make_sandbox; with_keys
  export STUB_DEVICES=""
  run_script
  check "exit 2" '[ "$status" -eq 2 ]'
  check "says no phone" 'grep -q "Телефон не подключён" <<<"$output"'
  check "no build" '! called "dotnet"'
}

case_two_devices_need_a_serial() {
  make_sandbox; with_keys
  export STUB_DEVICES='SER1\tdevice\nSER2\tdevice\n'
  run_script
  check "exit 2" '[ "$status" -eq 2 ]'
  check "lists both" 'grep -q SER1 <<<"$output" && grep -q SER2 <<<"$output"'
  check "suggests -s" 'grep -q -- "-s <серийный номер>" <<<"$output"'
  check "no build" '! called "dotnet"'
  check "no install" '! called "install"'
}

case_serial_option_picks_one_of_two() {
  make_sandbox; with_keys
  export STUB_DEVICES='SER1\tdevice\nSER2\tdevice\n'
  run_script -s SER2
  check "exit 0" '[ "$status" -eq 0 ]'
  check "installs on SER2" 'called "adb -s SER2 install -r"'
  check "never touches SER1" '! called "adb -s SER1"'
}

case_android_serial_variable_picks_one_of_two() {
  make_sandbox; with_keys
  export STUB_DEVICES='SER1\tdevice\nSER2\tdevice\n'
  ANDROID_SERIAL=SER1 run_script
  check "exit 0" '[ "$status" -eq 0 ]'
  check "installs on SER1" 'called "adb -s SER1 install -r"'
}

case_unauthorized_device_is_not_a_phone() {
  make_sandbox; with_keys
  export STUB_DEVICES='SER1\tunauthorized\n'
  run_script
  check "exit 2" '[ "$status" -eq 2 ]'
  check "no build" '! called "dotnet"'
}

case_one_ready_and_one_unauthorized_device_need_a_serial() {
  make_sandbox; with_keys
  export STUB_DEVICES='SER1\tdevice\nSER2\tunauthorized\n'
  run_script
  check "exit 2" '[ "$status" -eq 2 ]'
  check "lists both with states" 'grep -q "SER1 (device)" <<<"$output" && grep -q "SER2 (unauthorized)" <<<"$output"'
  check "no build" '! called "dotnet"'
  check "no install" '! called "install"'
}

case_serial_of_an_unauthorized_device_is_refused() {
  make_sandbox; with_keys
  export STUB_DEVICES='SER1\tdevice\nSER2\tunauthorized\n'
  run_script -s SER2
  check "exit 2" '[ "$status" -eq 2 ]'
  check "no install" '! called "install"'
}

case_android_13_is_refused() {
  make_sandbox; with_keys
  export STUB_SDK=33
  run_script
  check "exit 2" '[ "$status" -eq 2 ]'
  check "no build" '! called "dotnet"'
  check "no install" '! called "install"'
}

case_android_14_is_accepted() {
  make_sandbox; with_keys
  export STUB_SDK=34
  run_script
  check "exit 0" '[ "$status" -eq 0 ]'
}

case_device_without_arm64_is_refused() {
  make_sandbox; with_keys
  export STUB_ABI="x86_64,x86"
  run_script
  check "exit 2" '[ "$status" -eq 2 ]'
  check "mentions arm64-v8a" 'grep -q "arm64-v8a" <<<"$output"'
  check "no install" '! called "install"'
}

case_downgrade_is_reported_and_nothing_is_removed() {
  make_sandbox; with_keys
  export STUB_INSTALLED='    versionCode=300 minSdk=34 targetSdk=36\n    versionName=0.3.0\n'
  export STUB_INSTALL_OUT='Performing Streamed Install\nadb: failed to install x.apk: Failure [INSTALL_FAILED_VERSION_DOWNGRADE]'
  export STUB_INSTALL_EXIT=1
  run_script
  check "exit 5" '[ "$status" -eq 5 ]'
  check "shows the installed version" 'grep -q "0.3.0" <<<"$output"'
  check "shows the new version" 'grep -q "0.2.0" <<<"$output"'
  check "no uninstall" '! called "uninstall"'
  check "one install attempt" '[ "$(grep -c "install -r" "$sandbox/log")" -eq 1 ]'
}

case_other_signature_on_the_phone_is_reported_and_nothing_is_removed() {
  make_sandbox; with_keys
  export STUB_INSTALL_OUT='Performing Streamed Install\nadb: failed to install x.apk: Failure [INSTALL_FAILED_UPDATE_INCOMPATIBLE: Existing package com.pocketmusic signatures do not match newer version]'
  export STUB_INSTALL_EXIT=1
  run_script
  check "exit 5" '[ "$status" -eq 5 ]'
  check "explains the other signature" 'grep -q "другим ключом" <<<"$output"'
  check "no uninstall" '! called "uninstall"'
  check "no second attempt" '[ "$(grep -c "install" "$sandbox/log")" -eq 1 ]'
}

case_disconnect_during_install_fails_without_removal() {
  make_sandbox; with_keys
  export STUB_INSTALL_OUT='adb: error: device offline'
  export STUB_INSTALL_EXIT=1
  run_script
  check "exit 5" '[ "$status" -eq 5 ]'
  check "no uninstall" '! called "uninstall"'
}

case_same_version_is_reinstalled_in_place() {
  make_sandbox; with_keys
  export STUB_APK_CODE=100 STUB_APK_NAME=0.1.0
  run_script
  check "exit 0" '[ "$status" -eq 0 ]'
  check "exactly one install -r" '[ "$(grep -c "install -r" "$sandbox/log")" -eq 1 ]'
  check "no uninstall" '! called "uninstall"'
}

case_lost_version_query_after_install_is_reported() {
  make_sandbox; with_keys
  export STUB_DUMPSYS_FAIL_AFTER_INSTALL=1
  run_script
  check "exit 0, adb said Success" '[ "$status" -eq 0 ]'
  check "says the version is unconfirmed" 'grep -q "подтвердить не удалось" <<<"$output"'
  check "does not claim a version" '! grep -q "Готово. Установлено" <<<"$output"'
  check "no uninstall" '! called "uninstall"'
}

case_installed_version_is_shown_after_install() {
  make_sandbox; with_keys
  run_script
  check "exit 0" '[ "$status" -eq 0 ]'
  check "confirms" 'grep -q "Готово. Установлено: 0.1.0 (код 100)" <<<"$output"'
}

case_help_works_without_tools() {
  make_sandbox
  run_script -h
  check "exit 0" '[ "$status" -eq 0 ]'
  check "mentions the exit codes" 'grep -q "Коды выхода" <<<"$output"'
  check "no calls" '[ ! -s "$sandbox/log" ]'
}

case_unknown_option_is_an_argument_error() {
  make_sandbox
  run_script --bogus
  check "exit 1" '[ "$status" -eq 1 ]'
}

# The script text itself must never contain a way to delete the app.
case_script_never_uninstalls() {
  make_sandbox
  output=""
  check "no uninstall in the script" '! grep -vE "^[[:space:]]*#" "$script_under_test" | grep -qE "uninstall|pm clear|install .*-d "'
}

for case_function in $(declare -F | awk '{print $3}' | grep '^case_'); do
  run_case "$case_function"
done

echo
echo "passed: $passed, failed: $failed"
[ "$failed" -eq 0 ]
