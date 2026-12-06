#!/usr/bin/env python3
"""Parse boards/softx-fido.toml and emit Nix mkFirmware expressions and wipe env."""

from __future__ import annotations

import argparse
import json
from pathlib import Path
import shlex
import sys
import tomllib


def nix_str(value: str) -> str:
    return json.dumps(value)


def nix_path(path: Path) -> str:
    resolved = str(path.resolve())
    if not resolved.startswith("/") or any(c.isspace() for c in resolved):
        raise ValueError(f"Path cannot be formatted as a Nix path literal: {resolved}")
    return resolved


def board_wipe_env(board: dict) -> dict[str, str]:
    led = board.get("led", {})
    flash = board.get("flash", {})

    size_mb = int(flash.get("size_mb", 2))
    led_kind = str(led.get("kind", "gpio"))
    led_pin = int(led.get("pin", 25))

    wipe_env: dict[str, str] = {
        "FLASH_SIZE": f"{size_mb}M",
        "LED_KIND": led_kind,
        "LED_PIN": str(led_pin),
    }
    if "order" in led:
        wipe_env["LED_ORDER"] = str(led["order"])
    return wipe_env


def render_mkfirmware_expr(
    name: str,
    upstream_dir: Path,
    board: dict,
    features: str = "",
) -> str:
    usb = board.get("usb", {})
    led = board.get("led", {})
    presence = board.get("presence", {})
    flash = board.get("flash", {})

    size_mb = int(flash.get("size_mb", 2))
    kvmain_kb = int(flash.get("kvmain_kb", 896))
    led_kind = str(led.get("kind", "gpio"))
    led_pin = int(led.get("pin", 25))
    vidpid = str(usb.get("vidpid", "RSKey"))

    presence_source = str(presence.get("source", "bootsel")).strip().lower()
    if presence_source == "gpio":
        if "pin" not in presence:
            raise ValueError("[presence] source = 'gpio' requires 'pin'")
        presence_pin = str(int(presence["pin"]))
    else:
        presence_pin = "bootsel"

    args = [
        f"  name = {nix_str(name)};",
        f"  vidpid = {nix_str(vidpid)};",
        f"  flashSize = {nix_str(f'{size_mb}M')};",
        f"  kvmain = {nix_str(f'{kvmain_kb}K')};",
        f"  ledKind = {nix_str(led_kind)};",
        f"  ledPin = {led_pin};",
        f"  presencePin = {nix_str(presence_pin)};",
    ]

    if "vid" in usb:
        args.append(f"  usbVid = {nix_str(str(usb['vid']))};")
    if "pid" in usb:
        args.append(f"  usbPid = {nix_str(str(usb['pid']))};")
    if features:
        args.append(f'  cargoFlags = [ "--features" {nix_str(features)} ];')

    args_block = "\n".join(args)
    return (
        "let\n"
        f"  flake = builtins.getFlake {nix_str(str(upstream_dir.resolve()))};\n"
        "  mkFirmware = flake.lib.${builtins.currentSystem}.mkFirmware;\n"
        "in\n"
        "mkFirmware {\n"
        f"{args_block}\n"
        "}\n"
    )


def render_context_expr(upstream_dir: Path) -> str:
    resolved = upstream_dir.resolve()
    upstream_str = nix_str(str(resolved))
    firmware_nix = nix_path(resolved / "nix" / "firmware.nix")
    picotool_nix_path = resolved / "nix" / "picotool.nix"
    if picotool_nix_path.is_file():
        picotool_overlay = (
            f"      (_final: prev: {{ picotool = import {nix_path(picotool_nix_path)} {{ pkgs = prev; }}; }})"
        )
        overlays_block = f"[\n{picotool_overlay}\n    ]"
    else:
        overlays_block = "[ ]"

    return (
        "let\n"
        f"  flake = builtins.getFlake {upstream_str};\n"
        "  system = builtins.currentSystem;\n"
        "  pkgs = import flake.inputs.nixpkgs {\n"
        "    inherit system;\n"
        f"    overlays = {overlays_block};\n"
        "  };\n"
        "  fx = flake.inputs.fenix.packages.${system};\n"
        '  target = "thumbv8m.main-none-eabihf";\n'
        "  toolchain = fx.combine [\n"
        "    fx.stable.toolchain\n"
        "    fx.targets.${target}.stable.rust-std\n"
        "  ];\n"
        f"  fw = import {firmware_nix} {{\n"
        "    inherit pkgs target toolchain;\n"
        "  };\n"
        "in\n"
        "{\n"
        "  inherit system pkgs target toolchain fw;\n"
        "}\n"
    )


def render_picotool_expr() -> str:
    return "(import ./context.nix).pkgs.picotool\n"


