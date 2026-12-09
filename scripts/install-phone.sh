#!/usr/bin/env bash
# Builds the Release APK of PocketMusic and installs it over the installed app with `adb install -r`.
# Refuses to install an APK that is not signed with the owner's key. Never uninstalls the app.
#
# Exit codes: 0 installed, 1 arguments or tools, 2 device, 3 build, 4 signature, 5 install refused.

set -euo pipefail

readonly PACKAGE="com.pocketmusic"
readonly MIN_SDK=34
readonly REQUIRED_ABI="arm64-v8a"

script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo_root="$(cd "$script_dir/.." && pwd)"
key_dir="$HOME/.android"
owner_keystore="$key_dir/pocketmusic-release.keystore"
owner_pass_file="$key_dir/pocketmusic-release.pass"
owner_alias="pocketmusic"
# .NET for Android signs with its own debug keystore; the Android SDK has another one in ~/.android.
debug_keystores=("$HOME/.local/share/Xamarin/Mono for Android/debug.keystore" "$key_dir/debug.keystore")

# Everything that is verified and installed lives in a private per-run directory, so that nothing else
# (a concurrent build, another user of the shared output directory) can swap the APK between the check and the install.
work_dir="$(mktemp -d)"
trap 'rm -rf "$work_dir"' EXIT

usage() {
  cat <<'EOF'
Использование: scripts/install-phone.sh [-s <серийный номер>] [--apk <путь>] [-h]

Собирает Release PocketMusic, проверяет подпись и ставит приложение поверх
установленного (adb install -r). Приложение и его данные никогда не удаляются.

  -s <серийный номер>  устройство (или переменная ANDROID_SERIAL); обязательно,
                       если подключено больше одного
  --apk <путь>         не собирать, взять готовый APK
  -h                   эта справка

Проверки: Android 14+ и arm64-v8a на устройстве; сертификат подписи APK должен
совпасть с ключом владельца ~/.android/pocketmusic-release.keystore, отладочная
и любая другая подпись отклоняются до установки.

Коды выхода: 0 установлено; 1 параметры или инструменты; 2 устройство;
3 сборка; 4 подпись; 5 установка отклонена.

Пути к инструментам можно переопределить переменными ADB, APKSIGNER, AAPT2,
KEYTOOL, DOTNET; Android SDK берётся из ANDROID_SDK_ROOT или ~/Android/Sdk.
EOF
}

die() {
  local code="$1"
  shift
  echo "Ошибка: $*" >&2
  exit "$code"
}

# Lower case hex digits without colons and spaces.
normalize() {
  tr -d ': \r\t' | tr '[:upper:]' '[:lower:]'
}

serial="${ANDROID_SERIAL:-}"
apk=""
while [ $# -gt 0 ]; do
  case "$1" in
    -s)
      [ $# -ge 2 ] || die 1 "после -s нужен серийный номер."
      serial="$2"
      shift 2
      ;;
    --apk)
      [ $# -ge 2 ] || die 1 "после --apk нужен путь к APK."
      apk="$2"
      shift 2
      ;;
    -h | --help)
      usage
      exit 0
      ;;
    *)
      usage >&2
      die 1 "неизвестный параметр: $1"
      ;;
  esac
done

# ---- 1. Tools ----

sdk_root="${ANDROID_SDK_ROOT:-$HOME/Android/Sdk}"

newest_build_tool() {
  local name="$1" found
  found="$(printf '%s\n' "$sdk_root"/build-tools/*/"$name" | sort -V | tail -n 1)"
  if [ -x "$found" ]; then
    echo "$found"
  fi
}

adb_bin="${ADB:-}"
if [ -z "$adb_bin" ]; then
  adb_bin="$(command -v adb || true)"
fi
if [ -z "$adb_bin" ] && [ -x "$sdk_root/platform-tools/adb" ]; then
  adb_bin="$sdk_root/platform-tools/adb"
