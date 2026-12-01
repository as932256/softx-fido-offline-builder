#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "$0")" && pwd)"
cd "$ROOT"

IMAGE_TAG="softx-rskey-offline-builder:v1"
TAR_PATH="$ROOT/rs-key-offline-builder-v1.tar"
GZ_PATH="$ROOT/rs-key-offline-builder-v1.tar.gz"

mkdir -p "$ROOT/keys" "$ROOT/output"
chmod 700 "$ROOT/keys" 2>/dev/null || true

if [ -z "$(docker images -q "$IMAGE_TAG")" ]; then
    if [ ! -f "$GZ_PATH" ] && [ ! -f "$TAR_PATH" ] && compgen -G "$ROOT/rs-key-offline-builder-v1.tar.gz.part_*" >/dev/null; then
        echo "Reassembling split archive parts into $GZ_PATH ..."
        cat "$ROOT"/rs-key-offline-builder-v1.tar.gz.part_* > "$GZ_PATH"
    fi

    if [ -f "$GZ_PATH" ]; then
        echo "Loading offline image from $GZ_PATH ..."
        docker load -i "$GZ_PATH"
    elif [ -f "$TAR_PATH" ]; then
        echo "Loading offline image from $TAR_PATH ..."
        docker load -i "$TAR_PATH"
    else
        echo "Error: Image $IMAGE_TAG not found locally and no archive ($GZ_PATH / $TAR_PATH) exists." >&2
        exit 1
    fi
fi

echo "Starting SoftX-FIDO / RS-Key Offline Builder Web Console..."
docker compose up -d --no-build
echo "Offline Builder is running at http://127.0.0.1:8765"
