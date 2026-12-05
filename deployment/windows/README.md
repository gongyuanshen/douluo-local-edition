# Windows 部署与客户端私网重定位工具（v1.1.0）

这是 **需要自备匹配依赖的自托管部署工具**，不是下载后直接开服的完整游戏包。它不会从网上下载原版资源，也不包含服务端编译二进制、原游戏配表、客户端 APK、签名私钥或玩家存档。安装成功表示服务端文件已编译并安装，不代表手机已经连通。

## 准备材料

### 1. 部署服务端必需
1. Windows x64、Windows PowerShell 5.1 或 PowerShell 7、.NET SDK **8.0.425**（含服务运行所需的 ASP.NET Core 8 运行时）。
2. 从同一个发布标签下载的服务端源码。普通源码 ZIP 也可以，不要求安装 Git。
3. 有权自备的 **匹配版本**：把 `inputs.json` 的 `vendor` 项放入源码目录的 `vendor/`；把 `content` 项放入另一个目录，保留表中相对路径。清单含文件名、长度及 SHA-256，不含文件内容。至少需要协议 DLL、协议帧源码、游戏配表和对应的静态内容。

### 2. 重定位并自签名配套 Android APK 必需（可选）
如果你已经合法持有兼容的本地版 Android 客户端底包（私网 LAN 模式需 `com.hhgame.dlhh.local.lan` 底包，USB 回环模式需 `com.hhgame.dlhh.local` 底包），并希望将其绑定到你自己的私网 IPv4、使用你自己的 4096 位签名密钥重新签名并签发更新频道 `shell-4.json`，另需准备：
1. Python 3 且已安装 **UnityPy 1.25.4**（勿使用 `-O` 优化参数运行）。
2. JDK（含 `java.exe` 与 `keytool.exe`，可通过 `JAVA_HOME` 或 `-JavaHome` 指定）。
3. Android SDK Build-Tools（含 `zipalign.exe`、`aapt2.exe` 与 `lib/apksigner.jar`，可通过 `ANDROID_BUILD_TOOLS` 或 `-AndroidBuildTools` 指定）。

## 安装并启动服务端

在解压部署工具后的目录执行。下面的 `192.168.1.20` 是示例；必须换成服务主机实际使用、手机可到达的私网 IPv4。安装目标必须不存在，父目录要先建立。

```powershell
.\install.ps1 -SourceRoot 'D:\DouluoSource' -ContentDirectory 'D:\DouluoContent' `
  -InstallDirectory 'D:\DouluoServer' -ListenAddress 192.168.1.20 -ClientAddress 192.168.1.20
Set-Location 'D:\DouluoServer'
.\init.ps1
.\start.ps1 -ConfigPath .\deployment.json -CheckOnly
.\start.ps1 -ConfigPath .\deployment.json
```

每条命令成功后再执行下一条。安装会核对输入、锁定还原 NuGet、编译服务端并写入 `deployment.json`。正式启动只读这份地址配置，不改网卡或防火墙。相同 Wi-Fi 下两项地址填同一个值；`listenAddress` 要在本机，`clientAddress` 是手机要访问的地址。在第二个终端执行：

```powershell
Test-NetConnection 192.168.1.20 -Port 19080
Invoke-RestMethod http://192.168.1.20:44089/api/v1/login-announcements
```

## 生成自有密钥并重定位配套 APK（推荐在安装目录执行）

客户端 APK 内部静态绑定了游戏网关地址、内容/更新频道地址、4096 位 RSA 频道公钥以及 LAN 称号图片白名单，因此更换局域网 IP 或独立部署时需生成自己的签名密钥并重签 APK。

1. **首次生成独立的 4096 位频道密钥与 APK 签名密钥**（拒绝覆盖已有密钥；请妥善保管 `secrets\packaging\`，切勿公开）：

```powershell
Set-Location 'D:\DouluoServer'
.\init-keys.ps1 -KeysDirectory 'D:\DouluoServer\secrets\packaging' -JavaHome 'C:\Program Files\Java\jdk-21'
```

2. **将自备的兼容底包重定位到当前 `deployment.json` 中的 `clientAddress` 并签出 `shell-4.json`**：

```powershell
.\retarget-apk.ps1 `
  -InputApk 'D:\Inputs\compatible-lan.apk' `
  -InstallDirectory 'D:\DouluoServer' `
  -KeysDirectory 'D:\DouluoServer\secrets\packaging' `
  -PythonExe 'D:\PythonEnv\Scripts\python.exe' `
  -JavaHome 'C:\Program Files\Java\jdk-21' `
  -AndroidBuildTools 'C:\Android\Sdk\build-tools\35.0.0'