fi
apksigner_bin="${APKSIGNER:-$(newest_build_tool apksigner)}"
aapt2_bin="${AAPT2:-$(newest_build_tool aapt2)}"
keytool_bin="${KEYTOOL:-$(command -v keytool || true)}"
dotnet_bin="${DOTNET:-$(command -v dotnet || true)}"

[ -n "$adb_bin" ] || die 1 "не найден adb (поставьте platform-tools или задайте ADB)."
[ -n "$apksigner_bin" ] || die 1 "не найден apksigner в $sdk_root/build-tools (задайте APKSIGNER)."
[ -n "$aapt2_bin" ] || die 1 "не найден aapt2 в $sdk_root/build-tools (задайте AAPT2)."
[ -n "$keytool_bin" ] || die 1 "не найден keytool (JDK) (задайте KEYTOOL)."
if [ -z "$apk" ] && [ -z "$dotnet_bin" ]; then
  die 1 "не найден dotnet (задайте DOTNET)."
fi
if [ -n "$apk" ] && [ ! -f "$apk" ]; then
  die 1 "APK не найден: $apk"
fi

# ---- 2. Device ----

# Every device adb lists counts for the ambiguity check, whatever its state.
device_names=()
device_states=()
while IFS=$'\t' read -r name state; do
  state="${state%$'\r'}"
  [ -n "$name" ] || continue
  device_names+=("$name")
  device_states+=("$state")
done < <("$adb_bin" devices | tail -n +2)

print_devices() {
  local i
  for i in "${!device_names[@]}"; do
    printf '  %s (%s)\n' "${device_names[$i]}" "${device_states[$i]}" >&2
  done
}

if [ -z "$serial" ]; then
  if [ "${#device_names[@]}" -eq 0 ]; then
    die 2 "Телефон не подключён."
  fi
  if [ "${#device_names[@]}" -gt 1 ]; then
    echo "Подключено несколько устройств:" >&2
    print_devices
    die 2 "укажите устройство: -s <серийный номер> или ANDROID_SERIAL."
  fi
  if [ "${device_states[0]}" != "device" ]; then
    die 2 "устройство ${device_names[0]} не готово (состояние: ${device_states[0]})."
  fi
  serial="${device_names[0]}"
else
  state_of_serial=""
  for i in "${!device_names[@]}"; do
    if [ "${device_names[$i]}" = "$serial" ]; then
      state_of_serial="${device_states[$i]}"
    fi
  done
  [ -n "$state_of_serial" ] || die 2 "устройство $serial не подключено."
  [ "$state_of_serial" = "device" ] || die 2 "устройство $serial не готово (состояние: $state_of_serial)."
fi

adb_device() {
  "$adb_bin" -s "$serial" "$@"
}

device_sdk="$(adb_device shell getprop ro.build.version.sdk | tr -d '\r' || true)"
device_abis="$(adb_device shell getprop ro.product.cpu.abilist | tr -d '\r' || true)"
case "$device_sdk" in
  '' | *[!0-9]*) die 2 "не удалось определить версию Android на устройстве $serial." ;;
esac
if [ "$device_sdk" -lt "$MIN_SDK" ]; then
  die 2 "на устройстве $serial Android с уровнем API $device_sdk, нужен Android 14+ (API $MIN_SDK)."
fi
case ",$device_abis," in
  *",$REQUIRED_ABI,"*) ;;
  *) die 2 "устройство $serial не поддерживает $REQUIRED_ABI (ABI: ${device_abis:-неизвестно})." ;;
esac
echo "Устройство: $serial (API $device_sdk, $device_abis)"

# ---- 3. Build ----

apk_private="$work_dir/app.apk"
bad_apk_code=1
if [ -z "$apk" ]; then
  bad_apk_code=3
  echo "Сборка Release..."
  if ! (cd "$repo_root" && "$dotnet_bin" publish src/PocketMusic.Android -c Release -p:AndroidPackageFormats=apk -o "$work_dir/publish"); then
    die 3 "сборка Release не удалась."
  fi
  built="$(printf '%s\n' "$work_dir"/publish/*-Signed.apk | head -n 1)"
  [ -f "$built" ] || die 3 "после сборки не найден *-Signed.apk."
  cp -- "$built" "$apk_private"
