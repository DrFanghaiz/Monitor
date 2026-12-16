# Sentinel.App — .NET 8 项目总结

> 产品英文名已由 Monitor 改为 **Sentinel**（可执行文件 `Sentinel.App.exe`，安装包 `Sentinel-Setup.exe`）。
> 自 4.3.6 起已**移除本地手动计时**（页面、接口、`TimerService`、`UsageRepository`、`usage_records` 表），
> 记录口径统一为“远程会话自动记录”。

## 项目概述

公用机远程占用监控桌面应用，Windows 常驻运行。用 .NET 8 WPF + Blazor Hybrid 实现：
- 自动检测 **向日葵 / ToDesk / UU远程** 是否有人远程连接；
- 监控 **计算任务**（Gurobi/Python/MATLAB 等重任务进程 + CPU/内存负载）；
- 关机/注销保护（有计算任务时二次确认）；
- 自动记录远程会话（开始/结束/时长/操作人/设备），本机界面 + 网页发布供他人查看。

SQLite 本地数据库，单机运行，无云端依赖。

## 技术栈

- .NET 8 + WPF + Blazor Hybrid（BlazorWebView）
- Dapper + Microsoft.Data.Sqlite
- Serilog
- BCrypt.Net-Next
- ECharts（JS Interop）

## 如何运行

```bash
cd src/Monitor.App
dotnet run
```

发布/安装：`installer/build-installer.ps1` 生成 `artifacts/installer/Sentinel-Setup.exe`。
数据目录：`C:\ProgramData\Monitor`（数据库 `monitor.db`、`config.json`、`backups`、`logs`）。

## 项目结构

```
src/Monitor.App/
├── App.xaml(.cs)                   ← 应用入口：初始化 DB/配置/DI/服务/Web 主机/托盘/迷你窗
├── MainWindow.xaml(.cs)            ← 主窗口 + BlazorWebView + 关机保护(WndProc)
├── MiniStatusWindow.xaml(.cs)      ← 顶部居中 HUD 状态条（置顶、渐隐、收起为红点）
├── _Imports.razor / GlobalUsings.cs
├── Monitor.App.csproj              ← net8.0-windows, Sdk.Razor, UseWPF, UseWindowsForms(托盘)
├── Assets/                         ← 应用图标 monitor-icon.{ico,png}
│
├── Models/
│   ├── UsageRecord.cs              ← UseHistoryItem, UserStat, HourlyStat, DailyStat（统计模型）
│   ├── Reservation.cs
│   ├── RemoteSession.cs            ← 含 OperatorName/DeviceId/DeviceName/OperatorSource
│   ├── AuditLog.cs
│   └── AppStatus.cs                ← AppStatus/LocalUseInfo/RemoteControlInfo/ComputeInfo/JobProcessInfo/TimerState/SidebarStatus
│
├── Repositories/                   ← Dapper 数据访问
│   ├── IReservationRepository.cs + ReservationRepository.cs
│   ├── IRemoteSessionRepository.cs + RemoteSessionRepository.cs
│   └── IAuditRepository.cs + AuditRepository.cs
│
├── Services/
│   ├── RemoteMonitorService.cs     ← 轮询进程/窗口/端口检测三种远控，记录远程会话
│   ├── ComputeMonitorService.cs    ← 计算任务/CPU/内存采样
│   ├── StatusService.cs            ← 统一状态聚合（remote + compute + reservations）
│   ├── ReservationService.cs       ← 预约 CRUD + 时间段冲突检测
│   ├── StatisticsService.cs        ← 远程会话统计（操作人/趋势）
│   ├── TunnelService.cs            ← cloudflared/ngrok 子进程管理
│   ├── BackupService.cs            ← ZIP 备份数据库+配置
│   ├── WebAccessService.cs         ← 网页访问 Token/密码认证
│   ├── AppControlService.cs        ← 恢复出厂 / 迷你窗开关等控制回调
│   └── TimeFormat.cs               ← 时长格式化（hh:mm:ss）
│
├── Infrastructure/
│   ├── Database/
│   │   ├── DbConnectionFactory.cs
│   │   └── SchemaInitializer.cs    ← 建表 + 迁移（启动时删除旧 usage_records）
│   ├── Config/
│   │   ├── AppSettings.cs          ← 强类型配置（含 MemberDevices 成员-设备绑定）
│   │   └── MemberDeviceBinding.cs  ← MemberName / Tool / DeviceId / Note
│   ├── Security/PasswordManager.cs
│   └── System/
│       ├── InstanceLock.cs
│       ├── ProcessDetector.cs      ← 远控会话检测（进程 + 窗口 + 端口）
│       └── PeerIdentityResolver.cs ← 尽力读取对端设备号（向日葵/ToDesk）
│
├── Api/                            ← Minimal API
│   ├── AuthEndpoints.cs
│   ├── StatusEndpoints.cs          ← GET /api/status（含 remote_control/compute）
│   ├── StatisticsEndpoints.cs      ← /api/statistics/users|daily|distribution
│   ├── ReservationEndpoints.cs
│   ├── SettingsEndpoints.cs
│   ├── RemoteEndpoints.cs          ← /api/remote/operator、登记码、会话列表
│   └── WebStatusPageEndpoints.cs   ← 公共状态页 / 、/status
│
├── Components/
│   ├── App.razor
│   ├── OnboardingDialog.razor      ← 初次配置引导（2 步：账号与登记 / 公网发布）
│   ├── Layout/AppShell.razor、Sidebar.razor
│   └── Pages/
│       ├── Dashboard.razor         ← 仪表盘：主状态 + 计算任务 + 今日远程会话 + 预约
│       ├── History.razor           ← 远程会话记录（筛选/删除）
│       ├── Statistics.razor        ← 远程会话统计（操作人分布/趋势）
│       ├── ReservationPage.razor   ← 预约管理
│       └── Settings.razor          ← 密码/网页/公网/成员设备/桌面外观/备份
│
└── wwwroot/
    ├── index.html
    ├── css/app.css                 ← 设计 token（浅色默认 + 深色）、卡片、按钮、表格、动画
    └── js/app.js、echarts.min.js
```

