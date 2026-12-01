# SoftX-FIDO / RS-Key 离线编译机（Docker + Nix）

本目录是一套完整的 **RS-Key 离线固件编译与硬件安全签名产线工具**，已默认内置适配你原理图（`SoftX-FIDO`：`RP2354A` 2 MiB Flash、`GPIO25` 单色 LED、`SW1` BOOTSEL 确认按键）的板卡配置 [`rs-key/firmware/boards/softx-fido.toml`](rs-key/firmware/boards/softx-fido.toml)。

## 核心特性

1. **100% 离线可复现构建**：基于 `nixos/nix` 容器锁定 [`rs-key/flake.lock`](rs-key/flake.lock) 中的全部工具链（`rustc 1.99.1`、带 ECDSA 补丁的 `picotool`、`arm-none-eabi-gcc`、`flip-link`、`openssl`、`rsk` CLI），并通过 `cargo vendor` 将全部 Rust 依赖与 Git 依赖固化在镜像内部。
2. **开箱即用本地 Web 控制台**：运行后访问 `http://127.0.0.1:8765`（仅监听本机回环），无需任何外网 CDN。
3. **完整安全加密签名流水线**：
   - 生成 / 导入 `secp256k1` 私钥（支持 PKCS#8 AES-256-CBC 口令加密，私钥保存在主机 `./keys/` 目录，绝不打入镜像）；
   - 自动编译 TrustZone Secure + Non-secure 主固件与同容量 `rsk-wipe` 擦除工具；
   - 先对带分区表隔离的 `combined.elf` 与 `rsk-wipe` 进行 `picotool seal --sign` 签名再转 `.uf2`，并自动执行分区范围校验、Metadata Block 1 校验与 `picotool info -a` 验签门禁；
   - 自动生成 `otp_secureboot.json`、`SHA256SUMS`、全套分阶段 OTP 加固脚本及中文产线烧录指南 `provision/PROVISIONING-GUIDE.md`，支持一键打包 ZIP 下载。

---

## 目录结构

```text
.
├── Dockerfile                  # 离线编译机镜像定义（Nix 闭包 + cargo vendor + SoftX-FIDO 预热缓存）
├── docker-compose.yml          # Web 控制台容器编排（映射 127.0.0.1:8765 及 ./keys、./output）
├── build-offline-image.ps1/.sh # [联网阶段] 构建镜像并导出 rs-key-offline-builder-v1.tar
├── start-offline-builder.ps1/.sh # [离线阶段] 导入 tar（如未导入）并启动 Web 控制台
├── builder/
│   ├── build_and_sign.py       # 离线编译、签名、验签与 OTP 脚本生成引擎（支持 CLI）
│   ├── server.py               # 本地 Web 控制台 HTTP 后端
│   ├── static/index.html       # 中文 Web 控制台界面
│   └── entrypoint.sh           # 容器入口脚本
├── rs-key/                     # RS-Key 源码（已添加 firmware/boards/softx-fido.toml）
├── keys/                       # 密钥持久化挂载目录（勿提交到任何公共仓库）
└── output/                     # 编译产物与烧录包输出目录
```

---

## 第一步：获取或构建离线镜像包（二选一）

### 方式 A：从 GitHub Releases 直接下载（云端自动编译）
推送本仓库到 GitHub 后，[`.github/workflows/release-offline-image.yml`](.github/workflows/release-offline-image.yml) 会自动在云端构建镜像、执行 `--network none` 断网编译与签名测试，并将打包好的 `rs-key-offline-builder-v1.tar.gz`（超过 1.9 GiB 时会自动分卷为 `.part_00` 等附件）发布到 **GitHub Releases**（镜像不推向 GHCR）。

下载对应 Release 的全部附件到同一目录后，直接进入第二步即可（启动脚本会自动合并分卷并 `docker load`）。

### 方式 B：在本地有网机器自己打包
确保机器已安装 **Docker Desktop**（Windows）或 **Docker Engine**（Linux）：

### Windows (PowerShell)
```powershell
.\build-offline-image.ps1
```

