#!/usr/bin/env bash
# Starts the AppImage without a screen and makes sure that it stays up and plays with the libmpv it brought along: check-appimage.sh <AppImage> <version>
# Needs Xvfb and D-Bus. Its data goes to a temporary folder.
set -euo pipefail

app=$(realpath "$1") version=$2
work=$(mktemp -d)
export HOME=$work XDG_DATA_HOME=$work/data XDG_CONFIG_HOME=$work/config XDG_CACHE_HOME=$work/cache XDG_RUNTIME_DIR=$work/run
# Runners and containers have no FUSE.
export APPIMAGE_EXTRACT_AND_RUN=1 TMPDIR=$work/tmp
mkdir -p -m 700 "$XDG_RUNTIME_DIR" "$TMPDIR" "$work/music"
trap 'kill $(jobs -p) 2> /dev/null || true; sleep 1; rm -rf "$work"' EXIT

test "$("$app" --version)" = "$version"

xvfb-run -a dbus-run-session "$app" --music-folder "$work/music" --audio-output null --verbose > "$work/log" 2>&1 &
for _ in $(seq 40); do
    sleep 1
    for maps in /proc/[0-9]*/maps; do
        if grep -qs "$work/tmp/.*/libmpv\.so\.2" "$maps"; then
            program=$(dirname "$maps")
            sleep 5
            test -d "$program" || break 2
            echo "The app runs with its own libmpv."
            exit 0
        fi
    done
done
echo "The app did not start:" >&2
cat "$work/log" >&2
exit 1
