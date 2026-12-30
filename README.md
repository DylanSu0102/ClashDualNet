# ClashDualNet（Clash 双网切换）

> Cross-platform dual-network proxy switcher & traffic guard for **Clash Verge Rev (Mihomo)** — keep company Wi-Fi/intranet untouched while routing every proxy node through USB tethering or a secondary USB Wi-Fi adapter.

![Version](https://img.shields.io/badge/version-v3.1.0-blue)
![macOS](https://img.shields.io/badge/macOS-13.0%2B%20(Universal)-black?logo=apple)
![Windows](https://img.shields.io/badge/Windows-10%2F11%20(x64)-0078D6?logo=windows)
![License](https://img.shields.io/badge/license-MIT%20%2B%20ReRNDIS%20GPL--2.0-green)

**ClashDualNet** 是一款专为 **[Clash Verge Rev](https://github.com/clash-verge-rev/clash-verge-rev)（Mihomo 内核）** 打造的跨平台双网隔离与流量管控工具。

当你同时连接 **单位内网 / 默认 Wi-Fi** 与 **手机 USB 网络共享 / USB 无线网卡** 时，ClashDualNet 可以让**所有 Clash 代理节点强制走副网卡出网**，不改变系统默认路由、不影响内网与远程桌面（RDP），并提供完整的 **流量统计、限额告警、断线防泄漏与实时耗流排行**。

---

## 📦 直接下载（v3.1.0）

前往 [**Releases 页面**](https://github.com/DylanSu0102/ClashDualNet/releases/latest) 下载对应平台安装包：

| 平台 | 下载文件 | 环境要求 | 说明 |
| :--- | :--- | :--- | :--- |
| **macOS** | [`ClashDualNet-v3.1.0-macOS-Universal.zip`](https://github.com/DylanSu0102/ClashDualNet/releases/latest) | macOS 13.0+（Apple Silicon / Intel 通用） | 一体化版，已内置 ReRNDIS 驱动与自愈路由守护进程 |
| **Windows** | [`ClashDualNet-v3.1.0-Windows-x64.zip`](https://github.com/DylanSu0102/ClashDualNet/releases/latest) | Windows 10 / 11（64 位） | 免安装单文件版（已内置 .NET 10 运行时），开箱即用 |

---

## ✨ 核心功能

- **一键双网模式切换**：在 **外网副网卡模式（USB / USB Wi-Fi）** 与 **默认网络模式（系统主网卡）** 之间秒级切换，自动同步 Clash Verge 扩展脚本（`Script.js` 及当前订阅关联脚本）。
- **无感双网隔离，不影响内网**：所有代理节点与 `proxy-providers` 自动绑定 `interface-name` + `ip-version: ipv4`，代理 DNS 走副网卡网关，内网直连与 RDP 保持走主网卡。
- **副网卡白名单直连兜底（防偷跑流量）**：在 USB / 副网卡模式下默认自动将订阅的 `MATCH / FINAL` 兜底规则重写为 `MATCH,DIRECT` 并置于末尾（同时清理畸形规则片段、挽救排在 `MATCH` 后的自定义规则），让 IDE 升级、系统更新等未匹配流量自动走主网卡直连，可在设置页按需开关。
- **应用内一键检查与自动更新**：启动每日静默检测新版本，支持手动检查、更新日志预览、SHA-256 完整性校验、本地 Clash 代理自动回退，以及 macOS / Windows 原地自动替换重启。
- **断线防泄漏保护**：检测到 USB 手机断开或副网卡掉线时，自动关闭 Clash TUN，避免流量意外泄漏到单位 Wi-Fi。
- **流量统计与限额控制**：
  - 实时上下行速率、今日已用、月度账单周期用量、最近 7 天趋势柱状图
  - 自定义日 / 月流量限额，80% / 100% 提醒，可选超额自动关闭 Clash TUN
  - 大流量偷跑告警（持续 10 秒超过阈值自动提醒）
- **会话耗流 Top 5 排行**：自动通过 Mihomo 控制接口（macOS Unix Socket / Windows 命名管道与 HTTP）累计记录会话内耗流最高的域名与进程，支持一键断开指定连接。
- **系统托盘 / 菜单栏驻留**：关闭主窗口后自动常驻顶部菜单栏 / 右下角系统托盘，随时快速切换模式、查看流量与重启 Clash Verge，支持开机静默自启。

### 平台特性对比

| 功能 | macOS (`ClashDualNet.app`) | Windows (`ClashDualNet.exe`) |
| :--- | :---: | :---: |
| 原生框架 | Swift + SwiftUI（Universal） | C# WPF + WinForms（单文件自包含） |
| Android USB 网络共享（RNDIS） | ✅ 内置 ReRNDIS 驱动（免额外安装） | ✅ Windows 原生免驱支持 |
| USB 无线 Wi-Fi 模块（如 UGREEN AX900） | — | ✅ 支持（自动识别 SSID 与信号） |
| iPhone USB / USB 有线网卡 | — | ✅ 支持 |
| 插拔自愈 / 路由防超时 | ✅ `feth0-scoped-route.sh` 守护进程 | ✅ 低优先级跃点数 `Metric=500` |
| 主/副网卡网段冲突检测 | — | ✅ 自动预警 |
| Clash Verge 路径自动识别 | ✅ 标准 `.app` 路径 | ✅ 5 层探测 + 手动浏览记忆 |
| Mihomo 控制接口 | Unix Socket | Named Pipe + HTTP（自动禁用系统代理） |

---

## 🔧 工作原理

```text
系统默认路由（单位 Wi-Fi / 以太网） ──► 国内直连 / 公司内网 / RDP
Clash Verge (Mihomo TUN)
  └── Script.js 自动注入 interface-name & proxy-server-nameserver
        └── 副网卡（macOS: feth0 / Windows: USB Wi-Fi 或 RNDIS, Metric=500） ──► 所有代理节点出网
```

1. **macOS**：内置 `ReRNDISDaemon` 与 `rerndisctl` 提供免驱 Android USB 网卡（`feth0`），搭配 `feth0-scoped-route.sh` 后台守护进程，在重插拔或 DHCP 丢失时自动恢复 `-ifscope feth0` 作用域路由，彻底解决重连后节点 Timeout 问题。
2. **Windows**：将所选副网卡的 IPv4 跃点数设为 `500`（低优先级），确保副网卡不抢占默认路由；同时自动生成 `Merge.yaml` 内网排除规则，并优先通过 Windows 命名管道（`\\.\pipe\verge-mihomo`）与 Mihomo 内核通信，避免系统代理干扰。

---

## 🚀 使用指南

### macOS（`ClashDualNet.app`）

1. 解压 `ClashDualNet-v3.1.0-macOS-Universal.zip`，将 `ClashDualNet.app` 拖入「应用程序」（`/Applications`）。
2. 首次打开若 macOS 提示未验证开发者，可右键 →「打开」，或在终端执行：
   ```bash
   xattr -cr /Applications/ClashDualNet.app
   ```
3. 打开应用后点击顶部「一键安装初始化」，输入 Mac 登录密码完成内置驱动与自愈路由安装（只需一次）。
4. 连接安卓手机并开启「USB 网络共享」，打开 Clash Verge Rev（需开启服务模式 / TUN），即可在主窗口或菜单栏一键切换。

### Windows（`ClashDualNet.exe`）

1. 确保已安装并启动过一次 Clash Verge Rev。
2. 插入 USB 无线网卡（连上手机热点）或连接手机开启「USB 网络共享」。
3. 双击运行 `ClashDualNet.exe`（若 SmartScreen 提示未知发布者，点「更多信息」→「仍要运行」）。
4. 在上方下拉框选择外网副网卡，点击「设为副网卡 (Metric=500)」并允许 UAC 授权。
5. 在「网卡与限额」页点击一次「写入 TUN 内网排除规则」，然后回到总览点击「外网副网卡模式」即可。

---

## 🛠 从源码构建

### macOS

环境要求：macOS 13.0+、Xcode Command Line Tools（Swift 5+）。

```bash
# 请先参考 macos/Payload/README.md 放入 ReRNDISDaemon 与 rerndisctl
cd macos
./build.sh            # 仅构建并打包到 macos/dist/
./build.sh --install  # 构建并同时安装到 /Applications/ClashDualNet.app
```

### Windows（支持在 macOS / Linux 上交叉编译）

环境要求：.NET 10 SDK。

```bash
cd windows
./build-windows.sh    # 输出单文件 ClashDualNet.exe 与 ZIP 到 windows/dist/
```

---

## 📁 仓库结构

```text
ClashDualNet/
├── assets/
│   └── icon_source.jpg              # 应用图标原图
├── macos/
│   ├── Models.swift                 # 数据模型
│   ├── TrafficTracker.swift         # 流量统计、账单周期与告警
│   ├── NetworkManager.swift         # Clash Verge 脚本切换、驱动与路由管理
│   ├── UpdateChecker.swift          # GitHub Releases 自动检查、校验与原地更新
│   ├── main.swift                   # SwiftUI 面板与菜单栏入口
│   ├── gen_icon.swift               # .icns 图标生成器
│   ├── build.sh                     # 通用架构编译与打包脚本
│   └── Payload/                     # 驱动安装/卸载、自愈路由与断线保护脚本
└── windows/
    ├── ClashDualNet.csproj          # .NET 10 WPF 单文件项目配置
    ├── Program.cs                   # 应用入口、系统托盘与轮询调度
    ├── Models/Models.cs             # 数据模型
    ├── Services/                    # 网络检测、Clash Verge / Mihomo IPC、自动更新、流量与日志
    ├── UI/MainWindow.cs             # 纯代码 WPF 三标签页无滚动条界面
    ├── Assets/AppIcon.ico           # 多分辨率 Windows 图标
    ├── gen_ico.swift                # .ico 图标生成器
    └── build-windows.sh             # 交叉编译与打包脚本
```

---

## ❓ 常见问题

- **Q：Windows 版日志在哪里？**
  - `%LOCALAPPDATA%\ClashNetSwitcher\app.log`
- **Q：Windows 版提示「控制接口未连通」怎么办？**
  - 确认 Clash Verge Rev 已完全启动；若修改过默认控制器配置，可在日志中搜索 `Mihomo` 查看探测结果。
- **Q：macOS 版需要单独安装 ReRNDIS 吗？**
  - 不需要，Release 安装包已内置 `ReRNDISDaemon` 与 `rerndisctl`，无需额外安装 GUI 应用。
- **Q：如何恢复默认网络状态？**
  - 在软件内切换回「默认网络模式」即可；Windows 可在「网卡与限额」页点「恢复自动跃点数」，macOS 可点一键卸载驱动。

---

## 🙏 致谢与开源协议

- 主项目源码采用 **[MIT License](LICENSE)** 开源。
- macOS Release 包内置的 `ReRNDISDaemon` 与 `rerndisctl` 来自 [JellyBrick/ReRNDIS](https://github.com/JellyBrick/ReRNDIS)，遵循 **GPL-2.0** 协议（详见 `macos/Payload/LICENSE-ReRNDIS-GPLv2.txt`）。
- 感谢 [Clash Verge Rev](https://github.com/clash-verge-rev/clash-verge-rev) 与 [Mihomo](https://github.com/MetaCubeX/mihomo) 社区。
