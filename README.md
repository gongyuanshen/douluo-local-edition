## Windows 部署预览（需自备依赖）

部署工具和输入清单见 [Windows 部署说明](deployment/windows/README.md)。发布页仅提供源码和部署工具，不含已编译的服务端、游戏数据或 APK；缺少匹配依赖时不能部署。下面的版本说明指 v1.0.0 源码标签。

# Douluo Local Edition — Server Source (v1.0.0)

> **Self-authored C# server source release. External `vendor/` binaries and game assets are not bundled.**

This repository publishes the self-authored `.NET 8` local-edition game server source (`LocalEdition.Server`), in-repository management HTML views, and pinned build metadata as of the `v1.0.0` milestone. It is not affiliated with the original game publisher.

## Major Milestones Included in v1.0.0

Compared to the initial Stage 2 snapshot (`6bfcbb0`), `v1.0.0` adds:

- **Stage 3 Cross-Server Systems (F14–F22)**: cross-world storage and atomic batch journal recovery, cross-server Dragon Treasure rankings, cross-server Group Dup and Dragon Legend, Peak Arena / 64-player brackets, Cross-Server Hegemony, Cross Field Fight, and Champion Notices.
- **Follow-Up Features & Stability (F24–F31)**: Ancient Dragon Shop, Voucher & Direct Purchase flows (redemption codes, monthly card, VIP packs), Player Social Mail, One-Time & Recurring Operator Mail (`Admin/OperatorMail.html`), Dragon Bot Fill, multi-zone parity, and bounded write-refusal retry handling.
- **Bugfix & Performance Closeout**: 22 confirmed defect/stability fixes and 88/88 targeted performance optimizations, including opt-in offline checkpoint/delta storage (V1/V2 with optional social-mail cold archiving), off-lock checkpoint prewrite/rebase, heartbeat clone-scratch buffer reuse, and audited receipt/history read indexes.

## What Is Included vs. Excluded

- **Included (691 text files)**: `src/LocalEdition.Server/` (683 C# source files, `wwwroot/admin.html`, `Admin/OperatorMail.html`, `LocalEdition.Server.csproj`, `packages.lock.json`) plus root `.gitignore`, `Directory.Build.props`, `global.json`, and `README.md`.
- **Not Included**: any APK, third-party DLLs (`Douluo.Reborn.Protocol.dll`, `Newtonsoft.Json.dll`), imported protocol frame sources (`FrameCodec.cs`, `FrameHeader.cs`), original game catalogs/tables under `vendor/`, runtime `appsettings.json`, save files, authority/signing keys, certificates, deployment packages, or local test fixtures.

A clean clone is **not** a standalone build or runnable installation without supplying compatible external `vendor/` dependencies separately.

## Build & Basic Usage (With Compatible External `vendor/`)

1. Install **.NET SDK 8.0.425** (pinned by `global.json`; `Google.Protobuf 3.36.0` is restored via `packages.lock.json`).
2. Place your compatible external `vendor/` assemblies, frame sources, and catalog files at `./vendor/` relative to the repository root.
3. Restore and publish:

```powershell
dotnet --version
dotnet restore ./src/LocalEdition.Server/LocalEdition.Server.csproj --locked-mode
dotnet publish ./src/LocalEdition.Server/LocalEdition.Server.csproj -c Release --no-restore -o ./artifacts/runtime
```

4. Provide a local `appsettings.json` in `./artifacts/runtime` (keep the management endpoint bound to loopback `127.0.0.1:44090` only; never expose it publicly), initialize a fresh store, and start the server:

```powershell
cd ./artifacts/runtime
dotnet ./LocalEdition.Server.dll --initialize-store
dotnet ./LocalEdition.Server.dll
```

No prebuilt binaries, APKs, or third-party assets are distributed here, and no license is granted for external third-party materials.
