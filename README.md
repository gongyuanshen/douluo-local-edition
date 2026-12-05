# xx传说本地版 — 服务端源码与 Windows 一键部署工具（v1.1.0）

本仓库提供基于 `.NET 8` 自研的本地版游戏服务端源码（`src/LocalEdition.Server/`）及 Windows x64 编译安装、独立密钥生成、安卓客户端 APK 重定位自签名工具（`deployment/windows/`）。**不包含任何预设服务器 IP、个人私钥或玩家存档。**

> **新手部署请直接去 [Releases v1.1.0](https://github.com/gongyuanshen/douluo-local-edition/releases/tag/v1.1.0) 下载以下两个文件：**
> 1. **`Douluo-Full-Deploy-Windows-x64-v1.1.0.zip`**（完整一体化部署包，含源码、配表、静态资源、脱敏模板 APK 与脚本）
> 2. **`详细部署教程.txt`**（纯文本保姆级教程，按【第一步】至【第八步】写清环境安装、查 IP、开端口与常见报错排查，下载后用记事本打开照做即可）

---

## 快速概览（Windows x64）

先确保本机已安装：`.NET SDK 8.0.425`、`Python 3 + UnityPy==1.25.4`、`JDK 21+`、`Android SDK Build-Tools 35.0.0`。

### 第一步：解压一体化部署包
将 `Douluo-Full-Deploy-Windows-x64-v1.1.0.zip` 解压至纯英文无空格目录（推荐 `D:\DouluoDeploy`）。

### 第二步：编译并安装服务端
以管理员身份打开 PowerShell，进入 `D:\DouluoDeploy\deployment\windows`，将示例 IP 替换为你自己的真实 IPv4（目标目录 `D:\DouluoServer` 须事先不存在）：

**情况 A：云服务器公网 IP（内网网卡 IP 如 `10.0.4.8`，公网 IP 如 `203.0.113.10`）**
```powershell
cd D:\DouluoDeploy\deployment\windows
.\install.ps1 -InstallDirectory "D:\DouluoServer" `
  -ListenAddress 10.0.4.8 -ClientAddress 203.0.113.10
```

**情况 B：个人电脑局域网（同 Wi-Fi，如 `192.168.1.20`）**
```powershell
cd D:\DouluoDeploy\deployment\windows
.\install.ps1 -InstallDirectory "D:\DouluoServer" `
  -ListenAddress 192.168.1.20 -ClientAddress 192.168.1.20
```

### 第三步：初始化空存档并生成独立 4096 位密钥
```powershell
cd D:\DouluoServer
.\init.ps1
.\init-keys.ps1 -KeysDirectory "D:\DouluoServer\secrets\packaging" `
  -JavaHome "C:\Program Files\Java\jdk-21"
```

### 第四步：打包绑定你 IP 的安卓客户端 APK
将下面 3 行路径改为你本机实际路径后执行：
```powershell
$py  = (Get-Command python).Source
$jdk = "C:\Program Files\Java\jdk-21"
$bt  = "D:\Android\build-tools\35.0.0"

.\retarget-apk.ps1 -InstallDirectory "D:\DouluoServer" `
  -PythonExe $py -JavaHome $jdk -AndroidBuildTools $bt
```
生成好的专属 APK 位于 `D:\DouluoServer\client\huanghun-local-4.2.apk`。

### 第五步：放行端口并启动服务
在 Windows 防火墙与云服务器安全组中**仅放行 TCP `19080` 与 TCP `44089`**（严禁暴露管理端口 `44090`），然后启动：
```powershell
.\start.ps1 -ConfigPath .\deployment.json -CheckOnly
.\start.ps1 -ConfigPath .\deployment.json
```
将 `D:\DouluoServer\client\huanghun-local-4.2.apk` 传到手机安装即可登录游玩。

---

## 更多文档与安全说明

- **最完整的新手步骤、软件安装指引、防火墙一键命令与报错排查**：见 [Releases v1.1.0](https://github.com/gongyuanshen/douluo-local-edition/releases/tag/v1.1.0) 附件中的 **`详细部署教程.txt`**。
- **脚本参数、USB 调试模式与存档冷备恢复**：见 [deployment/windows/README.md](deployment/windows/README.md)。
- **管理后台**：仅限服务器本机浏览器访问 `http://127.0.0.1:44090/admin`，切勿映射至局域网或公网。
- **仓库纯文本范围**：本 Git 源码树跟踪 722 个自研纯文本文件（`src/LocalEdition.Server/` 702 + `deployment/windows/` 16 + 根构建文件 4），不含二进制、密钥或存档。