else
  cp -- "$apk" "$apk_private"
fi
echo "APK: ${apk:-собран заново}"

# What is checked below is exactly what is installed: the private copy.

# ---- 4. The package and its signature ----

badging_status=0
apk_badging="$("$aapt2_bin" dump badging "$apk_private" 2>&1)" || badging_status=$?
apk_package_line="$(printf '%s\n' "$apk_badging" | grep -m 1 '^package:' || true)"
if [ "$badging_status" -ne 0 ] || [ -z "$apk_package_line" ]; then
  die "$bad_apk_code" "aapt2 не смог прочитать сведения об APK; ничего не установлено."
fi
# Anchored: later attributes such as compileSdkVersionCodename='16' also end in name='.
apk_package="$(printf '%s\n' "$apk_package_line" | sed -n "s/^package: name='\([^']*\)'.*/\1/p")"
apk_code="$(printf '%s\n' "$apk_package_line" | sed -n "s/.*versionCode='\([0-9]*\)'.*/\1/p")"
apk_name="$(printf '%s\n' "$apk_package_line" | sed -n "s/.*versionName='\([^']*\)'.*/\1/p")"
if [ "$apk_package" != "$PACKAGE" ]; then
  die "$bad_apk_code" "в APK пакет '${apk_package:-?}', ожидался $PACKAGE; ничего не установлено."
fi
if [ -z "$apk_code" ] || [ -z "$apk_name" ]; then
  die "$bad_apk_code" "в APK не читаются versionCode и versionName; ничего не установлено."
fi

if ! certs="$("$apksigner_bin" verify --print-certs "$apk_private" 2>&1)"; then
  echo "$certs" >&2
  die 4 "подпись APK не прошла проверку."
fi
apk_shas=()
while IFS= read -r line; do
  apk_shas+=("$(printf '%s\n' "$line" | sed 's/.*digest:[[:space:]]*//' | normalize)")
done < <(printf '%s\n' "$certs" | grep 'certificate SHA-256 digest' || true)
[ "${#apk_shas[@]}" -gt 0 ] || die 4 "в выводе apksigner нет SHA-256 сертификата."

# ---- 5. Expected fingerprints ----

keytool_sha256() {
  local keystore="$1" key_alias="$2" pass_option="$3" pass_value="$4"
  "$keytool_bin" -list -v -keystore "$keystore" -alias "$key_alias" "$pass_option" "$pass_value" 2>/dev/null \
    | grep -m 1 'SHA256:' | sed 's/.*SHA256:[[:space:]]*//' | normalize || true
}

debug_shas=()
for debug_keystore in "${debug_keystores[@]}"; do
  if [ -f "$debug_keystore" ]; then
    debug_sha="$(keytool_sha256 "$debug_keystore" androiddebugkey -storepass android)"
    if [ -n "$debug_sha" ]; then
      debug_shas+=("$debug_sha")
    fi
  fi
done

signed_with_debug_key=0
for apk_sha in "${apk_shas[@]}"; do
  for debug_sha in "${debug_shas[@]}"; do
    if [ "$apk_sha" = "$debug_sha" ]; then
      signed_with_debug_key=1
    fi
  done
done

if [ "$signed_with_debug_key" -eq 1 ]; then
  die 4 "APK подписан отладочным ключом. Ключ владельца должен лежать в $owner_keystore (пароль в $owner_pass_file); ничего не установлено."
fi

if [ ! -f "$owner_keystore" ]; then
  die 4 "нет ключа владельца: $owner_keystore. Без него нельзя проверить подпись APK; ничего не установлено."
fi
if [ ! -f "$owner_pass_file" ]; then
  die 4 "нет файла пароля ключа владельца: $owner_pass_file; ничего не установлено."
fi

