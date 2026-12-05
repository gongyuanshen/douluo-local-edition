# Windows 部署与客户端重定位工具（v1.1.0）

本目录提供 Windows x64 服务端部署脚本及配套 Android 客户端 APK 重定位/自签名脚本，**不预填任何特定 IP、个人密钥或玩家存档**，支持以下三种部署网络形态：

1. **云服务器公网 IPv4（含云 NAT 内外网分离）**：`ListenAddress` 填云服务器内网网卡 IPv4（如 `10.0.4.8`；若公网 IP 直接绑在网卡上则同填公网 IP），`ClientAddress` 填云服务器公网 IPv4（如 `203.0.113.10`）。
2. **个人电脑 / 家庭局域网私网 IPv4**：`ListenAddress` 与 `ClientAddress` 同填本机局域网 IPv4（如 `192.168.1.20`）。
3. **本机 USB 回环（`127.0.0.1`）**：`ListenAddress` 与 `ClientAddress` 均填 `127.0.0.1`，配合 `adb reverse` 使用。

> 支持所有合法单播 IPv4（公网 IPv4、RFC1918 私网、CGNAT `100.64.0.0/10` 及 `127.0.0.1`），拒绝 `0.0.0.0/8`、非 `127.0.0.1` 回环、`169.254.0.0/16`、多播/保留/广播地址及混合回环配置。

## 环境要求

### 1. 部署并运行服务端必需
- Windows x64、Windows PowerShell 5.1 或 PowerShell 7
- .NET SDK **8.0.425**（含服务运行所需的 ASP.NET Core 8 运行时）

### 2. 重定位并自签名配套 Android APK 必需
- Python 3，且已安装 **UnityPy 1.25.4**（切勿带 `-O` 参数运行）
- JDK（含 `java.exe` 与 `keytool.exe`，通过 `JAVA_HOME` 或 `-JavaHome` 指定）
- Android SDK Build-Tools（含 `zipalign.exe`、`aapt2.exe` 与 `lib/apksigner.jar`，通过 `ANDROID_BUILD_TOOLS` 或 `-AndroidBuildTools` 指定）

## 一、安装并启动服务端

在部署包内的 `deployment\windows` 目录执行（若在一体化部署包中运行，`-SourceRoot` 与 `-ContentDirectory` 可省略，脚本会自动识别上级目录中的源码、`vendor\`、`content\` 与 `client\douluo-client-template.apk`；若单独使用工具包，请显式传入 `-SourceRoot` 与 `-ContentDirectory`）。

以下地址均为**占位示例**，请替换为你自己的实际 IPv4（安装目标目录必须事先不存在，父目录需先创建）：

### 场景 A：云服务器公网 IPv4（例如内网网卡 `10.0.4.8`，公网 IP `203.0.113.10`）

```powershell
.\install.ps1 -InstallDirectory 'D:\DouluoServer' -ListenAddress 10.0.4.8 -ClientAddress 203.0.113.10
Set-Location 'D:\DouluoServer'
.\init.ps1
```

### 场景 B：个人电脑局域网私网 IPv4（例如 `192.168.1.20`）

```powershell
.\install.ps1 -InstallDirectory 'D:\DouluoServer' -ListenAddress 192.168.1.20 -ClientAddress 192.168.1.20
Set-Location 'D:\DouluoServer'
.\init.ps1
```

## 二、生成独立密钥并打包绑定你 IP 的客户端 APK

通用模板底包（`client\douluo-client-template.apk`）已脱敏为 `127.0.0.1` 与一次性占位签名，**不包含任何作者 IP 或密钥**。每位部署者都必须先生成自己的 4096 位密钥，再重新打包出绑定自己 IP 的正式客户端 APK：

1. **生成你自己的 4096 位频道密钥与 APK 签名密钥**（拒绝覆盖已有密钥；请妥善保管 `secrets\packaging\`，切勿公开）：

```powershell
Set-Location 'D:\DouluoServer'
.\init-keys.ps1 -KeysDirectory 'D:\DouluoServer\secrets\packaging' -JavaHome 'C:\Program Files\Java\jdk-21'
```

2. **将模板 APK 绑定到当前 `deployment.json` 中的 `clientAddress` 并签出更新频道 `shell-4.json`**（省略 `-InputApk` 与 `-ClientAddress` 时自动读取 `client\douluo-client-template.apk` 与 `deployment.json`）：

```powershell
.\retarget-apk.ps1 `
  -InstallDirectory 'D:\DouluoServer' `
  -KeysDirectory 'D:\DouluoServer\secrets\packaging' `
  -PythonExe 'D:\PythonEnv\Scripts\python.exe' `
  -JavaHome 'C:\Program Files\Java\jdk-21' `
  -AndroidBuildTools 'C:\Android\Sdk\build-tools\35.0.0'
```

