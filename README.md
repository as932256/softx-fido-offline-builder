# SoftX-FIDO 固件自动编译仓库（基于 RS-Key）

本仓库跟踪上游开源硬件安全密钥项目 [**TheMaxMur/RS-Key**](https://github.com/TheMaxMur/RS-Key)，为 **SoftX-FIDO**（`RP2354A` / 2 MiB Flash / `GPIO25` LED / `BOOTSEL` SW1 按键）提供**自动追踪上游发版、云端直出未签名 `.uf2` 与 `.elf` 并发布至 GitHub Releases** 的流水线。

> 需要**完全断网离线 Docker 编译机 + Web 控制台**？原版完整项目已保留在 [**`tests`**](../../tree/tests) 分支。

---

## 直接下载固件

前往本仓库 [**Releases 页面**](../../releases) 下载最新 `softx-fido-v*` 发布中的文件（每套均同时提供 `.uf2` 与 `.elf`）：

- **`softx-fido-<版本>-default.uf2` / `.elf`**（推荐）：标准未签名固件，PIN 最低 4 位，支持 `ykman` / `rsk` / `PicoForge` 管理配置。
- **`softx-fido-<版本>-hardened.uf2` / `.elf`**：加固未签名固件，开启 `strong-pin` + `strict-config`（强制 6 位以上强 PIN，禁用未授权配置写入）。
- **`softx-fido-<版本>-rsk-wipe.uf2` / `.elf`**：适配 2 MiB Flash 的清零擦除工具，刷入后清空全部 Flash 并自动回到 BOOTSEL 模式。

---

## 用法一：直接刷入 `.uf2`（可逆、无需烧录 OTP）

1. 按住板载 **`SW1`（BOOTSEL）** 按键插入电脑 USB，出现 `RP2350` U 盘后把 `.uf2` 拖进去即可（重启后生效）。
2. 登录 Google Passkey / WebAuthn、SSH 或 GPG 签名时，板子 LED 会转为等待确认闪烁节奏，**按一下 `SW1`（BOOTSEL）** 即可放行。
3. 可搭配 `rsk lock enable` 开启可逆静态种子锁（无需烧 OTP）。

---

## 用法二：用 `.elf` 在本地轻量私钥签名（开启 Secure Boot + OTP）

> ⚠️ **必须对 `.elf` 签名，不要直接对 `.uf2` 签名**；且必须使用 RS-Key 带 ECDSA 补丁的 `picotool`（修复了上游 `picotool` 的 DER 填充 Bug）。私钥**绝不**上传到 GitHub。

在 Linux 或 Windows WSL2（安装好 Nix，且若需烧录 OTP 请用 `usbipd-win` 将设备转接到 WSL2）中：

1. 从 Releases 下载对应的固件 `.elf` 和 `rsk-wipe.elf` 到本地目录。
2. 使用脚本 [`scripts/sign-local.sh`](scripts/sign-local.sh) 一键生成私钥、完成签名、转出 `.uf2` 并验证签名：
   ```bash
   nix develop github:TheMaxMur/RS-Key -c bash scripts/sign-local.sh \
     --firmware softx-fido-v0.4.11-default.elf \
     --wipe softx-fido-v0.4.11-rsk-wipe.elf
   ```
   产物默认生成在 `./signed/` 目录（包含 `firmware-signed.uf2`、`rsk-wipe-signed.uf2`、`otp_secureboot.json`），私钥保存在 `./secrets/secure_boot_key.pem`（**请立即离线备份**）。
3. 进入 BOOTSEL 先拖入 `firmware-signed.uf2` 测试能正常启动并响应 Passkey/按键后，再按上游 [`docs/production.md`](https://github.com/TheMaxMur/RS-Key/blob/main/docs/production.md) 顺序执行 OTP 加固：
   - `rsk secure-boot load-key ./signed/otp_secureboot.json`
   - `rsk secure-boot harden`
   - `rsk secure-boot enable`（⚠️ 不可逆开启强制签名）
   - `rsk otp burn`（⚠️ 烧写 Page 58 芯片硬件存储主密钥，首次重启会迁移擦洗闪存，期间切勿断电）

---

## 用法三：Windows 轻量网页上位机（[`web-host/`](web-host/start-web-host.ps1)，免 Docker / 免 WSL）

如果不想拉取 2 GiB 以上的离线 Docker 镜像或配置 WSL2，可直接使用 [`web-host/`](web-host/start-web-host.bat)：

1. 双击 [`web-host/start-web-host.bat`](web-host/start-web-host.bat)（或运行 [`web-host/start-web-host.ps1`](web-host/start-web-host.ps1)），脚本会使用 Windows 自带 .NET Framework 4.x 秒级编译并启动本地网页控制台 `http://127.0.0.1:8765`。
2. 支持 **WinSCard (CCID) 免驱设备管理**（查看状态、开关 USB 协议能力、修改 LED/USB 身份、热重启/进 BOOTSEL），以及**拉取云端 `.elf`、本地 `secp256k1` 私钥离线签名、BOOTSEL 刷机与分阶段 Secure Boot / Page 58 OTP 烧录**。
3. 离线签名与 OTP 烧录需配合 ECDSA 补丁版 `picotool.exe`：由 [`.github/workflows/build-win-tools.yml`](.github/workflows/build-win-tools.yml) 自动编译发布到 `win-tools-latest` Release，在网页右上角点击下载或手动将 `picotool.exe` 放入 `web-host/bin/` 即可使用。

---

## 硬件配置（[`boards/softx-fido.toml`](boards/softx-fido.toml)）

- **MCU / Flash**：`RP2354A`，`2 MiB` Flash，`896 KiB` KVMAIN
- **状态灯**：`GPIO25` 普通高电平有效单色 LED（`kind = "gpio"`）
- **物理确认键**：`SW1`（`source = "bootsel"`）
- **USB 身份**：`RSKey`（默认）

---

## 上游同步机制

工作流 [`.github/workflows/release-softx-fido-uf2.yml`](.github/workflows/release-softx-fido-uf2.yml) 会每 6 小时自动检查 `TheMaxMur/RS-Key` 最新 Release，一旦上游发版便自动拉取编译并发布；也可在 Actions 页面手动点击 **Run workflow** 指定任意上游 Tag 或 `main` 分支。
