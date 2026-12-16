# Sentinel 4.7.7 修复记录（fix/4.7.7-audit）

- 基线：`ddcbff2`（分支 `fix/4.7.7-audit`）
- 依据：`docs/audit-4.7.7.md`（4.7.6-beta 自检）
- 构建：`dotnet build src/Monitor.App/Monitor.App.csproj -c Debug --no-restore` → 0 警告 0 错误
- 验收：`powershell -NoProfile -ExecutionPolicy Bypass -File tools\verify-all.ps1` → 4/4 通过

本文件记录每一项“改了什么、凭什么证明改好了、还剩什么风险”。所有数字都来自本轮实测，不是估算。

---

## P1-1 关闭按钮隐藏到托盘

**改动**

- `src/Monitor.App/App.xaml.cs:279` `HideToTray()`：`Hide()` + 首次气泡提示（原有逻辑，本轮补日志）。
- `src/Monitor.App/App.xaml.cs:270` `ExitApplication()`：仅托盘菜单“退出 Sentinel”与 HUD 右键调用，`IsExiting = true` 后再关窗。
- `src/Monitor.App/MainWindow.xaml.cs:194` `Close_Click` → `App.HideToTray()`。
- 新增可开关诊断日志：`src/Monitor.App/Infrastructure/Diagnostics/UiTrace.cs`（环境变量 `SENTINEL_UI_TRACE=1` 或配置项 `UiTraceEnabled=true` 打开，走 Serilog `Debug`，默认关闭）。埋点：`MainWindow.CloseClick / Closing`、`Tray.HideToTray.enter/exit`、`Tray.ExitApplication`、`ShowMainWindow`、`MainWindow.ApplyTitleBarTheme`。

**验收**（`tools/verify-c2t.ps1`，13/13 PASS）

- 关窗后 `IsWindowVisible(main)=false`：UIA Invoke 返回后 **34 ms**，合计 **89 ms**；进程存活，`/api/status` 仍 200。
- HUD 未受影响（仍常驻）；托盘图标可被 `Shell_NotifyIconGetRect` 定位。
- 托盘菜单：打开控制台 / 显示迷你悬浮窗 / 退出 Sentinel。
- 点“退出 Sentinel”后进程 **239 ms** 内退出，`exitCode=0`，主窗口句柄销毁。
- 日志链路完整：`MainWindow.CloseClick → Tray.HideToTray.enter(hwndVisible=True) → Tray.HideToTray.exit(hwndVisible=False) → Tray.ExitApplication → MainWindow.Closing → 进程退出`。

**为什么之前“点了还在”**：不是产品问题。一是 UIA 树读到的主窗口可见性受 HUD 干扰；二是自动化环境当时处于**锁屏**状态，真实鼠标事件不会送到应用窗口。改用 UIA InvokePattern（不经过命中测试）+ `IsWindowVisible` 判定后稳定复现。

---

## P1-2 `/api/status` 远程状态误报 / 字段口径

**初判（2026-10-30）**：空闲时 `GameViewerServer` 恒有 5 个 LISTEN、13 条 ESTABLISHED（11 条连公网 :443），且可见窗口里恒有 `GameViewerPrivateWindowClass` / `GameViewerPrivateWindowName`。据此把 TCP 阈值 `listenCount >= 4 || estRemote443 >= 3` 和该窗口关键词都当成误报来源，一并删除，UU 占用只剩 `uuyc-mux`。

**复核（2026-10-31，用户正在被 UU 远程控制却显示 `is_remote=false`）**：这台机器上 UU 是 4.44.0.3919，`uuyc-mux.exe` 文件存在但从不运行，`uuyc-cli device status --json` 也永远是 `hasActiveConnections=false`（CLI 走用户态客户端，看不到被控方向）。删掉窗口信号后，UU 被控变成 100% 漏报 —— 这就是用户看到的现象。

用一次“断开 → 重连”的 A/B 实测把信号分辨清楚了（`tools/out/uu-phase.txt` / `watch-remote` 采样，同一台机器同一客户端）：

| 状态 | `GameViewerPrivateWindowClass` 窗口 | `uuyc-mux` | 6052 ESTAB | `/api/status` |
|---|---|---|---|---|
| 被控中 00:15–00:18 | 存在、可见、2048×1152 @0,0 | 无 | 7~11 | `is_remote=true`, `occupied`, `[uuremote:window]` |
| 断开 00:18:06–00:21:42 | **不存在**（连接断开时被销毁） | 无 | 1 | `is_remote=false`, `idle`, `[background_process]` |
| 重连 00:21:47 起 | 重新创建 | 无 | 7+ | `is_remote=true`, `occupied` |

⇒ 该窗口只在会话期间存在，空闲时连窗口都没有；真正“恒为真”的误报源只有 TCP 阈值（日志 11:53:04 那条只有 `uuremote:session`、没有任何窗口，正好对应）。原来的窗口关键词其实是正信号，初判把它一起删掉是错的。

**改动（最终版）**

- `src/Monitor.App/Infrastructure/System/ProcessDetector.cs`：删除 `HasUuSessionSignal()` 与其 `uuremote:session` 信号（保留删除，它确实是误报源）；新增 `HasUuSessionWindow()` —— 枚举所有顶层窗口，**类名前缀** `GameViewerPrivateWindowClass` 且尺寸 ≥ 640×480 即判为会话。用类名而不是标题，避免后续版本改内部标题名/本地化；尺寸阈值排除残留的小窗口。
- `active = hasSessionProcess || hasSessionWindow || hasUuSessionWindow || hasTcpSession`，信号记为 `uuremote:window`；`uuyc-mux`（`SessionProcesses`）仍保留。
- `src/Monitor.App/Services/RemoteMonitorService.cs` `GetStatus()` 占用分支补 `RunningTools` / `ActiveToolCount` / `Conflict` 同源计算（原来该分支从不赋值 → 必然 `running_tools=[]` + `active_tool_count=1`）。

**验收**

- 字段口径：断开期间 40 次采样全部 `running_tools/active_tool_count` 一致，无 `is_remote=true + running_tools=[]`。
- 正向：连接时 `is_remote=true, remote_type=UU远程, running_tools=[UU远程], active_tool_count=1, confidence=high`。
- 反向：断开后 **5 秒内**回落 `idle / is_remote=false / matched_signals=[background_process]`，重连后 **5 秒内**恢复 `occupied`（采样见 `watch-remote.ps1` 00:15:39–00:22:07）。

**剩余风险**：UU 换客户端版本后 `GameViewerPrivateWindowClass` 可能改名；此时会退回漏报（不是误报）。ToDesk/向日葵路径未改。

---

## P2-1 公网页面数据最小化

**改动**

- 新增 `src/Monitor.App/Api/PublicStatusView.cs`：公网专用 DTO + `IsPublicRequest()`（有 `CF-Connecting-IP` 或 `CDN-Loop: cloudflare` 即判为公网）。
- `src/Monitor.App/Api/StatusEndpoints.cs:17`：公网访问 `/api/status` 只返回白名单字段；`:97` 新增 `/api/status/public`；两者都带 `Cache-Control: public, max-age=15` 与 `nosniff`。
- `src/Monitor.App/Api/WebStatusPageEndpoints.cs:26`：`/api/remote/sessions/public` 只返回 `start_time / end_time / duration_seconds / is_active`，不再含 `operator_name / remote_type / peer_device_*`；页面表格收敛为 3 列（开始/结束/时长）。
- 页面 JS 同步重写：不再读取姓名、设备、工具、进程列表。
- `src/Monitor.App/Api/RemoteEndpoints.cs:81`：`/api/remote/operator/register` **真正校验登记码**（原来 `RegistrationKey` 字段读了但从不验证，谁拿到公网 URL 都能改“当前操作人”）；`register/available` 返回 `registration_key_required`。

**验收**（`tools/verify-pub.ps1` PASS + `tools/verify-regkey2.ps1` 5/5 PASS）

- 本机直连 `/api/status`：保留 8/10 敏感字段（1281 B）；带 `CF-Connecting-IP` 后：**414 B**，`operator_name / peer_device_name / peer_device_id / peer_ip / remote_type / running_tools / matched_signals / processes / current_user / working_set_mb` 全部消失。
- `/api/status/public` 顶层只剩 `timestamp, computer_status, remote_control, compute, registration_key_required`；`remote_control` 只剩 `is_remote, status, start_time, elapsed_*, conflict, active_tool_count, operator_registered`；`compute` 只剩 `status, is_busy, cpu/memory/process_count, attribution`。
- 配置登记码后：页面出现登记码输入框；不带码 → 403 `登记码无效`；错码 → 403；对码 → 409 `当前没有活跃的远程占用会话`（说明码校验通过、后续业务校验生效）。验证后已还原为空（行为回到“未配置则不需要码”）。

---

## P2-2 深色模式 6px 浅边

**改动**

- `src/Monitor.App/MainWindow.xaml:149` 给容器命名 `x:Name="WebHost"`。
- `src/Monitor.App/MainWindow.xaml.cs:142` `ApplyTitleBarTheme()` 里同步 `WebHost.Background` 与窗口自身 `Background`（深色 `#1C1C1E` / 浅色 `#F5F5F7`）。

**验收**（`tools/verify-theme.ps1` 9/9 PASS）

真实用户路径：UIA 点标题栏 ◐（`ThemeBtn`）触发 `monitorToggleTheme()` → 页面 postMessage → 宿主换主题，然后 `PrintWindow(PW_RENDERFULLCONTENT)` 采样像素。

| 采样点 | 修复前（深色） | 修复后（深色） |
|---|---:|---:|
| 标题栏 | #1C1C1E（亮度 28） | #1C1C1E（28） |
| 左 6px | **#F5F5F7（245）** | #1C1C1E（28） |
| 右 6px | **#F5F5F7（245）** | #1C1C1E（28） |
| 底 6px | **#F5F5F7（245）** | #1C1C1E（28） |
| 内容区 | #2C2C2E（44） | #2C2C2E（44） |

切回浅色后 6px 恢复 245 —— 可逆，没有把浅色改坏。

**顺带发现（未在本轮改）**：`AppSettings.Theme` 与界面真实主题是两套 —— 界面主题存在 WebView 的 `localStorage['monitor.theme']`，配置项 `Theme` 只被 `/api/settings` 读写，不驱动 UI（Blazor 里没有任何主题控件）。所以“改 config.json 变深色”不会生效，别再用这个法子验证主题；建议 4.7.8 统一为单一来源。

---

## P2-3 每 2 秒全量进程枚举

**改动**（`src/Monitor.App/Services/ComputeMonitorService.cs`）

- `:180` 进程表改为**惰性**：`Dictionary<int, ProcNode> Table() => processTable ??= BuildProcessTable();`，只有命中白名单 job 进程时才建表（空闲时零成本）。
- `:425` `MainWindowTitle` 只对编辑器进程读取（原来是“每个进程都读一次”，等于每 2 秒上千次 `WM_GETTEXT`）。
- `:116` `Sample()` 加耗时监控：`> 500 ms` 记 `计算采样耗时过长`。

**验收（效果可量化）**

- 关闭按钮 UIA Invoke 耗时：改前 **2045 ms**（合计 2047 ms 才隐藏）→ 改后有一次测得 **12 / 55 / 58 ms**（合计 51 / 89 / 98 ms）。
- 日志里没有任何 `计算采样耗时过长`。

**说明**：采样间隔仍保留 2 秒（审计建议 3–5 秒是可选优化）。间隔不影响 UI 线程，真正卡界面的是全量枚举 + 窗口标题读取，已按需化。

---

## P2-4 `uuyc-cli` 超时无效

**改动**（`src/Monitor.App/Infrastructure/System/PeerIdentityResolver.cs:136`）

```csharp
var stdoutTask = p.StandardOutput.ReadToEndAsync();
_ = p.StandardError.ReadToEndAsync();          // 原来 stderr 重定向了却从不读 → 管道满会死锁
if (!p.WaitForExit(3000)) { try { p.Kill(entireProcessTree: true); } catch { } }
output = stdoutTask.Wait(1500) && stdoutTask.IsCompletedSuccessfully ? stdoutTask.Result : string.Empty;
```

原来是先 `ReadToEnd()` 再 `WaitForExit(3000)`：只要 CLI 挂住，`ReadToEnd` 无限阻塞，3 秒超时永远执行不到，远程检测循环停摆。

**验收**：仅代码审查 + 构建（本机 `uuyc-cli` 不提供远程会话信息，无法构造挂起场景）。风险低：超时后 `Kill(entireProcessTree)`，读不到输出就当空处理。

---

## P3 清理与加固