### Linux / macOS
```bash
chmod +x build-offline-image.sh start-offline-builder.sh
./build-offline-image.sh
```

脚本会在容器内完成 Nix 工具链拉取、`cargo vendor` 离线打包，并预编译验证一次 `softx-fido` 与 `picotool seal` 签名，最后导出便携镜像包 `rs-key-offline-builder-v1.tar`。

> 你现在可以把整个文件夹（或仅复制 `rs-key-offline-builder-v1.tar`、`docker-compose.yml`、`start-offline-builder.*`、`keys/`、`output/`）拷贝到**完全断网的离线编译机**上。

---

## 第二步：在断网离线机上启动 Web 控制台

### Windows (PowerShell)
```powershell
.\start-offline-builder.ps1
```

### Linux
```bash
./start-offline-builder.sh
```

启动后浏览器打开 **<http://127.0.0.1:8765>**：
1. 在右上角 **「签名密钥管理」** 中生成一对新的 `secp256k1` 密钥（建议设置保护口令），生成的私钥安全存放在主机 `./keys/<密钥名>/secure_boot_key.pem`。
2. 左侧确认板卡为 `softx-fido`，按需勾选安全特性（如 `strong-pin`、`strict-config`、`always-uv`）。
3. 确认开启 **Secure Boot 签名** 与 **同步编译 `rsk-wipe`**，点击 **「开始离线编译与安全签名」**。
4. 构建完成后，在右下角直接下载 `<job_id>-bundle.zip` 或单独下载 `firmware-signed.uf2`、`rsk-wipe-signed.uf2`、`otp_secureboot.json` 与 `provision/PROVISIONING-GUIDE.md`。

---

## 第三步：纯无网 CLI 批量编译模式（可选）

如果希望在完全断开容器网络的 `--network none` 模式下直接走命令行生成固件：

```bash
# 1. 生成密钥
docker run --rm --network none \
  -v "$PWD/keys:/data/keys" -v "$PWD/output:/data/output" \
  softx-rskey-offline-builder:v1 \
  cli keygen --name softx-prod --passphrase "your-strong-passphrase"

# 2. 离线编译并签名 SoftX-FIDO 固件与 rsk-wipe
docker run --rm --network none \
  -v "$PWD/keys:/data/keys" -v "$PWD/output:/data/output" \
  softx-rskey-offline-builder:v1 \
  cli build --board softx-fido --features strong-pin,strict-config \
  --key-name softx-prod --passphrase "your-strong-passphrase" --rollback 1
```

---

## 第四步：使用容器内 `rsk` / `picotool` 烧录与写 OTP（Linux / Windows 说明）

- **Linux 主机**：可直接透传 USB 设备进入容器执行产物 `provision/` 目录下的分阶段脚本：
  ```bash
  docker run --rm -it --privileged -v /dev/bus/usb:/dev/bus/usb \
    -v "$PWD/output/<job_id>:/work" \
    softx-rskey-offline-builder:v1 shell
  # 在容器内进入 /work/provision 按 01 -> 02 -> 03 -> 04 -> (05) -> 06 顺序执行
  ```
- **Windows 主机**：由于 Docker Desktop 运行在虚拟化 VM 中，直接拖拽 `firmware-signed.uf2` 到 `RP2350` U 盘即可刷入固件；如需在容器内直接运行 `rsk secure-boot` / `rsk otp burn` 操作芯片 OTP，需先通过 Microsoft 的 [`usbipd-win`](https://github.com/dorssel/usbipd-win) 将 RP2354A 设备附加到 WSL2，或直接在另一台 Linux 宿主机/WSL2 中运行 `provision/` 下的脚本。

> ⚠️ **安全提醒**：`RS-Key` 运行在 Flash XIP + TrustZone 架构下，不使用 RP2350 原生 SRAM Encrypted Boot；开启硬件级加密请严格按照产线目录 `provision/PROVISIONING-GUIDE.md` 的顺序执行 Secure Boot 与 OTP Page 58（`MKEK/DEVK`）烧录，并务必备份好 `./keys/` 下的私钥文件与 `rsk-wipe-signed.uf2`。