该命令会自动完成：
- 读取输入底包包名（通用模板 `com.hhgame.dlhh.local.lan` 兼容公网 IP、私网 IP、CGNAT 及 `127.0.0.1`；USB 专用底包 `com.hhgame.dlhh.local` 仅限 `127.0.0.1`）；
- 精准重写 `GatewayConfig`、`HotUpdateConfig`（写入你的 4096 位 `channel-public-key.json` 公钥）及 `Douluo.Reborn.Runtime.dll` 中的称号图片白名单地址（并清除旧地址字符串），其余游戏资源逐字节不变；
- 执行 16 KiB `zipalign` 与 APK Signature Scheme v2/v3 签名并校验指纹；
- 生成并双验签 `content\client-updates\channels\{lan|local}\shell-4.json`，输出 `D:\DouluoServer\client\huanghun-local-4.2.apk` 并回写 `deployment.json` 的 `apkPath`；
- 也可不传 `-InstallDirectory`，通过 `-InputApk`、`-ClientAddress`、`-OutputApk`（及可选 `-ChannelOutput`）独立打包。

3. **预检并启动服务端**：

```powershell
.\start.ps1 -ConfigPath .\deployment.json -CheckOnly
.\start.ps1 -ConfigPath .\deployment.json
```

启动后将生成的 `D:\DouluoServer\client\huanghun-local-4.2.apk` 安装到 Android 手机即可连接。可在第二个终端做连通性自检（把示例地址换成你的 `ClientAddress`）：

```powershell
Test-NetConnection 203.0.113.10 -Port 19080
Invoke-RestMethod http://203.0.113.10:44089/api/v1/login-announcements
```

## 三、端口、防火墙与安全提醒（必读）

- **放行端口**：仅需在云安全组 / Windows 防火墙放行 **TCP `19080`**（游戏网关）与 **TCP `44089`**（静态资源与更新频道 HTTP）。
- **严禁暴露管理口**：管理后台强制只监听 **`http://127.0.0.1:44090/admin`**，切勿将其映射到公网或局域网；如需远程访问，请通过 SSH 隧道或堡垒机在本机转发。
- **明文协议提示**：TCP `19080` 与 HTTP `44089` 为明文协议；若用于公网环境，请自行控制安全组访问来源白名单，切勿复用真实重要密码。
- **签名身份提示**：每位部署者生成的签名密钥独立；若手机已安装过其他证书签名的同包名客户端，Android 会拒绝覆盖安装，需先卸载旧包或自行备份。

## 四、USB 回环模式（`127.0.0.1`）

将 `ListenAddress` 和 `ClientAddress` 均设为 `127.0.0.1` 并重签 APK 后，用 `adb devices -l` 确认目标手机序列号并建立端口反向转发：

```powershell
$serial = Read-Host '输入已授权的目标手机序列号'
adb -s $serial reverse --list
adb -s $serial reverse --no-rebind tcp:19080 tcp:19080
adb -s $serial reverse --no-rebind tcp:44089 tcp:44089
adb -s $serial reverse --list
```

## 五、已有服升级与存档备份

按 Ctrl+C 正常停旧服并保留旧目录。安装到全新目录后**不要运行 `init.ps1`**，改用 `backup.ps1` 与 `restore.ps1` 迁移整组存档：

```powershell
.\backup.ps1 -DataDirectory 'D:\OldDouluoServer\data' -Archive 'D:\before-upgrade.zip'
.\restore.ps1 -Archive 'D:\before-upgrade.zip'
.\start.ps1 -ConfigPath .\deployment.json
```
