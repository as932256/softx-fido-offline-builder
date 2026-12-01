#!/usr/bin/env python3
"""Zero-dependency local HTTP console for SoftX-FIDO / RS-Key Offline Builder."""

from __future__ import annotations

from http import HTTPStatus
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import mimetypes
import os
from pathlib import Path
import threading
import traceback
from urllib.parse import unquote, urlparse

import build_and_sign as core

STATIC_DIR = Path(__file__).resolve().parent / "static"

JOB_LOCK = threading.Lock()
CURRENT_JOB: dict = {
    "status": "idle",
    "logs": [],
    "error": "",
    "result": None,
}


def _list_recent_outputs() -> list[dict]:
    core.RSK_OUTPUT_DIR.mkdir(parents=True, exist_ok=True)
    items = []
    dirs = sorted(
        (d for d in core.RSK_OUTPUT_DIR.iterdir() if d.is_dir()),
        key=lambda p: p.stat().st_mtime,
        reverse=True,
    )
    for d in dirs[:25]:
        manifest_path = d / "build-manifest.json"
        if not manifest_path.is_file():
            continue
        try:
            manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
        except Exception:
            continue
        files = [p.relative_to(d).as_posix() for p in sorted(d.rglob("*")) if p.is_file()]
        manifest["files"] = files
        manifest["bundle_zip"] = f"{d.name}-bundle.zip" if (d / f"{d.name}-bundle.zip").is_file() else ""
        items.append(manifest)
    return items


def _run_build_worker(cfg: core.BuildConfig) -> None:
    def append_log(line: str) -> None:
        with JOB_LOCK:
            CURRENT_JOB["logs"].append(line)
            if len(CURRENT_JOB["logs"]) > 4000:
                CURRENT_JOB["logs"] = CURRENT_JOB["logs"][-4000:]

    try:
        res = core.run_build(cfg, log=append_log)
        with JOB_LOCK:
            CURRENT_JOB["status"] = "success"
            CURRENT_JOB["result"] = res
    except Exception as exc:
        append_log(f"❌ 构建失败: {exc}")
        with JOB_LOCK:
            CURRENT_JOB["status"] = "error"
            CURRENT_JOB["error"] = str(exc)


