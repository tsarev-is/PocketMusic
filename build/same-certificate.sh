#!/usr/bin/env bash
# Fails unless two APKs are signed with the same certificate: same-certificate.sh <published.apk> <new.apk>
set -euo pipefail

if (( $# != 2 )); then
    echo "::error::Two APKs are expected, got $#." >&2
    exit 1
fi

apksigner=$(ls "$ANDROID_HOME"/build-tools/*/apksigner | sort -V | tail -1)
digest() {
    local certificates
    certificates=$("$apksigner" verify --print-certs "$1")
    grep -oP 'certificate SHA-256 digest: \K[0-9a-f]{64}' <<< "$certificates"
}

published=$(digest "$1")
new=$(digest "$2")
if [[ "$published" != "$new" ]]; then
    echo "::error::The new APK is signed with another certificate than the last release: phones would refuse the update." >&2
    exit 1
fi
echo "The certificate is the one of the last release."
