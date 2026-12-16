# Sentinel 4.7.6-beta 自检报告

> **4.7.7 修复结果见 [`docs/fix-4.7.7.md`](fix-4.7.7.md)**：本报告列出的 P1/P2/P3 问题已全部修复并验收（`tools\verify-all.ps1` 4/4 通过）。本文件保留原始自检结论与证据，作为修复前的基线。

- 自检时间：2026-10-30 09:22–09:35（America/New_York）
- 运行版本：安装版 4.7.6（`C:\Program Files\Sentinel\Sentinel.App.exe`）
- 方式：静态代码审查 + 运行态资源采样 + API/单实例实测 + 日志检查
- 限制：仅空闲约 105 秒采样；未做远程会话/计算任务压力测试；WebView2 截图不可靠，UI 以静态审查为主；静态 grep 因 513 个非 UTF-8 文件被跳过，结论不覆盖全部代码。

## 一、结论摘要

1. **未发现短时内存或句柄单调增长**：105 秒内 WS 246.8–249.8 MB，Handles 1959→1944，GDI 55，USER 76，线程 46→42；无持续上升趋势。
2. **完整进程树偏大但属 WebView2 基线**：Sentinel 进程树 9 个进程、约 757 MB（App 约 254 MB + 6 个 msedgewebview2 + cloudflared + conhost）。需要 30–60 分钟长跑才能排除缓慢泄漏。
3. **发现 1 个明确 UX/功能问题、1 个疑似误报、1 个隐私暴露、1 个暗色 UI 问题，以及若干健壮性/代码质量问题**。

## 二、问题清单（按优先级）

### P1-1 关闭按钮直接退出，托盘与后台监控随之停止

- `src/Monitor.App/MainWindow.xaml.cs:194`：`private void Close_Click(...) => Close();`
- `src/Monitor.App/App.xaml.cs:152-164`：`window.Closed` 中释放 Mutex、取消 Web 服务、Dispose 托盘/HUD/监控服务并 `Shutdown()`。
- 影响：用户点右上角 × 会完全退出 Sentinel，HUD、远程检测、计算任务监控全部停止；托盘菜单里又有“退出 Sentinel”，两个入口语义重复。对“公用机常驻监控”产品来说，× 通常应隐藏到托盘，退出应走托盘菜单或二次确认。
- 建议：× 改为 `Hide()` + 首次提示“已最小化到托盘”；托盘“退出 Sentinel”才真正退出；同时处理 `ShutdownMode`，避免隐藏后主窗口关闭导致进程退出。

### P1-2 远程占用状态疑似误报/字段自相矛盾

实测 `GET http://127.0.0.1:8080/api/status`：

```json
"is_remote": true,
"active_tool_count": 1,
"matched_signals": ["uuremote:window", "uuremote:session"],
"running_tools": [],
"peer_device_name": null
```

同时系统只有 AweSun/GameViewer 后台进程，没有 `uuyc-mux` 会话进程：

```
AweSun ×3, awesun_guard, GameViewer, GameViewerHealthd,
GameViewerServer, GameViewerService
```

- `src/Monitor.App/Infrastructure/System/ProcessDetector.cs:58-66`：UU 的 `SessionProcesses` 只有 `uuyc-mux`，但 `WindowKeywords` 包含“远程控制窗口”等窗口标题；当前没有 `uuyc-mux` 却出现 `uuremote:session`，说明“会话”可能由本地 GameViewer 窗口标题触发。
- `running_tools=[]` 与 `active_tool_count=1` 同时出现，前端“远程工具”列会显示空值，状态页却显示“疑似远程占用”。
- 影响：没有真正远程控制时也可能显示占用，误导管理员/访客；字段不一致也会让 UI 文案自相矛盾。
- 建议：区分“后台常驻窗口”和“真实会话”；只有 `uuyc-mux`/真实连接方向/会话进程才置 `is_remote`；统一 `active_tool_count` 与 `running_tools` 的口径；为 GameViewer 本地窗口增加排除条件。

### P2-1 公网状态页暴露操作人姓名与历史会话

- `src/Monitor.App/Api/WebStatusPageEndpoints.cs:23`：`/api/remote/sessions/public` 返回最近 5 条会话的 `operator_name`、`remote_type`、起止时间、时长。
- `src/Monitor.App/Api/StatusEndpoints.cs:11`：`/api/status` 公开返回远程工具、操作人、设备名、计算进程列表、归属等。
- 该服务通过 cloudflared 公网 URL 暴露，任何拿到 URL 的人都能读取。
- 影响：成员姓名、设备名、使用时间、正在跑的项目/进程对外可见，属于隐私/信息暴露。
- 建议：公网页只显示“空闲/占用/计算中”三态；姓名脱敏（张*）或仅管理员登录后可见；进程名/项目名不进入公开 payload；公开接口加最小字段白名单和缓存头。

### P2-2 深色模式下 WebView 背后是硬编码浅色

