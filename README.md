# 斗罗大陆本地版 — 服务端源码与 Windows 一键部署／客户端重定位工具（v1.1.0）

本仓库托管基于 `.NET 8` 自研的本地版游戏服务端源码（`src/LocalEdition.Server/`，702 个纯文本文件）以及 Windows x64 服务端部署、独立 4096 位密钥生成与 Android 客户端 APK 重定位自签名工具（`deployment/windows/`，16 个纯文本文件）。**仓库与发行包内均不预填任何特定服务器 IP、个人私钥、证书或玩家存档。**

---

## 一、快速部署（推荐：从 Releases 下载一体化部署包）

如果你希望直接在自己的 **Windows 云服务器（公网 IPv4 / 云 NAT）** 或 **个人电脑（局域网私网 IPv4）** 上开箱部署并生成绑定自己 IP 的 Android 客户端 APK：

1. 前往 [**Releases v1.1.0**](https://github.com/gongyuanshen/douluo-local-edition/releases/tag/v1.1.0) 下载附件中的 `Douluo-Full-Deploy-Windows-x64-v1.1.0.zip`（及 `.sha256` 校验文件），解压至任意干净目录（例如 `D:\DouluoDeploy`）。
2. 准备 Windows x64 运行环境：
   - **.NET SDK `8.0.425`**（含 ASP.NET Core 8 运行时，安装后确保 `dotnet` 在 `PATH` 中）
   - **Python 3 + `UnityPy == 1.25.4`**（用于重写客户端配置与运行时地址；请勿带 `-O` 参数运行）：
     ```powershell
     pip install UnityPy==1.25.4
     ```
   - **JDK**（推荐 JDK 21+，含 `java.exe` 与 `keytool.exe`）
   - **Android SDK Build-Tools**（推荐 `35.0.0`，含 `zipalign.exe`、`aapt2.exe` 与 `lib\apksigner.jar`）
3. 打开 PowerShell，进入解压目录内的 `deployment\windows`，按你的网络场景执行 **4 步命令**（以下 `10.0.4.8`、`203.0.113.10`、`192.168.1.20` 仅为格式示例，请替换为你自己的实际 IPv4；目标目录 `D:\DouluoServer` 须事先不存在，先建好父目录）：

### 第 1 步：编译并安装服务端

- **场景 A：云服务器公网 IPv4（云 NAT 内外网分离）**
  - `-ListenAddress` 填云服务器**内网网卡 IPv4**（可用 `ipconfig` 查看，如 `10.0.4.8`；若公网 IP 直接绑在网卡上，则两项都填公网 IP），`-ClientAddress` 填云服务器**公网 IPv4**（如 `203.0.113.10`）：
  ```powershell
  .\install.ps1 -InstallDirectory 'D:\DouluoServer' -ListenAddress 10.0.4.8 -ClientAddress 203.0.113.10
  ```
- **场景 B：个人电脑局域网私网 IPv4（同 Wi-Fi 联机）**
  ```powershell
  .\install.ps1 -InstallDirectory 'D:\DouluoServer' -ListenAddress 192.168.1.20 -ClientAddress 192.168.1.20
  ```
- **场景 C：本机 USB 数据线回环调试（`127.0.0.1`，配合 `adb reverse`）**
  ```powershell
  .\install.ps1 -InstallDirectory 'D:\DouluoServer' -ListenAddress 127.0.0.1 -ClientAddress 127.0.0.1
  ```

### 第 2 步：初始化空存档与独立 4096 位签名密钥

```powershell
Set-Location 'D:\DouluoServer'
.\init.ps1
.\init-keys.ps1 -KeysDirectory 'D:\DouluoServer\secrets\packaging' -JavaHome 'C:\Program Files\Java\jdk-21'
```

> 请妥善保管 `secrets\packaging\` 中的私钥，切勿公开上传。

### 第 3 步：打包绑定你服务器 IP 的专属客户端 APK

脚本会自动读取包内脱敏模板底包 `client\douluo-client-template.apk` 与 `deployment.json` 中的 `clientAddress`，生成绑定你 IP 与独立公钥的正式客户端 `D:\DouluoServer\client\huanghun-local-4.2.apk`，同时签出双 RSA 验签更新频道 `content\client-updates\channels\lan\shell-4.json` 并回写 `deployment.json`：

```powershell
.\retarget-apk.ps1 `
  -InstallDirectory 'D:\DouluoServer' `
  -KeysDirectory 'D:\DouluoServer\secrets\packaging' `
  -PythonExe 'D:\PythonEnv\Scripts\python.exe' `
  -JavaHome 'C:\Program Files\Java\jdk-21' `
  -AndroidBuildTools 'C:\Android\Sdk\build-tools\35.0.0'
```

### 第 4 步：预检、启动并安装客户端

```powershell
.\start.ps1 -ConfigPath .\deployment.json -CheckOnly
.\start.ps1 -ConfigPath .\deployment.json
```

服务启动后，将生成的 `D:\DouluoServer\client\huanghun-local-4.2.apk` 传到 Android 手机安装即可登录游玩。详细参数与 USB / 存档备份恢复指引请见 [deployment/windows/README.md](deployment/windows/README.md)。

---

## 二、端口放行与安全提醒

1. **只需开放 2 个 TCP 端口**：在云服务器安全组与 Windows 防火墙中仅放行 **TCP `19080`**（游戏网关）与 **TCP `44089`**（静态资源与更新频道 HTTP）。
2. **严禁暴露管理端口 `44090`**：管理后台（`http://127.0.0.1:44090/admin`）强制仅绑定本机回环，切勿映射到公网或局域网；如需远程访问，请通过 SSH 隧道或堡垒机在本机转发。
3. **明文协议注意**：游戏网关 TCP `19080` 与内容 HTTP `44089` 为明文协议。公网部署时建议按需在安全组限制访问来源 IP，勿复用个人常用密码。
4. **支持的 IP 范围**：部署与重定位脚本统一支持合法单播 IPv4（公网 IPv4、RFC1918 私网、CGNAT `100.64.0.0/10` 及 `127.0.0.1`），拒绝 `0.0.0.0/8`、非 `127.0.0.1` 回环、`169.254.0.0/16`、多播/保留/广播地址及混合回环配置。
5. **冷备与迁移**：停服后可使用安装目录中的 `.\backup.ps1` 与 `.\restore.ps1` 完成跨服整组存档的冷备与迁移。

---

## 三、从 Git 源码树自行构建说明

本 Git 代码仓库本身仅跟踪 **722 个自研纯文本文件**，不包含编译产物、原游戏依赖资源、APK、密钥或玩家存档：

- `src/LocalEdition.Server/`（702 个文件：698 个 C# 源文件、`wwwroot/admin.html`、`Admin/OperatorMail.html`、`LocalEdition.Server.csproj`、`packages.lock.json`）
- `deployment/windows/`（16 个文件：PowerShell / Python 部署与 APK 重定位脚本、零外部 NuGet 依赖的 `.NET 8` `ClientPackageTool` 源码、`inputs.json` 校验清单、`appsettings.example.json` 及中文部署说明）
- 根目录：`.gitignore`、`Directory.Build.props`、`global.json`、`README.md`（4 个文件）

若仅克隆本 Git 代码仓，需自备与 `deployment/windows/inputs.json` 哈希匹配的 `vendor/` 与 `content/` 目录，并在调用 `install.ps1` 时显式指定 `-SourceRoot` 与 `-ContentDirectory`（详见 [deployment/windows/README.md](deployment/windows/README.md)）。

---

## English Summary (`v1.1.0`)

This repository contains the self-authored `.NET 8` local-edition game server source (`src/LocalEdition.Server/`, 702 files) and Windows x64 deployment + Android APK IP-retargeting/self-signing tools (`deployment/windows/`, 16 files), with **no hardcoded IPs, private keys, or player saves**.

- **Major `v1.1.0` highlights**: 2026-12-04 merged server milestone (permanent VIP progression & title policy, B13 Wonderland & B14 Field Fight backends, original-gameplay rule preservation, cross-day online sync, P0 stability fixes) plus universal IPv4 deployment scripts (`install.ps1`, `init.ps1`, `init-keys.ps1`, `retarget-apk.ps1`, `start.ps1`, `backup.ps1`, `restore.ps1`, and zero-dependency `.NET 8` `ClientPackageTool`).
- **Supported addressing**: Public unicast IPv4 (including cloud NAT with separate internal NIC `ListenAddress` and public `ClientAddress`), RFC1918 private LAN IPv4, CGNAT `100.64.0.0/10`, and `127.0.0.1` USB loopback.
- **Security boundary**: Expose only TCP `19080` (gateway) and TCP `44089` (HTTP content/updates) as needed; keep management bound strictly to `127.0.0.1:44090`.
- **Release bundle**: See [Releases v1.1.0](https://github.com/gongyuanshen/douluo-local-edition/releases/tag/v1.1.0) and [deployment/windows/README.md](deployment/windows/README.md) for complete setup instructions.
