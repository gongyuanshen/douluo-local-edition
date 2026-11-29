# Windows 部署测试工具

这是 **需要自备依赖的部署预览**，不是下载后直接开服的游戏整包。它不会从网上下载原版资源，不会对 APK 签名或修改安卓客户端。安装成功表示服务端文件已编译并安装，不表示手机已经连通。

## 准备材料

1. Windows x64、Windows PowerShell 5.1 或 PowerShell 7、.NET SDK **8.0.425**（含服务运行所需的 ASP.NET Core 8 运行时）。
2. 从同一个发布标签下载的服务端源码。普通源码 ZIP 也可以，不要求安装 Git。
3. 有权自备的 **匹配版本**：把 `inputs.json` 的 `vendor` 项放入源码目录的 `vendor/`；把 `content` 项放入另一个目录，保留表中相对路径。清单含文件名、长度及 SHA-256，不含文件内容。至少需要协议 DLL、协议帧源码、游戏配表和对应的静态内容。没有一条命令能够从任意游戏 APK 生成这些依赖。
4. 游戏测试另需有权使用的兼容 Android 客户端。它的游戏网关和资源地址都要匹配；原版 APK 或为其他地址打包的 LAN APK 不能直接用。此发布 **未提供 APK、APK 打包命令、签名密钥或更新频道**。

## 安装并启动

在解压部署工具后的目录执行。下面的 `192.168.1.20` 是示例；必须换成服务主机实际使用、手机可到达的私网 IPv4。安装目标必须不存在，父目录要先建立。

```powershell
.\install.ps1 -SourceRoot 'D:\DouluoSource' -ContentDirectory 'D:\DouluoContent' `
  -InstallDirectory 'D:\DouluoServer' -ListenAddress 192.168.1.20 -ClientAddress 192.168.1.20
Set-Location 'D:\DouluoServer'
.\init.ps1
.\start.ps1 -ConfigPath .\deployment.json -CheckOnly
.\start.ps1 -ConfigPath .\deployment.json
```

每条命令成功后再执行下一条。安装会核对输入、锁定还原 NuGet、编译服务端，写入 `deployment.json`。正式启动只读这份地址配置，不改网卡或防火墙。相同 Wi-Fi 下两项地址填同一个值；`listenAddress` 要在本机，`clientAddress` 是手机要访问的地址。在第二个终端执行：

```powershell
Test-NetConnection 192.168.1.20 -Port 19080
Invoke-RestMethod http://192.168.1.20:44089/api/v1/login-announcements
```

HTTP 与 TCP 都通后，再用地址匹配的客户端注册、建角、打一场，重启后核对角色和结算。管理页仅由服务器本机访问 `http://127.0.0.1:44090/admin`。同网测试如需加防火墙规则，只向私网测试设备放行 TCP `19080`、`44089`，勿向互联网开放。工具只支持私网 IPv4 或回环；公网、域名、异网 VPN 和 Linux 均不在此预览的验收范围。

如果已拥有兼容 USB 客户端，可将两项地址均设为 `127.0.0.1`。先用 `adb devices -l` 确认已授权设备的序列号，再仅为缺失的端口创建映射；同一端口已有其他映射时，先停下来确认。

```powershell
$serial = Read-Host '输入已授权的目标手机序列号'
adb -s $serial reverse --list
adb -s $serial reverse --no-rebind tcp:19080 tcp:19080
adb -s $serial reverse --no-rebind tcp:44089 tcp:44089
adb -s $serial reverse --list
```

## 已有服升级

按 Ctrl+C 正常停旧服，保留旧目录。安装到全新目录后不运行 `init.ps1`。用新工具对旧档创建整组备份，再恢复到新目录：

```powershell
.\backup.ps1 -DataDirectory 'D:\OldDouluoServer\data' -Archive 'D:\before-upgrade.zip'
.\restore.ps1 -Archive 'D:\before-upgrade.zip'
.\start.ps1 -ConfigPath .\deployment.json
```

如果安装报告某些路径丢失或哈希不匹配，按报错补齐匹配版本，不要创建空文件绕过校验。公开提问题请写系统、客户端模式、复现步骤和报错；不要附 APK、账号、完整存档、私钥或令牌。
