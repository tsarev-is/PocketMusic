#!/usr/bin/env bash
# Signs a built APK with the key of the app and checks the result: sign-apk.sh <input.apk> <output.apk>
set -euo pipefail

input=$1
output=$2
missing=()
for name in ANDROID_KEYSTORE_BASE64 ANDROID_KEYSTORE_PASSWORD ANDROID_KEY_PASSWORD; do
    [[ -n "${!name:-}" ]] || missing+=("$name")
done
if (( ${#missing[@]} )); then
    echo "::error::Missing repository secrets: ${missing[*]}" >&2
    exit 1
fi

tools=$(ls -d "$ANDROID_HOME"/build-tools/*/ | sort -V | tail -1)
umask 077
keystore=$(mktemp)
trap 'rm -f "$keystore"' EXIT
base64 -d <<< "$ANDROID_KEYSTORE_BASE64" > "$keystore"

"$tools/apksigner" sign --ks "$keystore" --ks-key-alias pocketmusic \
    --ks-pass env:ANDROID_KEYSTORE_PASSWORD --key-pass env:ANDROID_KEY_PASSWORD \
    --v4-signing-enabled false --out "$output" "$input"

"$tools/zipalign" -c -P 16 4 "$output"
certificates=$("$tools/apksigner" verify --print-certs "$output")
echo "$certificates"
if grep -q 'CN=Android Debug' <<< "$certificates"; then
    echo "::error::The APK is signed with the debug key." >&2
    exit 1
fi
