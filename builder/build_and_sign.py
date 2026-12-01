#!/usr/bin/env python3
"""Offline RS-Key / SoftX-FIDO firmware builder, ECDSA signer, and OTP provisioning generator."""

from __future__ import annotations

import argparse
from dataclasses import dataclass, field
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import stat
import subprocess
import tempfile
import threading
from typing import Callable, Optional
import zipfile

RSK_SOURCE_DIR = Path(os.environ.get("RSK_SOURCE_DIR", "/opt/rs-key"))
RSK_WORK_DIR = Path(os.environ.get("RSK_WORK_DIR", "/opt/work"))
RSK_KEYS_DIR = Path(os.environ.get("RSK_KEYS_DIR", "/data/keys"))
RSK_OUTPUT_DIR = Path(os.environ.get("RSK_OUTPUT_DIR", "/data/output"))

ALLOWED_FEATURES = {
    "strong-pin": "要求 FIDO PIN 至少 6 位并拒绝常见弱 PIN",
    "strict-config": "禁用未授权配置写入（需要触碰/PIN 授权）",
    "always-uv": "默认启用 CTAP 2.1 alwaysUv（所有认证强制用户验证）",
    "strict-up": "静默探测也要求物理触碰确认",
    "fips-profile": "FIPS 风格策略（强 PIN、禁用 secp256k1、禁止种子导出等）",
    "advertise-pqc": "在 getInfo 中广播 ML-DSA 后量子算法（部分旧浏览器可能不兼容）",
    "largeblob-ext": "启用 CTAP 2.3 每凭证 largeBlob 扩展",
    "preview-sign": "启用实验性 previewSign 扩展",
    "display": "启用受信任显示屏交互（需配合 display 板卡与 LED_KIND=none）",
    "no-touch": "仅测试用：自动跳过物理按键触碰确认（生产环境切勿开启！）",
}

ALLOWED_VIDPID_PRESETS = [
    "RSKey",
    "Pico",
    "Dev",
    "Yubikey5",
    "YubikeyNeo",
    "YubiHSM",
    "NitroHSM",
    "NitroFIDO2",
    "NitroStart",
    "NitroPro",
    "Nitro3",
    "Gnuk",
    "GnuPG",
]

ALLOWED_LED_KINDS = ["ws2812", "gpio", "pimoroni", "rgb_gpio", "none"]
ALLOWED_LED_ORDERS = ["rgb", "grb"]
KEY_NAME_RE = re.compile(r"^[a-zA-Z0-9_-]{1,48}$")
FW_VERSION_RE = re.compile(r"^\d{1,3}(?:\.\d{1,3}){0,2}$")
HEX16_RE = re.compile(r"^(?:0x)?[0-9a-fA-F]{1,4}$")

BUILD_LOCK = threading.Lock()


class ValidationError(ValueError):
    """Raised when build or key parameters fail safety validation."""


def parse_size_bytes(raw: str, name: str) -> int:
    s = raw.strip().lower()
    mult = 1
    if s.endswith("mb"):
        mult = 1024 * 1024
        s = s[:-2]
    elif s.endswith("m"):
        mult = 1024 * 1024
        s = s[:-1]
    elif s.endswith("kb"):
        mult = 1024
        s = s[:-2]
    elif s.endswith("k"):
        mult = 1024
        s = s[:-1]
    s = s.strip()
    try:
        val = int(s, 16) if s.startswith("0x") else int(s, 10)
    except ValueError as exc:
        raise ValidationError(f"{name}={raw!r} 不是合法大小格式（例如 2M / 896K）") from exc
    out = val * mult
    if out <= 0 or out % 4096 != 0:
        raise ValidationError(f"{name}={raw!r} 必须为 4096 字节（4 KiB 扇区）的整数倍")
    return out


def parse_board_toml(path: Path) -> dict:
    data: dict = {"name": path.stem, "description": "", "raw": {}}
    lines = path.read_text(encoding="utf-8").splitlines()
    comments = []
    sec = ""
    for line in lines:
        stripped = line.strip()
        if not stripped:
            continue
        if stripped.startswith("#"):
            text = stripped.lstrip("#").strip()
            if text and not text.startswith("SPDX-") and not text.startswith("Copyright"):
                comments.append(text)
            continue
        if stripped.startswith("[") and stripped.endswith("]"):
            sec = stripped[1:-1].strip()
            data["raw"].setdefault(sec, {})
            continue
        if "=" in stripped:
            k, v = stripped.split("=", 1)
            v = v.split("#", 1)[0].strip().strip('"')
            data["raw"].setdefault(sec, {})[k.strip()] = v
    data["description"] = " ".join(comments[:3])
    return data


def list_boards() -> list[dict]:
    boards_dir = RSK_SOURCE_DIR / "firmware" / "boards"
    if not boards_dir.is_dir():
        return []
    items = [parse_board_toml(p) for p in sorted(boards_dir.glob("*.toml"))]
    items.sort(key=lambda b: (0 if b["name"] == "softx-fido" else 1, b["name"]))
    return items


def _ensure_safe_key_name(key_name: str) -> str:
    if not KEY_NAME_RE.match(key_name):
        raise ValidationError("密钥名称仅允许 1-48 位字母、数字、下划线或短横线")
    return key_name


def _key_dir(key_name: str) -> Path:
    safe = _ensure_safe_key_name(key_name)
    return RSK_KEYS_DIR / safe


def _is_encrypted_pem(pem_text: str) -> bool:
    return "BEGIN ENCRYPTED PRIVATE KEY" in pem_text or "Proc-Type: 4,ENCRYPTED" in pem_text


def _sha256_file(path: Path) -> str:
    h = hashlib.sha256()
    with path.open("rb") as f:
        while chunk := f.read(65536):
            h.update(chunk)
    return h.hexdigest()


def _pub_der_sha256(pub_pem_path: Path) -> str:
    proc = subprocess.run(
        ["openssl", "ec", "-pubin", "-in", str(pub_pem_path), "-outform", "DER"],
        capture_output=True,
        check=False,
    )
    if proc.returncode != 0:
        return ""
    return hashlib.sha256(proc.stdout).hexdigest()