- `src/Monitor.App/MainWindow.xaml:149`：`<Grid Grid.Row="1" Background="#F5F5F7">`。
- WebView 四周有 6px 内缩（`Margin="6,0,6,6"`，用于左右缩放命中条），深色主题下这圈会露出浅灰边；WebView 加载/切换页面时也会闪白。
- 建议：改为跟随主题的资源/绑定（如 `Background="{DynamicResource AppSurface}"`），或在主题切换时同步该 Grid 背景；至少改为深色安全的中性色并由代码设置。

### P2-3 计算监控每 2 秒全量枚举进程 + 读取窗口标题

- `src/Monitor.App/Services/ComputeMonitorService.cs:87` 使用 `PeriodicTimer(interval)`；`BuildProcessTable()` 遍历全部进程并读取 `MainWindowTitle`、父 PID。
- 影响：进程数多（200+）时每 2 秒一次的跨进程窗口标题查询会带来 CPU/句柄抖动；与远程检测、Sidebar 轮询叠加时更明显。
- 建议：采样间隔 3–5 秒；缓存进程表（仅对白名单 job 的父链按需解析）；避免对每个进程读 `MainWindowTitle`，只对编辑器候选读取。

### P2-4 `uuyc-cli` 超时实际无效，可能卡住监控循环

- `src/Monitor.App/Infrastructure/System/PeerIdentityResolver.cs:133`：先 `p.StandardOutput.ReadToEnd()`，之后才 `WaitForExit(3000)`。
- 若 CLI 挂起不退出，`ReadToEnd()` 会无限阻塞，后面的 3 秒超时永远不执行；远程检测循环会停摆。
- 建议：用 `ReadToEndAsync()` + `WaitForExitAsync` 加 `CancellationTokenSource(3000)`，超时后 `Kill(entireProcessTree: true)`；同时读取 stderr，避免管道缓冲区死锁。

### P3 代码质量/小问题

- `src/Monitor.App/App.xaml.cs:267`：`new System.Drawing.Icon(stream)` 创建的 Icon 未 Dispose；`NotifyIcon.Dispose()` 不保证释放该 GDI 句柄。建议保存字段并在退出时 Dispose。
- `src/Monitor.App/MainWindow.xaml.cs`：`WH_MOUSE_LL` 的 `MouseHookProc/HitResizeEdge/BeginNativeResize` 与 `_mouseHook` 已不再安装，但仍保留并在 `OnClosed` 里尝试 Unhook；属于死代码，建议删除，避免误以为仍有全局钩子。
- 单实例 Mutex 使用 `Local\Sentinel.App.SingleInstance`，只保证当前登录会话唯一；多用户同时登录时每个会话可各跑一份。若目标是“整机唯一”，改 `Global\` 并处理权限/UIPI；若按用户隔离则保持现状并在文档说明。
- `/api/auth` 未见失败次数限制/锁定（需进一步确认 `AuthEndpoints` 实现）；公网暴露下建议加失败延迟/锁定。
- 托盘图标、HUD、WebView2 生命周期总体正确：`MiniStatusWindow` 三个 DispatcherTimer 在 `Closed` 停止；`Sidebar` 实现 `IDisposable` 并 Dispose Timer；`ComputeMonitorService`/`RemoteMonitorService`/`TunnelService` 退出时均有 Dispose。

## 三、运行态资源

| 指标 | 起始 | 结束（105s） | 判断 |
|---|---:|---:|---|
| Working Set | 247.8 MB | 249.8 MB | 平稳波动 |
| Private | 173.8 MB | 176.7 MB | 平稳 |
| Handles | 1959 | 1944 | 未增长 |
| GDI | 55 | 55 | 稳定 |
| USER | 74→76 | 76 | 稳定 |
| Threads | 46 | 42 | 稳定 |

- 进程树：9 个进程 / 757 MB；其中 `msedgewebview2.exe` 6 个。
- 日志：`app20261030_004.log` 最近 400 行无 ERROR/Exception/WARN。
- API、单实例实测正常：第二次启动后仍只有 1 个 `Sentinel.App` 进程。

## 四、UI 自检（静态）

- 980×640 最小尺寸：侧栏 `clamp(216px,18vw,238px)`、导航项满宽兜底已加入；`@media(max-width:1080px)` 会把 KPI 改为 2 列，首屏会变高，需实机确认“计算任务”是否仍在首屏。
- 暗色模式：除 P2-2 的浅色底外，标题栏/胶囊颜色由代码按主题设置；未发现其他硬编码浅色背景。
- 交互：左右 6px 命中条会占用窗口最外侧 6px，属于缩放热区；WebView 内容从 6px 开始，正常内容不被覆盖。
- 关闭行为见 P1-1，是当前最影响“常驻监控”体验的 UI 语义问题。

## 五、建议修复顺序

1. P1-1 关闭到托盘（产品行为，需确认）。
2. P1-2 远程状态误报/字段口径（影响核心判断，优先）。
3. P2-1 公开页数据最小化（安全/隐私）。
4. P2-2 暗色背景、P2-3 采样开销、P2-4 超时。
5. P3 清理与加固。

## 六、尚未覆盖

- 30–60 分钟长跑、反复打开/关闭主窗口、切换主题、HUD 悬停/收起、远程会话真实连接、计算任务起停。
- WebView2 子进程的独立内存趋势（本次仅统计总树）。
- 全部 513 个非 UTF-8 源文件的静态扫描。