## 数据库（SQLite）

> `usage_records` 已下线删除（启动时自动 DROP），历史仅存于 `docs/backup/monitor-before-usage-drop-20261029.db`。

- **reservations** — 预约（id, user_name, date, start_hour, end_hour, status, created_at）
- **remote_sessions** — 远程会话（id, remote_type, start_time, end_time, duration_seconds, is_active,
  operator_name, source, end_reason, last_seen_at, peer_device_id, peer_device_name, operator_source）
- **audit_log** — 审计日志（id, action, details, timestamp）
- **schema_meta** — 结构版本（当前 schema_version = 4）

## 配置文件（config.json 关键项）

- 账号：admin_password_hash、web_server_password_hash、operator_registration_key
- 网页：web_server_port(8080)、web_server_enabled
- 公网：tunnel_enabled、tunnel_mode、tunnel_*_path
- 远控检测：remote_monitor_enabled、remote_monitor_interval
- 计算监控：compute_monitor_enabled、compute_monitor_interval、compute_job_processes、compute_cpu_threshold_percent
- 关机保护：shutdown_guard_enabled
- 成员绑定：member_devices（成员名 / 工具 / 设备 ID / 备注）
- 桌面：mini_window_enabled、mini_window_left/top、theme、density
- 备份：auto_backup、backup_retention_days、backup_path

## 主要功能

1. **远控检测**：向日葵/ToDesk/UU远程 三工具；只有“会话级”信号（会话进程/窗口/端口）才判占用，后台常驻不算。
2. **计算任务监控**：白名单进程 + CPU/内存阈值，首页主状态显示“正在计算/空闲”。
3. **关机保护**：有计算任务时拦截关机/注销并二次确认。
4. **操作人识别**：设备映射自动识别 + 网页登记码兜底；登记时可勾选“记住此设备”自动绑定成员。
5. **远程会话记录**：自动开始/结束、时长、工具、设备、操作人；历史/统计均以此为准。
6. **HUD 悬浮条**：屏幕顶部居中，显示 状态/是否跑代码/CPU/内存/远程占用；渐隐、2 秒后收起为红点。
7. **托盘**：打开控制台 / 显示 HUD / 退出。

## UI 要点

- 默认**浅色**，支持深色（右上角切换）；设计 token 集中在 `app.css` 开头。
- 状态色：`idle` 绿、`in_use` 蓝、`remote_controlled`/`error` 红、`computing`/`unknown` 琥珀。
- 组件复用类：`.card` `.btn` `.input` `.badge` `.status-dot` `.hero` `.kpi` 等。

## 组件通信

- Blazor → Service → Repository → SQLite（直接 DI，不走 HTTP）。
- 侧栏状态每 3 秒刷新；仪表盘每秒刷新；HUD 每秒刷新。
- ECharts 通过 `IJSRuntime.InvokeVoidAsync("renderChart", ...)`。

## 已知边界

- 远控设备号来自本地配置/联系人，个别版本或工具（UU）可能读不到，需网页登记兜底。
- “运行代码”与“远程的人”的归属尚未自动绑定（可后续做推断 + 一键改签）。
- HUD 可覆盖窗口化/无边框全屏游戏，但无法覆盖独占全屏游戏。
