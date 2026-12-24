#!/usr/bin/env bash
# Makes the installer for Windows: windows-installer.sh <published folder for win-x64> <version> <output.exe>. Needs 7z and Docker (NSIS runs in Debian 12).
set -euo pipefail

published=$(realpath "$1") version=$2 output=$(realpath -m "$3")
here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../.." && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

cp -r "$published" "$work/app"
find "$work/app" -name '*.pdb' -delete
bash "$here/fetch.sh" libmpv-windows "$work/libmpv.7z"
7z e -y -o"$work/app" "$work/libmpv.7z" libmpv-2.dll > /dev/null
test -f "$work/app/libmpv-2.dll"
cp "$root/LICENSE" "$root/THIRD-PARTY-NOTICES.md" "$work/app/"
cp "$root/src/PocketMusic.Desktop/Assets/icon.ico" "$here/installer.nsi" "$work/"

# The uninstaller removes exactly what was installed: the folder may hold a yt-dlp the owner has put there.
(cd "$work/app" && find . -type f -printf '%P\n' | sort | sed 's|/|\\|g; s|.*|Delete "$INSTDIR\\&"|') > "$work/uninstall.nsh"
(cd "$work/app" && find . -mindepth 1 -type d -printf '%P\n' | sort -r | sed 's|/|\\|g; s|.*|RMDir "$INSTDIR\\&"|') >> "$work/uninstall.nsh"

size=$(du -sk "$work/app" | cut -f1)
docker run --rm -v "$work:/work" -w /work debian:12-slim bash -c "
    apt-get update -qq && DEBIAN_FRONTEND=noninteractive apt-get install -qq -y --no-install-recommends nsis > /dev/null &&
    makensis -V2 -DVERSION=$version -DSIZE=$size installer.nsi && chown $(id -u):$(id -g) PocketMusic-Setup.exe"
mkdir -p "$(dirname "$output")"
mv "$work/PocketMusic-Setup.exe" "$output"