class Handler(BaseHTTPRequestHandler):
    server_version = "SoftX-Offline-Builder/1.0"

    def log_message(self, format: str, *args) -> None:
        return

    def _send_json(self, payload: dict, status: int = HTTPStatus.OK) -> None:
        body = json.dumps(payload, ensure_ascii=False).encode("utf-8")
        self.send_response(status)
        self.send_header("Content-Type", "application/json; charset=utf-8")
        self.send_header("Content-Length", str(len(body)))
        self.send_header("Cache-Control", "no-store")
        self.end_headers()
        self.wfile.write(body)

    def _read_json(self) -> dict:
        length = int(self.headers.get("Content-Length", "0"))
        if length <= 0 or length > 1_048_576:
            raise core.ValidationError("请求体为空或超过 1 MiB 限制")
        raw = self.rfile.read(length)
        try:
            data = json.loads(raw.decode("utf-8"))
        except json.JSONDecodeError as exc:
            raise core.ValidationError("JSON 格式不合法") from exc
        if not isinstance(data, dict):
            raise core.ValidationError("JSON 根节点必须为对象")
        return data

    def _serve_file(self, path: Path, download_name: str = "") -> None:
        if not path.is_file():
            self._send_json({"error": "文件不存在"}, HTTPStatus.NOT_FOUND)
            return
        ctype, _ = mimetypes.guess_type(str(path))
        if not ctype:
            ctype = "application/octet-stream"
        size = path.stat().st_size
        self.send_response(HTTPStatus.OK)
        self.send_header("Content-Type", ctype)
        self.send_header("Content-Length", str(size))
        self.send_header("Cache-Control", "no-store")
        if download_name:
            self.send_header("Content-Disposition", f'attachment; filename="{download_name}"')
        self.end_headers()
        with path.open("rb") as f:
            while chunk := f.read(65536):
                self.wfile.write(chunk)

    def do_GET(self) -> None:
        parsed = urlparse(self.path)
        path = parsed.path

        if path == "/" or path == "/index.html":
            self._serve_file(STATIC_DIR / "index.html")
            return

        if path == "/api/health":
            self._send_json({"ok": True, "offline": True})
            return

        if path == "/api/state":
            with JOB_LOCK:
                job_snap = {
                    "status": CURRENT_JOB["status"],
                    "logs": list(CURRENT_JOB["logs"]),
                    "error": CURRENT_JOB["error"],
                    "result": CURRENT_JOB["result"],
                }
            self._send_json(
                {
                    "boards": core.list_boards(),
                    "features": core.ALLOWED_FEATURES,
                    "vidpid_presets": core.ALLOWED_VIDPID_PRESETS,
                    "led_kinds": core.ALLOWED_LED_KINDS,
                    "led_orders": core.ALLOWED_LED_ORDERS,
                    "keys": core.list_keys(),
                    "outputs": _list_recent_outputs(),
                    "job": job_snap,
                }
            )
            return

        if path == "/api/build/status":
            with JOB_LOCK:
                self._send_json(
                    {
                        "status": CURRENT_JOB["status"],
                        "logs": list(CURRENT_JOB["logs"]),
                        "error": CURRENT_JOB["error"],
                        "result": CURRENT_JOB["result"],
                    }
                )
            return

        if path.startswith("/api/keys/"):
            parts = path.split("/")
            # /api/keys/<name>/download/<filename>
            if len(parts) == 6 and parts[4] == "download":
                key_name = unquote(parts[3])
                filename = unquote(parts[5])
                if filename not in {"secure_boot_pub.pem", "otp_secureboot.json", "meta.json"}:
                    self._send_json({"error": "出于私钥安全，Web 仅允许下载公钥与 OTP 指纹文件；私钥请直接在主机 ./keys 目录备份"}, HTTPStatus.FORBIDDEN)
                    return
                try:
                    kdir = core._key_dir(key_name).resolve()
                    target = (kdir / filename).resolve()
                    target.relative_to(kdir)
                except Exception:
                    self._send_json({"error": "非法密钥路径"}, HTTPStatus.BAD_REQUEST)
                    return
                self._serve_file(target, download_name=f"{key_name}-{filename}")
                return

        if path.startswith("/api/outputs/"):
            # /api/outputs/<job_id>/download/<relpath>
            rest = path[len("/api/outputs/") :]
            if "/download/" in rest:
                job_id, rel = rest.split("/download/", 1)
                job_id = unquote(job_id)
                rel = unquote(rel)
                if not job_id or "/" in job_id or "\\" in job_id or ".." in job_id:
                    self._send_json({"error": "非法任务 ID"}, HTTPStatus.BAD_REQUEST)
                    return
                base = (core.RSK_OUTPUT_DIR / job_id).resolve()
                target = (base / rel).resolve()
                try:
                    target.relative_to(base)
                except ValueError:
                    self._send_json({"error": "非法文件路径"}, HTTPStatus.BAD_REQUEST)
                    return
                self._serve_file(target, download_name=target.name)
                return

        self._send_json({"error": "Not found"}, HTTPStatus.NOT_FOUND)

    def do_POST(self) -> None:
        parsed = urlparse(self.path)
        path = parsed.path

        try:
            data = self._read_json()

            if path == "/api/keys/generate":
                name = str(data.get("name", "")).strip()
                passphrase = str(data.get("passphrase", ""))
                overwrite = bool(data.get("overwrite", False))
                meta = core.generate_key(name, passphrase=passphrase, overwrite=overwrite)
                self._send_json({"ok": True, "key": meta, "keys": core.list_keys()})
                return

            if path == "/api/keys/import":
                name = str(data.get("name", "")).strip()
                pem_content = str(data.get("pem", ""))
                passphrase = str(data.get("passphrase", ""))
                overwrite = bool(data.get("overwrite", False))
                meta = core.import_key(name, pem_content, passphrase=passphrase, overwrite=overwrite)
                self._send_json({"ok": True, "key": meta, "keys": core.list_keys()})
                return

            if path == "/api/build":
                def parse_int_field(key: str, default: int) -> int:
                    raw = data.get(key, default)
                    try:
                        return int(raw)
                    except (TypeError, ValueError) as exc:
                        raise core.ValidationError(f"{key} 必须为整数") from exc

                cfg = core.BuildConfig(
                    board=str(data.get("board", "softx-fido")).strip(),
                    features=[str(x).strip() for x in data.get("features", []) if str(x).strip()],
                    vidpid=str(data.get("vidpid", "RSKey")).strip(),
                    usb_vid=str(data.get("usb_vid", "")).strip(),
                    usb_pid=str(data.get("usb_pid", "")).strip(),
                    usb_manufacturer=str(data.get("usb_manufacturer", "")).strip(),
                    usb_product=str(data.get("usb_product", "")).strip(),
                    fw_version=str(data.get("fw_version", "5.8.0")).strip(),
                    flash_size=str(data.get("flash_size", "")).strip(),
                    kvmain=str(data.get("kvmain", "")).strip(),
                    led_kind=str(data.get("led_kind", "")).strip(),
                    led_pin=str(data.get("led_pin", "")).strip(),
                    led_order=str(data.get("led_order", "")).strip(),
                    presence_source=str(data.get("presence_source", "")).strip(),
                    presence_pin=str(data.get("presence_pin", "")).strip(),
                    presence_active_high=bool(data.get("presence_active_high", False)),
                    sign_enabled=bool(data.get("sign_enabled", True)),
                    key_name=str(data.get("key_name", "softx-default")).strip(),
                    passphrase=str(data.get("passphrase", "")),
                    major=parse_int_field("major", 1),
                    minor=parse_int_field("minor", 0),
                    rollback=parse_int_field("rollback", 1),
                    build_wipe=bool(data.get("build_wipe", True)),
                )
                cfg.validate()
                with JOB_LOCK:
                    if CURRENT_JOB["status"] == "running":
                        self._send_json({"error": "已有编译任务正在运行，请等待完成"}, HTTPStatus.CONFLICT)
                        return
                    CURRENT_JOB["status"] = "running"
                    CURRENT_JOB["logs"] = ["[初始化] 已校验参数，正在启动离线编译与签名流水线..."]
                    CURRENT_JOB["error"] = ""
                    CURRENT_JOB["result"] = None
                t = threading.Thread(target=_run_build_worker, args=(cfg,), daemon=True)
                t.start()
                self._send_json({"ok": True, "status": "running"})
                return

            self._send_json({"error": "Not found"}, HTTPStatus.NOT_FOUND)
        except core.ValidationError as exc:
            self._send_json({"error": str(exc)}, HTTPStatus.BAD_REQUEST)
        except Exception as exc:
            traceback.print_exc()
            self._send_json({"error": f"内部错误: {exc}"}, HTTPStatus.INTERNAL_SERVER_ERROR)


def main() -> None:
    host = os.environ.get("RSK_BIND_HOST", "0.0.0.0")
    port = int(os.environ.get("RSK_PORT", "8765"))
    server = ThreadingHTTPServer((host, port), Handler)
    print(f"[SoftX-FIDO Offline Builder] Listening on http://{host}:{port} (offline=true)", flush=True)
    server.serve_forever()


if __name__ == "__main__":
    main()