def render_rsk_wipe_expr(name: str, board: dict) -> str:
    wipe_env = board_wipe_env(board)
    env_lines = "\n".join(f"    {k} = {nix_str(v)};" for k, v in wipe_env.items())
    return (
        "let\n"
        "  ctx = import ./context.nix;\n"
        "  inherit (ctx) pkgs target toolchain fw;\n"
        "in\n"
        "pkgs.stdenv.mkDerivation (\n"
        "  {\n"
        f"    pname = {nix_str(name)};\n"
        '    version = "0.1.0";\n'
        "    src = fw.firmwareSrc;\n"
        "    inherit (fw) cargoDeps;\n"
        "    nativeBuildInputs = [\n"
        "      pkgs.rustPlatform.cargoSetupHook\n"
        "      toolchain\n"
        "      pkgs.gcc-arm-embedded\n"
        "      pkgs.picotool\n"
        "      pkgs.flip-link\n"
        "    ];\n"
        "    buildPhase = ''\n"
        "      runHook preBuild\n"
        '      export PATH="${toolchain}/lib/rustlib/$(rustc -vV | sed -n \'s/^host: //p\')/bin:$PATH"\n'
        "      export CARGO_NET_OFFLINE=true\n"
        '      remap_config="target.${target}.rustflags=[\\"--remap-path-prefix=$NIX_BUILD_TOP=/build\\",\\"--remap-path-prefix=${toolchain}=/toolchain\\"]"\n'
        '      cargo build --config "$remap_config" --locked --release --target ${target} -p rsk-wipe\n'
        "      runHook postBuild\n"
        "    '';\n"
        "    installPhase = ''\n"
        "      runHook preInstall\n"
        '      mkdir -p "$out"\n'
        f'      cp "target/${{target}}/release/rsk-wipe" "$out/{name}.elf"\n'
        f'      picotool uf2 convert "$out/{name}.elf" -t elf "$out/{name}.uf2"\n'
        "      runHook postInstall\n"
        "    '';\n"
        "    doCheck = false;\n"
        "  }\n"
        "  // {\n"
        f"{env_lines}\n"
        "  }\n"
        ")\n"
    )


def render_env(board: dict) -> str:
    usb = board.get("usb", {})
    led = board.get("led", {})
    presence = board.get("presence", {})
    flash = board.get("flash", {})

    kvmain_kb = int(flash.get("kvmain_kb", 896))

    env_map: dict[str, str] = {
        **board_wipe_env(board),
        "KVMAIN": f"{kvmain_kb}K",
    }

    if "power_pin" in led:
        env_map["LED_POWER_PIN"] = str(led["power_pin"])
    if "max_leds" in led:
        env_map["MAX_LEDS"] = str(led["max_leds"])
    if "manufacturer" in usb:
        env_map["USB_MANUFACTURER"] = str(usb["manufacturer"])
    if "product" in usb:
        env_map["USB_PRODUCT"] = str(usb["product"])
    if str(presence.get("source", "bootsel")).strip().lower() == "gpio" and "active_high" in presence:
        env_map["PRESENCE_ACTIVE_HIGH"] = "1" if bool(presence["active_high"]) else "0"

    usr_led = board.get("usr_led", {})
    if "pin" in usr_led:
        env_map["USR_LED_PIN"] = str(usr_led["pin"])
    if "active_high" in usr_led:
        env_map["USR_LED_ACTIVE_HIGH"] = "1" if bool(usr_led["active_high"]) else "0"

    lines = [f"export {k}={shlex.quote(v)}" for k, v in env_map.items()]
    return "\n".join(lines) + "\n"


def main() -> int:
    parser = argparse.ArgumentParser(description="Render Nix expressions and env from board TOML.")
    parser.add_argument("--board-file", required=True, type=Path)
    parser.add_argument("--upstream-dir", required=True, type=Path)
    parser.add_argument("--work-dir", required=True, type=Path)
    args = parser.parse_args()

    board = tomllib.loads(args.board_file.read_text(encoding="utf-8"))
    args.work_dir.mkdir(parents=True, exist_ok=True)

    (args.work_dir / "default.nix").write_text(
        render_mkfirmware_expr("softx-fido-default", args.upstream_dir, board, features=""),
        encoding="utf-8",
    )
    (args.work_dir / "hardened.nix").write_text(
        render_mkfirmware_expr(
            "softx-fido-hardened",
            args.upstream_dir,
            board,
            features="strong-pin,strict-config",
        ),
        encoding="utf-8",
    )
    (args.work_dir / "context.nix").write_text(
        render_context_expr(args.upstream_dir),
        encoding="utf-8",
    )
    (args.work_dir / "picotool.nix").write_text(
        render_picotool_expr(),
        encoding="utf-8",
    )
    (args.work_dir / "rsk-wipe.nix").write_text(
        render_rsk_wipe_expr("softx-fido-rsk-wipe", board),
        encoding="utf-8",
    )
    (args.work_dir / "board.env").write_text(render_env(board), encoding="utf-8")
    return 0


if __name__ == "__main__":
    sys.exit(main())
