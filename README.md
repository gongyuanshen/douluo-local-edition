# xx传说本地版 — 服务端源码与 Windows 一键部署工具（v1.1.0）

本仓库提供基于 `.NET 8` 自研的本地版游戏服务端源码（`src/LocalEdition.Server/`）及 Windows x64 编译安装、独立密钥生成、安卓客户端 APK 重定位自签名工具（`deployment/windows/`）。**不包含任何预设服务器 IP、个人私钥或玩家存档。**

> **新手部署请直接去 [Releases v1.1.0](https://github.com/gongyuanshen/douluo-local-edition/releases/tag/v1.1.0) 下载以下三个文件：**
> 1. **`Douluo-Full-Deploy-Windows-x64-v1.1.0.zip`**（完整一体化部署包，含源码、配表、静态资源、脱敏模板 APK 与脚本）
> 2. **`详细部署教程.txt`**（纯文本保姆级教程，按【第一步】至【第八步】写清环境安装、查 IP、开端口与常见报错排查，下载后用记事本打开照做即可）
> 3. **`玩法.md`**（服务端代码完成情况与已开发玩法/未开发活动详细清单，也可直接在仓库点击查看 [玩法.md](玩法.md)）

---

## ⚠️ 重要说明：服务端完成度与玩法局限（部署前必看）

> [!WARNING]
> **本项目并非官方原版完整服务端，无法覆盖原游戏的全部历史活动与玩法！**

1. **客户端基座与服务端重建流程（无官方原版服务端源码）**：
   - **安卓客户端 APK**：基于 **`hh4.2版本`** 旧版客户端改造、脱敏与重签打包，沿用其运行框架、静态资源与网络通信协议；
   - **服务端代码（`src/LocalEdition.Server/` 共 702 个 C# 源文件）**：在没有任何官方原版服务端源码、数据库或后台配置的前提下从零逆向重建，全部规则与数值严格遵循 **`bl1013版本` → `hh4.2版本` → `单机版` → `自定义规则`** 的四级递进流程（优先对齐 `bl1013版本` 数值与产出，缺失项补查 `hh4.2版本`，仍缺再参考旧 `单机版` 且不引入 GM 无限资源，三者皆缺的后台黑盒参数以确定性自定义本地规则补齐闭环）。
2. **活动与玩法覆盖有限**：
   - **已开发闭环**：凡是在现有旧版客户端包中具备明确客户端入口、网络协议与静态配表支撑的核心内容——包括 **18 项阵容与角色穿戴养成回收**、**14 类 PVE 副本与挑战**（主线 174 章、精英与外敌入侵、日常副本、海神试炼、神禁之地、神秘矿洞、远古遗迹、神核、兽族入侵、世界 Boss、奇境探险等）、**10 类同服与跨服竞技组队**（夺骨、斗魂场、霸主、神王之路、巅峰之路、共战神界、龙神传说含机器人自动补席、领域争夺、64 强巅峰斗魂场、四周跨服争霸）、**完整宗门与社交体系**以及 **约 20 项常驻与周期活动**——服务端均已开发并打通完整存档闭环（缺失的原服黑盒参数采用确定性本地规则补齐）。
   - **未开发内容**：原版商业服中大量**纯依赖官方后台实时动态下发配置**或旧客户端仅有残缺空壳的活动与入口均**未开发**（例如：开服七日目标/七日狂欢、全服充值/消费/战力冲榜、一钻夺宝、海神聚宝、迎财神、月末抽奖、幸运翻牌、连线、马拉松、限时折扣/弹窗礼包、普通道具团购、好友切磋、独立龙穴、玩家发红包等）。
3. **去现金化与体验边界**：已彻底移除真实现金充值通道，改用游戏内**「代金券」**（通过兑换码或本机管理后台发放）完成月卡、扫荡特权、直购与五类充值活动闭环，并剔除了特定参考私服专属纪念道具链。此外，定时玩法严格按服务器北京时间（`UTC+8`）与角色等级开放；大存档下个别跨区写操作响应偏慢、赛中实时战报回放及少数缺材料点击无飘字等客户端细节仍存在已知局限。
4. **完整清单查阅与下载**：已开发玩法细目、未开发活动清单及新存档子模块启用说明，请务必阅读 **[玩法.md](玩法.md)**（或前往 [Releases v1.1.0](https://github.com/gongyuanshen/douluo-local-edition/releases/tag/v1.1.0) 附件下载 `玩法.md`）。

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

- **服务端完成情况、已开发玩法与未开发活动完整清单**：见 [玩法.md](玩法.md)（Releases 附件同提供下载）。
- **最完整的新手步骤、软件安装指引、防火墙一键命令与报错排查**：见 [Releases v1.1.0](https://github.com/gongyuanshen/douluo-local-edition/releases/tag/v1.1.0) 附件中的 **`详细部署教程.txt`**。
- **脚本参数、USB 调试模式与存档冷备恢复**：见 [deployment/windows/README.md](deployment/windows/README.md)。
- **管理后台**：仅限服务器本机浏览器访问 `http://127.0.0.1:44090/admin`，切勿映射至局域网或公网。
- **仓库纯文本范围**：本 Git 源码树跟踪 723 个自研纯文本文件（`src/LocalEdition.Server/` 702 + `deployment/windows/` 16 + 根文档与构建文件 5），不含二进制、密钥或存档。