owner_sha="$(keytool_sha256 "$owner_keystore" "$owner_alias" -storepass:file "$owner_pass_file")"
[ -n "$owner_sha" ] || die 4 "не удалось прочитать сертификат из $owner_keystore (alias $owner_alias)."

# The APK must carry exactly one signer and it must be the owner.
if [ "${#apk_shas[@]}" -ne 1 ] || [ "${apk_shas[0]}" != "$owner_sha" ]; then
  echo "SHA-256 сертификатов APK (${#apk_shas[@]}):" >&2
  printf '  %s\n' "${apk_shas[@]}" >&2
  echo "SHA-256 сертификата владельца:  $owner_sha" >&2
  for debug_sha in "${debug_shas[@]}"; do
    echo "SHA-256 отладочного сертификата: $debug_sha" >&2
  done
  die 4 "APK подписан не только ключом владельца; ничего не установлено."
fi
echo "Подпись владельца, SHA-256: $owner_sha"

# ---- 6. Versions ----

# Sets installed_text and returns 1 when the device could not be asked (as opposed to the app being absent).
installed_version() {
  local info code name query_status=0
  info="$(adb_device shell dumpsys package "$PACKAGE" 2>/dev/null)" || query_status=$?
  if [ "$query_status" -ne 0 ]; then
    installed_text="не удалось узнать (adb завершился с кодом $query_status)"
    return 1
  fi
  info="$(printf '%s' "$info" | tr -d '\r')"
  code="$(printf '%s\n' "$info" | grep -m 1 -o 'versionCode=[0-9]*' | cut -d= -f2 || true)"
  name="$(printf '%s\n' "$info" | grep -m 1 -o 'versionName=[^ ]*' | cut -d= -f2 || true)"
  if [ -n "$code" ]; then
    installed_text="$name (код $code)"
  else
    installed_text="не установлено"
  fi
}

installed_version || true
before="$installed_text"
echo "Установлено сейчас: $before"
echo "Ставится:           $apk_name (код $apk_code)"

# ---- 7. Install: update in place, never uninstall ----

echo "Установка..."
install_status=0
install_out="$(adb_device install -r "$apk_private" 2>&1)" || install_status=$?
printf '%s\n' "$install_out"

if [ "$install_status" -ne 0 ] || ! printf '%s\n' "$install_out" | grep -q '^Success'; then
  reason="установка не завершилась."
  case "$install_out" in
    *INSTALL_FAILED_UPDATE_INCOMPATIBLE* | *INSTALL_FAILED_SHARED_USER_INCOMPATIBLE* | *INSTALL_PARSE_FAILED_INCONSISTENT_CERTIFICATES*)
      reason="обновление поверх невозможно: установленное приложение подписано другим ключом. Ничего не удалено; удалять приложение или нет, решает владелец." ;;
    *INSTALL_FAILED_VERSION_DOWNGRADE*)
      reason="код версии APK меньше установленного: установлено $before, ставится $apk_name (код $apk_code). Приложение и данные не изменены." ;;
    *INSTALL_FAILED_OLDER_SDK*)
      reason="Android на устройстве старше, чем требует приложение (нужен Android 14+)." ;;
    *INSTALL_FAILED_NO_MATCHING_ABIS*)
      reason="в APK нет библиотек для процессора устройства (нужен $REQUIRED_ABI)." ;;
    *INSTALL_FAILED_INSUFFICIENT_STORAGE*)
      reason="на устройстве не хватает места." ;;
    *"device offline"* | *"no devices"* | *"device not found"* | *"closed"*)
      reason="связь с устройством пропала во время установки. На телефоне осталась прежняя или новая версия с данными; проверьте и запустите скрипт ещё раз." ;;
  esac
  die 5 "$reason"
fi

# ---- 8. Result ----

if installed_version; then
  echo "Готово. Установлено: $installed_text"
else
  echo "Готово: adb сообщил об успешной установке, но установленную версию подтвердить не удалось ($installed_text). Проверьте телефон." >&2
fi
