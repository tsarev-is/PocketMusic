#!/usr/bin/env bash
# Runs in a container of Debian 12: puts libmpv and what it needs into a folder. collect-libmpv.sh <folder for the libraries> <folder for the licences> <owner>
# The AppImage starts on systems with glibc 2.35 and newer (Ubuntu 22.04, Debian 12).
set -euo pipefail

libraries=$1 licences=$2 owner=$3 glibc=2.35
export DEBIAN_FRONTEND=noninteractive
apt-get update -qq
apt-get install -qq -y --no-install-recommends libmpv2 patchelf gcc libc6-dev > /dev/null

# Every desktop has these, and they must fit its drivers, its fonts and its C library.
system='^(ld-linux.*|lib(c|m|dl|rt|pthread|resolv|util|stdc\+\+|gcc_s|z|expat|uuid|com_err|asound|fontconfig|freetype|X11|X11-xcb|xcb|xcb-dri[23]|xcb-glx|GL|GLX|GLdispatch|OpenGL|EGL|gbm|drm|wayland-client))\.so.*$'

mkdir -p "$libraries" "$licences"
trap 'chown -R "$owner" "$libraries" "$licences"' EXIT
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
done < <(grep -v '^libarchive\.' /tmp/list)

# libmpv reads archives with libarchive. The app never opens one, and the library of Debian asks for a newer glibc than all the others.
# libmpv is not loaded without it, so an empty one takes its place: it has every function libmpv names, and each of them fails.
objdump -T "$libraries/libmpv.so.2" | awk '/\*UND\*/ && $NF ~ /^archive_/ { print "void *" $NF "(void) { return 0; }" }' > /tmp/archive.c
test -s /tmp/archive.c
gcc -shared -fPIC -nostdlib -Wl,-soname,libarchive.so.13 -o "$libraries/libarchive.so.13" /tmp/archive.c
chmod 644 "$libraries/libarchive.so.13"

for library in "$libraries"/*.so*; do
    needed=$(objdump -T "$library" | { grep -oP 'GLIBC_\K2[0-9.]+' || true; } | sort -V | tail -1)
    if [[ -n $needed && $(printf '%s\n' "$needed" "$glibc" | sort -V | tail -1) != "$glibc" ]]; then
        echo "$(basename "$library") needs glibc $needed, the AppImage has to start with $glibc." >&2
        exit 1
    fi
done

# A library that is neither in the package nor on every desktop keeps libmpv from being loaded.
while read -r library _; do
    while read -r name; do
        [[ -e $libraries/$name || $name =~ $system ]] || { echo "$library needs $name, which is not in the package." >&2; exit 1; }
    done < <(patchelf --print-needed "$libraries/$library")
done < /tmp/list

{
    echo "These libraries come unchanged from Debian 12, apart from the path they look for each other in."
    echo "libarchive.so.13 is not the library of that name: it is an empty one made for this package, as the app opens no archives."
    echo "Their sources: https://snapshot.debian.org/ under the name and the version of the source package."
    echo
    sort -u /tmp/packages
} > "$licences/PACKAGES.txt"
