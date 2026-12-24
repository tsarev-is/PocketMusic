#!/usr/bin/env bash
# Runs in a container of Debian 12: puts libmpv and what it needs into a folder. collect-libmpv.sh <folder for the libraries> <folder for the licences> <owner>
# Debian 12 is the oldest system the AppImage starts on (glibc 2.36).
set -euo pipefail

libraries=$1 licences=$2 owner=$3
export DEBIAN_FRONTEND=noninteractive
apt-get update -qq
apt-get install -qq -y --no-install-recommends libmpv2 patchelf > /dev/null

# Every desktop has these, and they must fit its drivers, its fonts and its C library.
system='^(ld-linux.*|lib(c|m|dl|rt|pthread|resolv|util|stdc\+\+|gcc_s|z|expat|uuid|com_err|asound|fontconfig|freetype|X11|X11-xcb|xcb|xcb-dri[23]|xcb-glx|GL|GLX|GLdispatch|OpenGL|EGL|gbm|drm|wayland-.*))\.so.*$'

mkdir -p "$libraries" "$licences"
ldd "$(readlink -f /usr/lib/x86_64-linux-gnu/libmpv.so.2)" | awk '$3 ~ /^\// { print $1, $3 }' | while read -r name path; do
    [[ $name =~ $system ]] || echo "$name $(readlink -f "$path")"
done > /tmp/list
echo "libmpv.so.2 $(readlink -f /usr/lib/x86_64-linux-gnu/libmpv.so.2)" >> /tmp/list

while read -r name path; do
    install -m 644 "$path" "$libraries/$name"
    patchelf --set-rpath '$ORIGIN' "$libraries/$name"
    package=$(dpkg-query -S "$path" 2> /dev/null || dpkg-query -S "*/$(basename "$path")")
    package=${package%%:*}
    dpkg-query -W -f '${Package} ${Version} (source ${source:Package} ${source:Version})\n' "$package" >> /tmp/packages
    cp -n "/usr/share/doc/$package/copyright" "$licences/$package.txt"
done < /tmp/list

{
    echo "These libraries come unchanged from Debian 12, apart from the path they look for each other in."
    echo "Their sources: https://snapshot.debian.org/ under the name and the version of the source package."
    echo
    sort -u /tmp/packages
} > "$licences/PACKAGES.txt"
chown -R "$owner" "$libraries" "$licences"
