# SoftX-FIDO 固件自动编译仓库（基于 RS-Key）

本仓库跟踪上游开源硬件安全密钥项目 [**TheMaxMur/RS-Key**](https://github.com/TheMaxMur/RS-Key)，为 **SoftX-FIDO**（`RP2354A` / 2 MiB Flash / `GPIO25` LED / `BOOTSEL` SW1 按键）提供**自动追踪上游发版、云端直出未签名 `.uf2` 固件并发布至 GitHub Releases** 的流水线。

> 需要**完全断网离线 Docker 编译机 + 私钥隔离签名 + OTP 熔丝产线工具**？原版完整项目已保留在 [**`tests`**](../../tree/tests) 分支。

---

## 直接下载固件

前往本仓库 [**Releases 页面**](../../releases) 下载最新 `softx-fido-v*` 发布中的 `.uf2` 固件：

- **`softx-fido-<版本>-default.uf2`**（推荐）：标准未签名固件，PIN 最低 4 位，支持 `ykman` / `rsk` / `PicoForge` 管理配置。
- **`softx-fido-<版本>-hardened.uf2`**：加固未签名固件，开启 `strong-pin` + `strict-config`（强制 6 位以上强 PIN，禁用未授权配置写入）。
- **`softx-fido-<版本>-rsk-wipe.uf2`**：适配 2 MiB Flash 的清零擦除工具，刷入后清空全部 Flash 并自动回到 BOOTSEL 模式。

---

## 刷入与使用

1. **刷入固件**：按住板载 **`SW1`（BOOTSEL）** 按键插入电脑 USB，出现 `RP2350` U 盘后把 `.uf2` 拖进去即可（重启后生效）。
2. **日常确认方式**：登录 Google Passkey / WebAuthn、SSH 或 GPG 签名时，板子 LED 会转为等待确认闪烁节奏，**按一下 `SW1`（BOOTSEL）** 即可放行。
3. **无安全启动限制**：这里发布的 `.uf2` **未经过 Secure Boot 私钥签名**，可随时反复拖拽升级或擦除，不涉及不可逆 OTP 熔丝操作。

---

## 硬件配置（[`boards/softx-fido.toml`](boards/softx-fido.toml)）

- **MCU / Flash**：`RP2354A`，`2 MiB` Flash，`896 KiB` KVMAIN
- **状态灯**：`GPIO25` 普通高电平有效单色 LED（`kind = "gpio"`）
- **物理确认键**：`SW1`（`source = "bootsel"`）
- **USB 身份**：`RSKey`（默认）

修改 [`boards/softx-fido.toml`](boards/softx-fido.toml) 并推送到 `main`，会自动触发重新编译并更新当前 Release。

---

## 上游同步机制

工作流 [`.github/workflows/release-softx-fido-uf2.yml`](.github/workflows/release-softx-fido-uf2.yml) 会：
1. **定时自动检查**：每 6 小时检查一次 `TheMaxMur/RS-Key` 的最新 Release；一旦上游发布新版本，自动拉取该版本源码并编译发布对应 `softx-fido-<tag>` Release。
2. **手动触发**：在 GitHub Actions 页面点击 **Run workflow**，可留空拉取上游最新 Release，或手动输入任意上游标签 / 分支（如 `main`）编译测试版。
