## Windows 部署与客户端重定位工具（需自备依赖）

部署脚本、输入校验清单与配套私网 APK 重定位自签工具见 [Windows 部署说明](deployment/windows/README.md)。发布页仅提供自研源码与部署/重签脚本，不含已编译服务端、原游戏配表/资源、APK、签名密钥或玩家存档；缺少匹配依赖时不能部署。

# Douluo Local Edition — Server Source & Deployment Tools (v1.1.0)

> **Self-authored C# server source and Windows self-hosting/client-retargeting tools. External `vendor/` binaries, game assets, APKs, saves, and signing keys are not bundled.**

This repository publishes the self-authored `.NET 8` local-edition game server source (`LocalEdition.Server`), in-repository management HTML views, pinned build metadata, and Windows self-hosting deployment + private-IPv4 client retargeting tools as of the `v1.1.0` milestone. It is not affiliated with the original game publisher.

## Major Milestones Included in v1.1.0

Compared to `v1.0.0` (`7c223e5`), `v1.1.0` adds:

- **Merged Gameplay & Stability Update (2026-12-04)**:
  - Permanent VIP progression rules and title acquisition/display policy;
  - Full backend support for **B13 Wonderland** and **B14 Field Fight**;
  - Original-gameplay rule preservation (World Boss, Dragon Treasure, Supreme Draw, Dragon Legend bot-fill timing) with cross-zone Banxia item retirement (`--retire-banxia-403393-cross`) and partner-star retirement verification (`--plan-retire-partner-stars-cross`);
  - Cross-day online sync (`C06`) and three-way merged historical acceptance & P0 server stability fixes.
- **Windows Self-Hosting Deployment & Private-IPv4 Client Retargeting (`deployment/windows/`)**:
  - Server install, fresh two-zone initialization, startup, and cross-save backup/restore scripts (`install.ps1`, `init.ps1`, `start.ps1`, `backup.ps1`, `restore.ps1`) with SHA-256 input verification (`inputs.json`);
  - Independent 4096-bit key generation (`init-keys.ps1`) and self-signed private-IPv4 / loopback APK retargeting + dual-RSA-verified `shell-4.json` channel publishing (`retarget-apk.ps1`, `retarget_apk.py`, and standalone `.NET 8` `ClientPackageTool`) for users supplying their own compatible local-edition base APK;
  - Optional `apkPath` support in `deployment.json` / `start.ps1` to serve `/client-updates/releases/huanghun-local-4.2.apk` (HTTP `200` / `206` Range).

## Network & Security Boundary

- Game TCP (`19080`) and content HTTP (`44089`) are cleartext protocols. Both server deployment scripts and APK retargeting tools **enforce RFC1918 private IPv4 (`10.0.0.0/8`, `172.16.0.0/12`, `192.168.0.0/16`) or loopback (`127.0.0.1`) only** and reject public Internet IP addresses.
- For remote cloud servers, connect clients over an encrypted private mesh VPN (such as WireGuard or ZeroTier using an RFC1918 address) instead of exposing cleartext ports publicly.
- Keep the management endpoint bound to loopback (`127.0.0.1:44090`) only; never expose it to LAN or the Internet.

## What Is Included vs. Excluded

- **Included (722 text files)**:
  - `src/LocalEdition.Server/` (702 files: 698 C# source files, `wwwroot/admin.html`, `Admin/OperatorMail.html`, `LocalEdition.Server.csproj`, `packages.lock.json`);
  - `deployment/windows/` (16 files: PowerShell/Python deployment and APK retargeting scripts, zero-dependency standalone `ClientPackageTool` C# source/project, `inputs.json` checksum manifest, `appsettings.example.json`, and Chinese guide);
  - Root `.gitignore`, `Directory.Build.props`, `global.json`, and `README.md` (4 files).
- **Not Included**: any APK, third-party DLLs (`Douluo.Reborn.Protocol.dll`, `Newtonsoft.Json.dll`), imported protocol frame sources (`FrameCodec.cs`, `FrameHeader.cs`), original game catalogs/tables under `vendor/`, static `content/` assets, runtime `appsettings.json`, save files, authority/signing keys, certificates, or local test fixtures.

A clean clone is **not** a standalone build or runnable installation without supplying compatible external `vendor/` (and `content/` / base APK) dependencies separately.

## Build & Basic Usage (With Compatible External Dependencies)

1. Install **.NET SDK 8.0.425** (pinned by `global.json`; locked NuGet dependency `Google.Protobuf 3.36.0`).
2. Place your compatible external `vendor/` assemblies, frame sources, and catalog files at `./vendor/` relative to the repository root (and `content/` in a separate directory matching `deployment/windows/inputs.json`).
3. Use the Windows deployment scripts in `deployment/windows/`:

```powershell
Set-Location .\deployment\windows
.\install.ps1 -SourceRoot 'D:\DouluoSource' -ContentDirectory 'D:\DouluoContent' `
  -InstallDirectory 'D:\DouluoServer' -ListenAddress 192.168.1.20 -ClientAddress 192.168.1.20
Set-Location 'D:\DouluoServer'
.\init.ps1
.\start.ps1 -ConfigPath .\deployment.json -CheckOnly
.\start.ps1 -ConfigPath .\deployment.json
```

4. Optionally generate your own 4096-bit signing keys and retarget a compatible self-supplied local-edition APK (`init-keys.ps1` + `retarget-apk.ps1`; requires Python 3 with `UnityPy 1.25.4`, JDK, and Android SDK `build-tools`). See [deployment/windows/README.md](deployment/windows/README.md) for full instructions.

No prebuilt binaries, APKs, or third-party assets are distributed here, and no license is granted for external third-party materials.
