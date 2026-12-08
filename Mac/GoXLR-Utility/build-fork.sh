#!/bin/bash
set -euo pipefail

# Build only: does not install, launch, or alter the user's GoXLR profiles.
if [[ $# -lt 2 || $# -gt 3 ]]; then
    echo "Usage: $0 /path/to/w1zardz-goxlr-utility-checkout /new/build-directory [git-ref]" >&2
    exit 2
fi

FORK_SOURCE="$(cd -- "$1" && pwd)"
FORK_REF="${3:-HEAD}"
if [[ -e "$2" ]]; then
    echo "Refusing to overwrite build directory: $2" >&2
    exit 2
fi

git -C "$FORK_SOURCE" cat-file -e "${FORK_REF}^{commit}"
mkdir -p -- "$2/source"
BUILD_ROOT="$(cd -- "$2" && pwd)"
git -C "$FORK_SOURCE" archive "$FORK_REF" | tar -x -C "$BUILD_ROOT/source"
cd -- "$BUILD_ROOT/source"

if ! grep -q "mod tahoe_tests" daemon/src/platform/macos/core_audio.rs; then
    echo "Expected built-in macOS Tahoe CoreAudio discovery in daemon/src/platform/macos/core_audio.rs." >&2
    echo "Use a checkout of w1zardz/goxlr-utility at commit 241d7f9 or newer, or use build-tahoe.sh for upstream v1.2.4." >&2
    exit 1
fi

# An existing Cargo cache may be shared; the sources remain a separate pristine copy.
export CARGO_TARGET_DIR="${GOXLR_CARGO_TARGET_DIR:-$BUILD_ROOT/target}"
cargo build --locked --release --all-features -p goxlr-daemon -p goxlr-client \
    --target aarch64-apple-darwin > "$BUILD_ROOT/build.log" 2>&1 || {
    tail -60 "$BUILD_ROOT/build.log" >&2
    exit 1
}
cargo test --locked --release --all-features -p goxlr-daemon \
    --target aarch64-apple-darwin tahoe_tests > "$BUILD_ROOT/test.log" 2>&1 || {
    tail -60 "$BUILD_ROOT/test.log" >&2
    exit 1
}

mkdir -- "$BUILD_ROOT/artifact"
cp -- "$CARGO_TARGET_DIR/aarch64-apple-darwin/release/goxlr-daemon" "$BUILD_ROOT/artifact/"
cp -- "$CARGO_TARGET_DIR/aarch64-apple-darwin/release/goxlr-client" "$BUILD_ROOT/artifact/"
cp -- LICENSE LICENSE-3RD-PARTY "$BUILD_ROOT/artifact/"
echo "Built daemon: $BUILD_ROOT/artifact/goxlr-daemon"
echo "Built client: $BUILD_ROOT/artifact/goxlr-client"
echo "Build log: $BUILD_ROOT/build.log"
echo "Test log: $BUILD_ROOT/test.log"