def list_keys() -> list[dict]:
    RSK_KEYS_DIR.mkdir(parents=True, exist_ok=True)
    result = []
    for entry in sorted(RSK_KEYS_DIR.iterdir()):
        if not entry.is_dir():
            continue
        priv = entry / "secure_boot_key.pem"
        pub = entry / "secure_boot_pub.pem"
        otp_json = entry / "otp_secureboot.json"
        meta_file = entry / "meta.json"
        if not priv.is_file():
            continue
        pem_text = priv.read_text(encoding="utf-8", errors="ignore")
        encrypted = _is_encrypted_pem(pem_text)
        meta = {}
        if meta_file.is_file():
            try:
                meta = json.loads(meta_file.read_text(encoding="utf-8"))
            except json.JSONDecodeError:
                meta = {}
        bootkey0_hex = ""
        if otp_json.is_file():
            try:
                otp_data = json.loads(otp_json.read_text(encoding="utf-8"))
                fp = otp_data.get("bootkey0")
                if isinstance(fp, list):
                    bootkey0_hex = bytes(fp).hex()
            except Exception:
                pass
        result.append(
            {
                "name": entry.name,
                "encrypted": encrypted,
                "has_public": pub.is_file(),
                "has_otp_json": otp_json.is_file(),
                "bootkey0_hex": bootkey0_hex,
                "pub_der_sha256": meta.get("pub_der_sha256") or (_pub_der_sha256(pub) if pub.is_file() else ""),
                "created_at": meta.get("created_at", ""),
            }
        )
    return result


