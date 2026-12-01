FROM nixos/nix:latest

LABEL org.opencontainers.image.title="SoftX-FIDO / RS-Key Offline Builder"
LABEL org.opencontainers.image.description="Air-gapped Nix + Cargo offline firmware compiler and Secure Boot signer for RS-Key / SoftX-FIDO"

# Configure Nix for container builds (enable flakes, disable sandbox inside unprivileged container)
RUN mkdir -p /etc/nix /opt/nix-profiles /opt/cargo-home /opt/cargo-vendor /opt/cache-target /opt/work /opt/builder /data/keys /data/output && \
    printf "experimental-features = nix-command flakes\nfilter-syscalls = false\nsandbox = false\n" > /etc/nix/nix.conf

WORKDIR /opt/rs-key
COPY rs-key/ /opt/rs-key/

# 1. Materialize & pin the slim offlineBuilder Nix devShell closure (rustc 1.99.1, patched picotool, arm-none-eabi-gcc, flip-link, openssl, rskPython)
# 2. Capture the post-shellHook exported environment (including rust-lld sysroot PATH) so offline runtime works instantaneously
RUN nix develop /opt/rs-key#offlineBuilder --profile /nix/var/nix/profiles/rsk-offline-builder --command bash -c \
    'export -p | grep -vE "^declare -x (PWD|OLDPWD|SHLVL|_)=" > /opt/rsk-dev-env.sh'

# 3. Normalize script line endings using Nix-provided find/sed, vendor all crates, and enforce offline Cargo
RUN bash -lc 'set -euo pipefail; \
    set +u; source /opt/rsk-dev-env.sh; set -u; \
    find /opt/rs-key/scripts -type f -name "*.sh" -exec sed -i "s/\x0d//g" {} +; \
    chmod +x /opt/rs-key/scripts/*.sh; \
    mkdir -p "${TMPDIR:-/tmp}"; \
    for ca in "${NIX_SSL_CERT_FILE:-}" /etc/ssl/certs/ca-certificates.crt /etc/ssl/certs/ca-bundle.crt; do \
      if [ -n "$ca" ] && [ -f "$ca" ]; then export CARGO_HTTP_CAINFO="$ca"; export SSL_CERT_FILE="$ca"; break; fi; \
    done; \
    export CARGO_HOME=/opt/cargo-home; \
    cd /opt/rs-key; \
    python3 -c "import subprocess; out = subprocess.check_output([\"cargo\", \"vendor\", \"--locked\", \"/opt/cargo-vendor\"], text=True); i = out.find(\"[source.\"); assert i != -1, out; open(\"/opt/cargo-home/config.toml\", \"w\").write(out[i:] + \"\\n[net]\\noffline = true\\n\")"'

# 4. Pre-warm build cache for SoftX-FIDO and verify offline compilation + ECDSA ELF signing work end-to-end
RUN bash -lc 'set -euo pipefail; \
    set +u; source /opt/rsk-dev-env.sh; set -u; \
    mkdir -p "${TMPDIR:-/tmp}"; \
    export CARGO_HOME=/opt/cargo-home; \
    cd /opt/rs-key; \
    BOARD=softx-fido bash scripts/build.sh --offline --target-dir /opt/cache-target; \
    BOARD=softx-fido cargo build --offline --locked --release --target thumbv8m.main-none-eabihf --target-dir /opt/cache-target/wipe -p rsk-wipe; \
    tmpd=$(mktemp -d); \
    openssl ecparam -genkey -name secp256k1 -noout -out "$tmpd/test.pem"; \
    picotool seal --sign --hash /opt/cache-target/trustzone/combined.elf -t elf "$tmpd/signed.elf" -t elf "$tmpd/test.pem" "$tmpd/otp.json" --major 1 --minor 0 --rollback 1; \
    picotool uf2 convert "$tmpd/signed.elf" -t elf "$tmpd/signed.uf2"; \
    picotool info -a "$tmpd/signed.uf2" | grep -qE "signature:[[:space:]]+verified"; \
    rm -rf "$tmpd"'

COPY builder/ /opt/builder/
RUN bash -lc 'set -euo pipefail; \
    set +u; source /opt/rsk-dev-env.sh; set -u; \
    sed -i "s/\x0d//g" /opt/builder/entrypoint.sh; \
    chmod +x /opt/builder/entrypoint.sh /opt/builder/*.py'

ENV RSK_SOURCE_DIR=/opt/rs-key \
    RSK_DEV_ENV=/opt/rsk-dev-env.sh \
    CARGO_HOME=/opt/cargo-home \
    RSK_CACHE_TARGET=/opt/cache-target \
    RSK_WORK_DIR=/opt/work \
    RSK_KEYS_DIR=/data/keys \
    RSK_OUTPUT_DIR=/data/output \
    RSK_BIND_HOST=0.0.0.0 \
    RSK_PORT=8765

EXPOSE 8765
VOLUME ["/data/keys", "/data/output"]

ENTRYPOINT ["/opt/builder/entrypoint.sh"]
CMD ["web"]
