#!/usr/bin/env bash
# publish-release.sh <version of the phone> <version of the computer> <commit> <folder with the packages>
# Puts everything that is new into one release. The version of a part that is not new is empty. GH_REPO names the repository.
# The apps update themselves from here: the tags and the names of the packages must stay as they are (AppUpdateSource).
set -euo pipefail

phone=$1 desktop=$2 commit=$3 folder=$4
files=() downloads=()
repo=https://github.com/$GH_REPO
version_in() { grep -oP "<$2>\K[^<]+" "$(dirname "$0")/../src/$1/$1.csproj"; }
if [ -n "$phone" ]; then
  files+=("$folder/PocketMusic-$phone.apk")
  downloads+=("- Android $phone: \`PocketMusic-$phone.apk\`")
elif [ -n "$desktop" ]; then
  # Who opens a release of one part finds the other one from there.
  downloads+=("- Android stays at $(version_in PocketMusic.Android ApplicationDisplayVersion): [download]($repo/releases/latest)")
fi
if [ -n "$desktop" ]; then
  linux=PocketMusic-$desktop-x86_64.AppImage windows=PocketMusic-$desktop-x64-Setup.exe
  mv "$folder/PocketMusic-x86_64.AppImage" "$folder/$linux"
  mv "$folder/PocketMusic-Setup-x64.exe" "$folder/$windows"
  files+=("$folder/$linux" "$folder/$windows")
  downloads+=("- Linux $desktop: \`$linux\`, allow it to run and open it" "- Windows $desktop: \`$windows\`")
elif [ -n "$phone" ]; then
  downloads+=("- Linux and Windows stay at $(version_in PocketMusic.Desktop Version): [download]($repo/releases/tag/desktop-latest)")
fi

# Phones look for their update in the latest release, so a release of the computer alone is never the latest one.
if [ -n "$phone" ]; then
  tag=v$phone title="Pocket Music $phone" latest=true
  # One number is enough when both parts have the same.
  [ -z "$desktop" ] || [ "$desktop" = "$phone" ] || title="$title, Linux and Windows $desktop"
elif [ -n "$desktop" ]; then
  tag=desktop-v$desktop title="Pocket Music for Linux and Windows $desktop" latest=false
else
  echo "::error::Nothing is new."
  exit 1
fi

for file in "${files[@]}"; do
  [ -s "$file" ] || { echo "::error::There is no $file"; exit 1; }
done
found=$(git ls-remote --tags origin "refs/tags/$tag")
if [ -n "$found" ]; then
  echo "::error::The tag $tag appeared during the build."
  exit 1
fi

notes=$(mktemp)
printf '%s\n' "${downloads[@]}" > "$notes"
# The section of the version. A version of the computer alone has a heading of its own: ## [Desktop 1.0.1] - date.
[ -n "$phone" ] && section=$phone || section="Desktop $desktop"
news=$(awk -v v="$section" 'index($0, "## [" v "]") == 1 { on = 1; next } on && /^(## \[|\[[^]]+\]: )/ { exit } on' CHANGELOG.md)
[ -n "$news" ] || news=$(printf '\nWhat is new: [CHANGELOG](%s/blob/%s/CHANGELOG.md)' "$repo" "$tag")
printf '%s\n' "$news" >> "$notes"

gh release create "$tag" "${files[@]}" --target "$commit" --title "$title" --notes-file "$notes" --latest="$latest"
[ -z "${GITHUB_OUTPUT:-}" ] || printf 'tag=%s\ndesktop=%s\n' "$tag" "$desktop" >> "$GITHUB_OUTPUT"