| 项 | 改动 | 验收 |
|---|---|---|
| 托盘 Icon 未释放 | `App.xaml.cs` 新增字段 `_trayIconImage` / `_trayIconStream`，窗口关闭时与 `NotifyIcon` 一起 Dispose | 代码审查；GDI 句柄不再由 Icon 持有到进程结束 |
| 死钩子代码 | `MainWindow.xaml.cs` 删除 `WH_MOUSE_LL` 全套：`_hookOwner/_mouseHook/_mouseProc/_resizeCursor/MouseHookProc/HitResizeEdge/UpdateResizeCursor/BeginNativeResize`、两个结构体、`SetWindowsHookEx/UnhookWindowsHookEx/CallNextHookEx/GetForegroundWindow/GetModuleHandle/GetWindowRect/RECT` 与 `OnClosed` 里的 Unhook（约 95 行） | 构建 0 警告；`verify-c2t` 13/13 仍 PASS（缩放/关窗行为未变） |
| 单实例 Mutex 仅会话级 | `App.xaml.cs:422` `CreateInstanceMutex()`：优先 `Global\Sentinel.App.SingleInstance`，标准用户无 `SeCreateGlobalPrivilege` 时退回 `Local\` | 实测 `Mutex.TryOpenExisting('Global\…')` = True；连续启动两次进程数仍为 **1** |
| `/api/auth` 无限流 | 限流其实**存在**（5 次失败 / 10 分钟 → 429），但按 socket 地址计数：隧道下所有人都是 `127.0.0.1`，攻击者试 5 次就能把管理员一起锁死。新增 `src/Monitor.App/Infrastructure/Networking/ClientAddress.cs`：仅当对端是回环（本机隧道）时信任 `CF-Connecting-IP` 并校验 IP 合法性，`/api/auth` 与 `/api/remote/operator/register` 都改用它 | `tools/verify-auth.ps1` 4/4 PASS：同一来源 6 次 → `401,401,401,401,401,429`；换来源仍 401；本机直连仍 401 |

---

## 本轮验证脚本

| 脚本 | 覆盖 | 结果 |
|---|---|---|
| `tools/verify-c2t.ps1` | 关闭到托盘 + 托盘退出 + UITRACE 链路 | 13/13 PASS |
| `tools/verify-pub.ps1` | 公网字段最小化 / 页面渲染 | PASS |
| `tools/verify-theme.ps1` | 深色 6px 边（真实点 ◐ 路径） | 9/9 PASS |
| `tools/verify-auth.ps1` | 登录限流按来源分桶 | 4/4 PASS |
| `tools/verify-all.ps1` | 上面四个串起来跑 | 4/4 通过 |
| `tools/ci-gate.ps1` | **门禁**：构建 + `verify-all`，任一失败非零退出；`installer/build-installer.ps1` 打包前自动调用 | GATE: PASS；故意注入失败时 exit=1 |
| `tools/watch-remote.ps1` | 远程状态长时间采样（P1-2） | 36 次 0 异常 |

验收默认打 Debug 构建的 exe；验装机后的程序或 publish 产物时用环境变量指过去（四个脚本都支持）：

```powershell
$env:SENTINEL_EXE = 'C:\Program Files\Sentinel\Sentinel.App.exe'
powershell -NoProfile -ExecutionPolicy Bypass -File tools\verify-all.ps1
```

自动化两个前提（写在这里免得下次踩）：

1. 本机交互会话可能停在**锁屏**：UIA 读树、`InvokePattern`、`PostMessage` 都还能用，但 `SetCursorPos`/`mouse_event`/`keybd_event` 不会送到应用窗口。托盘菜单是给 NotifyIcon 宿主窗口 `PostMessage(host, 0x800, host, 0x0205)`（`WM_USER+1024` + `WM_RBUTTONUP`）打开的。
2. 跑脚本前先 `Stop-Process -Name Sentinel.App`：运行中的 exe 会锁 `bin\Debug\...\Sentinel.App.exe`，构建会失败；`obj` 写入也需要 `danger-full-access`。

---

## 版本与打包（2026-10-30 22:21）

- 版本号统一升到 **4.7.7-beta**：`src/Monitor.App/Monitor.App.csproj`（`Version`/`FileVersion` 4.7.7、`AssemblyVersion` 4.7.7.0）、`installer/Monitor.iss`（`MyAppVersion`、`OutputBaseFilename`、`VersionInfoVersion`）、`installer/build-installer.ps1` 里硬编码的产物文件名。
- 产物：`artifacts/installer/Sentinel-Setup-4.7.7-beta-x64.exe`，71,873,751 B（68.5 MiB），`FileVersion 4.7.7`，SHA256 前缀 `a3a56452`。
- 全流程实跑一次通过：门禁 GATE: PASS → `dotnet publish` 自包含 win-x64 → ISCC 编译 49.5 s → 产物校验存在。
- **装机验证已完成**（2026-10-30 22:5x）：用户装好后用 `SENTINEL_EXE=C:\Program Files\Sentinel\Sentinel.App.exe` 跑 `tools/verify-all.ps1`，**4/4 PASS** —— 关闭到托盘隐藏 46 ms、托盘退出 391 ms `exitCode=0`、深色 6px 9/9、限流 4/4，`/api/status` 返回 `is_remote=false` 且 `running_tools`/`active_tool_count` 一致。
- 之前那次无意覆盖：`Sentinel-Setup-4.7.6-beta-x64.exe` 曾被灌入 4.7.7 代码（同名覆盖），已删除，避免拿错包；`Sentinel-Setup.exe`（06:46，真 4.7.6 代码）保留作回滚。

### 装机验证（需要管理员）

安装包 `PrivilegesRequired=admin`，而编码会话不是管理员（`C:\Program Files\Sentinel` 不可写、token 里没有 Administrators SID），所以装机由用户手动完成。已完成的两次：2026-10-30 22:49 装 4.7.7-beta（验收 4/4）；2026-10-31 01:07 用 4.7.8-beta 覆盖安装，装机版 `FileVersion 4.7.8`，四件套 **4/4 PASS**，真实被控会话下 `/api/status` 返回 `is_remote=true / occupied / UU远程 / peer_device_name=ATOM-LU-DESKTOP / peer_device_id=…`，`remote_sessions` 同一会话（id=144→145）落了 `peer_device_name` 与 `peer_device_id`。之后每次重新打包都走同一套：

```powershell
& 'E:\Projects\Monitor\artifacts\installer\Sentinel-Setup-<版本>-x64.exe' /VERYSILENT /SUPPRESSMSGBOXES /NORESTART
$env:SENTINEL_EXE = 'C:\Program Files\Sentinel\Sentinel.App.exe'
powershell -NoProfile -ExecutionPolicy Bypass -File tools\verify-all.ps1
```

数据目录 `C:\ProgramData\Monitor` 不受影响，配置与历史记录沿用。

## 4.7.8-beta（2026-10-31）：UU 被控检测修正

4.7.7-beta 装到用户机器上后暴露出 P1-2 的过度修正：用户正在被 UU 远程控制，`/api/status` 却报 `is_remote=false`。原因与实测见上方 P1-2“复核”（`uuyc-mux` 从不运行；`GameViewerPrivateWindowClass` 窗口才是正信号，只在会话期间存在）。

- 改动文件：`src/Monitor.App/Infrastructure/System/ProcessDetector.cs` —— 新增 `HasUuSessionWindow()`，按**窗口类名前缀 + 尺寸 ≥ 640×480** 判定 UU 被控；TCP 阈值（`listenCount>=4 || estRemote443>=3`）保持删除。
- 版本：`src/Monitor.App/Monitor.App.csproj` `Version/FileVersion=4.7.8`、`AssemblyVersion=4.7.8.0`；`installer/Monitor.iss` `MyAppVersion "4.7.8-beta"`、`OutputBaseFilename=Sentinel-Setup-4.7.8-beta-x64`、`VersionInfoVersion=4.7.8.0`；`installer/build-installer.ps1` 期望产物名同步。
- 现场 A/B（Debug 构建实跑）：连接 → `is_remote=true / occupied / [uuremote:window]`；断开 3.6 分钟 → `idle / [background_process]`（无误报）；重连 → 恢复 `occupied`。两个方向都在 1 个采样周期（5 s）内生效。

重建产物（含控制端识别）：`artifacts/installer/Sentinel-Setup-4.7.8-beta-x64.exe`，71,878,854 B，SHA256 前缀 `FAA45988`；publish 产物跑 `SENTINEL_EXE='E:/Projects/Monitor/artifacts/publish/Monitor/Sentinel.App.exe' tools/verify-all.ps1` 仍是 4/4，并在真实被控会话上验到 `peer_device_name=ATOM-LU-DESKTOP`。

### 控制端设备识别（4.7.8 追加，2026-10-31）

用户反馈：登记弹窗里「设备=未知设备、来源 IP=未知」，希望知道**是谁在控制这台机器**，并明确“不一定是 IP，只要唯一即可”。

实测结论（UU 4.44.0.3919）：

- `uuyc-cli device status --json` 恒返回 `hasActiveConnections=false`、`assist status` 恒空 —— CLI 只看得见“我控制别人”，看不见“别人控制我”。
- 本地 `%LOCALAPPDATA%\GameViewer` 的 ini/缓存没有入向会话记录；`log\server\streamer_log_controlled_*.slog` 是加密二进制。
- `GameViewerServer` 的连接全部指向中继 `111.31.120.238:443` / `111.62.84.166:443`，没有 P2P 对端 → 中继 IP 不等于控制端 IP，不能写进「来源 IP」误导管理员。
- 旧逻辑（`PeerIdentityResolver.ReadUuRemote`）只把“账号内在线且不是本机”的设备当候选；而 `config.json` 里 `UuLocalDeviceName` 恰好被配成了**控制端的名字**（`ATOM-LU-DESKTOP`），于是真正的控制端被当成自己排除掉 → 永远是「未知设备」。

有效信号来自 UU 客户端自己的界面（`GameViewer.exe` 主窗口，Qt，UIA 可读）：

| AutomationId | 内容 |
| --- | --- |
| `ControllerInfoView.textLabel` | `当前有 1 台设备正在控制此电脑` |
| `ControllerInfoView.ControllerItemWidget.controllerNameLabel` | 控制端设备名（实测 `ATOM-LU-DESKTOP`） |
| `ControllerInfoView.ControllerItemWidget.controllTimeLabel` | `连接时间 00:29:09` |

改动：

- 新增 `src/Monitor.App/Infrastructure/System/UuControllerUi.cs`：`UuControllerUi.TryRead()` 用 UIA 读上面三个元素，返回 `UuControllerUiInfo(DisplayName, Count, Duration)`；结果缓存 5 s、失败退避 20 s，异常全部吞掉，读不到就当“未知”，绝不影响占用检测。
- `src/Monitor.App/Infrastructure/System/PeerIdentityResolver.cs`：`ReadUuRemote()` 改为**先读界面**，读到了就直接作为对端（不再用 `UuLocalDeviceName` 排除，避免再次把真控制端排掉）；并用 `uuyc-cli device list --json` 把设备名映射成账号内唯一 `deviceId`。新增 `ResolveUuUiOnly()` 供会话中补采；`QueryUuDeviceList()` 抽出 CLI 调用。
- `src/Monitor.App/Services/RemoteMonitorService.cs`：会话进行中的“补采”分支增加 UU 界面补采（客户端界面刷新比会话建立晚，启动瞬间可能还没写出来），拿到后写回 `remote_sessions.peer_device_id / peer_device_name`。

验收（Debug 构建，真实被控会话）：

- `GET /api/status` → `is_remote=true, remote_type=UU远程, peer_device_id=aeawuq6nwua4ed3h, peer_device_name=ATOM-LU-DESKTOP, matched_signals=[uuremote:window]`。
- 登记弹窗 UIA 文本：`远控工具=UU远程 / 设备=ATOM-LU-DESKTOP / 来源 IP=未知 / 开始时间=2026-10-31 00:57:52`。
- 控制台页面：`远程工具=UU远程 · ATOM-LU-DESKTOP`，最近会话行显示 `设备 ATOM-LU-DESKTOP`。
- 数据库：`remote_sessions` id=125 记录 `peer_device_id=aeawuq6nwua4ed3h / peer_device_name=ATOM-LU-DESKTOP`（此前 124 条 UU 记录全是 NULL）。

残余风险：① 设备名不是全局唯一，若两台机器重名则只靠名字无法区分（`deviceId` 能区分，但只有同一 UU 账号内的设备才有 id）；② 控制端未登录同一账号时，界面只给名字、映射不到 id；③ UU 改版/客户端未运行都会退化为「未知设备」——退化方向是“少信息”，不会误报别的设备。

## 4.7.9-beta（2026-10-31）：计算任务归属与展示重构

用户提了两条（原话节选）：①「历史记录中，首先分为两类，一类为计算任务，一类为远程控制任务……用户进行远程控制可能只是为了传文件并在机器上启动计算任务，启动之后可能就会停止远控，因此此类计算任务需要归类到远程控制的名下而不是本地……左侧为远程控制记录，右侧为计算任务历史记录，每一个计算任务要有归属」；②「当前的控制台计算任务的显示仍呈现一个基础的表格形式，一行一列显得既复古又不易读……信息优先级：谁运行的 → 用哪个 IDE → 项目名称 → 进程信息」。

### 数据层

- `compute_sessions` 新增 `editor TEXT` / `project TEXT` / `remote_session_id INTEGER`，schema 版本 5 → 6（`SchemaInitializer.MigrateComputeSessions`，老库启动时自动补列，不动既有数据）。
- `RemoteControlStatus.ActiveSessionId` 暴露当前远程会话 id；`StatusService` 把它随归属一起传给 `ComputeMonitorService.SyncAttribution`，落库到 `remote_session_id`。
- 归属改「粘性」：远控期间开始的计算会话归属 `remote`（记操作人 / 设备 / IP / 会话 id），**远控断开后不再被自动判定降级成 `local`**——这正是“传完文件断开远控，任务仍算那次远控”的诉求；手动改签（控制台「改判给远程 / 改判给本机」）之后自动判定不再覆盖；新计算会话开始时重置这两个状态，避免上一轮归属污染下一轮。
- `ComputeInfo.LocalUserName` 让「本机」也能落到具体的人（显示成 `本机 · happx` 而不是笼统的「本机」）。

### 展示层

- 控制台「计算任务」：表格 → 任务卡片，按 `(编辑器, 项目)` 聚合。卡片自上而下就是用户给的优先级：谁在跑（远程 · 操作人/设备 或 本机 · 用户名）→ IDE 徽标（品牌色圆点）→ 项目名 → 进程 chips（名字 + PID，悬停看内存）→ 进程数 / 内存 / 最长运行。
- 历史记录：原来上下两张表 → 左右双栏（左「远程控制记录」、右「计算任务」），窄窗（< 980 px）自动回落单列；计算任务行有归属色点 + 归属文案 + IDE + 项目 + 进程 + 时间 + 时长，范围/搜索同时过滤两栏。
- 新增 IDE 识别：Antigravity / Codex / Windsurf / Zed（`EditorProcesses`、`EditorDisplay`、`TaskView.IdeColor`），并修掉把控制台进程标题当项目名的问题（`…\pycharm64.exe` → 未识别项目）。

### 验收

- 构造两个宿主进程（`pycharm64` / `code`）各带 2–3 个 python 子进程：控制台出 2 张卡片（PyCharm 2 进程、VS Code 3 进程），徽标/项目/进程 chips/内存(23 MB / 35 MB)/时长都正确；历史页右栏 2 条、左栏 145 条远程记录，1600×967 逻辑分辨率下双栏并排。
- `tools/ci-gate.ps1` 4/4 PASS；publish 产物同套验收 4/4。
- 归属粘性真机验证（Debug 4.7.9 + 假 `pycharm64.exe` 带 3 个 python 子进程）：运行中被判 `local` → UIA 点「改判给远程」→ `/api/status` 立刻变 `attr=remote, note=手动改签`；任务结束后 `compute_sessions` 最新行仍是 `attribution=remote`（不再被自动判定冲回 `local`）。
- 产物：`artifacts/installer/Sentinel-Setup-4.7.9-beta-x64.exe`，71,879,754 B，SHA256 前缀 `8094D6B1`；publish 产物 `FileVersion 4.7.9`、`ProductVersion 4.7.9+2796609b`；`SENTINEL_EXE=<publish>/Sentinel.App.exe` 四件套 4/4。
- 残余：归属是「会话级」粘性（同一段连续计算只记一次归属）；项目名依赖 IDE 窗口标题，拿不到时显示「未识别项目」；`remote_session_id` 已落库，界面暂未再按会话二次分组。

- **复测说明（4.7.9 复核）**：同一脚本在“冷启动后第一次点击”仍稳定测得约 **2.0 s**（4.7.9 与已安装 4.7.8 各测一次：2066 ms / 2068 ms，隐藏本身仍是 38–39 ms），说明这 2 s 不是 2 秒全量枚举造成、也不随 4.7.9 变化，而是 WebView2 冷启动/Blazor 首帧期间 UI 线程被占（点任何按钮都会等）。真正被 P2-3 消除的是“空闲每 2 s 枚举全部进程并逐个读窗口标题”：现在没有白名单任务进程时 `BuildProcessTable()` 根本不会被调用，有任务时也只对编辑器进程读标题。启动首点延迟留作 4.7.10 候选（把 WebView2 初始化挪到窗口显示之后 / 首帧前禁用标题栏按钮）。

## 4.7.10-beta（2026-10-31）：排版基线（字号 ≤4 级、最小 12px、对齐优先）

用户反馈（原话）：“计算任务里的排版还是不够美观，且与整体的风格不符，请注意，该对齐的一定要对齐，一个界面中的文字大小不要超过4种，最好三种。最小可用文字尺寸是12px。如果不够用，可以考虑使用字重，字体颜色，间距设计来调整页面的关系。”

### 字号刻度（每屏 ≤4 级）
| 页面 | 字号 | 用途 |
| --- | --- | --- |
| 控制台 | 26px | hero 状态大字（正在计算 / 远程占用 / 空闲） |
| | 19px | KPI 数值（CPU / 内存 / 任务数 / 占用态） |
| | 15px | 小节标题、任务卡片里的项目名 |
| | 12px | 其余全部：hero facts 的标签与值、KPI 标签与说明、归属提示、进程芯片、统计行、最近会话行 |
| 历史记录 | 26px | 页面标题 |
| | 15px | 面板标题（远程控制记录 / 计算任务） |
| | 13px | 记录主标题、项目名 |
| | 12px | 其余：副标题、时间范围、时长、徽标、按钮、空状态 |

层级不再靠字号：`font-weight`（500 / 600 / 650）+ 颜色（`--text-primary` / `--text-secondary` / `--text-muted`）+ 间距表达。

### 改动
- `src/Monitor.App/wwwroot/css/macos.css`
  - 4.7.3／4.7.5 的“首屏紧凑”规则把标签压到 10.5px / 11px（`.page .hero.hero-compact .fact .k`、`.page .kpi.kpi-compact .note` 等 5 处）→ 全部抬到 12px；hero facts 列宽由 `1.25fr .75fr` 调成 `0.85fr 1.15fr`，避免值被挤成两行。
  - 删除 4.7.9 卡片改版后已无引用的死样式 `.job-table / .job-line / .job-head / .job-project`。
  - 任务卡片重写：`.task-card` 用 `--bg-card` + 1px 边框（hover 只改边框与阴影，不再位移）；`.ide-badge` 定宽 132px 居中，保证同列卡片项目名从同一竖线开始；`.task-stats` 由三列网格改成一行点分隔（`3 个进程 · 96 MB 内存 · 00:17:31 最长运行`），消掉数值/标签参差。
  - 历史页 `.comp-*` 与 `.rc-*` 对齐微调：`.comp-row` 垂直居中、`.comp-sub/.comp-meta` 抬到 12px、`.rc-right` 间距 12px、窄列统一 `text-overflow:ellipsis`。
  - 文件末尾新增“4.7.10 排版基线”段，用 `.page-dashboard` / `.page-history` 作用域类兜住两屏的 12px 底线。
- `src/Monitor.App/Components/Pages/Dashboard.razor`：根节点 `page page-dashboard`；任务卡片指标改 `<b>0%</b><s>CPU</s>`；归属条去掉与卡片头行重复的“本机 · happx”，只留规则说明与两个改判按钮。
- hero 四个 facts 由「共用一个浅灰底 + 1px 缝」改成四块独立圆角卡片（`.hero-facts{gap:8px}`、`.fact{border-radius:10px}`），消除长文本把行高撑开后底部露出的灰条。
- `src/Monitor.App/Api/StatusEndpoints.cs`：`/api/status` 的 `compute` 补上 `local_user_name`（控制台页面走进程内 `StatusService` 本来就有，HTTP 客户端拿不到，属字段口径不一致）。
- `src/Monitor.App/Components/Pages/History.razor`：根节点 `page page-history`；远程行副标题只留时间范围（设备名进 `title`），同一天只显示一次日期；计算行改成 `● IDE · 项目` + `进程 · 时间范围`。

### 验收
- 造 6 个白名单 python 进程（两个假 IDE 父进程 `pycharm64.exe` / `antigravity.exe`，项目名 `resnet-train` / `feature-store`），`/api/status` 显示 `6 个进程 · 2 个任务`，两张卡片徽标左边缘与项目名左边缘各自对齐。
- 截图（`PrintWindow(..., 2)`，先 `SetProcessDPIAware()`）：控制台浅色 / 深色、历史记录浅色 / 深色 —— 双栏并排、左栏 145 条远程记录、右栏 120 条计算任务；深色下卡片、芯片、时长条颜色正常。
- 字号扫描：`grep "font-size:(9|10|10\.5|11|11\.5)px"` 在两屏相关选择器下为 0 命中（仅设置页残留 11.5px，不在本轮范围）。
- `tools/ci-gate.ps1` → GATE: PASS 4/4；打包产物 `SENTINEL_EXE=...artifacts\publish\Monitor\Sentinel.App.exe` 复验 4/4。
- 打包：`installer/build-installer.ps1` → ISCC 44.000 s → `artifacts/installer/Sentinel-Setup-4.7.10-beta-x64.exe`，71,872,242 B，SHA256 前缀 `aa140481d62731a0`；publish 产物 `FileVersion 4.7.10`。
- 验证脚本 `tools/verify-theme.ps1` 修掉一个自身缺陷：主题记在 WebView 的 `localStorage` 里，上次运行若停在深色，旧的“浅色基线”断言会误报失败 → 现在起点是深色时先切回浅色（并记一条 `回到浅色基线` 检查），再跑 6px 边判定。

### 残余
- hero 的“远程工具”值较长时（例如“向日葵、UU远程（后台）”）仍会折行，属数据长度问题，未做截断。
- 设置页仍保留 11.5px 两处，未纳入本轮。

## 4.7.11-beta（2026-10-31）：计算任务卡重做（方案 B）

用户反馈（原话）：**「计算任务里的排版还是不够美观，且与整体的风格不符」**（m02993），随后明确指出「计算任务卡的设计存在严重不足」，要求先出设计再实现。设计由外部方案给出三案，选定 **B：以「项目 + 责任人」为卡片锚点**。

### 诊断（为什么旧卡不好看）

1. 卡片以**进程**为中心，缺「项目 + 责任人」这个对象锚点；
2. 归属、资源、时长全挤在一层，容易把 CPU 读成「完成进度」；
3. 进程芯片铺满默认视图（还带 PID），细节压过主体，改判按钮离它作用的对象太远。

### 改动

`src/Monitor.App/Components/Pages/Dashboard.razor`

- KPI 标签「计算任务」→「计算进程」（该数字是白名单进程数，不是任务数）。
- 卡头右侧：`{tasks.Count} 个任务` + 「归属说明」按钮（原全局归属横幅删除，说明改为 320px 悬浮层）。
- **任务行是一行式**（`.task-row` + `.tr-head`）：`▍IDE`（2×12px 品牌细线，定宽 88）· 项目（15px/650，flex 占满）· 责任人 + 归属短标签（12px）· `CPU · 内存 · 最长运行`（12px，数值 600 + tabular-nums）· 活动状态（定宽 84，右对齐）· 展开箭头。整行高约 40px，正常窗口下 8–10 个任务一屏可见。
- 点整行展开 `.tr-body`：`N 个进程 · 归属说明` + 「改判 ▾」+ `.tc-detail` 进程表（进程/CPU/内存/已运行，按 CPU 降序，**PID 只出现在这一层**）。
- 改判浮层（`.tr-menu`）挂在展开区，并如实标注「改判作用于本次计算会话的全部任务」。
- 第一版按设计稿做的是五段式大卡片（约 190px/个），用户反馈「每个任务占用面积太大，多个任务运行时根本无法一眼看到」，因此改成一行式：默认只给一眼可比的四件事（哪个 IDE、哪个项目、谁在跑、多少 CPU/内存/多久），细节全部进展开区。

`src/Monitor.App/Components/Pages/TaskView.cs` 新增纯函数：`PersonText`、`OwnerMeta`、`Status`、`CpuText`、`DurText`、`PeakText`。

`src/Monitor.App/wwwroot/css/macos.css`：删除 4.7.9 卡片样式（`.task-attrib`/`.task-card-head`/`.ide-badge`/`.task-stats` 等），新增「4.7.11 计算任务卡片（方案 B）」段。

### 排版规则

- 卡内字号只有 **19 / 15 / 12** 三级（页面标题 26 保留）；层级用字重 500/600/650 + 颜色 `--text-primary` / `--text-secondary` / `--text-muted` + 间距表达，不用字号堆层级。
- 圆角 16、内边距 16、卡间距 12；指标行标签与数值紧贴（`flex` + `gap:8px`），不再左右撑开。
- 活动状态只陈述数据可证的事实：`未检测到进程`（0 进程）/ `刚启动`（<10s）/ `有 CPU 活动`（≥10s 且 CPU>0）/ `暂未见 CPU 活动`（≥10s 且 CPU=0）；不给「完成度/剩余时间」这类无法证明的指标。
- 时长标「最长运行」，<60s 显示 `33s`，>99h 显示 `4d 04h`；CPU<0.1% 显示 `<0.1%`；未知 IDE 一律中性色，不分配虚构品牌色。
- hero 的「远程工具」值改为单行省略（`text-overflow:ellipsis` + `title` 全文），修掉 `向日葵、UU远程（后台）` 在窄格子里折成 `（后` / `台）` 把整行撑高的问题。

### 验收

- 构建：`dotnet build src/Monitor.App/Monitor.App.csproj -c Debug --no-restore` → 0 警告 0 错误。
- 真机截图（`PrintWindow(h,hdc,2)`，`SetProcessDPIAware()` 先调）：`dash-4.7.11.png` / `dash-4.7.11-dark.png` / `hist-4.7.11.png` / `hist-4.7.11-dark.png`，两个 IDE 两个项目 7 个进程的合成任务全部对齐：IDE 品牌条与状态右对齐、项目名单行、三组指标基线一致、「N 个进程 ▾」与「CPU 最高：python · 8%」同行。
- 门禁：`tools/ci-gate.ps1` → 四件套 4/4 PASS；打包后 publish 产物再跑一次 `SENTINEL_EXE=artifacts/publish/Monitor/Sentinel.App.exe tools/verify-all.ps1` → 4/4 PASS。
- 产物：`artifacts/installer/Sentinel-Setup-4.7.11-beta-x64.exe`，71,881,913 B，SHA256 前缀 `1F7D06E12FC62DDD`；publish `FileVersion 4.7.11`。

### 与设计的偏差（如实记录）

1. **改判仍是会话级**：`compute_sessions` 每会话只有一份 attribution，接口不接收「任务分组标识」；真正做成任务级需要新表（`compute_tasks`）+ 新接口，留待后续。
2. 未实现设计稿里的「CPU 合计」列名区分（三列仍是 CPU / 内存 / 最长运行），因为分组后 CPU 已是该任务所有进程之和。
3. 深色模式下卡片与页面底色对比度略低（卡片 `--bg-elev` 与页面 `--bg` 差 1 级），按现有 token 未另设色阶。

## 4.7.12-beta（2026-10-31）：任务密度、分组与真实图标

用户反馈：「我觉得每一个任务占用的面积太大了，多个任务运行时根本无法一眼看到」，随后补充「我同意按责任人分组 + 组可折叠；状态分组留成可切换的第二种排法；给 pycharm、vscode 等前面加上其各自的图标」。

### 改动
1. **任务行改一行式**（默认收起）：`<article class="task-row">` 内一行放下「IDE 图标 + 名称 · 项目 · 责任人+归属 · CPU/内存/最长运行 · 活动状态 · 展开箭头」，行高约 40px，正常窗口一屏 8–10 个任务；点整行展开进程表（进程/CPU/内存/已运行，PID 只在这一层出现）。
2. **分组 + 可折叠**：右上角三段切换「按人 / 按状态 / 不分组」，默认按人；组标题行显示 `责任人 · 归属` 与 `N 个任务 · X% CPU`，点击折叠（状态存在组件内存里，不做持久化）。
3. **真实品牌图标**：图标取自 **OpenAI 官方 VS Code 扩展自带的图标集** `C:\Users\happx\.vscode\extensions\openai.chatgpt-26.1021.22027-win32-x64\webview\apps\*.png`（64px，共 29 个编辑器），复制其中 17 个到 `src/Monitor.App/wwwroot/icons/`（pycharm / vscode / vscode-insiders / intellij / goland / webstorm / rider / android-studio / phpstorm / rustrover / cursor / antigravity / windsurf / zed / sublime-text / xcode / textmate）；`TaskView.IdeIcon` 映射编辑器名到图标，未覆盖的仍回退字母方块。
   - **Codex 用 OpenAI 花瓣** `codex.svg`（同扩展 `resources\blossom-black.svg`）：单色图标不能用 `<img>`，改成 `background:var(--text-primary)` + `-webkit-mask:var(--mask)` 的 `<span class="ide-logo ide-logo-mask">`，浅色下近黑、深色下近白，由 `TaskView.IdeIconMasked()` 判定。
   - 此前从 `codex.exe` 抠 `ExtractAssociatedIcon` 是**错的**：那是控制台程序的通用窗口图标（黑底白框 + 蓝色终端屏），不是品牌标识 —— 用户直接指出「codex的不对呀这个图标」。
   - 历史页的 `comp-ide-dot` 同步换成 14px 小图标；深色模式给非 mask 图标加一圈 1px 白色 `drop-shadow`，避免近黑图标糊进卡片底色。
4. **会话进行中补写 IDE/项目**：`ComputeMonitorService.TrackSession` 原来只在「进程数或 top 进程名变化」时更新会话行，而 IDE 窗口标题常常比任务晚几秒才设置，于是整段会话在历史里一直显示「未知 IDE · 未识别项目」。现在把 `editor`/`project` 也纳入变化判定（`_lastTrackedEditor`/`_lastTrackedProject`），晚到的项目名会补写进当前会话；用延迟 12 秒才设标题的假宿主实测，会话行最终写入 `editor=PyCharm, project=late-title-test`。

### 踩坑
`src/Monitor.App/wwwroot/css/app.css:579` 已有一条 `.seg button{...font-size:11.5px;padding:5px 0...}` 的分段控件样式，特异性 (0,1,1) 高于我最初写的 `.seg-btn` (0,1,0)，导致三段切换被压成 11.5px 挤在一起的小字。解决办法是换前缀（`.task-seg` / `.task-seg-btn`）而不是加 `!important`，避免以后同类冲突。

### 产物
`artifacts/installer/Sentinel-Setup-4.7.12-beta-x64.exe`，72,097,694 B，SHA256 `0855EF27B23230FCC50833E97F1D251D152935C479231878090355B1CA18BC10`；publish 产物 `FileVersion 4.7.12` / `ProductVersion 4.7.12+ce3d0a3…`，`SENTINEL_EXE=<publish> tools/verify-all.ps1` → 4/4 PASS。

4. **首屏 hero 的四个事实格重排**（用户反馈“这里现在很丑”：`UU远程 · ATOM-LU-DESKTOP` 在窄格里折成 `ATOM-LU-` / `DESKTOP`，`2026-10-31 11:04:47` 也被拆成两行）。
   - 值统一单行 `nowrap + ellipsis`，不再按字符折行；`远程工具` 只放工具名，**被控设备另起一行**（12px muted，自身省略），`开始时间` 主行放 `hh:mm:ss`、日期作为下一行 muted 小字；两者都带 `title` 保留全文。
   - 窄窗口（CSS ≤1180px）把 hero 从「左标题 / 右 2×2 事实格」改成「标题在上、四个事实格一行铺满」，每格约 220–280px，设备名与完整时间都能放下；≤880px 再退回 2×2。
   - 踩坑：`hero-facts` 的列定义在 `app.css` 与 `macos.css` 各有一份，最初只写 `repeat(4,minmax(0,1fr))` 没生效，四格退回内容宽度（宽窄不一）——加 `!important` 后正常，已在注释里说明原因。
   - 顺带修：`index.html` 的 CSS 版本号从 `?v=4.7.6` 提到 `?v=4.7.12`，避免 WebView2 复用旧样式表。

### 验收
- 真机截图：`tools/out/icons2.png`（浅色：Codex 花瓣 + Cursor + Zed + VS Code 四个任务一屏）、`tools/out/icons2-dark.png`（深色）、`tools/out/icons2-hist.png`（历史页右栏 14px 图标）；早前 `icons-owner.png`/`status-final.png`/`crop-seg2.png` 为分组与三段切换的验收图。
- `tools/ci-gate.ps1` 四件套 4/4 PASS。

## 4.7.13-beta（2026-10-31）：托盘菜单改自绘

用户反馈：「这个托盘右键点击后的窗口还沿用的windows的样式，也需要重做」——原来 `App.xaml.cs` 里用的是 `System.Windows.Forms.ContextMenuStrip`，外观完全由 Windows 决定（直角、灰色系统勾选框），和主界面不是一套语言。

### 改动
1. 新增 `src/Monitor.App/Ui/TrayMenuWindow.xaml(.cs)`：`WindowStyle=None` + `AllowsTransparency` + 透明背景的 WPF 弹出窗，根节点是 10px 圆角的 `Border`（1px 边框 + 16px 柔和阴影），内部三行 `Button` + 一条分隔线；行高 32、13px 文字、hover 8px 圆角浅底，`退出 Sentinel` 用危险色。菜单跟随 `App.IsDarkTheme`（由 `MainWindow.ApplyTitleBarTheme` 维护）切换深浅两套配色。
2. 位置按托盘图标锚点计算并夹到 `Screen.WorkingArea` 内：默认在图标上方，贴近屏幕顶部时改向下展开；`Deactivated` / `Esc` 关闭。
3. 迷你悬浮窗那一行用 16×16 圆角勾选框 + `AutomationProperties.ItemStatus` 表达「已开启/已关闭」，`App.SetMiniWindowEnabled` 不再维护 WinForms 菜单项的勾选态。
4. 托盘图标 `MouseUp` 右键 → `ShowTrayMenu()`，每次 **新建** 一个菜单窗口（WPF 窗口关闭后实例不能复用）。

### 踩到的三个真实 bug（都修了）
1. **复用实例崩溃**：菜单关掉后再 `Show()` 抛 `Cannot set Visibility or call Show ... after a Window has closed`，日志 `WARNING | Tray menu failed`。改为一律 `new Ui.TrayMenuWindow()`。
2. **点菜单没反应**：在 UIA `InvokePattern.Invoke()` 驱动的输入回调里同步 `Close()` 会重入消息泵，动作永远不执行（日志只有 `TrayMenu.Click`，没有后续）。改为 **先执行动作、再 `Dispatcher.BeginInvoke(CloseMenu, Background)` 异步关窗**。
3. **第二次切换直接把进程带走**：`Deactivated` 与点击关窗并发，重复 `Close()` 抛 `InvalidOperationException: 在窗口关闭期间，无法将可见性设置为可见，也无法调用 Show、ShowDialog、Close …`，未处理异常结束进程。改为 `CloseMenu()` 一次性守卫（`_closing`）。
   - 这个 bug 是临时加的「未处理异常兜底日志」抓到的：`AppDomain.UnhandledException` + `DispatcherUnhandledException` + `TaskScheduler.UnobservedTaskException` 三处都写 Serilog（`未处理的界面异常` / `Fatal.Dispatcher`），顺带解决以后进程静默消失的问题。

### 验收
`tools/verify-c2t.ps1` 扩到 **17 条**（新增：菜单是自绘窗口、三个条目齐全、菜单内没有 `MenuItem` 控件、勾选状态可读、关闭后 HUD 隐藏、再开 HUD 恢复），**17/17 PASS**：关闭按钮 UIA Invoke 55ms、隐藏合计 89ms、托盘退出 234ms `exitCode=0`。
截图 `tools/out/tray-menu-4.7.13.png`（浅色，`SetProcessDPIAware` 后再 `PrintWindow`，否则 125% 缩放下只截到 216x152 的虚拟尺寸、卡片被裁）。

窗口尺寸在 `Show()` 之前用 `Items.Measure()` 定下来（未布局时窗口 `DesiredSize.Height` 是 0，用它摆位会让菜单先出现在 (0,0) 再跳动）。

### 产物
`artifacts/installer/Sentinel-Setup-4.7.13-beta-x64.exe`，72,098,938 B，SHA256 `55a2e35a5352944071d57595101bead0a19fa54484ccb82ee6bbb981b16de33b`；publish 产物 `FileVersion 4.7.13` / `ProductVersion 4.7.13-beta`，`SENTINEL_EXE=<publish> tools/verify-all.ps1` → 4/4 PASS；`tools/ci-gate.ps1` → `GATE: PASS`（c2t 17/17、pub、theme 9/9、auth 4/4）。

## 4.7.14-beta（2026-10-31）：UU 控制端身份（设备号 + 型号/名字）

用户反馈（用 iPad 通过 UU 控制这台机器时）：

> uu远程的判据仍然存在问题，例如当前我就是用iPad远程控制的你，但并未得到具体的型号，你提到的那个窗口现在出现了吗，那个可能需要点击托盘图标

先澄清一个常被混为一谈的地方：**「有没有被控」和「谁在控制」是两件事**。前者一直是准的——实测被控窗口存在：

```
6052 | visible | GameViewerPrivateWindowClass | 1831x1272 | GameViewerPrivateWindowName
```

`/api/status` → `is_remote=true, matched_signals=['uuremote:window']`。真正缺的是控制端身份（`peer_device_name` / `peer_device_id` 为空）。

### 为什么拿不到型号（实测，不是猜）

1. UU 只在**客户端界面**里写「谁在控制这台电脑」（`ControllerInfoView.*` 那一块）。
2. 客户端收进托盘后界面内容被销毁：对 `GameViewer.exe`（pid 23796）的两个 `Qt51519QWindowIcon` 窗口（208×88、920×680）强行 `ShowWindow`，截图是**纯白**（`tools/out/uu-client-forced.png`，1380×1020），UIA `FindAll(Descendants)` 返回 **0** 个元素，`SetForegroundWindow` + `WM_GETOBJECT`(OBJID_CLIENT) 也无效。对比上午界面开着时可以读到 118 个元素。**结论：只有点托盘图标让 UU 重建界面才读得到。**
3. `uuyc-cli device list --json` 只有两台 Windows 设备（`aeawuq6nwua4ed3h`/ATOM-LU-DESKTOP、`aeawuxrjeaa5smsn`/GBOOKLU，均 `isOnline=false`），**平板不在账号设备列表里**，CLI 看不到被控方向（`device status` 恒 `hasActiveConnections=false`、`assist status` 恒空）。
4. 日志不可用：`connection_log_controlled_*.slog` / `streamer_log_controlled_*.slog` 全加密，grep 设备号/`iPad`/`ATOM` 全 0。
5. UU 的连接全走中继（`111.31.120.238:443`、`111.62.84.166:443`），没有 P2P 直连 ⇒ **没有可信的控制端 IP 可写**，不能拿中继地址冒充。

### 找到的信号：`config\server\<设备ID>.ini`

`D:\UUYC\GameViewer\config\server\` 下每个连过的控制端一份 ini，**mtime = 该设备最近一次连接/断开**，内容含该设备的屏幕参数。与 `monitor.db` 的 `remote_sessions` 逐条对齐：

| 会话 | 时间 | 对应 ini | ini mtime | 内容 |
|---|---|---|---|---|
| 294 / 296 | 12:22–12:32 | `aeawuq6nwua4ed3h.ini`（界面读到过 ATOM-LU-DESKTOP） | 12:32:34 | — |
| 297 | 12:38:54–12:50:18 | `aeawuujeoqa44anx.ini` | 12:50:14 | `[super_screen] width=2746 height=1908` |

2746×1908 比例 1.4392，正是 10.9/11 英寸 iPad 的宽高比 ⇒ **iPad 的设备号 = `aeawuujeoqa44anx`**。

### 改动
1. 新增 `src/Monitor.App/Infrastructure/System/UuPeerCatalog.cs`：从运行中的 `GameViewerServer`/`GameViewer` 定位 `config\server`（回退 `D:\UUYC\GameViewer\config\server`、`%LOCALAPPDATA%\GameViewer\config\server`），取 30 分钟内最新写过的 `*.ini`，解析 `width`/`height`，按屏幕比例过滤后给出 `UuPeerRecord(DeviceId, Width, Height, LastWrite, Label)`；`Label()` 把 1.30–1.50 且高≤2300 判为 `iPad（wxh）`、1.55–1.85 判为 `桌面（wxh）`、其余直接给 `wxh`。
2. `src/Monitor.App/Infrastructure/System/ProcessDetector.cs`：抽出 `public static (int Width, int Height)? FindUuSessionWindow()`，`HasUuSessionWindow()` 改为 `=> FindUuSessionWindow() != null`（行为不变，只为拿到窗口尺寸）。
3. `src/Monitor.App/Infrastructure/System/PeerIdentityResolver.cs`：界面读不到时走 `CatalogFallback()`，用**当前采集窗口的宽高比**校验 ini（`Math.Abs(aspect - expected) > 0.08` 直接放弃），避免把上一位控制端的 ini 套到本次会话；界面读得到时调 `RememberUiName()` 把名字与设备号绑定存缓存。
4. 新增 `src/Monitor.App/Infrastructure/System/UuPeerNameCache.cs`：`%ProgramData\Monitor\uu_peers.json`（`{"<设备ID>":"<界面名>"}`），界面读到名字时写入，之后按设备号反查，缓存名优先于推断名。只存设备号与显示名，不含账号/令牌。

### 验收（Debug 构建实测）
```
is_remote     = True
peer_device_name = iPad（2746×1908）      # 无缓存时按屏幕参数推断
peer_device_id   = aeawuujeoqa44anx
matched_signals  = ['uuremote:window']
```
写入缓存 `{"aeawuujeoqa44anx":"iPad Air"}` 后重启 → `peer_device_name = iPad Air`（缓存优先生效）；测试后已删除该文件。

### 产物
`artifacts/installer/Sentinel-Setup-4.7.14-beta-x64.exe`，72,095,463 B，SHA256 `befe98cda59a68c1bcf77c6d4b6721455300b0007d01241a91941b0a1053b704`；publish 产物 `FileVersion 4.7.14` / `ProductVersion 4.7.14+f53ad09`；`SENTINEL_EXE=<publish> tools/verify-all.ps1` → 4/4 PASS；`tools/ci-gate.ps1` → `GATE: PASS`（c2t 17/17、pub、theme 9/9、auth 4/4）。

### 局限（如实记录）
- `iPad（2746×1908）` 里的「iPad」是**按屏幕比例推断**的，不是型号查询结果；有了缓存后会显示界面里真正的名字。
- 首次连接的全新设备，在 UU 写出它的 ini 之前（以及界面不可读时）仍然只能显示未知。
- 界面路径依赖 UU 的 AutomationId（`ControllerInfoView.ControllerItemWidget.controllerNameLabel`），UU 改版会退化为「设备号 + 推断名」，不会误报。

## 4.7.15-beta（2026-10-31）：修正 4.7.14 的“mtime 新鲜度”误判

用户装完 4.7.14-beta 后反馈：

> 现在是使用的电脑控制的，但还是没有正确识别我

（登记弹窗仍然显示 `设备 = 未知设备`、`来源 IP = 未知`，`远程工具 = UU远程`。）

### 根因：拿“最近写过 ini”当判据是错的

4.7.14 的 `UuPeerCatalog.LatestRecent()` 只接受 **30 分钟内写过** 的 ini。实测这次的会话：

| 事实 | 值 |
|---|---|
| 被控窗口 | `GameViewerPrivateWindowClass` 2048×1152，比例 **1.7778** |
| 当前控制端 | 同一台桌面机 ATOM-LU-DESKTOP（`aeawuq6nwua4ed3h`，2560×1440，比例 1.7778） |
| 它的 ini | `aeawuq6nwua4ed3h.ini`，**mtime 12:32:34**（22:46 的会话没有重写它） |

UU **不会为老设备重写 ini**——文件只在设备首次连入/屏幕参数变化时落盘。于是 30 分钟门槛把唯一正确的条目排除了，`CatalogFallback()` 返回空 ⇒ 仍然「未知设备」。

### 改动

1. `src/Monitor.App/Infrastructure/System/UuPeerCatalog.cs` 重写：`LatestRecent(maxAge, aspect)` → **`Match(double? expectedAspect)`**。
   - 不再看 mtime 新鲜度，改以**屏幕比例**为首要判据（容差 `AspectTolerance = 0.01`），比例同样接近时取 mtime 更新的一台；
   - 新增 `ReadAll()`，跳过 `open=0`（该设备没启用扩展屏，不代表控制中）与没有 `width/height` 的条目；
   - `Match()` 在没给比例时退化为「mtime 最新的有效条目」。
2. `src/Monitor.App/Infrastructure/System/PeerIdentityResolver.cs`：
   - `CatalogFallback()` 改用 `Match(expectedAspect)`；名字优先级为 **界面缓存名 → 账号设备列表里的真名（按设备号查）→ 推断描述**；
   - 新增 `LookupUuDeviceName(deviceId)`：按设备号调 `uuyc-cli device list --json` 查名字，查不到就 30 秒内不再尝试（`_lastCliLookup` 节流），查到即写入名字缓存，之后直接命中缓存，不会每 2 秒起一个进程；
   - `RememberUiName()` 同样改用 `Match()`。

### 验收（Debug 构建，22:50 实测）

```
is_remote        = True
matched_signals  = ['uuremote:window']
peer_device_name = ATOM-LU-DESKTOP          # 来自 uuyc-cli 的真实设备名
peer_device_id   = aeawuq6nwua4ed3h
```
`C:\ProgramData\Monitor\uu_peers.json` 同步写入 `{"aeawuq6nwua4ed3h": "ATOM-LU-DESKTOP"}`；`monitor.db` 的 `remote_sessions` id=313 已落库设备名 + 设备号 + 操作人。

比例判别的可靠性来自实测的三个互不冲突的值：`2560×1440 → 1.7778`、`2746×1908 → 1.4392`、`2560×1600 → 1.6000`；同一设备的窗口比例与 ini 比例之差 < 0.001。

### 局限（更新）
- 两台**比例完全相同**的设备（例如两台 2560×1440 的机器）仍无法区分，会挑 mtime 最新的那台——此时设备号可能指错，但不会把「有人在控制」误判成「没人控制」。
- 首次连接的全新设备，在 UU 写出它的 ini 之前仍然只能显示未知。
- `iPad（2746×1908）` 这类描述仍是**按比例推断**，不是型号查询；界面读到过真名后会被缓存名替代。

### 产物
`artifacts/installer/Sentinel-Setup-4.7.15-beta-x64.exe`，72,110,859 B，SHA256 `50d8b938cd996a469d73c35091a1db6c1667d9d867a3e7936219c7fe9a1bbcd3`；publish 产物 `FileVersion 4.7.15`；`SENTINEL_EXE=<publish> tools/verify-all.ps1` → 4/4 PASS；`tools/ci-gate.ps1` → `GATE: PASS`（c2t 17/17、pub、theme 9/9、auth 4/4）。

## 4.7.16-beta（2026-10-31）：UU 控制端“多特征联合指纹”

### 为什么还要改

4.7.15 用「会话窗口比例」单特征匹配 `config\server\<设备ID>.ini`，用户明确指出这个局限不可接受：
**两台比例相同的机器会指错人**，而这台公用机的核心诉求正是“自动、唯一地认出控制人”。

### 先穷举，再决定（全部只读探针）

| 想找的“唯一设备号”来源 | 结论 | 证据 |
| --- | --- | --- |
| UU 服务端日志 `log\server\*.slog` | 不可用 | `SLOG\r\n\x1a\n` 私有容器，熵 6.76，Crypto++ 加密，密钥不在文件里 |
| 本地 HTTP（32387/49685） | 不可用 | 所有路径 404 空体，只有云端路由字符串；`uuycbridge.js` 只暴露票据/配置方法 |
| 托盘图标唤起客户端再读 UIA | 不可用 | 收托盘后 QML 内容被销毁，`FindAll` 返回 0 个元素；PostMessage/ShowWindow 均无效 |
| `uuyc-cli device status` / `assist status` | 不可用 | 恒 `hasActiveConnections:false`，被控方向对它不可见 |
| Windows 通知库 / 注册表 / DPAPI 凭据 | 不可用 | 通知库无 UU 记录；`user_info.ini` 是 DPAPI 密文，不解（不应拿用户凭据打云端） |
| `security.ini`、`setting_*.ini`、`config\server\*.ini`、`user_setting.ini` | **可用** | 明文含设备号、屏幕尺寸、客户端窗口尺寸、帧率、首次连入记录 |

既然没有任何**单一**来源能唯一确定，就改成**多特征联合**：多个独立特征合起来，近似唯一即可。

### 实现：`src/Monitor.App/Infrastructure/System/UuPeerFingerprint.cs`

对每个候选设备合并四类本地证据：

1. `config\server\<设备ID>.ini` 的 `[super_screen] width/height`（**权威**，UU 自己写的对端屏幕）；
2. `%LOCALAPPDATA%\GameViewer\setting_*.ini` 按设备号分节的 `sr/sb`（**仅兜底**）、`frame_rate`；
3. `%LOCALAPPDATA%\GameViewer\security.ini` 的 `privacy_screen_not_set_prompt_<设备ID>`（证明该设备连入过）；
4. `%ProgramData%\Monitor\uu_peers.json` 的已知设备名 + `uu_peer_geometry.json` 的历史会话窗口尺寸。

打分：

| 特征 | 权重 |
| --- | --- |
| 历史观测到过**同样的窗口尺寸** | 100 |
| 窗口 = 屏幕 × 档位系数（1/1、9/10、4/5、3/4、2/3、3/5、1/2，宽高同时校验） | 40–50 |
| 比例吻合（仅兜底） | 8 |
| 有首次连入记录 | 4 |
| 已有已知设备名 | 3 |
| 屏幕存在但对不上任何档位 | −10 |

判定：**最高分 ≥ 40 且领先第二名 ≥ 15** 才返回设备号；否则返回空，界面显示“未识别”，
会话结束后由 UU 自己写出的 ini 补齐。宁可不认，也不认错。

### 实现过程中修掉的两个真坑

1. **`sr/sb` 不可信**：GBOOKLU 的 `sr/sb = 2193/1233`，而它真实屏幕是 `2560×1600` —— 若直接采信，
   2560×1600 的会话会被判成“无人匹配”。改为 `config\server` 的 ini 优先，`sr/sb` 只在该设备没有 ini 时兜底。
2. **“任意分母 ≤ 12”会凑出假匹配**：2194×1234 能凑出 `×7/8 = 1920×1080`，导致 ATOM 与 GBOOKLU
   同时得分（57 vs 54，差距小于阈值 ⇒ 直接返回未知）。改成 UU 实际使用的固定档位阶梯后，
   1920×1080 只会命中 `2560×1440 × 3/4`。

### 验收（离线矩阵 + 真机会话）

`tools/out/fptest`（临时工程，验证后已删除）对同一份本地特征跑判定：

```
2560x1440 -> aeawuq6nwua4ed3h  (ATOM-LU-DESKTOP)  历史会话尺寸 2560×1440     conf=0.83
2048x1152 -> aeawuq6nwua4ed3h  (ATOM-LU-DESKTOP)  屏幕 2560×1440 × 4/5       conf=0.48
1920x1080 -> aeawuq6nwua4ed3h  (ATOM-LU-DESKTOP)  屏幕 2560×1440 × 3/4       conf=0.48
2746x1908 -> aeawuujeoqa44anx  (iPad)             屏幕 2746×1908 × 1/1       conf=0.42
2560x1600 -> aeawuxrjeaa5smsn  (GBOOKLU)          屏幕 2560×1600 × 1/1       conf=0.45
```

真机会话（Debug 构建，23:23 实测）：

```
is_remote        = True
matched_signals  = ['uuremote:window']
peer_device_id   = aeawuq6nwua4ed3h
peer_device_name = ATOM-LU-DESKTOP
operator_name    = 向子路
operator_source  = auto          # 设备号 → MemberDevices 绑定 → 自动认人
```

对比同一晚 22:53:30 的会话（`peer="-" operator="-"`，设备未知、操作人未登记），这轮把
“设备号 → 成员绑定 → 操作人”整条链路打通了。

### 局限（如实说明）

- 两台**完全同分辨率、且同一档位**的机器同时存在时，评分会并列 ⇒ 返回“未识别”，
  不会指错人；等其中一台连入后写入历史尺寸，下次就能区分。
- 全新设备在 UU 写出 ini 之前仍显示未识别（会话结束后自动补齐，下次即命中）。
- 设备号本身来自 UU 明文 ini 的文件名，若 UU 改版换了存储格式，需要重新取证。

### 产物

`artifacts/installer/Sentinel-Setup-4.7.16-beta-x64.exe`，72,102,626 B，SHA256 `89de7957df1d8f71aecee14483459d90a6743177e69fd59d6636d7e6e5956bad`；publish 产物 `FileVersion 4.7.16`；`SENTINEL_EXE=<publish> tools/verify-all.ps1` → 4/4 PASS；`tools/ci-gate.ps1` → `GATE: PASS`（c2t 17/17、pub、theme 9/9、auth 4/4）。

顺手删掉了 `UuPeerCatalog.Match()`（4.7.15 的单比例判定，已无调用方），`UuPeerCatalog` 只保留 ini 读取与描述推断。

### 装机验收（2026-11-01 00:22）

用户安装 `Sentinel-Setup-4.7.16-beta-x64.exe` 后实测：

- `C:\Program Files\Sentinel\Sentinel.App.exe` → `FileVersion 4.7.16` / `ProductVersion 4.7.16+e699eb27`
- `SENTINEL_EXE='C:\Program Files\Sentinel\Sentinel.App.exe' tools/verify-all.ps1` → **4/4 PASS**（c2t 17/17、pub、theme 9/9、auth 4/4）
- 真实会话：`peer_device_id=aeawuq6nwua4ed3h`、`peer_device_name=ATOM-LU-DESKTOP`、`operator_name=向子路`、`operator_source=auto`
- `monitor.db` 的 `remote_sessions` id 341–344 连续会话全部 `operator_source=auto` 且设备号/设备名落库

即：**装机版已能唯一识别控制端设备并自动绑定控制人**，无需再手工登记。

## 4.7.17-beta（2026-11-01）：身份识别置信度 + 登记默认记住设备

用户诉求（m08942「做 2 和 3」）：② 登记流程默认勾选「记住此设备」，两步并一步；③ 给识别结果补置信度并在网页上标注（自动确定 / 待确认）。

### ① 登记默认记住设备

WPF 的「远程控制登记」弹窗本来就是记住设备的（`src/Monitor.App/App.xaml.cs:228` 调 `svc.TrySetOperatorName(dlg.EnteredName!, rememberDevice: true, out var error)`，按钮文案也是「确定并记住」），所以真正需要改的是公网页：

- `src/Monitor.App/Api/WebStatusPageEndpoints.cs` 的登记表单里 `<input type="checkbox" id="remember">` 改为 `id="remember" checked`。
- 实测 `GET /` 返回 `id="remember" checked style="width:auto;height:auto">记住此设备`。

### ② 身份识别置信度

数据链路（每一层都补字段，不改变既有语义）：

| 位置 | 改动 |
| --- | --- |
| `Infrastructure/System/PeerIdentityResolver.cs:8` | `PeerCandidate(string Tool, string DeviceId, string? DeviceName, double Confidence = 0d, string? Source = null)` |
| 同上，各识别路径 | 界面直读 `(1.0, "ui")`；向日葵本地配置 `(1.0, "local")`；UU 指纹 `(fp.Confidence, "fingerprint")`；账号在线设备兜底 `(0.4, "cli")` |
| `Services/RemoteMonitorService.cs` | 新增 `_peerConfidence`/`_peerSource`，会话开始、切换工具、界面补采三处都取候选里最高的（`BestConfidence`），会话结束清零 |
| 同上 `RemoteControlStatus` | 新增 `PeerConfidence` / `PeerSource` |
| `Models/AppStatus.cs` `RemoteControlInfo` | 同上两个字段 |
| `Services/StatusService.cs` | 透传两个字段 |
| `Api/StatusEndpoints.cs` | `/api/status` 输出 `peer_confidence`（0–1）与 `peer_source`（ui/fingerprint/cli/local） |
| `Components/Pages/TaskView.cs` | `PeerConfidenceTag(double)`：≥0.8 → `（自动确定）`，0.4–0.8 → `（待确认）`，其余 → `（自动）` |
| `Components/Pages/Dashboard.razor` | 首屏「操作人」事实格改为 `OperatorText` 方法，自动识别时追加置信度标签 |
| `Components/Pages/History.razor` | 远程记录行在工具徽标后加 `自动识别` 徽标（`r.OperatorSource == "auto"`） |

公网页 `/api/status/public` **不输出**置信度与设备号，保持 4.7.7 的最小化口径不变。

### 验收（Debug 构建 + 真实 UU 会话）

```
/api/status  remote_control:
  is_remote          True            status            occupied
  peer_device_id     aeawuq6nwua4ed3h
  peer_device_name   ATOM-LU-DESKTOP
  operator_name      向子路           operator_source   auto
  peer_confidence    0.8333           peer_source       fingerprint
