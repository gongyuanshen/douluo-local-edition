# xx传说本地版 — 服务端源码与 Windows 一键部署工具（v1.2.0）

本仓库提供基于 `.NET 8` 自研的本地版游戏服务端源码（`src/LocalEdition.Server/` 与共享协议 `client/quality-of-life/`）及 Windows x64 编译安装、独立密钥生成、安卓客户端 APK 重定位自签名工具（`deployment/windows/`）。**不包含任何预设服务器 IP、个人私钥或玩家存档。**

> **新手部署请直接去 [Releases v1.2.0](https://github.com/gongyuanshen/douluo-local-edition/releases/tag/v1.2.0) 下载以下三个文件：**
> 1. **`Douluo-Full-Deploy-Windows-x64-v1.2.0.zip`**（完整一体化部署包，含服务端完整源码、408 个配表、静态资源、已脱敏的最新通用模板 APK 与全套脚本）
> 2. **`Deploy-Guide-CN.txt`**（纯文本保姆级教程，按【第一步】至【第八步】写清环境安装、查 IP、开端口与常见报错排查，下载后用记事本打开照做即可）
> 3. **`Gameplay-Coverage-CN.md`**（服务端代码完成情况与已开发玩法/未开发活动详细清单，也可直接在仓库点击查看 [玩法.md](玩法.md)）

---

## v1.2.0 核心更新亮点

- **`hh6.0版本` 精选内容（M1–M11）全量实装并真机验证闭环**：
  - **养成突破上限**：神翼至尊 8 阶（124 帧彩虹光环）/ 200 级精炼 / 9 孔镶嵌与原地合成 / 20 阶共鸣 / 10–14 级神石转换；星命 17–26 座（81–130 节点）+ 满级溢出经验 + 主角升七彩与攻/防光环切换；神核 6–10 章 + 16 种金/彩神核与 5 页签斗魂商店 + 43–122 档成就；心法 300 级 / 3–5 阶突破 / 自动洗练（锁行与预算停手）/ 双档全返重生 / 钻石续费心法特权；神佑 6 组 40 级（含山川闪避词条）+ 破印升级与神佑重生；主角武魂传承 37–47（男女 22 套实战模型）+ 图鉴 19–24 + 一键强化全部至 360 级。
  - **新增活动与双主题**：史莱克学院（代金券优先/钻石兜底无现金内院激活、任务联动、买等级与学分商店）、幸运狂欢砸金蛋（100 幸运值必出彩蛋大奖）、七日目标跨服主题冲榜（跨区排名、`CMD 253` 查跨服阵容、跨周自动结榜发永久邮件与轮换主题）、以及「新版 ↔ 怀旧版」完整双版视觉主题实时热切换。
- **副本、社交与体验批量扩展**：主线普通副本扩展至 **200 章**、精英副本扩展至 **128 章**、海神试炼第 9 章与组队协同、天启（觉醒）扩展至 **140 阶**与重置、好友切磋、天马竞速、勋章商店、角色改性别符（`40492`）、魂器一键选级、装备 20 件批量重生、魂兵紫升同名橙二次确认、登录页多账号下拉切换、设置页退出到登录界面、全局加速球冷启自动归 `1×`。
- **一键开服体验升级**：`init.ps1` 升级为 **72 项全量新存档自动激活**，初始化空存档后所有同服与跨服玩法开箱即用，无需再手工逐项执行迁移命令。

---

## ⚠️ 重要说明：服务端完成度与玩法局限（部署前必看）

> [!WARNING]
> **本项目并非官方原版完整服务端，无法覆盖原游戏的全部历史活动与玩法！**

1. **客户端基座与服务端重建流程（无官方原版服务端源码）**：
   - **安卓客户端 APK**：基于 **`hh4.2版本`** 旧版客户端改造、脱敏并注入 `hh6.0版本` 精选内容（M1–M11）与双主题客户端补丁重签打包，沿用其运行框架与网络通信协议；
   - **服务端代码（`src/LocalEdition.Server/` 755 个 + `client/quality-of-life/` 12 个，共 767 个 C# 源文件）**：在没有任何官方原版服务端源码、数据库或后台配置的前提下从零逆向重建，全部规则与数值严格遵循 **`bl1013版本` → `hh4.2版本` → `单机版` → `自定义规则`** 的四级递进流程，并在 v1.2.0 进一步融合了 `bl1216版本` 体验扩展与 `hh6.0版本` 精选内容的完整服务端规则及真机验证修复。
2. **活动与玩法覆盖范围**：
   - **已开发闭环**：覆盖 **20+ 项角色/穿戴养成与回收系统**、**14 类 PVE 副本与挑战**（主线 200 章、精英 128 章、海神试炼 9 章含组队、神核 10 章等）、**11 类同服与跨服竞技组队**（含好友切磋、跨服七日主题冲榜、龙神机器人补席、64 强巅峰斗魂场、四周跨服争霸等）、**完整宗门与社交体系**，以及 **史莱克学院、幸运狂欢砸金蛋、七日目标冲榜、夜市、赛马/天马竞速、趣味答题、龙王秘宝、代金券充值闭环等 23+ 项常驻与周期活动**。
   - **未开发内容**：原版商业服中仍依赖官方后台实时动态下发的运营活动（如全服充值/消费/战力冲榜、一钻夺宝、海神聚宝、迎财神、月末抽奖、幸运翻牌、连线、马拉松、限时折扣/弹窗礼包、普通道具团购、独立龙穴、能量塔、海船、玩家发红包等）均**未开发**。
3. **去现金化与体验边界**：已彻底移除真实现金充值通道，改用游戏内**「代金券」**（通过兑换码或本机管理后台发放）及等价钻石兜底完成月卡、扫荡特权、史莱克学院、直购与五类充值活动闭环。此外，定时玩法严格按服务器北京时间（`UTC+8`）与角色等级开放；完整清单请查阅 **[玩法.md](玩法.md)**。

---

## 快速概览（Windows x64）

先确保本机已安装：`.NET SDK 8.0.425`、`Python 3 + UnityPy==1.25.4`、`JDK 21+`、`Android SDK Build-Tools 35.0.0`。

### 第一步：解压一体化部署包
将 `Douluo-Full-Deploy-Windows-x64-v1.2.0.zip` 解压至纯英文无空格目录（推荐 `D:\DouluoDeploy`）。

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

### 第三步：初始化空存档（自动激活 72 项全量模块）并生成独立 4096 位密钥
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
将 `D:\DouluoServer\client\huanghun-local-4.2.apk` 传到手机或平板安装即可登录游玩。

---

## 更多文档与安全说明

- **服务端完成情况、已开发玩法与未开发活动完整清单**：见 [玩法.md](玩法.md)（Releases 附件同提供下载 `Gameplay-Coverage-CN.md`）。
- **最完整的新手步骤、软件安装指引、防火墙一键命令与报错排查**：见 [Releases v1.2.0](https://github.com/gongyuanshen/douluo-local-edition/releases/tag/v1.2.0) 附件中的 **`Deploy-Guide-CN.txt`**。
- **脚本参数、USB 调试模式与存档冷备恢复**：见 [deployment/windows/README.md](deployment/windows/README.md)。
- **管理后台**：仅限服务器本机浏览器访问 `http://127.0.0.1:44090/admin`，切勿映射至局域网或公网。
- **仓库纯文本范围**：本 Git 源码树跟踪 792 个自研纯文本文件（`src/LocalEdition.Server/` 759 + `client/quality-of-life/` 12 + `deployment/windows/` 16 + 根文档与构建文件 5），不含二进制、密钥或存档。