```

该命令会自动完成以下核验与输出：
- 核对输入底包包名与目标模式一致（私网 IPv4 对应 `com.hhgame.dlhh.local.lan`，`127.0.0.1` 对应 `com.hhgame.dlhh.local`）；
- 仅更新 `GatewayConfig`、`HotUpdateConfig`（写入你的 `channel-public-key.json` 公钥）及 LAN 模式下的 `Douluo.Reborn.Runtime.dll` 称号图片白名单地址，其余条目保持逐字节不变；
- 执行 16 KiB `zipalign` 与 APK Signature Scheme v2/v3 签名，并核验签名证书指纹与你的 `apk-signing.p12` 一致；
- 生成并双验签 `content\client-updates\channels\{lan|local}\shell-4.json`，同时把重签后的 APK 写入 `D:\DouluoServer\client\huanghun-local-4.2.apk` 并更新 `deployment.json` 的 `apkPath`（之后运行 `start.ps1 -ConfigPath .\deployment.json` 即自动提供 `/client-updates/releases/huanghun-local-4.2.apk` 的 HTTP 200/206 下载）；
- 也可不传 `-InstallDirectory`，改用 `-ClientAddress`、`-OutputApk`（及可选 `-ChannelOutput`）独立输出。

> 注意：用你新生成的密钥签名后，若手机上曾安装过不同证书签名的同包名客户端，Android 覆盖安装会报签名不一致，需按需备份/更换安装身份。

## 网络与安全边界（重要）

- 游戏网关 TCP `19080` 与内容 HTTP `44089` 均为**明文协议**，因此服务端脚本与客户端重定位脚本**均强制拦截公网 IP**，只允许 RFC1918 私网 IPv4（`10.0.0.0/8`、`172.16.0.0/12`、`192.168.0.0/16`）或回环 `127.0.0.1`。
- **如需在远端云服务器上部署**：请勿尝试放开公网明文直连；请在云服务器与手机间使用 **WireGuard / ZeroTier** 等组建私有虚拟局域网（分配 `10.x.x.x` 或 `192.168.x.x` 地址），将服务端和 APK 绑定到该虚拟私网地址即可。
- 管理页仅由服务器本机访问 `http://127.0.0.1:44090/admin`，切勿映射到局域网或公网。同网防火墙仅向私网设备放行 TCP `19080`、`44089`。

## USB 回环模式（`127.0.0.1`）

如果使用兼容 USB 客户端，可将两项地址均设为 `127.0.0.1`（并用 USB 底包重签）。先用 `adb devices -l` 确认已授权设备的序列号，再仅为缺失的端口创建映射；同一端口已有其他映射时，先停下来确认：

```powershell
$serial = Read-Host '输入已授权的目标手机序列号'
adb -s $serial reverse --list
adb -s $serial reverse --no-rebind tcp:19080 tcp:19080
adb -s $serial reverse --no-rebind tcp:44089 tcp:44089
adb -s $serial reverse --list
```

## 已有服升级

按 Ctrl+C 正常停旧服，保留旧目录。安装到全新目录后**不要运行 `init.ps1`**。用新工具对旧档创建整组备份，再恢复到新目录：

```powershell
.\backup.ps1 -DataDirectory 'D:\OldDouluoServer\data' -Archive 'D:\before-upgrade.zip'
.\restore.ps1 -Archive 'D:\before-upgrade.zip'
.\start.ps1 -ConfigPath .\deployment.json
```

如果安装报告某些路径丢失或哈希不匹配，按报错补齐匹配版本，不要创建空文件绕过校验。公开提问题请写系统、客户端模式、复现步骤和报错；不要附 APK、账号、完整存档、私钥或令牌。
