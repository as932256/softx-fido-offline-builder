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

echo "==> [1/3] Building SoftX-FIDO unsigned default firmware (.uf2 + .elf)"
DEFAULT_OUT="$(nix build --impure --no-link --print-out-paths -f "$TMP_WORK/default.nix")"
cp "$DEFAULT_OUT/softx-fido-default.uf2" "$OUT_DIR/softx-fido-${RELEASE_LABEL}-default.uf2"
cp "$DEFAULT_OUT/softx-fido-default.elf" "$OUT_DIR/softx-fido-${RELEASE_LABEL}-default.elf"
chmod 644 \
  "$OUT_DIR/softx-fido-${RELEASE_LABEL}-default.uf2" \
  "$OUT_DIR/softx-fido-${RELEASE_LABEL}-default.elf"

echo "==> [2/3] Building SoftX-FIDO unsigned hardened firmware (.uf2 + .elf)"
HARDENED_OUT="$(nix build --impure --no-link --print-out-paths -f "$TMP_WORK/hardened.nix")"
cp "$HARDENED_OUT/softx-fido-hardened.uf2" "$OUT_DIR/softx-fido-${RELEASE_LABEL}-hardened.uf2"
cp "$HARDENED_OUT/softx-fido-hardened.elf" "$OUT_DIR/softx-fido-${RELEASE_LABEL}-hardened.elf"
chmod 644 \
  "$OUT_DIR/softx-fido-${RELEASE_LABEL}-hardened.uf2" \
  "$OUT_DIR/softx-fido-${RELEASE_LABEL}-hardened.elf"

echo "==> [3/3] Building matching 2 MiB rsk-wipe erase tool (.uf2 + .elf)"
WIPE_ELF="$OUT_DIR/softx-fido-${RELEASE_LABEL}-rsk-wipe.elf"
WIPE_UF2="$OUT_DIR/softx-fido-${RELEASE_LABEL}-rsk-wipe.uf2"
nix develop --no-write-lock-file -c bash -c "
  set -euo pipefail
  cargo build --locked --release --target thumbv8m.main-none-eabihf -p rsk-wipe
  cp target/thumbv8m.main-none-eabihf/release/rsk-wipe \"$WIPE_ELF\"
  chmod 644 \"$WIPE_ELF\"
  picotool uf2 convert \"$WIPE_ELF\" -t elf \"$WIPE_UF2\"
  chmod 644 \"$WIPE_UF2\"
"

echo "==> Verifying UF2 and ELF outputs with picotool info -a"
nix develop --no-write-lock-file -c bash -c "
  set -euo pipefail
  for artifact in \
    \"$OUT_DIR/softx-fido-${RELEASE_LABEL}-default.uf2\" \
    \"$OUT_DIR/softx-fido-${RELEASE_LABEL}-default.elf\" \
    \"$OUT_DIR/softx-fido-${RELEASE_LABEL}-hardened.uf2\" \
    \"$OUT_DIR/softx-fido-${RELEASE_LABEL}-hardened.elf\" \
    \"$OUT_DIR/softx-fido-${RELEASE_LABEL}-rsk-wipe.uf2\" \
    \"$OUT_DIR/softx-fido-${RELEASE_LABEL}-rsk-wipe.elf\"; do
    test -s \"\$artifact\"
    echo \"--- \$(basename \"\$artifact\") ---\"
    picotool info -a \"\$artifact\"
  done
"

(
  cd "$OUT_DIR"
  sha256sum ./*.uf2 ./*.elf > SHA256SUMS.txt
)

ls -lh "$OUT_DIR"
cat "$OUT_DIR/SHA256SUMS.txt"
