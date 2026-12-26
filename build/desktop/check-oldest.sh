#!/usr/bin/env bash
# Runs check-appimage.sh in Ubuntu 22.04 without a network: check-oldest.sh <AppImage> <version>. Needs Docker.
set -euo pipefail

app=$(realpath "$1") version=$2
here=$(cd "$(dirname "$0")" && pwd)

docker build -q -t pocket-music-oldest - > /dev/null <<'IMAGE'
FROM ubuntu:22.04
RUN apt-get update -qq && DEBIAN_FRONTEND=noninteractive apt-get install -qq -y --no-install-recommends \
    xvfb xauth dbus-daemon libice6 libsm6 libfontconfig1 libasound2 libegl1 libgl1 libgbm1 > /dev/null
IMAGE
docker run --rm --init --network none -v "$app:/PocketMusic.AppImage:ro" -v "$here:/build:ro" pocket-music-oldest \
    timeout 120 bash /build/check-appimage.sh /PocketMusic.AppImage "$version"
