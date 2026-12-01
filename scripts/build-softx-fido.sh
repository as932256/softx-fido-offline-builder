#!/usr/bin/env bash
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
BOARD_FILE="${BOARD_FILE:-$ROOT/boards/softx-fido.toml}"
UPSTREAM_DIR="${UPSTREAM_DIR:-$ROOT/upstream-rs-key}"
OUT_DIR="${OUT_DIR:-$ROOT/dist}"
RELEASE_LABEL="${RELEASE_LABEL:-dev}"

if [ ! -f "$BOARD_FILE" ]; then
  echo "Error: board file not found: $BOARD_FILE" >&2
  exit 1
fi

if [ ! -f "$UPSTREAM_DIR/flake.nix" ]; then
  echo "Error: upstream RS-Key checkout not found at: $UPSTREAM_DIR" >&2
  exit 1
fi

mkdir -p "$OUT_DIR"
TMP_WORK="$(mktemp -d)"
trap 'rm -rf "$TMP_WORK"' EXIT

python3 "$ROOT/scripts/render_nix_config.py" \
  --board-file "$BOARD_FILE" \
  --upstream-dir "$UPSTREAM_DIR" \
  --work-dir "$TMP_WORK"

# Export optional compile-time knobs (e.g., LED_ORDER, USB_PRODUCT) for Nix envOr fallbacks.
# shellcheck source=/dev/null
source "$TMP_WORK/board.env"

cd "$UPSTREAM_DIR"

echo "==> [1/3] Building SoftX-FIDO unsigned default firmware (softx-fido-${RELEASE_LABEL}-default.uf2)"
DEFAULT_OUT="$(nix build --impure --no-link --print-out-paths -f "$TMP_WORK/default.nix")"
cp "$DEFAULT_OUT/softx-fido-default.uf2" "$OUT_DIR/softx-fido-${RELEASE_LABEL}-default.uf2"
chmod 644 "$OUT_DIR/softx-fido-${RELEASE_LABEL}-default.uf2"

echo "==> [2/3] Building SoftX-FIDO unsigned hardened firmware (softx-fido-${RELEASE_LABEL}-hardened.uf2)"
HARDENED_OUT="$(nix build --impure --no-link --print-out-paths -f "$TMP_WORK/hardened.nix")"
cp "$HARDENED_OUT/softx-fido-hardened.uf2" "$OUT_DIR/softx-fido-${RELEASE_LABEL}-hardened.uf2"
chmod 644 "$OUT_DIR/softx-fido-${RELEASE_LABEL}-hardened.uf2"

echo "==> [3/3] Building matching 2 MiB rsk-wipe erase tool (softx-fido-${RELEASE_LABEL}-rsk-wipe.uf2)"
WIPE_UF2="$OUT_DIR/softx-fido-${RELEASE_LABEL}-rsk-wipe.uf2"
nix develop --no-write-lock-file -c bash -c "
  set -euo pipefail
  cargo build --locked --release --target thumbv8m.main-none-eabihf -p rsk-wipe
  picotool uf2 convert target/thumbv8m.main-none-eabihf/release/rsk-wipe -t elf \"$WIPE_UF2\"
"

echo "==> Verifying UF2 outputs with picotool info -a"
nix develop --no-write-lock-file -c bash -c "
  set -euo pipefail
  for uf2 in \
    \"$OUT_DIR/softx-fido-${RELEASE_LABEL}-default.uf2\" \
    \"$OUT_DIR/softx-fido-${RELEASE_LABEL}-hardened.uf2\" \
    \"$OUT_DIR/softx-fido-${RELEASE_LABEL}-rsk-wipe.uf2\"; do
    test -s \"\$uf2\"
    echo \"--- \$(basename \"\$uf2\") ---\"
    picotool info -a \"\$uf2\"
  done
"

(
  cd "$OUT_DIR"
  sha256sum ./*.uf2 > SHA256SUMS.txt
)

ls -lh "$OUT_DIR"
cat "$OUT_DIR/SHA256SUMS.txt"
