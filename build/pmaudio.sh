#!/usr/bin/env bash
set -euo pipefail

if ! command -v cargo >/dev/null || ! command -v cargo-ndk >/dev/null; then
    echo "Building Pocket Music for Android requires Rust and cargo-ndk 4.1.2 on PATH. See README.md." >&2
    exit 1
fi
if [[ "${1:-}" == "--check-toolchain" ]]; then exit 0; fi
output=$1
shift
: "${ANDROID_NDK_HOME:?Set ANDROID_NDK_HOME to the Android NDK r28 or newer. See README.md.}"
readelf=( "$ANDROID_NDK_HOME"/toolchains/llvm/prebuilt/*/bin/llvm-readelf )
cd "$(dirname "$0")/../native/pmaudio"
export CARGO_TARGET_DIR="$output/target"
export RUSTFLAGS="${RUSTFLAGS:-} -C link-arg=-Wl,-z,max-page-size=16384"
targets=()
for abi in "$@"; do targets+=(-t "$abi"); done
cargo ndk --platform 34 "${targets[@]}" -o "$output" build --release --locked
for abi in "$@"; do
    alignments=$("${readelf[0]}" -lW "$output/$abi/libpmaudio.so" | awk '$1=="LOAD" {print $NF}')
    if [[ -z "$alignments" ]]; then echo "Missing LOAD segments for $abi" >&2; exit 1; fi
    for alignment in $alignments; do
        if [[ ! "$alignment" =~ ^0x[[:xdigit:]]+$ ]] || (( alignment < 16384 || (alignment & (alignment - 1)) != 0 )); then
            echo "libpmaudio requires 16 KB LOAD alignment ($abi: $alignment)" >&2
            exit 1
        fi
    done
done