def generate_key(key_name: str, passphrase: str = "", overwrite: bool = False) -> dict:
    kdir = _key_dir(key_name)
    priv = kdir / "secure_boot_key.pem"
    pub = kdir / "secure_boot_pub.pem"
    meta_path = kdir / "meta.json"
    if kdir.exists() and priv.exists() and not overwrite:
        raise ValidationError(f"密钥 '{key_name}' 已存在，请更换名称或显式勾选覆盖")
    kdir.mkdir(parents=True, exist_ok=True)
    os.chmod(kdir, 0o700)

    gen = subprocess.run(
        ["openssl", "ecparam", "-genkey", "-name", "secp256k1", "-noout"],
        capture_output=True,
        check=False,
    )
    if gen.returncode != 0:
        raise RuntimeError(f"OpenSSL 生成 secp256k1 密钥失败: {gen.stderr.decode(errors='ignore')}")

    if passphrase:
        env = os.environ.copy()
        env["RSK_KEY_PASS"] = passphrase
        enc = subprocess.run(
            [
                "openssl",
                "pkcs8",
                "-topk8",
                "-v2",
                "aes-256-cbc",
                "-iter",
                "600000",
                "-passout",
                "env:RSK_KEY_PASS",
                "-out",
                str(priv),
            ],
            input=gen.stdout,
            env=env,
            capture_output=True,
            check=False,
        )
        if enc.returncode != 0:
            raise RuntimeError("PKCS#8 加密私钥失败")
    else:
        fd = os.open(priv, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
        with os.fdopen(fd, "wb") as f:
            f.write(gen.stdout)
    os.chmod(priv, 0o600)

    env = os.environ.copy()
    pub_cmd = ["openssl", "ec", "-in", str(priv), "-pubout", "-out", str(pub)]
    if passphrase:
        env["RSK_KEY_PASS"] = passphrase
        pub_cmd.extend(["-passin", "env:RSK_KEY_PASS"])
    pub_res = subprocess.run(pub_cmd, env=env, capture_output=True, check=False)
    if pub_res.returncode != 0:
        raise RuntimeError("提取公钥失败")

    meta = {
        "name": key_name,
        "curve": "secp256k1",
        "encrypted": bool(passphrase),
        "pub_der_sha256": _pub_der_sha256(pub),
        "created_at": datetime.now(timezone.utc).isoformat(),
    }
    meta_path.write_text(json.dumps(meta, indent=2, ensure_ascii=False), encoding="utf-8")
    return meta


def import_key(key_name: str, pem_content: str, passphrase: str = "", overwrite: bool = False) -> dict:
    kdir = _key_dir(key_name)
    priv = kdir / "secure_boot_key.pem"
    pub = kdir / "secure_boot_pub.pem"
    meta_path = kdir / "meta.json"
    if not pem_content or "PRIVATE KEY" not in pem_content:
        raise ValidationError("导入的 PEM 内容无效：未找到 PRIVATE KEY 头")
    if kdir.exists() and priv.exists() and not overwrite:
        raise ValidationError(f"密钥 '{key_name}' 已存在，请更换名称或勾选覆盖")

    encrypted = _is_encrypted_pem(pem_content)
    if encrypted and not passphrase:
        raise ValidationError("导入的是加密 PEM 私钥，必须提供口令用于校验与提取公钥")

    with tempfile.TemporaryDirectory() as td:
        tmp_priv = Path(td) / "import.pem"
        tmp_priv.write_text(pem_content.strip() + "\n", encoding="utf-8")
        env = os.environ.copy()
        check_cmd = ["openssl", "ec", "-in", str(tmp_priv), "-noout", "-text"]
        if encrypted:
            env["RSK_KEY_PASS"] = passphrase
            check_cmd.extend(["-passin", "env:RSK_KEY_PASS"])
        chk = subprocess.run(check_cmd, env=env, capture_output=True, check=False)
        if chk.returncode != 0:
            raise ValidationError("无法解析私钥或口令错误（仅支持 EC secp256k1 私钥）")
        text_out = chk.stdout.decode(errors="ignore")
        if "secp256k1" not in text_out:
            raise ValidationError("私钥曲线不是 secp256k1（RP2350 Secure Boot 要求 secp256k1）")

        kdir.mkdir(parents=True, exist_ok=True)
        os.chmod(kdir, 0o700)
        fd = os.open(priv, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
        with os.fdopen(fd, "w", encoding="utf-8") as f:
            f.write(pem_content.strip() + "\n")
        os.chmod(priv, 0o600)

        pub_cmd = ["openssl", "ec", "-in", str(priv), "-pubout", "-out", str(pub)]
        if encrypted:
            pub_cmd.extend(["-passin", "env:RSK_KEY_PASS"])
        pub_res = subprocess.run(pub_cmd, env=env, capture_output=True, check=False)
        if pub_res.returncode != 0:
            raise RuntimeError("提取导入私钥的公钥失败")

    meta = {
        "name": key_name,
        "curve": "secp256k1",
        "encrypted": encrypted,
        "pub_der_sha256": _pub_der_sha256(pub),
        "created_at": datetime.now(timezone.utc).isoformat(),
    }
    meta_path.write_text(json.dumps(meta, indent=2, ensure_ascii=False), encoding="utf-8")
    return meta


@dataclass
class BuildConfig:
    board: str = "softx-fido"
    features: list[str] = field(default_factory=list)
    vidpid: str = "RSKey"
    usb_vid: str = ""
    usb_pid: str = ""
    usb_manufacturer: str = ""
    usb_product: str = ""
    fw_version: str = "5.8.0"
    flash_size: str = ""
    kvmain: str = ""
    led_kind: str = ""
    led_pin: str = ""
    led_order: str = ""
    presence_source: str = ""
    presence_pin: str = ""
    presence_active_high: bool = False
    sign_enabled: bool = True
    key_name: str = "softx-default"
    passphrase: str = ""
    major: int = 1
    minor: int = 0
    rollback: int = 1
    build_wipe: bool = True

    def validate(self) -> dict:
        boards = {b["name"]: b for b in list_boards()}
        if self.board not in boards:
            raise ValidationError(f"未知板卡 {self.board!r}，可选: {', '.join(sorted(boards))}")
        board_meta = boards[self.board]["raw"]

        for feat in self.features:
            if feat not in ALLOWED_FEATURES:
                raise ValidationError(f"不允许的 Cargo feature: {feat!r}")

        if self.vidpid and self.vidpid not in ALLOWED_VIDPID_PRESETS:
            raise ValidationError(f"未知 VIDPID 预设 {self.vidpid!r}")

        for label, val in [("usb_vid", self.usb_vid), ("usb_pid", self.usb_pid)]:
            if val:
                if not HEX16_RE.match(val.strip()):
                    raise ValidationError(f"{label}={val!r} 必须为 16 位十六进制（如 0x1209）")

        for label, val in [("usb_manufacturer", self.usb_manufacturer), ("usb_product", self.usb_product)]:
            if val:
                if any(ord(c) < 32 for c in val):
                    raise ValidationError(f"{label} 包含非法控制字符")
                if len(val.encode("utf-8")) > 32:
                    raise ValidationError(f"{label} 长度超过 32 字节限制（USB_STR_MAX）")

        if self.fw_version:
            if not FW_VERSION_RE.match(self.fw_version.strip()):
                raise ValidationError(f"FW_VERSION={self.fw_version!r} 格式必须为 X.Y.Z")
            for p in self.fw_version.strip().split("."):
                if not (0 <= int(p) <= 255):
                    raise ValidationError("FW_VERSION 每段数值必须在 0..=255 之间")

        eff_flash = self.flash_size.strip() or (f"{board_meta.get('flash', {}).get('size_mb', '4')}M")
        eff_kv = self.kvmain.strip() or (f"{board_meta.get('flash', {}).get('kvmain_kb', '1408')}K")
        flash_bytes = parse_size_bytes(eff_flash, "FLASH_SIZE")
        kv_bytes = parse_size_bytes(eff_kv, "KVMAIN")
        if flash_bytes > 16 * 1024 * 1024:
            raise ValidationError("FLASH_SIZE 不得超过 16M")
        if kv_bytes < 128 * 1024:
            raise ValidationError("KVMAIN 不得小于 128K")
        usable = min(flash_bytes, 0xFFF_000)
        kvcnt = 128 * 1024
        if usable <= kv_bytes + kvcnt or (usable - kv_bytes - kvcnt) < 1024 * 1024:
            raise ValidationError(
                f"FLASH_SIZE={eff_flash} 与 KVMAIN={eff_kv} 留给固件代码的空间不足 1 MiB（2M Flash 请用 KVMAIN=896K）"
            )

        eff_led_kind = self.led_kind.strip() or board_meta.get("led", {}).get("kind", "ws2812")
        if eff_led_kind not in ALLOWED_LED_KINDS:
            raise ValidationError(f"LED_KIND={eff_led_kind!r} 不合法")
        if "display" in self.features and eff_led_kind != "none":
            raise ValidationError("启用 display 特性时必须设置 LED_KIND=none")

        if self.led_pin.strip():
            try:
                lp = int(self.led_pin.strip())
            except ValueError as exc:
                raise ValidationError("LED_PIN 必须为数字 0..=29") from exc
            if not (0 <= lp <= 29):
                raise ValidationError("LED_PIN 超出 RP2350A 范围 (0..=29)")

        if self.led_order.strip() and self.led_order.strip().lower() not in ALLOWED_LED_ORDERS:
            raise ValidationError("LED_ORDER 仅支持 rgb 或 grb")

        eff_pres = self.presence_source.strip().lower() or board_meta.get("presence", {}).get("source", "bootsel").lower()
        if eff_pres not in ("bootsel", "gpio"):
            raise ValidationError("PRESENCE_SOURCE 仅支持 bootsel 或 gpio")
        if eff_pres == "gpio":
            if "display" in self.features:
                raise ValidationError("启用 display 特性时不能使用 GPIO PRESENCE_PIN")
            pin_str = self.presence_pin.strip() or board_meta.get("presence", {}).get("pin", "")
            try:
                pp = int(pin_str)
            except ValueError as exc:
                raise ValidationError("使用 GPIO 在场按键时必须指定有效的 PRESENCE_PIN (0..=29)") from exc
            if not (0 <= pp <= 29):
                raise ValidationError("PRESENCE_PIN 超出 RP2350A 范围 (0..=29)")

        if self.sign_enabled:
            _ensure_safe_key_name(self.key_name)
            if not (0 <= self.major <= 65535 and 0 <= self.minor <= 65535):
                raise ValidationError("镜像版本号 major / minor 必须在 0..=65535")
            if not (0 <= self.rollback <= 47):
                raise ValidationError("防回滚版本号 rollback 必须在 0..=47（0 表示暂不写入防回滚版本；47 为默认 OTP 上限）")

        return {
            "eff_flash": eff_flash,
            "eff_kv": eff_kv,
            "eff_led_kind": eff_led_kind,
            "eff_pres": eff_pres,
        }


def _shred_file(path: Path) -> None:
    if not path.exists():
        return
    try:
        size = path.stat().st_size
        with path.open("r+b") as f:
            f.seek(0)
            f.write(b"\x00" * size)
            f.flush()
            os.fsync(f.fileno())
    finally:
        path.unlink(missing_ok=True)


def _ram_temp_dir() -> str | None:
    shm = Path("/dev/shm")
    if shm.is_dir() and os.access(shm, os.W_OK):
        return str(shm)
    return None


def _verify_partition_fence(elf_path: Path, log: Callable[[str], None]) -> None:
    nm = subprocess.run(
        ["arm-none-eabi-nm", str(elf_path)],
        capture_output=True,
        text=True,
        check=False,
    )
    if nm.returncode != 0:
        raise RuntimeError(f"arm-none-eabi-nm 读取符号失败: {nm.stderr}")
    kv_start = kv_end = None
    for line in nm.stdout.splitlines():
        parts = line.split()
        if len(parts) >= 3:
            if parts[2] == "__kvmain_start":
                kv_start = parts[0].zfill(8)[-8:]
            elif parts[2] == "__kvcnt_end":
                kv_end = parts[0].zfill(8)[-8:]
    if not kv_start or not kv_end:
        raise RuntimeError("ELF 缺少 __kvmain_start / __kvcnt_end 符号")
    want = f"{kv_start}->{kv_end}"

    info = subprocess.run(
        ["picotool", "info", "-a", str(elf_path)],
        capture_output=True,
        text=True,
        check=False,
    )
    txt = info.stdout + info.stderr
    p0 = re.search(r"^\s*partition 0\s+.*$", txt, flags=re.M)
    p1 = re.search(r"^\s*partition 1\s+.*$", txt, flags=re.M)
    if not p0 or "NSBOOT(rw)" not in p0.group(0):
        raise RuntimeError(f"partition 0 未授予 NSBOOT(rw) 权限:\n{txt}")
    if not p1 or "NSBOOT(-)" not in p1.group(0) or want not in p1.group(0):
        raise RuntimeError(f"partition 1 存储隔离范围与 ELF 符号 {want} 不一致:\n{txt}")
    log(f"✓ BOOTSEL 存储隔离分区校验通过: partition 1 = {want} (NSBOOT(-))")


def _run_logged(cmd: list[str], cwd: Path, env: dict[str, str], log: Callable[[str], None]) -> None:
    log(f"$ {' '.join(cmd)}")
    proc = subprocess.Popen(
        cmd,
        cwd=str(cwd),
        env=env,
        stdout=subprocess.PIPE,
        stderr=subprocess.STDOUT,
        text=True,
        bufsize=1,
    )
    assert proc.stdout is not None
    lines: list[str] = []
    for line in proc.stdout:
        clean = line.rstrip("\r\n")
        lines.append(clean)
        log(clean)
    rc = proc.wait()
    if rc != 0:
        tail = "\n".join(lines[-25:])
        raise RuntimeError(f"命令执行失败 (exit={rc}): {' '.join(cmd)}\n{tail}")


def _write_provisioning_bundle(out_dir: Path, cfg: BuildConfig, job_id: str, picotool_report: str) -> None:
    prov = out_dir / "provision"
    prov.mkdir(parents=True, exist_ok=True)
    rb_flag = f"--rollback {cfg.rollback}" if cfg.rollback > 0 else "(未使用 --rollback，保持 floor=0)"
    rb_expected = (
        "预期看到 `SECURE_BOOT_ENABLE: True`、`ROLLBACK_REQUIRED: True` 与 `boot version "
        f"{cfg.rollback}/48`。"
        if cfg.rollback > 0
        else "预期看到 `SECURE_BOOT_ENABLE: True`、`ROLLBACK_REQUIRED: False` 与 `boot version 0/48`。"
    )

    guide = f"""# SoftX-FIDO / RS-Key 安全加密与产线烧录指引

- **构建任务 ID**: `{job_id}`
- **目标板卡**: `{cfg.board}`
- **启用特性**: `{','.join(cfg.features) if cfg.features else '默认（需物理触碰确认 + 存储分区隔离）'}`
- **防回滚策略**: `major={cfg.major}, minor={cfg.minor}` {rb_flag}
- **USB 身份**: `VIDPID={cfg.vidpid}` {cfg.usb_vid or ''} {cfg.usb_pid or ''}

> ⚠️ **不可逆警告**：Step 2 ~ Step 6 会烧录 RP2354A 一次性 OTP 熔丝，操作前请先完整读完本指引！
> 尤其在 Step 1 验证 `firmware-signed.uf2` 能正常启动并响应 FIDO/按键后，再开始烧写 OTP。
> 本板原理图未引出 SWD 接口，请务必妥善保存 `rsk-wipe-signed.uf2` 与离线私钥，否则失去恢复手段。

---

## 阶段零：先刷入签名固件验证硬件基本功能（可逆）

1. 按住板载 **BOOTSEL (`SW1`)** 按钮插入电脑 USB（只插公头或母座其中之一）。
2. 将 `firmware-signed.uf2` 拖入 `RP2350` 盘符，或运行 `01-flash-signed-test.sh` / `.ps1`。
3. 等待重新枚举后确认：
   - `LED2`（GPIO25）按状态闪烁；
   - 运行 `rsk status`（或在浏览器打开 `webauthn.io` 注册 Passkey 并按 `SW1` 确认）一切正常。

---

## 阶段一：开启硬件 Secure Boot（在 BOOTSEL 模式下运行）

> 💡 以下命令均需在 `RS-Key` 的 `nix develop` 或具备 `rsk` + 补丁版 `picotool` 的 Linux/WSL 环境中执行（也可通过本容器 `docker run --rm --privileged -v /dev/bus/usb:/dev/bus/usb ... rsk ...`）。

1. **Stage A — 写入启动公钥指纹到 Slot 0**（此时仍可运行未签名固件）：
   ```bash
   ./02-stage-a-load-key.sh
   ```
   按提示输入确认词后，`rsk secure-boot status` 应显示 `[0]KV.`，`SECURE_BOOT_ENABLE: False`。执行 `picotool reboot` 验证签名固件正常启动。

2. **Stage B — 禁用 SWD 调试并启用 Glitch 毛刺检测**（写入 8 份冗余拷贝）：
   ```bash
   ./03-stage-b-harden.sh
   ```
   确认 `DEBUG_DISABLE: True`、`SECURE_DEBUG_DISABLE: True`、`hardening copies complete: True`、`GLITCH enable/sens: True / 3`。断电冷插拔一次确认仍能正常启动。

3. **Stage C — 开启不可逆强制签名校验 (`SECURE_BOOT_ENABLE`)**：
   ```bash
   ./04-stage-c-enable-secureboot.sh
   ```
   - 务必先确认板子内部当前已经刷的是 **`firmware-signed.uf2`**！
   - 烧写后执行 `picotool reboot` 正常启动一次，再重新按住 `SW1` 进 BOOTSEL 运行 `rsk secure-boot status`：{rb_expected}
   - （建议在测试板上反测一次）尝试刷入 `firmware-unsigned.uf2`，重启后板子应**拒绝启动**；随后重新刷回 `firmware-signed.uf2` 应恢复正常。

4. **Stage D（可选）— 永久锁死启动密钥槽 (`lock`)**：
   - **不执行** `05-stage-d-lock-optional.sh`：保留 Slot 1~3，日后若私钥泄露仍可轮换 3 次密钥。
   - **执行** `05-stage-d-lock-optional.sh`：吊销 Slot 1~3 并禁止 BOOTSEL 修改 Page 1/2，安全性最高但失去密钥轮换能力。

---

## 阶段二：开启硬件主密钥存储加密 (`OTP Page 58 MKEK + DEVK`)

> ⏱️ **建议在刚擦空或全新未录入凭证的板子上执行此步**。若已提前设置过 FIDO/PIV/OpenPGP PIN，需按 `docs/production.md` 验证一遍各 PIN 并冷插拔以完成旧记录迁移。

1. 再次进入 BOOTSEL 模式运行：
   ```bash
   ./06-stage-2-otp-mkek-burn.sh
   ```
2. 烧录完成后设备会自动重启，**首次启动会执行数据迁移 + 全片旧密文擦洗（耗时数秒并可能自动再重启一次）——期间绝不能断电或切换 USB 口！**
3. 等待 USB 重新枚举后运行：
   ```bash
   rsk otp status
   ```
   确认显示 Page 58 已封闭锁定（`sealed` / `0x3D3D3D`），代表此设备的凭证静态加密已彻底绑定芯片一次性硬件主密钥。

---

## 日常固件升级与擦除恢复

- 日常升级请务必使用 **同一个签名私钥**、保持 **`BOARD={cfg.board}`**（`FLASH_SIZE`/`KVMAIN` 不变），且 `--rollback` 不低于当前设备 Floor（可用 `07-update-firmware.sh`）。
- 如需彻底擦空 Flash 重新初始化：进入 BOOTSEL 后执行：
  ```bash
  picotool load -v -x ../rsk-wipe-signed.uf2
  ```
  擦空后 OTP 中的签名公钥指纹与 Page 58 硬件主密钥会保留，再重新刷入 `firmware-signed.uf2` 即可恢复。

---

## 离线签名验证记录 (`picotool info -a`)

```text
{picotool_report.strip()}
```
"""
    (prov / "PROVISIONING-GUIDE.md").write_text(guide, encoding="utf-8", newline="\n")

    scripts = {
        "01-flash-signed-test.sh": """#!/usr/bin/env bash
set -euo pipefail
DIR="$(cd "$(dirname "$0")/.." && pwd)"
echo "[1/2] Checking BOOTSEL device..."
picotool info
echo "[2/2] Flashing firmware-signed.uf2 and rebooting..."
picotool load -v "$DIR/firmware-signed.uf2"
picotool reboot
echo "Done. Wait for USB enumeration and run: rsk status"
""",
        "01-flash-signed-test.ps1": """$ErrorActionPreference = "Stop"
$Dir = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
Write-Host "[1/2] Checking BOOTSEL device..." -ForegroundColor Cyan
picotool info
Write-Host "[2/2] Flashing firmware-signed.uf2 and rebooting..." -ForegroundColor Cyan
picotool load -v (Join-Path $Dir "firmware-signed.uf2")
picotool reboot
Write-Host "Done. Wait for USB enumeration and verify with rsk status / webauthn.io." -ForegroundColor Green
""",
        "02-stage-a-load-key.sh": """#!/usr/bin/env bash
set -euo pipefail
DIR="$(cd "$(dirname "$0")/.." && pwd)"
echo "Ensure ONLY the target RP2354A device is connected in BOOTSEL mode."
rsk secure-boot status
rsk secure-boot load-key "$DIR/otp_secureboot.json"
rsk secure-boot status
echo "Next: run 'picotool reboot', confirm signed firmware boots, then enter BOOTSEL for Stage B."
""",
        "03-stage-b-harden.sh": """#!/usr/bin/env bash
set -euo pipefail
echo "Stage B: disabling SWD debug + enabling glitch detector (sensitivity=3)..."
rsk secure-boot harden
rsk secure-boot status
echo "Next: power-cycle the board normally to confirm boot, then enter BOOTSEL for Stage C."
""",
        "04-stage-c-enable-secureboot.sh": """#!/usr/bin/env bash
set -euo pipefail
echo "WARNING: SECURE_BOOT_ENABLE is IRREVERSIBLE! Confirm firmware-signed.uf2 is already flashed & tested."
rsk secure-boot enable
rsk secure-boot status
echo "Next: run 'picotool reboot', verify 'rsk status', then re-enter BOOTSEL and check 'rsk secure-boot status'."
""",
        "05-stage-d-lock-optional.sh": """#!/usr/bin/env bash
set -euo pipefail
echo "WARNING: This permanently revokes slots 1..3 and locks OTP pages 1 & 2 from BOOTSEL."
echo "Skip this script if you want to retain future key rotation capability."
rsk secure-boot lock
rsk secure-boot status
""",
        "06-stage-2-otp-mkek-burn.sh": """#!/usr/bin/env bash
set -euo pipefail
echo "[1/2] Preflight check on OTP page 58..."
rsk otp burn --dry-run
echo "[2/2] Burning MKEK + DEVK + Chaff (device will reboot and scrub flash; DO NOT UNPLUG)..."
rsk otp burn
echo "Wait ~5-10s for migration + page-58 auto-seal reboot, then verify with: rsk otp status"
""",
        "07-update-firmware.sh": """#!/usr/bin/env bash
set -euo pipefail
DIR="$(cd "$(dirname "$0")/.." && pwd)"
echo "Rebooting into BOOTSEL (or enter BOOTSEL manually with SW1)..."
rsk reboot bootsel || true
sleep 2
picotool info
picotool load -v "$DIR/firmware-signed.uf2"
picotool reboot
echo "Firmware updated. Verify with: rsk status"
""",
    }
    for name, body in scripts.items():
        p = prov / name
        p.write_text(body, encoding="utf-8", newline="\n")
        if name.endswith(".sh"):
            os.chmod(p, 0o755)


def run_build(cfg: BuildConfig, log: Optional[Callable[[str], None]] = None) -> dict:
    if log is None:
        log = print
    resolved = cfg.validate()

    with BUILD_LOCK:
        ts = datetime.now(timezone.utc).strftime("%Y%m%d-%H%M%S")
        short = secrets.token_hex(3)
        job_id = f"{cfg.board}-{ts}-{short}"
        out_dir = RSK_OUTPUT_DIR / job_id
        out_dir.mkdir(parents=True, exist_ok=True)

        work_target = RSK_WORK_DIR / "target"
        work_target.mkdir(parents=True, exist_ok=True)

        env = os.environ.copy()
        env["CARGO_NET_OFFLINE"] = "true"
        env["BOARD"] = cfg.board
        if cfg.vidpid:
            env["VIDPID"] = cfg.vidpid
        if cfg.usb_vid:
            env["USB_VID"] = cfg.usb_vid.strip()
        if cfg.usb_pid:
            env["USB_PID"] = cfg.usb_pid.strip()
        if cfg.usb_manufacturer:
            env["USB_MANUFACTURER"] = cfg.usb_manufacturer
        if cfg.usb_product:
            env["USB_PRODUCT"] = cfg.usb_product
        if cfg.fw_version:
            env["FW_VERSION"] = cfg.fw_version.strip()
        if cfg.flash_size.strip():
            env["FLASH_SIZE"] = cfg.flash_size.strip()
        if cfg.kvmain.strip():
            env["KVMAIN"] = cfg.kvmain.strip()
        if cfg.led_kind.strip():
            env["LED_KIND"] = cfg.led_kind.strip()
        if cfg.led_pin.strip():
            env["LED_PIN"] = cfg.led_pin.strip()
        if cfg.led_order.strip():
            env["LED_ORDER"] = cfg.led_order.strip().lower()
        if cfg.presence_source.strip().lower() == "bootsel":
            env["PRESENCE_PIN"] = "bootsel"
            env["PRESENCE_ACTIVE_HIGH"] = "0"
        elif cfg.presence_source.strip().lower() == "gpio":
            env["PRESENCE_PIN"] = cfg.presence_pin.strip()
            env["PRESENCE_ACTIVE_HIGH"] = "1" if cfg.presence_active_high else "0"

        if "no-touch" in cfg.features:
            log("⚠️ 警告：已启用 no-touch 特性，物理按键触碰确认将被自动跳过，仅限自动化测试，请勿用于生产！")

        log(f"==> [1/4] 开始离线编译 TrustZone 主固件 (BOARD={cfg.board}, FLASH={resolved['eff_flash']}, KVMAIN={resolved['eff_kv']})")
        build_cmd = [
            "bash",
            str(RSK_SOURCE_DIR / "scripts" / "build.sh"),
            "--offline",
            "--target-dir",
            str(work_target),
        ]
        if cfg.features:
            build_cmd.extend(["--features", ",".join(cfg.features)])
        _run_logged(build_cmd, RSK_SOURCE_DIR, env, log)

        combined_elf = work_target / "trustzone" / "combined.elf"
        combined_uf2 = work_target / "trustzone" / "combined.uf2"
        if not combined_elf.is_file() or not combined_uf2.is_file():
            raise RuntimeError("未找到编译产物 combined.elf / combined.uf2")

        fw_unsigned_elf = out_dir / "firmware-unsigned.elf"
        fw_unsigned_uf2 = out_dir / "firmware-unsigned.uf2"
        shutil.copy2(combined_elf, fw_unsigned_elf)
        shutil.copy2(combined_uf2, fw_unsigned_uf2)
        _verify_partition_fence(fw_unsigned_elf, log)

        wipe_unsigned_elf = out_dir / "rsk-wipe-unsigned.elf"
        wipe_unsigned_uf2 = out_dir / "rsk-wipe-unsigned.uf2"
        if cfg.build_wipe:
            log("==> [2/4] 离线编译匹配容量的擦除工具 rsk-wipe...")
            wipe_target = work_target / "wipe"
            wipe_cmd = [
                "cargo",
                "build",
                "--offline",
                "--locked",
                "--release",
                "--target",
                "thumbv8m.main-none-eabihf",
                "--target-dir",
                str(wipe_target),
                "-p",
                "rsk-wipe",
            ]
            _run_logged(wipe_cmd, RSK_SOURCE_DIR, env, log)
            built_wipe = wipe_target / "thumbv8m.main-none-eabihf" / "release" / "rsk-wipe"
            if not built_wipe.is_file():
                raise RuntimeError("未找到 rsk-wipe 编译产物")
            shutil.copy2(built_wipe, wipe_unsigned_elf)
            _run_logged(
                ["picotool", "uf2", "convert", str(wipe_unsigned_elf), "-t", "elf", str(wipe_unsigned_uf2)],
                out_dir,
                env,
                log,
            )

        picotool_report_parts: list[str] = []
        if cfg.sign_enabled:
            log(f"==> [3/4] 使用私钥 '{cfg.key_name}' 执行 Secure Boot ELF 签名与校验...")
            kdir = _key_dir(cfg.key_name)
            priv_pem = kdir / "secure_boot_key.pem"
            if not priv_pem.is_file():
                raise ValidationError(f"签名私钥 '{cfg.key_name}' 不存在，请先生成或导入私钥")
            pem_text = priv_pem.read_text(encoding="utf-8", errors="ignore")
            is_enc = _is_encrypted_pem(pem_text)
            if is_enc and not cfg.passphrase:
                raise ValidationError(f"私钥 '{cfg.key_name}' 受口令保护，请输入私钥口令")

            fw_signed_elf = out_dir / "firmware-signed.elf"
            fw_signed_uf2 = out_dir / "firmware-signed.uf2"
            otp_json = out_dir / "otp_secureboot.json"
            wipe_signed_elf = out_dir / "rsk-wipe-signed.elf"
            wipe_signed_uf2 = out_dir / "rsk-wipe-signed.uf2"

            with tempfile.TemporaryDirectory(dir=_ram_temp_dir()) as td:
                os.chmod(td, 0o700)
                signing_key = priv_pem
                temp_key = Path(td) / "unenc.pem"
                if is_enc:
                    dec_env = os.environ.copy()
                    dec_env["RSK_KEY_PASS"] = cfg.passphrase
                    dec = subprocess.run(
                        [
                            "openssl",
                            "ec",
                            "-in",
                            str(priv_pem),
                            "-passin",
                            "env:RSK_KEY_PASS",
                            "-out",
                            str(temp_key),
                        ],
                        env=dec_env,
                        capture_output=True,
                        check=False,
                    )
                    if dec.returncode != 0:
                        raise ValidationError("私钥口令不正确，无法解密签名私钥")
                    os.chmod(temp_key, 0o600)
                    signing_key = temp_key

                try:
                    seal_fw_cmd = [
                        "picotool",
                        "seal",
                        "--sign",
                        "--hash",
                        str(fw_unsigned_elf),
                        "-t",
                        "elf",
                        str(fw_signed_elf),
                        "-t",
                        "elf",
                        str(signing_key),
                        str(otp_json),
                        "--major",
                        str(cfg.major),
                        "--minor",
                        str(cfg.minor),
                    ]
                    if cfg.rollback > 0:
                        seal_fw_cmd.extend(["--rollback", str(cfg.rollback)])
                    _run_logged(seal_fw_cmd, out_dir, env, log)
                    _run_logged(
                        ["picotool", "uf2", "convert", str(fw_signed_elf), "-t", "elf", str(fw_signed_uf2)],
                        out_dir,
                        env,
                        log,
                    )

                    if cfg.build_wipe:
                        seal_wipe_cmd = [
                            "picotool",
                            "seal",
                            "--sign",
                            "--hash",
                            str(wipe_unsigned_elf),
                            "-t",
                            "elf",
                            str(wipe_signed_elf),
                            "-t",
                            "elf",
                            str(signing_key),
                            "--major",
                            str(cfg.major),
                            "--minor",
                            str(cfg.minor),
                        ]
                        if cfg.rollback > 0:
                            seal_wipe_cmd.extend(["--rollback", str(cfg.rollback)])
                        _run_logged(seal_wipe_cmd, out_dir, env, log)
                        _run_logged(
                            ["picotool", "uf2", "convert", str(wipe_signed_elf), "-t", "elf", str(wipe_signed_uf2)],
                            out_dir,
                            env,
                            log,
                        )
                finally:
                    _shred_file(temp_key)

            shutil.copy2(otp_json, kdir / "otp_secureboot.json")

            for label, target_uf2 in [("firmware-signed.uf2", fw_signed_uf2)] + (
                [("rsk-wipe-signed.uf2", wipe_signed_uf2)] if cfg.build_wipe else []
            ):
                info = subprocess.run(
                    ["picotool", "info", "-a", str(target_uf2)],
                    capture_output=True,
                    text=True,
                    check=False,
                )
                txt = info.stdout + info.stderr
                picotool_report_parts.append(f"=== {label} ===\n{txt.strip()}\n")
                if re.search(r"(?:hash|signature):\s+incorrect", txt):
                    raise RuntimeError(f"{label} 校验失败：检测到 incorrect 摘要或签名\n{txt}")
                if not re.search(r"hash:\s+verified", txt):
                    raise RuntimeError(f"{label} 校验失败：未通过 hash verified\n{txt}")
                if not re.search(r"signature:\s+verified", txt):
                    raise RuntimeError(f"{label} 校验失败：未通过 signature verified\n{txt}")
                if label == "firmware-signed.uf2" and cfg.rollback > 0:
                    m_blk = re.search(r"Metadata Block 1.*?block type:\s+(\S+)", txt, flags=re.S)
                    if not m_blk or m_blk.group(1) != "ignored":
                        raise RuntimeError(
                            f"{label} 校验失败：未忽略旧未签名 Metadata Block 1 (got {m_blk.group(1) if m_blk else 'missing'})\n{txt}"
                        )
            log("✓ picotool info -a 验证通过：哈希、ECDSA 签名、分区隔离与元数据块状态均已校验！")

        log("==> [4/4] 生成分阶段烧录/OTP 加密引导脚本、校验清单与产线压缩包...")
        picotool_report = "\n".join(picotool_report_parts) if picotool_report_parts else "（未开启签名，仅生成未签名开发测试镜像）"
        (out_dir / "picotool-info.txt").write_text(picotool_report, encoding="utf-8")
        if cfg.sign_enabled:
            _write_provisioning_bundle(out_dir, cfg, job_id, picotool_report)

        manifest = {
            "job_id": job_id,
            "created_at": datetime.now(timezone.utc).isoformat(),
            "board": cfg.board,
            "features": cfg.features,
            "vidpid": cfg.vidpid,
            "usb_vid": cfg.usb_vid,
            "usb_pid": cfg.usb_pid,
            "usb_manufacturer": cfg.usb_manufacturer,
            "usb_product": cfg.usb_product,
            "fw_version": cfg.fw_version,
            "flash_size": resolved["eff_flash"],
            "kvmain": resolved["eff_kv"],
            "led_kind": resolved["eff_led_kind"],
            "presence_source": resolved["eff_pres"],
            "sign_enabled": cfg.sign_enabled,
            "key_name": cfg.key_name if cfg.sign_enabled else "",
            "major": cfg.major,
            "minor": cfg.minor,
            "rollback": cfg.rollback,
        }
        (out_dir / "build-manifest.json").write_text(
            json.dumps(manifest, indent=2, ensure_ascii=False), encoding="utf-8"
        )

        files = sorted(
            p for p in out_dir.rglob("*") if p.is_file() and p.name not in {"SHA256SUMS", f"{job_id}-bundle.zip"}
        )
        sums = [f"{_sha256_file(p)}  {p.relative_to(out_dir).as_posix()}" for p in files]
        (out_dir / "SHA256SUMS").write_text("\n".join(sums) + "\n", encoding="utf-8", newline="\n")

        zip_path = out_dir / f"{job_id}-bundle.zip"
        all_for_zip = sorted(p for p in out_dir.rglob("*") if p.is_file() and p != zip_path)
        with zipfile.ZipFile(zip_path, "w", compression=zipfile.ZIP_DEFLATED) as zf:
            for p in all_for_zip:
                zf.write(p, arcname=p.relative_to(out_dir).as_posix())

        log(f"✓ 全部完成！输出目录: {out_dir}")
        manifest["output_dir"] = str(out_dir)
        manifest["bundle_zip"] = zip_path.name
        manifest["files"] = [p.relative_to(out_dir).as_posix() for p in sorted(out_dir.rglob("*")) if p.is_file()]
        return manifest


def _cli() -> None:
    parser = argparse.ArgumentParser(description="RS-Key / SoftX-FIDO Offline Builder & Signer")
    sub = parser.add_subparsers(dest="cmd", required=True)

    sub.add_parser("list-boards", help="List available board configs")
    sub.add_parser("list-keys", help="List stored secp256k1 signing keys")

    kg = sub.add_parser("keygen", help="Generate a new secp256k1 Secure Boot signing key")
    kg.add_argument("--name", required=True, help="Key profile name")
    kg.add_argument("--passphrase", default="", help="Optional PKCS#8 encryption passphrase")
    kg.add_argument("--overwrite", action="store_true")

    bp = sub.add_parser("build", help="Compile firmware + rsk-wipe offline and sign")
    bp.add_argument("--board", default="softx-fido")
    bp.add_argument("--features", default="", help="Comma-separated features (e.g. strong-pin,strict-config)")
    bp.add_argument("--vidpid", default="RSKey")
    bp.add_argument("--usb-vid", default="")
    bp.add_argument("--usb-pid", default="")
    bp.add_argument("--usb-manufacturer", default="")
    bp.add_argument("--usb-product", default="")
    bp.add_argument("--fw-version", default="5.8.0")
    bp.add_argument("--flash-size", default="")
    bp.add_argument("--kvmain", default="")
    bp.add_argument("--led-kind", default="")
    bp.add_argument("--led-pin", default="")
    bp.add_argument("--led-order", default="")
    bp.add_argument("--presence-source", default="")
    bp.add_argument("--presence-pin", default="")
    bp.add_argument("--presence-active-high", action="store_true")
    bp.add_argument("--no-sign", action="store_true")
    bp.add_argument("--key-name", default="softx-default")
    bp.add_argument("--passphrase", default="")
    bp.add_argument("--major", type=int, default=1)
    bp.add_argument("--minor", type=int, default=0)
    bp.add_argument("--rollback", type=int, default=1)
    bp.add_argument("--no-wipe", action="store_true")

    args = parser.parse_args()
    if args.cmd == "list-boards":
        print(json.dumps(list_boards(), indent=2, ensure_ascii=False))
    elif args.cmd == "list-keys":
        print(json.dumps(list_keys(), indent=2, ensure_ascii=False))
    elif args.cmd == "keygen":
        print(json.dumps(generate_key(args.name, args.passphrase, args.overwrite), indent=2, ensure_ascii=False))
    elif args.cmd == "build":
        feats = [f.strip() for f in args.features.split(",") if f.strip()]
        cfg = BuildConfig(
            board=args.board,
            features=feats,
            vidpid=args.vidpid,
            usb_vid=args.usb_vid,
            usb_pid=args.usb_pid,
            usb_manufacturer=args.usb_manufacturer,
            usb_product=args.usb_product,
            fw_version=args.fw_version,
            flash_size=args.flash_size,
            kvmain=args.kvmain,
            led_kind=args.led_kind,
            led_pin=args.led_pin,
            led_order=args.led_order,
            presence_source=args.presence_source,
            presence_pin=args.presence_pin,
            presence_active_high=args.presence_active_high,
            sign_enabled=not args.no_sign,
            key_name=args.key_name,
            passphrase=args.passphrase,
            major=args.major,
            minor=args.minor,
            rollback=args.rollback,
            build_wipe=not args.no_wipe,
        )
        res = run_build(cfg)
        print(json.dumps(res, indent=2, ensure_ascii=False))


if __name__ == "__main__":
    _cli()
