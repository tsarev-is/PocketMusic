#!/usr/bin/env bash
# publish-latest.sh <version> <tag of its release> <commit> <folder with the packages>
# Puts the packages of the desktop client into the release desktop-latest, where the links of the README lead. GH_REPO names the repository.
set -euo pipefail

version=$1 release=$2 commit=$3 folder=$4
tag=desktop-latest
title="Pocket Music for Linux and Windows: latest version"
files=("$folder/PocketMusic-x86_64.AppImage" "$folder/PocketMusic-Setup-x64.exe")
for file in "${files[@]}"; do
  [ -s "$file" ] || { echo "::error::There is no $file"; exit 1; }
done

notes=$(cat <<NOTES
The same files as in [Pocket Music for Linux and Windows $version](https://github.com/$GH_REPO/releases/tag/$release). The next version replaces them.

- Linux: \`PocketMusic-x86_64.AppImage\`, allow it to run and open it.
- Windows: \`PocketMusic-Setup-x64.exe\`.
NOTES
)

# Never the latest release of the repository: phones look for their update there.
if gh release view "$tag" --json tagName > /dev/null 2>&1; then
  gh release upload "$tag" "${files[@]}" --clobber
  gh release edit "$tag" --title "$title" --notes "$notes" --latest=false
  # The tag matters only for the archives with the source.
  gh api --method PATCH "repos/$GH_REPO/git/refs/tags/$tag" -f sha="$commit" -F force=true > /dev/null ||
    echo "::warning::The tag $tag still points to the former version."
else
  gh release create "$tag" "${files[@]}" --target "$commit" --title "$title" --notes "$notes" --latest=false
fi
