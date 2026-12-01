#!/usr/bin/env bash
set -euo pipefail

# Lightweight local Secure Boot signer for SoftX-FIDO unsigned .elf artifacts.
# Requires: openssl and RS-Key's ECDSA-patched picotool (e.g. via `nix develop` or `nix shell`
# from https://github.com/TheMaxMur/RS-Key, because stock picotool has an ECDSA DER padding bug).

usage() {
  cat <<'EOF'
Usage:
  scripts/sign-local.sh --firmware <unsigned-firmware.elf> [options]

Options:
  --firmware <path>   Required: unsigned partitioned firmware .elf downloaded from Releases
  --wipe <path>       Optional: unsigned rsk-wipe .elf downloaded from Releases
  --key <path>        secp256k1 private key PEM (default: ./secrets/secure_boot_key.pem;
                      auto-generated if missing)
  --out-dir <dir>     Output directory (default: ./signed)
  --major <n>         Image major version (default: 1)
  --minor <n>         Image minor version (default: 0)
  --rollback <n>      Anti-rollback floor version (default: 1; pass 0 to omit --rollback)
  -h, --help          Show this help
EOF
}

FIRMWARE_ELF=""
WIPE_ELF=""
KEY_PATH="./secrets/secure_boot_key.pem"
OUT_DIR="./signed"
MAJOR="1"
MINOR="0"
ROLLBACK="1"

while [ "$#" -gt 0 ]; do
  case "$1" in
    --firmware) FIRMWARE_ELF="${2:-}"; shift 2 ;;
    --wipe) WIPE_ELF="${2:-}"; shift 2 ;;
    --key) KEY_PATH="${2:-}"; shift 2 ;;
    --out-dir) OUT_DIR="${2:-}"; shift 2 ;;
    --major) MAJOR="${2:-}"; shift 2 ;;
    --minor) MINOR="${2:-}"; shift 2 ;;
    --rollback) ROLLBACK="${2:-}"; shift 2 ;;
    -h|--help) usage; exit 0 ;;
    *) echo "Unknown option: $1" >&2; usage >&2; exit 2 ;;
  esac
done

if [ -z "$FIRMWARE_ELF" ] || [ ! -f "$FIRMWARE_ELF" ]; then
  echo "Error: --firmware <path> is required and must exist." >&2
  usage >&2
  exit 1
fi

if [[ "$FIRMWARE_ELF" != *.elf ]]; then
  echo "Error: --firmware must be an .elf file (sealing UF2 directly can leave unsigned metadata active)." >&2
  exit 1
fi

if [ -n "$WIPE_ELF" ] && [ ! -f "$WIPE_ELF" ]; then
  echo "Error: --wipe file not found: $WIPE_ELF" >&2
  exit 1
fi

for tool in openssl picotool; do
  if ! command -v "$tool" >/dev/null 2>&1; then
    echo "Error: '$tool' not found in PATH." >&2
    if [ "$tool" = "picotool" ]; then
      echo "Hint: run inside RS-Key's Nix devshell to get the ECDSA-patched picotool:" >&2
      echo "  nix develop github:TheMaxMur/RS-Key -c $0 --firmware \"$FIRMWARE_ELF\" ..." >&2
    fi
    exit 1
  fi
done

mkdir -p "$(dirname "$KEY_PATH")" "$OUT_DIR"

if [ ! -f "$KEY_PATH" ]; then
  echo "==> Generating new secp256k1 Secure Boot private key: $KEY_PATH"
  openssl ecparam -genkey -name secp256k1 -noout -out "$KEY_PATH"
  chmod 600 "$KEY_PATH"
  echo "    IMPORTANT: Back up $KEY_PATH offline before enabling OTP Secure Boot!"
else
  echo "==> Reusing existing signing key: $KEY_PATH"
fi

PUB_PEM="$OUT_DIR/secure_boot_pub.pem"
openssl ec -in "$KEY_PATH" -pubout -out "$PUB_PEM" 2>/dev/null

SEAL_VER_ARGS=(--major "$MAJOR" --minor "$MINOR")
if [ "$ROLLBACK" != "0" ]; then
  SEAL_VER_ARGS+=(--rollback "$ROLLBACK")
fi

FW_SIGNED_ELF="$OUT_DIR/firmware-signed.elf"
FW_SIGNED_UF2="$OUT_DIR/firmware-signed.uf2"
OTP_JSON="$OUT_DIR/otp_secureboot.json"

echo "==> Sealing firmware ELF -> $FW_SIGNED_UF2"
picotool seal --sign --hash "$FIRMWARE_ELF" -t elf \
  "$FW_SIGNED_ELF" -t elf "$KEY_PATH" "$OTP_JSON" "${SEAL_VER_ARGS[@]}"
picotool uf2 convert "$FW_SIGNED_ELF" -t elf "$FW_SIGNED_UF2"

verify_signed_uf2() {
  local uf2="$1"
  local info
  info="$(picotool info -a "$uf2")"
  printf '%s\n' "$info"
  if ! printf '%s\n' "$info" | grep -qE "hash:[[:space:]]+verified"; then
    echo "Error: $uf2 failed hash verification!" >&2
    exit 1
  fi
  if ! printf '%s\n' "$info" | grep -qE "signature:[[:space:]]+verified"; then
    echo "Error: $uf2 failed signature verification!" >&2
    exit 1
  fi
}

echo "==> Verifying signed firmware UF2"
verify_signed_uf2 "$FW_SIGNED_UF2"

if [ -n "$WIPE_ELF" ]; then
  WIPE_SIGNED_ELF="$OUT_DIR/rsk-wipe-signed.elf"
  WIPE_SIGNED_UF2="$OUT_DIR/rsk-wipe-signed.uf2"
  echo "==> Sealing rsk-wipe ELF -> $WIPE_SIGNED_UF2"
  picotool seal --sign --hash "$WIPE_ELF" -t elf \
    "$WIPE_SIGNED_ELF" -t elf "$KEY_PATH" "${SEAL_VER_ARGS[@]}"
  picotool uf2 convert "$WIPE_SIGNED_ELF" -t elf "$WIPE_SIGNED_UF2"
  echo "==> Verifying signed rsk-wipe UF2"
  verify_signed_uf2 "$WIPE_SIGNED_UF2"
fi

(
  cd "$OUT_DIR"
  sha256sum ./*.uf2 ./*.json > SHA256SUMS.txt
)

echo
echo "Done! Signed artifacts in: $OUT_DIR"
ls -lh "$OUT_DIR"
