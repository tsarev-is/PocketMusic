#!/usr/bin/env bash
# The pinned files the packages of the desktop client are made with: fetch.sh <appimagetool|appimage-runtime|libmpv-windows> <output>
# A new version means a new address and a new SHA-256 together.
set -euo pipefail

case "$1" in
    appimagetool)
        urls=(https://github.com/AppImage/appimagetool/releases/download/1.9.1/appimagetool-x86_64.AppImage)
        sha256=ed4ce84f0d9caff66f50bcca6ff6f35aae54ce8135408b3fa33abfc3cb384eb0 ;;
    appimage-runtime)
        urls=(https://github.com/AppImage/type2-runtime/releases/download/20251108/runtime-x86_64)
        sha256=2fca8b443c92510f1483a883f60061ad09b46b978b2631c807cd873a47ec260d ;;
    libmpv-windows)
        # GitHub keeps only the last builds, SourceForge keeps them all.
        urls=(https://downloads.sourceforge.net/project/mpv-player-windows/libmpv/mpv-dev-x86_64-20261108-git-55d3feb45c.7z
            https://github.com/shinchiro/mpv-winbuild-cmake/releases/download/20261108/mpv-dev-x86_64-20261108-git-55d3feb45c.7z)
        sha256=7c147cb7ceaba717414e782ef4398de728f679db6e86daaa8aeb175670cb7994 ;;
    *) echo "Unknown file: $1" >&2; exit 2 ;;
esac

for url in "${urls[@]}"; do
    if curl -fsSL --retry 3 --max-time 300 -o "$2" "$url" && sha256sum --check --status <<< "$sha256  $2"; then
        exit 0
    fi
    echo "Not usable: $url" >&2
done
rm -f "$2"
exit 1
