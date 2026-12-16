<div align="center">

<img src="src/Monitor.App/Assets/monitor-icon-128.png" alt="Sentinel Logo" width="84" height="84" />

# Sentinel

**面向实验室与团队公用 Windows 工作站的远程占用与计算任务监控系统**

[![Release](https://img.shields.io/badge/version-5.0-0966c3?style=flat-square)](https://github.com/DrFanghaiz/Monitor/releases)
[![Platform](https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-0078D6?style=flat-square)](#快速开始)
[![.NET](https://img.shields.io/badge/.NET-8.0%20WPF%20%2B%20Blazor-512BD4?style=flat-square)](#从源码构建与测试)
[![Tests](https://img.shields.io/badge/tests-13%20suites%20%7C%201122%20passed-12744c?style=flat-square)](#运行测试)

[功能特性](#核心功能) · [界面预览](#界面预览) · [快速开始](#快速开始) · [隐私与安全](#隐私与安全边界) · [从源码构建](#从源码构建与测试) · [目录结构](#目录结构)

<br />

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/screenshots/dashboard-dark.png" />
  <source media="(prefers-color-scheme: light)" srcset="docs/screenshots/dashboard-light.png" />
  <img src="docs/screenshots/dashboard-light.png" alt="Sentinel 5.0 控制台" width="920" />
</picture>

</div>

---

## 简介

在实验室或团队共用的 GPU / 高性能计算工作站上，最常见的问题往往不是算力不够，而是信息不透明：

- **有人连着远控却不知道是谁**，直接抢连打断对方操作；
- **远控已断开但后台还在跑训练或求解任务**，误以为机器空闲而重启或关机；
- **事后复盘缺少记录**，无法统计各成员的远控时段与算力使用情况。

**Sentinel** 是一个基于 **.NET 8 + WPF + BlazorWebView** 构建的自包含 Windows 桌面应用，将 **远程控制占用监测**、**计算进程归属追踪**、**防误关机保护**、**顶部迷你状态悬浮窗** 以及 **可选的公网只读状态页** 整合为单一安装包，开箱即用，无需额外安装 .NET 运行时。

---

## 核心功能

### 远程占用检测与身份识别
- **三款主流远控支持**：每 3 秒自动巡检 **UU远程**、**向日葵**、**ToDesk** 的真实被控会话信号（被控窗口、会话进程、网络/回环连接与显示参数），后台常驻不会误判为占用。
- **控制端设备识别与成员绑定**：支持在单台控制端且设备唯一匹配时自动确认控制端身份（无法唯一确定时仅标注为待确认，不做猜测）；管理员可在「成员与设备」或网页管理端维护设备与成员映射，后续连接自动填充使用人。
- **并发冲突提醒**：检测到多个远控工具或多个控制端同时接入时立即提示冲突。

### 计算任务追踪与防误关机
- **白名单进程深度识别**：内置 `python`、`pythonw`、`matlab`、`gurobi`、`cplex`、`julia`、`Rscript`、`java` 等常见计算与求解器白名单（支持逐项增删与批量编辑），自动解析脚本入口名、所属 IDE（PyCharm、VS Code、Cursor 等）、项目名与 Conda 环境。
- **实时硬件指标**：集成 CPU、GPU（多卡优先独显）、内存使用率与温度/功耗监测，展开即可查看最近 15 分钟资源趋势与进程排行。
- **单点快速归属**：控制台支持通过内联成员选择器一键确认或更改进程使用人（未解锁时自动弹出管理员验证弹窗）。
- **关机与重启保护**：检测到活跃计算进程时阻止误关机与误重启。

### 历史记录、统计与迷你悬浮窗
- **历史时间线与详情检查器**：统一沉淀远程会话与计算任务，支持按类型、时间范围、关键字筛选，支持批量清理、归属更正与 CSV 导出。
- **7 天 / 30 天使用统计**：提供 24 小时时段热力图、每日时长趋势、成员远控排行与计算时长分布。
- **顶部迷你悬浮窗**：始终置顶的极简状态胶囊，自动避让全屏应用，支持拖拽与收起；主窗口关闭时自动最小化至系统托盘。

### 可选公网状态页与运维保障
- **Cloudflare 隧道发布**：支持固定域名（命名隧道）或免配置临时地址，将精简状态页分享给团队成员，方便连接前先确认占用情况；提供可选的开机无人登录状态服务（`Sentinel.BootHost`）。
- **状态通知与备份**：支持冲突/恢复 Webhook 推送、每日自动备份与一键还原、以及 24 小时 / 7 天故障诊断时间线导出。

---

## 界面预览

| 控制台（浅色） | 控制台（深色） |
| :---: | :---: |
| ![控制台浅色](docs/screenshots/dashboard-light.png) | ![控制台深色](docs/screenshots/dashboard-dark.png) |

| 成员与设备（三级同窗详情） | 数据统计（深色热力图） |
| :---: | :---: |
| ![成员与设备详情](docs/screenshots/members-detail.png) | ![数据统计深色](docs/screenshots/statistics-dark.png) |

<details>
<summary>查看更多：设置中心（6 大分类工作台）</summary>

![设置中心](docs/screenshots/settings-monitor.png)

</details>

---

## 快速开始

### 1. 下载安装
前往 [Releases](https://github.com/DrFanghaiz/Monitor/releases) 下载最新版本的自包含安装包 `Sentinel-Setup-5.0-x64.exe`（可对照同目录 `.sha256` 校验完整性）：

1. 以**管理员身份**运行 `Sentinel-Setup-5.0-x64.exe`（读取硬件温度/功耗传感器及配置开机自启需要管理员权限）。
2. 默认安装路径为 `C:\Program Files\Sentinel`，覆盖升级默认保留本机历史记录、设置与备份。
3. 首次启动时按引导设置管理员密码（8–72 位字符）。

### 2. 数据与配置路径

| 路径 | 用途 |
| --- | --- |
| `C:\ProgramData\Monitor\config.json` | 应用配置、成员名单与设备绑定（敏感令牌使用 Windows DPAPI 加密存储） |
| `C:\ProgramData\Monitor\monitor.db` | 远程会话、计算任务与进程归属数据库（SQLite WAL 模式） |
| `C:\ProgramData\Monitor\backups\` | 自动与手动配置/数据库备份 |
| `C:\ProgramData\Monitor\logs\` | 按天滚动的运行与故障诊断日志 |

> 常用配置均可在桌面端「设置」页面直接可视化修改，无需手动编辑 JSON 文件。

---

## 隐私与安全边界

Sentinel 默认采用**最小暴露与失败关闭（Fail-Closed）**策略：

- **默认仅监听本机**：本地 Web 服务仅绑定 `127.0.0.1:8080`；公网隧道默认关闭，且**在未设置管理员密码前禁止启动**。
- **公网状态页最小化暴露**：默认仅公开占用状态与计算进程数，其余字段均需管理员在「设置 → 访问与公网 → 访客可见内容」中按需手动勾选：

| 类别 | 字段范围 |
| --- | --- |
| 默认公开 | 机器占用状态、活跃计算进程数量、团队协调入口（如已配置） |
| 可选公开（默认关闭） | 已绑定操作人姓名、计算进程入口/编辑器/Conda 环境、近期远控记录、整机 CPU/内存、显卡名称与可用显存 |
| 始终非公开（服务端剔除） | 项目路径、启动参数、对端设备号、对端 IP、未确认候选归属、PID、本机 Windows 用户名 |

- **零侵入检测原则**：完全基于本机可见证据（窗口、进程、端口、显示参数及产品公开状态）判断占用，不注入任何远控软件进程，不破解加密日志，不读取云端凭据。
- **管理操作门禁**：成员管理、系统设置、归属修改与网页管理端均受管理员密码与登录限流保护。

---

## 从源码构建与测试

### 环境要求
- Windows 10 / 11 (x64)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)（支持 `net8.0-windows`）
- PowerShell 7 (`pwsh`) 或 Windows PowerShell 5.1
- （仅打包安装包需要）根目录放置 `cloudflared.exe`，以及本机 NSIS 3.x（或置于 `tools/nsis/ext/nsis-3.11/makensis.exe`）

### 编译桌面端

```powershell
dotnet build src/Monitor.App/Monitor.App.csproj -c Release
```

### 运行测试

项目内置 13 套自动化定向测试（覆盖远控识别、身份生命周期、悬浮窗生命周期、计算任务、GPU 选择、公网隐私边界与开机状态服务）：

```powershell
# 运行全部 13 套 Release 回归测试
pwsh -NoProfile -ExecutionPolicy Bypass -File tools/run-tests.ps1

# 按模块运行（all / remote / overlay / compute / web / boot）
pwsh -NoProfile -ExecutionPolicy Bypass -File tools/run-tests.ps1 -Scope web
```

如需在本机运行包含托盘、主题切换与登录限流的完整提权验收门禁（需管理员终端，运行期间会重启本机被测实例）：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools/ci-gate.ps1
```

### 构建 Windows 安装包

```powershell
# 完整验收并构建安装包至 artifacts/installer/Sentinel-Setup-<Version>-x64.exe
powershell -NoProfile -ExecutionPolicy Bypass -File installer/build-installer.ps1

# 或指定独立输出目录
powershell -NoProfile -ExecutionPolicy Bypass -File installer/build-installer.ps1 -OutputDirectory 'artifacts/releases/Sentinel-5.0'
```

更多构建细节见 [安装器构建说明](installer/README.md)。

---

## 目录结构

```text
Monitor/
├── src/
│   ├── Monitor.App/                   # 桌面应用主工程（WPF 壳 + BlazorWebView + 本地 API）
│   │   ├── Api/                       # 状态查询、公开脱敏视图与网页管理端点
│   │   ├── Components/                # Blazor 页面（控制台、历史、统计、成员、设置）与共享组件
│   │   ├── Infrastructure/            # 配置、SQLite 数据访问、安全门禁与本机检测器
│   │   ├── Repositories/              # 远程会话与计算会话仓储
│   │   ├── Services/                  # 远程巡检、计算监控、隧道、备份、统计与诊断服务
│   │   ├── Ui/                        # 悬浮窗状态机与状态文案映射
│   │   └── wwwroot/                   # Sentinel 5.0 桌面端样式表与前端交互脚本
│   └── Monitor.BootHost/              # 可选 Windows 开机无人登录状态服务
├── installer/                         # NSIS 安装包脚本、数据保护逻辑与自启配置脚本
├── tools/
│   ├── run-tests.ps1                  # 统一回归测试入口（13 套测试）
│   ├── ci-gate.ps1                    # 提权构建与端到端验收门禁
│   └── tests/                         # 各模块独立测试工程与安装器数据边界校验
└── docs/                              # 界面截图、审计与设计记录
```

日常维护入口与按模块选择测试的对应关系见 [PROJECT_STRUCTURE.md](PROJECT_STRUCTURE.md)。

---

## 已知边界

- **身份识别边界**：当前仅 UU远程 支持基于在线设备与控制端特征的自动身份确认；向日葵与 ToDesk 目前提供被控会话占用检测。当多台同名/同特征设备无法唯一区分时，系统会保守标记为「待确认」，由成员或管理员手动确认。
- **硬件传感器降级**：非管理员权限运行时无法加载内核硬件驱动，CPU 频率/温度/功耗与部分传感器指标会自动降级隐藏，其余监测与管理功能不受影响。
