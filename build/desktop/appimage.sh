#!/usr/bin/env bash
# Makes the AppImage of the desktop client: appimage.sh <published folder for linux-x64> <output.AppImage>. Needs Docker.
set -euo pipefail

published=$(realpath "$1") output=$(realpath -m "$2")
here=$(cd "$(dirname "$0")" && pwd)
root=$(cd "$here/../.." && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT

app=$work/AppDir
mkdir -p "$app/usr/lib" "$app/usr/share/licenses"
cp -r "$published" "$app/usr/lib/pocket-music"
find "$app" -name '*.pdb' -delete
cp "$root/LICENSE" "$root/THIRD-PARTY-NOTICES.md" "$app/usr/share/licenses/"
cp "$root/src/PocketMusic.Desktop/Assets/icon.png" "$app/pocket-music.png"
ln -s pocket-music.png "$app/.DirIcon"
ln -s usr/lib/pocket-music/PocketMusic.Desktop "$app/AppRun"
cat > "$app/pocket-music.desktop" <<'ENTRY'
[Desktop Entry]
Type=Application
Name=Pocket Music
Comment=Your music collection
Comment[de]=Deine Musiksammlung
Comment[es]=Tu colección de música
Comment[pl]=Twoja kolekcja muzyki
Comment[pt]=Sua coleção de música
Comment[ru]=Ваша коллекция музыки
Comment[tr]=Müzik koleksiyonunuz
Exec=PocketMusic.Desktop
Icon=pocket-music
Categories=AudioVideo;Audio;Player;
StartupWMClass=pocket-music
Terminal=false
ENTRY

docker run --rm -v "$here:/build:ro" -v "$app/usr:/usr-app" debian:12-slim \
    bash /build/collect-libmpv.sh /usr-app/lib/pocket-music /usr-app/share/licenses/libraries "$(id -u):$(id -g)"

bash "$here/fetch.sh" appimagetool "$work/appimagetool"
bash "$here/fetch.sh" appimage-runtime "$work/runtime"
chmod +x "$work/appimagetool"
mkdir -p "$(dirname "$output")"
(cd "$work" && ARCH=x86_64 ./appimagetool --appimage-extract-and-run --no-appstream --runtime-file runtime AppDir "$output")
