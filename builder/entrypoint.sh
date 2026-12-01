#!/usr/bin/env bash
set -euo pipefail

# Load pre-evaluated Nix devShell toolchain (rustc 1.99.1, patched picotool, arm-none-eabi-gcc, flip-link, openssl, rskPython)
set +u
source "${RSK_DEV_ENV:-/opt/rsk-dev-env.sh}"
set -u

mkdir -p "${TMPDIR:-/tmp}"
export CARGO_HOME="${CARGO_HOME:-/opt/cargo-home}"
export RSK_SOURCE_DIR="${RSK_SOURCE_DIR:-/opt/rs-key}"
export RSK_CACHE_TARGET="${RSK_CACHE_TARGET:-/opt/cache-target}"
export RSK_WORK_DIR="${RSK_WORK_DIR:-/opt/work}"
export RSK_KEYS_DIR="${RSK_KEYS_DIR:-/data/keys}"
export RSK_OUTPUT_DIR="${RSK_OUTPUT_DIR:-/data/output}"

mkdir -p "$RSK_KEYS_DIR" "$RSK_OUTPUT_DIR" "$RSK_WORK_DIR"
chmod 700 "$RSK_KEYS_DIR" 2>/dev/null || true

# Seed incremental target cache once so first build completes quickly
if [ ! -d "$RSK_WORK_DIR/target/trustzone" ] && [ -d "$RSK_CACHE_TARGET" ]; then
    echo "[entrypoint] Initializing warmed offline build cache..."
    cp -a "$RSK_CACHE_TARGET" "$RSK_WORK_DIR/target"
fi

cmd="${1:-web}"
if [ "$#" -gt 0 ]; then
    shift
fi

case "$cmd" in
    web)
        exec python3 /opt/builder/server.py "$@"
        ;;
    cli)
        exec python3 /opt/builder/build_and_sign.py "$@"
        ;;
    rsk)
        cd "$RSK_SOURCE_DIR"
        exec rsk "$@"
        ;;
    shell|bash)
        cd "$RSK_SOURCE_DIR"
        exec bash "$@"
        ;;
    *)
        exec "$cmd" "$@"
        ;;
esac