```

- 控制台首屏：操作人显示 **向子路（自动确定）**（0.833 ≥ 0.8），截图 `tools/out/shot17-dash.png`。
- 历史页：远程记录行显示 `向子路 · UU远程 · 自动识别`，截图 `tools/out/shot17-hist.png`。
- 公网页登记表单：`记住此设备` 默认勾选。

### 判读口径

- `peer_source = ui` 或 `local`：工具自己的界面/本地配置直接给出的设备号，置信 1.0。
- `peer_source = fingerprint`：多特征联合指纹命中，置信度即指纹的领先程度（4.7.16 的打分归一化）。
- `peer_source = cli`：账号内“唯一一台在线其它设备”的兜底猜测，置信 0.4，界面显示「待确认」。
- 界面上三个档位：`（自动确定）` / `（待确认）` / `（自动）`；无设备号时仍显示「未登记」。

### 产物

- 门禁：`GATE: PASS`（c2t 17/17、pub、theme 9/9、auth 4/4）。
- 包：`artifacts/installer/Sentinel-Setup-4.7.17-beta-x64.exe`，**72,109,112 B**，SHA256 `4ECADD70F75BB0348C526091A86D1B04C5BA4A495C31B99959AA88D1A1213982`。
- publish 产物 `FileVersion 4.7.17`；`SENTINEL_EXE=<publish> tools/verify-all.ps1` → **4/4 PASS**。
- **尚未装机**（需要管理员），装机后复验命令见上文「装机验证」小节。


## 4.7.18-beta（2026-11-01）：托盘菜单位置错位（DPI 坐标系混用）

用户反馈（装机 4.7.17 后）：托盘图标右键，菜单弹在了别的位置（截图里菜单离图标很远、还压到别的窗口上）。

### 根因

一次坐标系混用：

- `System.Windows.Forms.Cursor.Position` 与 `Screen.WorkingArea` 给的是**物理像素**；
- WPF 的 `Window.Left/Top` 是 **DIP**。

程序是 **system-DPI-aware**（实测 `GetProcessDpiAwareness` = 1），本机屏幕 2560×1440、125%（`GetDpiForMonitor` = 120），于是同一个数字在两套坐标里差了 1.25 倍：锚点 (1919,1205) 被当成 DIP 直接赋给 `Left/Top`，窗口实际落到了 (2149,1296)-(2419,1486)——右移 230px、下移 91px，底部还超出了工作区。

（`Screen.WorkingArea` 在 DPI 不感知的 PowerShell 探针里看到的是 2048×1152，正是 2560×1440 ÷ 1.25 的虚拟尺寸，这也是我早期判断“屏幕就是 2048×1152”的原因。）

### 修复

`src/Monitor.App/Ui/TrayMenuWindow.xaml.cs`：

- 新增 `DpiScale` 属性：`System.Drawing.Graphics.FromHwnd(IntPtr.Zero).DpiX / 96.0`（system-aware 进程取到的就是系统缩放，本机 1.25）。
- 锚点、工作区、以及菜单内外边距（外层阴影留白 16、与光标的 8px 间隙）全部先换算到 DIP 再夹紧，最后才赋给 `Left/Top`。
- `UITRACE TrayMenu.Shown` 增加 `scale=` 与 `anchor=`，下次再偏能直接看出是坐标还是缩放的问题。

### 回归断言（tools/verify-c2t.ps1）

新增一条：先把光标 `SetCursorPos` 到托盘图标中心（模拟真实右键位置），再触发菜单，断言菜单矩形贴着图标（`bottom < icon.top`、`right` 落在图标中心 ±160 内）。现在共 **18 条**断言。

负向对照（把 `scale` 强制为 1.0，即退回 4.7.17 的算法）实测：

```
[FAIL] 托盘菜单贴近托盘图标（DPI 缩放不偏位） — 菜单 rect=(2149,1296)-(2419,1486) 图标中心=(1919,1205)
```

恢复修复后：

```
[PASS] 托盘菜单贴近托盘图标（DPI 缩放不偏位） — 菜单 rect=(1669,995)-(1939,1185) 图标中心=(1919,1205)
```

### 产物

- 门禁：`GATE: PASS`（c2t 18/18、pub、theme 9/9、auth 4/4）。
- 包：`artifacts/installer/Sentinel-Setup-4.7.18-beta-x64.exe`，**72,102,993 B**，SHA256 `09AD41FBA822A300B473D3770EDB4E120CAF9743A53B5392B3567048910ECB86`。
- publish 产物 `FileVersion 4.7.18`。

## 4.7.19-beta（2026-11-01）：全量审阅后的一轮回修

这一批不是新功能，是把「功能缺失 / 页面组织 / 性能开销」审阅出来的问题按严重度修掉。审阅方式：两路只读子代理（前端信息架构、后端功能完整性）+ 我自己对运行中的 4.7.18 做实测（CPU、RSS、DB 写入、接口鉴权、真实数据分布）。

### A 批：正确性（会让数据错、让隐私漏）

| 问题 | 证据 | 修法 |
| --- | --- | --- |
| 会话时长系统性虚高 | `remote_sessions` 380 条里 358 条 `end_reason=app_restarted`；id=33 实际心跳停在 09:45:55（6 秒），库里记成 10:59:01 / 4391 秒（73 分钟） | 结束时用**最后一次心跳**（`last_seen_at`）作为 `end_time`，`duration` 做 0 下限；`NormalizeActiveRemoteSessions` 同步改；优雅退出时新增 `RemoteMonitorService.Shutdown("app_exit")` 主动结算，不再依赖下次启动的兜底 |
| 公网隧道默认开启且不检查口令 | `TunnelEnabled` 默认 `true`；`StartAsync` 在 `if (WebServerEnabled)` **之前**无条件执行；哈希为空时比对默认口令 `123456` | 默认改 `false`；启动门禁 `TunnelEnabled && WebServerEnabled && IsPasswordSet`，否则只记一行 `Public tunnel not started (原因)` |
| 强杀后 cloudflared 变孤儿 | 验证脚本反复 `Stop-Process -Force` 后实测累积 **15 个** cloudflared，旧公网地址仍然在线 | 启动时 `KillStaleCloudflared()` 先清理同名进程；顺带把 cloudflared 的 stderr 写进日志（此前只塞进内部字段，用户看不到） |
| 统计接口无鉴权 | `/api/statistics/users` 无 token 实测 **200**，能读出成员名与远程使用分布 | 四个统计接口统一要求 `Authorization: Bearer <token>`，无效返回 401 |
| CORS 全开 | `AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader()` | 改成只信任 loopback 来源（前端在 WebView 内，`wwwroot` 全目录无 `fetch(`，不跨源请求） |

### B 批：历史数据质量

| 问题 | 证据 | 修法 |
| --- | --- | --- |
| 计算会话碎片 | 374 行里 `duration_seconds<=2` 152 条、`process_count=0` 197 条（整机 CPU 高但没有白名单进程也会落库） | 只有命中白名单进程才算任务；连续 3 次采样且 ≥6 秒才建会话，开始时间回填首次命中时刻；退出时结算未结束会话 |
| `created_at` 存的是 UTC | 新建行 `created_at=05:05:43` 与 `start_time=01:05:43` 差 4 小时（`DEFAULT CURRENT_TIMESTAMP` 是 UTC） | 默认值改 `datetime('now','localtime')` |
| 历史脏数据 | 上面两类问题留下的行 | schema 版本升 7，一次性 `RepairHistory`：修正 UTC 时间戳、把 `end_time` 收回 `last_seen_at`、删除 ≤2 秒或零进程的计算碎片。实测 `compute_sessions` 374 → **142** 行、`≤2s` 152 → **0**；远程 id=33 由 4391 秒修正为 **5 秒** |

### C 批：页面组织

| 问题 | 修法 |
| --- | --- |
| 侧栏在窄窗不收起（`macos.css` 后写的全局 `.sidebar{width:clamp(216px,18vw,238px)}` 与无条件 `.nav-text{display:inline}` 盖掉了三套媒体查询） | 在基础宽度之后按 ≤1100 / ≤900 / ≤760 重新声明宽度与隐藏规则；兜底块改成 `@media (min-width:901px)` |
| 启动瞬间红字「疑似占用」 | 新增 `Ui/StatusPresentation.For(...)` 作为唯一映射：`initializing/unknown` → 灰色「正在检测」，侧栏、标题栏状态点、看板共用它，删掉两处重复实现 |
| 设置页没有主题/密度入口，密度功能等于没有 | 新增「外观」组：主题、密度、迷你悬浮窗。主题与密度都读写 WebView 的 `localStorage`（与标题栏 ◐ 同一个值），不引入第二套主题来源 |
| 公网地址只在日志里 | 设置页「公网发布」行加 `title`，弹层里新增「当前可访问地址」等宽可复制块 |
| 六个死配置键（`MinimizeToTray`、`WindowAlwaysOnTop`、`MaxDailyHours`、`RemoteTools`、`MiniWindowLeft/Top`） | 删除，并在 `MergeDefaults` 里去掉对它们的恢复 |

## 4.7.21-beta（2026-11-01）：连续右键叠加出多个托盘菜单

用户反馈（原文）：「我发现我点击右键多少次就会出现多少个界面.....」

### 根因
`TrayMenuWindow` 的失焦关闭带了「必须先收到 `Activated` 才允许关闭」的门槛：

```csharp
private bool _activatedOnce;
Deactivated += (_, _) => { if (_activatedOnce) CloseMenu(); };
Activated += (_, _) => _activatedOnce = true;
```

4.7.20 把定位改成「Show 之后再用 `SetWindowPos` 摆位置」后，`Activate()` 在某些时序下拿不到前台焦点，`Activated` 不触发，`_activatedOnce` 永远是 false —— 于是旧菜单永远不关，`ShowTrayMenu()` 又每次都 `new` 一个窗口，点几次就叠几个。

### 改动
1. `src/Monitor.App/App.xaml.cs`：新增字段 `private Ui.TrayMenuWindow? _trayMenu;`，`ShowTrayMenu()` 先 `_trayMenu?.CloseMenu()` 再新建，`Closed` 回调里在 `ReferenceEquals` 成立时置空 —— **同一时刻最多一个菜单**，与失焦逻辑无关地兜底。
2. `src/Monitor.App/Ui/TrayMenuWindow.xaml.cs`：删掉 `_activatedOnce`，改为时间戳判断 —— `if ((DateTime.UtcNow - _shownAtUtc).TotalMilliseconds < 200) return; CloseMenu();`（`_shownAtUtc` 在 `ShowMenu` 里赋值）。显示后 200ms 内的失焦忽略，之后失焦即关。

### 验收
`tools/verify-c2t.ps1` 新增第 19 条：连续 3 次 `PostMessage(host, 0x800, host, 0x0205)`（间隔 700ms），每次统计 title 为 `Sentinel 托盘菜单` 的**可见**窗口数，要求恒为 1。

```
[PASS] 连续右键只保留一个托盘菜单（不叠加） — 每次点击后可见菜单数=1, 1, 1 当前 hwnd=0x1a52240
[PASS] 托盘菜单贴着托盘图标（右下角对齐，误差 ≤48px） — 菜单 rect=(3015,1861)-(3339,2092) 图标 rect=(3179,2100)-(3467,2160) 右下差=(16,-8)
RESULT: PASS
```

另修掉脚本里两处 C# 风格的 `//` 注释（PowerShell 会把它当命令执行，每次跑都打印「无法识别 //」噪音）。

### 产物

- `artifacts/installer/Sentinel-Setup-4.7.21-beta-x64.exe`，**72,108,678 B**，SHA256 `EC69EDAAFF4A348797FFB3CF518F1D82919C4AE7B78FCA12C9AD81C617F935CB`，`FileVersion 4.7.21.0`。
- 门禁 `GATE: PASS`（c2t 19/19、pub、theme 9/9、auth 4/4）。

## 4.7.20-beta（2026-11-01）：托盘菜单定位改物理像素 —— 修复 4.7.19 的遗留

4.7.19 发布给用户后仍反馈「右键位置还是很奇怪」（附截图：菜单飘在图标左上角远处），这一版专门修它。

### C 批补充：托盘菜单定位（4.7.20 重做）

用户反馈「右键位置还是很奇怪」时，菜单确实离图标很远。实测这台机器：主屏 **3840×2160 @150%**（`Screen.Bounds` 在 system-aware 进程里读成 2560×1440），另有一块**左侧 800×1280 副屏**，托盘图标物理位置 `(3143,2100)-(3467,2160)`。

- 4.7.18 的做法是「物理像素 ÷ DpiScale = DIP」再赋 `Window.Left/Top`。日志显示算出来 `left=2003.3 top=1230.7`，实际窗口却落在 `(1319,1845)` 附近——**WPF 的 DIP 换算与 `Cursor.Position` / `Screen.WorkingArea` 的比例并不是同一个数**，中间任何一次隐式换算都会把菜单甩出去一千多像素。
- 现在改成：先 `Show()`，再用 `GetWindowRect` 取窗口**真实物理矩形**，全部用物理像素算目标位置（右下角对齐图标、底部留 8px、`Screen.WorkingArea` 夹紧），最后 `SetWindowPos` 直接摆 HWND；同时把等价的 DIP 写回 `Left/Top`，并在 `Loaded` / `ContentRendered` 两处再对齐一次，避免 WPF 布局阶段把窗口摆回 `(0,0)`。
- 验收断言同时收紧：原来只要求「在图标上方 160px、水平 ±80~160」，横向偏 1200px 也会 PASS；现在要求**底边落在图标顶边上下 8~40px 内、右边与图标中心相差 ≤48px**，并在读取前等一帧（菜单刚 `Show` 时布局还没跑完，早读会读到中间态）。
- 实测 4 次连跑（4.7.20 包）：`菜单 (2997,1861)-(3321,2092)` vs `图标 (3143,2100)-(3467,2160)`，右下差 `(+16, -8)`，4/4 稳定 PASS。


### 产物

- `artifacts/installer/Sentinel-Setup-4.7.20-beta-x64.exe`，**72,111,476 B**，SHA256 `9C8130FA1EFC67019B4B0215C072FDD71C4940C25AF41FB0D8350D7A1C193CB2`，`FileVersion 4.7.20.0`。
- 门禁 `GATE: PASS`（c2t 18/18、pub、theme 9/9、auth 4/4）。

### D 批：性能

| 问题 | 修法 |
| --- | --- |
| 三个定时器各自刷新（标题栏 1 s、看板 1 s、侧栏 3 s），看板每秒一次 `GetFullStatus()` + 一次 SQL | 看板 1 s → **3 s**、侧栏 3 s → **5 s**（错开，避免同刻并发读库）；标题栏只保留时钟 |
| 远程心跳每 3 秒写一次库 | 降到 **最多每 20 秒一次**（心跳只用于判定会话存活） |
| SQLite 默认 journal，读写互相阻塞 | 打开 **WAL** + `busy_timeout=5000` + `synchronous=NORMAL` |
| 历史页搜索每敲一个字就两次全表查询 | 300 ms 防抖；远程记录只取最近 **500** 条（仓储新增 `limit` 参数） |
| 进度条每条记录都重算全表最大值（O(n²)） | 在 `LoadRecords` 里算一次 `_maxDuration` |
| 统计接口把整表读进内存再按小时展开 | 未改（记录量级还小），列入 4.7.20 候选 |

### E 批：文档与宣称

- `README.md` 整篇重写：原文还是上一代 Python + FastAPI + React 的说明（`python main.py`、端口 8000），与现在的 WPF + Blazor 实现完全不符。
- `PRODUCT.md` 去掉不存在的 AnyDesk 支持，明确只识别 向日葵 / ToDesk / UU远程，且**后台常驻不算占用**。

### 验收

- 门禁 `GATE: PASS`（关闭到托盘 18/18、公网隐私、深色 9/9、登录限流 4/4）。
- A 批逐条实测：合成 active 行结算为 `last_seen_at`；置空口令后无 cloudflared 且日志给出原因；`/api/statistics/users` 从 200 变 401。
- B 批实测：1 秒的 `python -c` 不产生记录；12 秒任务恰好 1 行且 `duration=12`、`start` 为首次命中时刻。
- D 批实测：`journal_mode=wal`，`monitor.db-wal` 生成；60 秒内 WAL 变化 1 次（此前 60 秒 21 次写入）。
- 产物（4.7.19 当版）：`artifacts/installer/Sentinel-Setup-4.7.19-beta-x64.exe`，72,109,234 B，SHA256 `80C89AA3…BB8B`，`FileVersion 4.7.19.0`；publish 产物单独跑 `verify-all` 4/4 PASS。

### 已知未修（4.7.20 候选）

- 统计接口仍是整表载入（`StatisticsService` 无 LIMIT、无 SQL 聚合）。
- `Settings.razor` / `Members.razor` 里少量可点击行仍是 `div`（键盘不可达），未改成 `button`。
- 备份只能创建不能删除/还原；计算记录不能删除或导出；改密码不吊销既有 token。
- 公网白名单只认 `CF-Connecting-IP`，用 ngrok / 其它反代时会被判成“非公网”（只会更保守）。
- 窄窗布局（≤900 px 侧栏收起）在锁屏会话下无法用截图验证，只有代码层面保证；`MinWidth=980` 实际上让窗口不会小于 980 DIP，这条分支基本走不到。

## 4.7.22-beta（2026-11-01）：HUD 语义与自绘菜单、托盘菜单定位收敛

用户反馈「红点不合理 / 内容冗余 / 还能怎么优化」，本轮把四条建议全部落地。

### 1. 状态点语义（原来是错的）
- `remote_controlled` 原来是纯红 `#EF4444`，与「检测异常」同色——把正常业务画成了故障。改为靛色 `#5B5BD6`；红色只留给 `error` 与 `control_conflict`。
- `initializing` / `unknown` 原来是红 +「疑似占用」，启动瞬间必然误报。改为灰色 `#94A3B8`「检测中」。
- 显著性：状态点 10px + 900ms 呼吸动画（1.0↔0.35）；收起成圆点时放大到 16px 并加同色柔光。

### 2. 内容精简
- 删除「代码 无」（空闲/被控时恒定无意义）。
- 「远程」标签改「工具」（原来读成「远程 远程」）。
- 「归属」只在计算态出现：它是计算任务的归属，与「操作人」并列会自相矛盾（一个说未确认、一个说是向子路）。
- 计算态补「远程 操作人」：计算优先级高于远控，否则「有人在远程」在跑任务时整条消失。
- 设备名截断 22 字符、操作人截断 20 字符，避免单字段把条撑到半屏。
- 实测宽度：远控态 1143px → 831px；计算态 595px。

### 3. HUD 右键菜单改自绘
`TrayMenuWindow` 抽出 `ShowItems(anchor, title, IReadOnlyList<MenuItemSpec>)`，托盘与 HUD 共用同一套渲染与定位；HUD 菜单标题为 `Sentinel 状态条菜单`，条目：打开控制台 / 保持常亮（勾选）/ 隐藏此悬浮窗 / 分隔 / 退出 Sentinel。WinForms `ContextMenu` 已完全移除。

### 4. 被控/计算中不再缩成圆点
`_urgent`（error / computing / remote_controlled）时鼠标离开只降到 55% 不透明度并保持整条，不再 4 秒后缩成 12px 圆点——那种状态需要一直看得见。

### 5. 前台全屏时自动隐藏
`UpdateFullscreenGuard()` 每秒检查前台窗口：排除自身与 `Shell_TrayWnd`/`Progman`/`WorkerW`，若其矩形覆盖所在屏幕 ≥95% 则隐藏 HUD，恢复后重新置顶。避免常驻 Topmost 的条盖住游戏/播放器。

### 6. 托盘菜单定位（真实存在的老问题）
- 对话框尺寸不能靠预先 `Items.Measure()`：模板/字体/阴影逐个就位，预先量出的高度比最终窗高大 30px，按它算位置底边就偏 30px。改为尺寸交给 `SizeToContent`，显示后按**真实矩形**摆位。
- WPF 在显示后几百毫秒内会反复改窗高，单次延时校正总会赶上中间尺寸 → 改为 100ms × 最多 8 次的有限期收敛（不无限轮询）。
- 验收断言改为校验真正的不变量：菜单右边缘 = 光标 x + 16（±12px）、底边不高于光标且不超出工作区（本机任务栏图标在工作区之外，`work.Bottom=2100`、图标中心 2130，产品会把菜单夹进工作区，因此允许比光标高 90px）。旧断言用托盘图标矩形当参照，`SetCursorPos` 在无人值守会话里不一定生效，会给出 −171/−386 这类假失败。
- 读取菜单项加 8 次 × 200ms 重试：分层窗口刚 Show 时 UIA 偶发枚举不到子元素。

### 验收
- `tools/verify-c2t.ps1` **19/19 PASS**（连跑 2 次）；`tools/ci-gate.ps1` **GATE: PASS（4/4）**。
- 产物 `artifacts/installer/Sentinel-Setup-4.7.22-beta-x64.exe`：**72,109,631 B**，SHA256 `f2a50775846edda4624e49c6e5387f529f24ef7702cf8e59bc799b5287a6929a`。
- 已知未覆盖：HUD 右键菜单需要真实鼠标悬停（悬停前窗口是点击穿透的），锁屏/无人值守会话无法自动化验证，仅做了代码级核对。

## 4.7.23-beta（2026-11-02）：托盘菜单右缘对齐图标、点别处自动消失

用户两轮反馈：① 菜单右缘比图标多出约 6px、托盘 tooltip 压在菜单底边上；② 「点击其他地方菜单不消失」，并要求先讲清逻辑。

### 为什么不消失（原逻辑的漏洞）
菜单是 Topmost 的 WPF 窗口，关闭依赖 Deactivated。但只要 Activate() 拿不到前台焦点（在 NotifyIcon 消息回调里经常被拒绝），Deactivated 就永远不来；4.7.20 为修「叠菜单」又加了「必须先收到 Activated」的门槛，两者叠加导致旧菜单既不因失焦关闭、也不因新菜单出现而关闭。4.7.22 为让它更像系统菜单又主动 Activate()，失败时 WPF 仍补一次 Deactivated，菜单刚出现就自己关掉（表现为闪一下消失）。

### 现在的三条规则（各自独立可测）
1. 定位：读托盘图标真实矩形（EnumWindows 找 WinForms 宿主 + Shell_NotifyIconGetRect），anchor = 图标中心，右缘 = icon.Right + 4；全程物理像素 + SetWindowPos，不经 DIP 换算。
2. 不抢焦点：Show 前后都不调用 Activate()；菜单靠 Topmost 浮在最上层，鼠标点击照样能落到菜单项上。
3. 消失：_focusWatch 每 120ms 检查前台窗口，记录「Show 之前的前台窗口」，一旦前台变成第三个窗口就关；Deactivated 与 Esc 作为附加路径。因为不抢焦点，不会再「自己关自己」。

### 顺带
- 菜单打开期间把 _trayIcon.Text 置空（tooltip 否则压在菜单底边），Closed 时恢复。
- tools/verify-c2t.ps1 的定位断言从「贴着光标 x+16」改为「右缘对齐图标右缘 +4、底边贴图标上沿」（误差 ≤12px）——产品定位规则变了，旧断言测的已不是同一件事。

### 验收与产物
tools/verify-c2t.ps1 19/19 PASS（连跑 3 次），tools/ci-gate.ps1 GATE PASS 4/4。
安装包 artifacts/installer/Sentinel-Setup-4.7.23-beta-x64.exe，70,825,360 B，
SHA256 0961AA880C3AB723A199A5CA988B610EBF8F46B7EA9985CAE85B666BE7A1E558。

## 仍未覆盖 / 建议下一步

- 30–60 分钟长跑与反复开关托盘、切换主题、HUD 悬停收起的组合压测。
- 真实 UU / ToDesk / 向日葵 会话的正向检测（本机无法构造）。
- `AppSettings.Theme` 与 `localStorage['monitor.theme']` 双来源统一（见 P2-2 附注）。
- 三态降级后公网页的可用性（当前只显示 空闲/占用/计算中 与时间，管理员更细的信息需要登录后台看）。

## 4.7.26-beta（2026-11-02）：GPU 卡片、KPI 四卡横排、拖拽节流

1. **显卡卡片**（`HardwareSensors.CollectGpu()` + `ComputeInfo.Gpu*` + `/api/status`）：优先独显（`GpuNvidia`/`GpuAmd`），没有才用核显；读占用率、温度、功耗、显存用量。实测本机 `AMD Radeon RX 5600 XT`：`29.5% / 55 °C / 27 W / 3.0-15.9 GB`。
2. **KPI 四卡横排**：CPU → 显卡 → 内存 → 计算进程，始终 `repeat(4,minmax(0,1fr))`，不再在窄窗变两列。
3. **四卡排版统一**：显卡卡原来误用 `.label`（其余是 `.k`）、进度条用 `<span>`（其余是 `.bar i`，所以那条几乎看不见）、颜色阈值也与 CPU/内存不一致——全部对齐；「计算进程」没有百分比，改为空轨道而不是恒满格；`.note` 单行省略，显卡全名进 `title`，四张卡说明行等高对齐。
4. **拖拽/缩放节流**：`MainWindow.WndProc` 接 `WM_ENTERSIZEMOVE`/`WM_EXITSIZEMOVE` 维护 `App.IsUserResizing`；拖动期间看板刷新 3 秒 → 6 秒，侧栏 5 秒刷新直接跳过；`backdrop-filter` 模糊半径 24px → 14px（每帧重新采样背景是缩放时最贵的一项）。
5. **验收脚本适配提权**：4.7.25 起清单要求管理员，非提权会话连 `Stop-Process` 都 Access denied，导致门禁假失败；`installer/build-installer.ps1` 现在检测到非提权就 `Start-Process -Verb RunAs` 重新拉起 `tools/ci-gate.ps1` 并检查退出码。

产物：`Sentinel-Setup-4.7.26-beta-x64.exe`，72,351,812 B，SHA256 `f6b12f984f92669377741648c4794e2f61a5e25bbebf3fe3bb150ec0e35b8350`。

## 4.7.25-beta（2026-11-02）：实时 CPU 频率 + 温度 + 功耗（LibreHardwareMonitorLib）

之前 CPU 卡上的频率是注册表 `~MHz`（固定基准值，2496 MHz 永不变化），不是实时值。改为：

- 依赖 `LibreHardwareMonitorLib 0.9.6`（MPL-2.0），只开 CPU 传感器：`IsCpuEnabled`，其余全部关闭（主板/显卡/存储的驱动加载会拖慢启动）。
- 新增 `src/Monitor.App/Infrastructure/System/HardwareSensors.cs`：频率取各逻辑核 `SensorType.Clock` 平均值；温度优先 `Average/Package` 传感器，否则取各核最大值；功耗取 `SensorType.Power` 的 `Package` 项。驱动加载失败只记一次日志并永久降级。
- `ComputeInfo` 扩展：`CpuFrequencyMhz`（改为实时值）、`CpuBaseMhz`、`CpuTemperatureC?`、`CpuPowerW?`；`/api/status` 暴露 `cpu_base_mhz` / `cpu_temperature_c` / `cpu_power_w`。
- 仪表盘 CPU 卡：`42%` 后面跟 `3.44 GHz`（悬停提示基准 2.50 GHz 与睿频/降频说明），note 行显示 `52 °C · 50.9 W · 12 核`。

**提权策略**：新增 `src/Monitor.App/app.manifest`，`requestedExecutionLevel level="requireAdministrator"`——传感器要加载内核驱动，非提权时温度/功耗恒为空，与其半残不如统一提权。代价：每次启动（含开机自启）都会过 UAC。

实测（本机，提权运行）：`cpu_frequency_mhz=3437`（基准 2496，说明正在睿频）、`cpu_temperature_c=52.3`、`cpu_power_w=50.9`。

## 4.7.24-beta（2026-11-02）：仪表盘信息精简 + 窗口八向缩放

按反馈调整控制台首屏：
- CPU 卡把处理器基准频率并到百分比同一行（`100% 2.50 GHz`），note 只留「整机实时 · 12 核」。
  频率取自注册表 `HKLM\HARDWARE\DESCRIPTION\System\CentralProcessor ` 的 `~MHz`（零依赖，WMI 要多引一个包不值）；
  `ComputeInfo.CpuFrequencyMhz` 新增字段，`/api/status` 的 `compute.cpu_frequency_mhz` 一并暴露。
- 删掉 KPI 里的「已占用」卡（hero 大卡片已有同样信息），KPI 与 hero facts 都从四列改三列，
  删掉随之无用的 `GetOccupied()`。
- hero 大卡片去掉「远程工具」一栏，只留操作人／开始时间／已占用时长。

顺带修两个真问题：
- **HUD 全屏守卫误判**：原用「覆盖屏幕 95%」判定，普通**最大化**窗口在 2560×1440 屏上高 1400（97%）也算全屏，
  于是 HUD 被无故隐藏（门禁里 `HUD 状态未受关闭影响` 因此失败）。改为「覆盖整块显示器 ±2px」。
- **窗口不可上下缩放**：`MainWindow.WndProc` 的 `WM_NCHITTEST` 只处理左右两边（`HTLEFT`/`HTRIGHT`），
  上下边和四个角没有任何命中，只能靠右下角 `.window-resize-grip`。补齐八向：新增 `HTTOP/HTTOPLEFT/HTTOPRIGHT/HTBOTTOM/HTBOTTOMLEFT/HTBOTTOMRIGHT`，
  边缘命中宽度 `ResizeEdge = 8`（DIP），左上/右上角优先于上边，避免拖标题栏按钮被当成缩放。
  验证：对窗口发 `WM_NCHITTEST`，九个采样点返回 13/12/14/10/11/16/15/17/1，全部符合预期。

产物：`artifacts/installer/Sentinel-Setup-4.7.24-beta-x64.exe`，70,817,351 B，SHA256 `2279EEA38198B658C62D1CD6E22F30398B67D77AB8A3FB9FACFA3BE010A6F1B8`；
`tools/ci-gate.ps1` 门禁 PASS（c2t 19/19、pub、theme 9/9、auth 4/4）；提交 `801c89c`（功能）、本段记录随包提交。

门禁期间发现并修掉一个脚本时序问题：`verify-c2t.ps1` 偶发「菜单窗口找到了但一个按钮都读不到」——
失焦守卫可能已经把那个窗口关掉，手里拿的是正在销毁的句柄。现在遇到空列表会重新右键一次换新窗口再读（最多 3 轮），并按 12×200ms 重试。

## 4.7.23-beta 安装包改用 NSIS（2026-11-02）

原来的安装包用 Inno Setup，向导是 Inno 的骨架：左侧配图、页序、按钮位置都和常见国产软件的 NSIS 安装包不一样，
只改文案无法做到「看起来就是同一个东西」。按要求整体换成 NSIS（MUI2）。

- 脚本：`installer/Monitor.nsi`（UTF-8 带 BOM + `Unicode true`，含 SimpChinese 语言包）；
  界面资源 `installer/assets/{welcome,finish,header}.bmp` 由脚本生成（蓝色渐变面板，与 NSIS 安装包一致）。
- 页序：欢迎页 → 选择安装位置 → 数据设置（自绘 nsDialogs 单选页）→ 附加任务 → 安装 → 完成；
  卸载：确认 → 卸载中。
- 逻辑与 4.7.23 的 Inno 版等价：安装/卸载前 `taskkill` 掉 `Sentinel.App.exe` 与 `cloudflared.exe`（托盘程序点关闭只是隐藏，
  不结束进程就覆盖不了文件）；数据设置页默认「保留现有数据」，选删除时二次确认；卸载询问是否删数据，
  默认按钮为「否」（MB_DEFBUTTON2），静默卸载保留数据并跳过提示；`SetShellVarContext all` +
  `$APPDATA\Monitor` 指向 `C:\ProgramData\Monitor`（NSIS 没有 `$COMMONAPPDATA`）。
- 构建：`installer/build-installer.ps1` 改为调用 `makensis`，优先用仓库便携版
  `tools\nsis\ext\nsis-3.11\makensis.exe`，其次系统安装的 NSIS；版本号通过 `/DAPP_VERSION` 注入，
  产物名仍为 `Sentinel-Setup-<版本>-x64.exe`。旧的 `installer/Monitor.iss` 已删除，避免两套脚本并存。
- 验证：编译成功；用 `RequestExecutionLevel user` + `$TEMP` 安装目录的测试变体实际拉起向导截图
  （`docs/installer-ux/nsis-welcome.png`），欢迎页与网易UU 那类 NSIS 安装包同构：左侧蓝色面板、标题
  「欢迎使用 Sentinel 安装程序」、正文三段、按钮「下一步(N) / 取消(C)」。
  **未做**：完整安装/卸载没有真机执行（需要管理员），升级结束旧实例、卸载保留数据两条仍只有代码级保证。

## 4.7.27-beta（2026-11-02）：四指标卡重设计（设计稿落地）

按 `docs/design/kpi-cards/reference.html`（用户提供的 Open Design 工程，已连同 4 张参考图入库）重排控制台首屏的四张指标卡：**芯片名 → 大读数 + 单位 → 轨道 → 2×2 键值对**。

### 数据层（LibreHardwareMonitorLib 补齐缺口）
- `Infrastructure/System/HardwareSensors.cs`：新增 `CpuName`（CPU 硬件的 Name）、`CoreCount`、`MemoryUsedMb`/`MemoryAvailableMb`（`SensorType.Data` 的 `Memory Used`/`Memory Available`，LHM 以 GB 上报，×1024 转 MB）；`IsMemoryEnabled` 由 `false` 改为 `true`。
- 核数曾试图数 LHM 的 `SensorType.Clock` 传感器个数，实测 12 线程的 i5-12400F 只报 7 个 → 改用 `Environment.ProcessorCount`。
- `Models/AppStatus.cs` 增 `CpuName`/`CpuCoreCount`/`MemAvailableMb`；`SampleCore()` 与 `GetStatus()` 两处映射；`/api/status` 增 `cpu_name`/`cpu_cores`/`mem_available_mb`。
- **内存口径统一**：`SampleCore()` 里用 LHM 的 `used`/`available` 覆盖 `GlobalMemoryStatusEx` 的结果（`total = used + available`、`percent = used / total`）；`GetStatus()` 的 `MemAvailableMb` 用快照差值 `total - used`，不再二次读传感器——否则两次采样之间会漂移几十 MB。实测 `29634 + 13187 = 42821`，三者严格自洽。

### 界面
- `Components/Pages/Dashboard.razor`：四张 `.card.metric`——CPU（读数 + 实时 GHz、温度/功耗/核心/频率）、显卡（型号 chip、温度/功耗/显存已用/显存总量）、内存（已用/可用/总量/占用率）、计算进程（运行中/白名单/归属/状态，轨道留空，因为这一格没有百分比）。
- 新增辅助方法 `Short/TempText/WattText/GigabyteText/RunningCount/AttributionShort`（`AttributionText` 已存在，重名会报 CS0111）。
- `wwwroot/css/macos.css` 追加 4.7.27 段：字号只用 26/12 两档，层级靠字重与颜色；`.meter` 6px 轨道 + `.warn/.crit` 变体；`.kv` 2×2 网格、`margin-top:auto` 让四张卡的键值行底对齐。

### 验收与产物
- `dotnet build -c Debug`：0 警告 0 错误。
- 门禁：**提权**运行 `tools/ci-gate.ps1` → `GATE: PASS`（c2t 19/19、pub、theme 9/9、auth 4/4）。注意 4.7.25 起程序清单要求管理员，非提权会话跑门禁会因无法 Stop-Process 被测进程而 1/4 假失败。
- 包：`artifacts/installer/Sentinel-Setup-4.7.27-beta-x64.exe`，72,369,040 B，SHA256 `3d1945198f1737061bd2d31ba135c4cc5798341dc1c1788d8f917bba0931bf2d`。

### 4.7.27 修正：卡片过窄导致信息被截断
首版四张卡在 1650px 窗口里每张只有约 205px，出现两类遮挡：① 型号名被 `Short(22)` + 省略号截成「AMD Radeon RX 5600…」，关键型号看不到；② 键值对是 2×2 网格，每列约 95px，`AMD Radeon RX 5600 XT`、`29.0 GB` 等值被省略号吃掉。

修法：
- 型号名不再截断（去掉 `Short(...)`，完整渲染），`.chip` 改为 `max-width:58%` + `white-space:normal` + `overflow-wrap:anywhere`，最多两行。
- `.kv` 由 2×2 改为**单列四行**（标签左、值右），`.kv b` 去掉 `overflow:hidden/text-overflow:ellipsis`。
- `@media (max-width:1500px)` 下 `.page .kpi.kpi-compact` 改为 `repeat(2, minmax(0,1fr))`，让卡片在中等窗口下也有约 400px 宽（2×2 排布）。

### 4.7.27 定稿：严格按设计稿 `reference.html` 重做四卡

上一版我自己发明了「chip = 型号名」和「kv 单列」两处布局，与设计稿不符，且型号被截断。已按 `docs/design/kpi-cards/reference.html` 逐条移植：

| 设计要素 | 设计稿 | 落地 |
| --- | --- | --- |
| 栅格 | `.metrics{repeat(4,1fr);gap:16px}`，≤1080 才两列 | 同（`.page .kpi.kpi-compact` 强制 4 列，`@media 1080` 两列） |
| 卡片 | `padding:17px 18px 16px` | 同 |
| 标题 | `.metric-label` 12px/500 muted | 同 |
| 徽标 | `.chip` **状态词**（如「偏高」）11px 药丸 | CPU 按占用率给 正常/偏高/紧张（≥60 偏高、≥85 紧张），其余卡无徽标 |
| 型号 | `.metric-sub` 11.5px faint，单独一行，`title` 带全名 | 同（型号不再塞进徽标） |
| 读数 | `.reading-value` 32px / 单位 14px；文字型 28px | 同（计算进程卡用 28px） |
| 轨道 | `.meter` 6px + `.meter-fill{width:var(--value)}`；进程卡用 `.meter--rule` 1px 细线 | 同 |
| 键值 | `.facts{repeat(2,1fr);gap:10px 12px;min-height:70px}`，`dt` 11px faint / `dd` 13px，单位 `.unit` 11px | 同（四张卡底部因此对齐） |
| 状态 | `.status-dot` 绿点、`.status-dot--run` 蓝点 | 内存卡「正常」绿点；进程卡 运行中 蓝点 / 空闲 绿点 |

- 型号行按设计稿自带 `text-overflow:ellipsis`（设计本身如此），悬停有 `title` 显示全名。
- 构建 0 警告 0 错误；包 `artifacts/installer/Sentinel-Setup-4.7.27-beta-x64.exe`，72,365,559 B，SHA256 `719593f5369011ab53d92b904e7e5acf661787c1d97157e8e7f85516cc0c2c33`。

## 4.7.28-beta（2026-11-02）：四卡固定一行

用户反馈「一行四个卡片仍然没有实现」。根因不是栅格写错，而是**本机 150% 缩放**：1650 物理宽的窗口只有约 1100 CSS px，而上一版照设计稿在 `@media (max-width:1080px)` 退成两列 —— 用户看到的就是 2×2。

修法：删掉「窄了就两列」的规则，任何宽度都保持 `repeat(4,minmax(0,1fr))`；改为在 ≤1200px / ≤900px 两档**压缩内边距与字号**（卡片 padding 17/14/12、读数 32/28/25、facts 间距与字号同步缩小），让四张卡在 1100 CSS px 内也能放下而不裁字。

包：`artifacts/installer/Sentinel-Setup-4.7.28-beta-x64.exe`，72,349,906 B，SHA256 `d2de6b8c6962c115b2e44c696648d6ab4472e3013e451c630b93bca52e6b43b9`。

## 4.7.29-beta（2026-11-02）：Cloudflare 固定域名改 token 模式

**现象**（服务器实测）：点「授权」提示“Cloudflare 授权已完成”，再点「配置并启动」却报“本机缺少隧道凭据文件，请先执行 Cloudflare 授权”。本机正常。

**根因**：`cloudflared tunnel login` 只写账号级 `cert.pem`；而命名隧道的**凭据文件 `<tunnelId>.json` 只存在于创建该隧道的那台机器**上。隧道 `monitor` 是在开发机上用 `tunnel create` 建的，服务器虽然 login 成功、也能查到同一个 tunnelId，但本地没有那份 json，旧代码在 `GetCredentialsFile` 处直接失败——授权确实是成功的，缺的是另一台机器上的文件。

**改法（token 模式）**：
- `AppSettings` 新增 `CloudflareTunnelToken`（并接入 `GetValue`/`SetValue` 两个 switch，便于设置页与配置读写）。
- `ConfigureCloudflareNamedTunnelAsync`：凭据文件不存在时改为执行 `cloudflared tunnel token <name>`，用正则 `eyJ[A-Za-z0-9_\-\.]{40,}` 从输出里取 JWT；取不到才报错（错误文案附上 cloudflared 原始输出）。拿到 token 后写入配置。
- `WriteCloudflaredConfig` 的 `credentials-file` 行改为可选：token 模式下不写该行，config 里只保留 `tunnel:` 与 `ingress:`。
- `RunCloudflared`：有 token 时用 `tunnel --config <cfg> run --token "<jwt>"` 启动；没有 token 时维持原来的 `run <name>`。

**同时修掉的门禁假失败**：`tools/verify-c2t.ps1` 读取菜单矩形时，刚 Show 的窗口 `GetWindowRect` 可能返回 `0×0`（布局未完成），断言直接判「右缘差 -3144」失败。改成**轮询到宽高 > 0 为止（最多 2.5 s）**再取值。修后 `tools/ci-gate.ps1` 稳定 4/4。

包：`artifacts/installer/Sentinel-Setup-4.7.29-beta-x64.exe`，72,366,891 B，SHA256 `04ba3340fa0b9af323b33c053b18a43ab72c3e0aea113c8e8d100862f26799c0`。

## 4.7.30-beta（2026-11-02）：四卡垂直方向收紧

反馈：宽度已合适，但卡片太高、彼此间隔太散。

| 项 | 4.7.29 | 4.7.30 |
| --- | --- | --- |
| 卡间距 | 16px | **12px** |
| 卡内边距 | 17 / 18 / 16 | **12 / 14 / 11** |
| 读数 | 32px / 行高 38 | **26px / 行高 30** |
| 读数下边距 | `6px 0 12px` | **`2px 0 8px`** |
| 轨道高度 | 6px | **5px** |
| facts | `min-height:70px`、`gap:10px 12px`、上边距 14 | **不设最小高度**、`gap:5px 10px`、上边距 8 |
| 标签/值 | 11 / 13 | **10.5 / 12.5** |
| 型号行 | 11.5px | 11px |

四张卡仍是 `repeat(4)` 一行；高度现在由内容自然决定（每卡 facts 都是两行，因此仍对齐）。

包：`artifacts/installer/Sentinel-Setup-4.7.30-beta-x64.exe`，72,372,773 B，SHA256 `d3d44f9e2db61fc76d71480f7d971374fcad28303f323f2c7236cee72a84a442`。

## 4.7.31-beta（2026-11-03）：服务器场景的被控判定改用「到控制端的高端口直连」

### 问题
服务器（Windows Server，无人值守）上三种工具都识别不出被控：厂商在该场景走静默投屏，**不创建任何 UI 窗口**，
`GameViewerPrivateWindowClass` / `OrayUI` 全部不可见，桌面版的窗口判据在服务器上恒为假。

### 证据（`tools/diag/conn-watch.tsv`，2026-11-02 19:28–19:49，同一台服务器依次被三种工具连入）
| 状态 | 向日葵 AweSun | ToDesk | UU GameViewerServer |
| --- | --- | --- | --- |
| 空闲 | 3 个进程，仅 `120.26.5.110:443` | 仅 `140.143.180.79:443` | 仅 `42.186.118.70:443`（1 条） |
| 被控 | **8 个进程**（新派生 5 个），`111.31.26.8:443` | 派生会话进程，`10.60.42.26:65426/28/29/31`、`120.221.62.26:21100/:8081`（7 条） | 4 → 11 条，`10.60.42.26:51787`、`111.62.84.x:443` |

关键差别不是「连接数量」，而是**有没有一条远端端口 ≥ 1024 的直连**（443/80 是云端常驻通道，空闲也存在；
`123.58.184.232:80` 这类更新/接口连接同理）。断开后高端口连接立即消失，各工具都一致。

### 改动（`src/Monitor.App/Infrastructure/System/ProcessDetector.cs`）
- 进程快照新增 `pidNames`（pid → 进程名），把 TCP 表里的连接按 pid 归到具体工具（`IsToolProcess`：AweSun/Sunlogin、ToDesk、GameViewer/uuyc）。
- 新增 `HasPeerConnection(pids, out peerIp, out established)`：已建立 + 非回环 + **远端端口 ≥ 1024**。
  命中即判定该工具被控，并把对端 IP 记到 `PeerLinkedIp`（服务器场景的「来源 IP」由此可得）。
- 补充判据：向日葵进程数 ≥ 5（空闲恒为 3）；UU 已建立连接数 ≥ 4（空闲恒为 1，覆盖只走中继的会话）。
- 原有窗口/进程/ToDesk 方向缓存判据全部保留，新判据是「或」关系，桌面版行为不变。

### 验证
- 本机（正在被 UU 控制的桌面）：`is_remote=true`、`matched_signals=["uuremote:window","uuremote:tcp"]`，新增信号正确触发。
- 服务器需装 4.7.31 后复验（该机器上三种工具的空闲/被控样本已具备）。

包：`artifacts/installer/Sentinel-Setup-4.7.31-beta-x64.exe`，72,370,876 B，SHA256 `b19dbafb7471cf2f77dcd76aeb555121bd3ae4d4671179fdb048aa58eaaf0d6c`。

## 4.7.32-beta（2026-11-03）：facts 区行距再压缩

反馈：卡片下方四个指标（facts）仍然「占用的间距太大」，整体偏高。只动间距与行高，不动字号层级：

| 项 | 4.7.30/4.7.31 | 4.7.32 |
| --- | --- | --- |
| 卡内边距 | 12 / 14 / 11 | **11 / 13 / 10** |
| 读数行高 | 30px | **27px** |
| 读数 → 轨道 | 8px | **6px** |
| 轨道高度 | 5px | **4px** |
| 轨道 → facts | 8px | **10px**（反馈后回调：太贴了） |
| facts 行间距 | 5px | **1px** |
| dt 行高 / dd 行高 | 13 / 16 | **12 / 15** |
| 型号行行高 | 14px | **13px** |

四张卡仍是一行四个，高度由内容决定。

包：`artifacts/installer/Sentinel-Setup-4.7.32-beta-x64.exe`，72,367,330 B，SHA256 `6e6bdb5b7d39ce7d3372a0e3d788d17ecd198f923ec7a8bd034bed39c940a0df`。
