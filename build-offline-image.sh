#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "$0")" && pwd)"
cd "$ROOT"

IMAGE_TAG="softx-rskey-offline-builder:v1"
TAR_PATH="$ROOT/rs-key-offline-builder-v1.tar"

echo "[1/3] Checking Docker..."
docker version >/dev/null

echo "[2/3] Building offline builder image ($IMAGE_TAG)..."
echo "      This step runs online once to cache Nix toolchain, patched picotool, and Cargo crates."
docker build -t "$IMAGE_TAG" -f Dockerfile .

echo "[3/3] Exporting portable offline image archive -> $TAR_PATH ..."
docker save -o "$TAR_PATH" "$IMAGE_TAG"

echo
ls -lh "$TAR_PATH"
echo "DONE! Copy $TAR_PATH to your air-gapped machine and load with:"
echo "  docker load -i rs-key-offline-builder-v1.tar"
