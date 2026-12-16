# Sentinel 修复交接

日常维护从 [项目结构说明](PROJECT_STRUCTURE.md) 开始，其中记录了当前源码与可核验的构建。

## 4.7.36 交接快照（2026-11-20，历史）

- 最新基线：`5028d95` `feat(4.7.36) 设备绑定、管理员门禁、Conda 环境与静默自启`（分支 `fix/4.7.7-audit`）。工作区已干净。
- 源码版本：`4.7.36`；安装器脚本版本：`4.7.36-beta`。
- 最后验收候选：`artifacts/candidates/Sentinel-4.7.36-rc.15-20261118/Sentinel-Setup-4.7.36-rc.15-x64.exe`（100,727,233 B，SHA-256 `57afb77fe0e1951da1d6119d6ca94b54378a4b7d25679afa3a977f512bb9fe34`，未签名）。候选由冻结源码快照 `e904a5770d03e7b16ef5fd4ecb6beef6e60466d5235cfe6bc182400852437843` 构建；提交前工作区与该快照 599/599 个源文件逐字节一致。
- 已部署：`https://fanghaiz.top/status` 与 `https://fanghaiz.top/admin/devices` 均 HTTP 200（2026-11-20 核查）；服务器安装的是 4.7.36-rc.15（rc.14 与 rc.15 程序文件相同，rc.15 只修安装器自启命令）。
- 已完成：取消远控登记弹窗、设备绑定与 `/admin/devices` 管理员页、非控制台页面管理员密码门禁、逐进程 Conda 环境、移除整机 CPU 阈值、登录后静默自启、PawnIO 可选安装、NSIS 安装器。
- 验证：`dotnet build` → 0 警告 0 错误；三组回归测试 **250 项通过（54 + 69 + 127）、0 失败、0 跳过**；rc.15 安装器模拟自启 5/5。
- 完整记录：[`docs/fix-4.7.36.md`](docs/fix-4.7.36.md)。

**仍未完成**：向日葵 / ToDesk 控制端唯一身份未接入（只有 UU 能自动识别设备号）；计算任务仍是白名单进程判定，11/18 讨论的“仅 PyCharm/VSCode/MATLAB 且有执行证据”尚未实现；安装包未签名；登录后静默自启、管理员门禁、设备绑定需在服务器上做一次真实全链路验收。

以下为 4.7.7–4.7.32 的历史交接记录，保留备查。

## 4.7.7 当时的当前状态（历史）

- 产品：Sentinel（Windows 公用机占用监控），主程序 `src/Monitor.App/`。
- 已安装：`4.7.22-beta`（新包 4.7.23-beta 待装：`artifacts/installer/Sentinel-Setup-4.7.23-beta-x64.exe`，72,117,100 B）（`C:\Program Files\Sentinel\Sentinel.App.exe`，FileVersion 4.7.22）。装机后四件套 4/4 PASS；托盘菜单已改为物理像素定位（不再随 DPI 漂移），连续右键只保留一个菜单。
- 安装包：`artifacts/installer/Sentinel-Setup-4.7.27-beta-x64.exe`（72,367,330 B，SHA256 `6e6bdb5b…a0df`）
- 自检报告：`docs/audit-4.7.7.md`。
- 当前分支：`fix/4.7.7-audit`（从 `main` 创建，基线已提交）。

## 4.7.7 本轮目标与顺序（历史）

1. 关闭窗口 → 隐藏到托盘；只有托盘“退出 Sentinel”才真正退出。
2. 远程状态误报/字段口径（`/api/status` 出现 `is_remote=true`、`running_tools=[]`）。
3. 公网页面数据最小化（`/api/remote/sessions/public`、`/api/status`）。
4. 深色模式 6px 浅边、2 秒全量进程枚举、`uuyc-cli` 超时。
5. 清理与加固（托盘 Icon、死钩子代码、Mutex、`/api/auth` 限流）。

## 已完成（本轮全部收口）

全部 5 项已改完并验收，逐项改动/证据见 **[`docs/fix-4.7.7.md`](docs/fix-4.7.7.md)**。一句话版本：

| 项 | 结论 | 证据 |
|---|---|---|
| P1-1 关闭到托盘 | 关闭 → 隐藏（34 ms），托盘“退出 Sentinel” → 进程 239 ms 内 `exitCode=0` | `tools/verify-c2t.ps1` 13/13 |
| P1-2 远程误报 | 唯一恒为真的误报源是 TCP 阈值（5 LISTEN / 11 条公网 443），已删；`GameViewerPrivateWindowName` 其实是**正信号**（只在被控期间存在），改为按窗口类名 `GameViewerPrivateWindowClass` + 尺寸 ≥640×480 判定。同时修好 `running_tools=[]` 字段口径 | 真机 A/B：连接→`occupied`、断开 5 s 内→`idle`、重连→`occupied` |
| P1-2b 控制端设备 | UU 被控时登记弹窗/控制台显示控制端设备名（实测 `ATOM-LU-DESKTOP`）并映射到账号内唯一 `deviceId`；此前 UU 的 124 条会话 `peer_device_*` 全是 NULL | `UuControllerUi`（UIA 读 UU 客户端「当前有 N 台设备正在控制此电脑」）+ `/api/status` 与 `remote_sessions` id=125 |
| P2-1 公网隐私 | 公网只回白名单字段（1281 B → 414 B），历史会话只剩时间；登记码真正校验 | `tools/verify-pub.ps1` |
| P2-2 深色 6px 边 | 6px 由 `#F5F5F7`(245) 变 `#1C1C1E`(28)，切回浅色可逆 | `tools/verify-theme.ps1` 9/9 |
| P2-3 每 2 秒全量枚举 | 进程表按需构建（无任务进程时完全不枚举）+ 只对编辑器读窗口标题；曾测得关闭按钮 2045 ms → 12/55/58 ms；4.7.9 复核：冷启动首点仍约 2.0 s（4.7.8 同样），属 WebView2 冷启动，与枚举无关 | `tools/verify-c2t.ps1` 计时 |
| P2-4 `uuyc-cli` 超时 | 改 `ReadToEndAsync` + `WaitForExit(3000)` + `Kill(entireProcessTree)`，不再无限阻塞 | 代码审查（本机无法构造） |
| P1-3 计算任务归属与展示 | `compute_sessions` 加 `editor/project/remote_session_id`（schema v6）；归属粘性（远控断开不降级为本地）；控制台改任务卡片、历史页改左右双栏 | 构造 pycharm64/code 两个宿主各带 2–3 个 python 子进程，卡片与双栏渲染正确；改判给远程后任务结束仍 `attribution=remote`；`tools/ci-gate.ps1` 4/4 |
| P1-4 排版基线 | 每屏字号 ≤4 级、最小 12px、对齐优先；任务卡片改定宽徽标 + 点分隔统计行；历史双栏行对齐 | 6 进程 / 2 任务截图（浅色 + 深色、控制台 + 历史页）；`grep font-size` 两屏无 10/10.5/11/11.5px；`tools/ci-gate.ps1` 4/4 |
| P1-5 计算任务卡重做（方案 B） | 卡内字号只留 19/15/12，层级用字重/颜色/间距；卡片以「项目 + 责任人」为锚点，五行结构 + 可展开进程表；改判改卡片内浮层 | `dash-4.7.11[-dark].png`、`hist-4.7.11[-dark].png` 四张真机截图；`tools/ci-gate.ps1` 4/4 |
| P1-6 任务密度·分组·真实图标 | 任务改一行式（约 40px，一屏 8–10 个）；右上角按人/按状态/不分组三段切换 + 组可折叠；IDE 用从本机 exe/ico 提取的真实图标（缺图标回退字母方块）；会话进行中补写晚到的 IDE/项目 | `icons-owner.png`、`status-final.png`、`icons-hist.png` 三张真机截图；`track-session` 延迟标题实测写入 `editor=PyCharm, project=late-title-test`；`tools/ci-gate.ps1` 4/4 |
| P3 清理加固 | 托盘 Icon Dispose、删死钩子约 95 行、Mutex 改 `Global\`（无权限退回 `Local\`）、`/api/auth` 按真实来源分桶 | `tools/verify-auth.ps1` 4/4 |

回归一条命令跑完：

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File tools\verify-all.ps1   # 4/4 通过
```

**仍未覆盖**：30–60 分钟长跑压测；ToDesk/向日葵 正向检测未在真机会话上验证（UU 已用真机 A/B 验证）；`AppSettings.Theme` 与 WebView `localStorage['monitor.theme']` 两套主题来源尚未统一（4.7.8+ 建议）。

控制端识别补充：UU 的被控方向没有 IP 可写（连接全是中继 :443，没有 P2P 对端），也不要写中继 IP 冒充来源 IP；唯一标识来自 UU 客户端界面的设备名 + 账号内 `deviceId`。`config.json` 的 `UuLocalDeviceName` 现在只作为“界面读不到时的兜底提示”，界面上读到控制端时不再用它排除（4.7.7 的「未知设备」就是它被配成控制端名字导致的）。

**4.7.8-beta（2026-10-31）**：只改 `ProcessDetector.cs` 的 UU 判据 + 版本号；详见 `docs/fix-4.7.7.md` 的「4.7.8-beta」小节。

**4.7.9-beta（2026-10-31）**：计算任务归属（远控断开仍归属那次远控）+ 控制台任务卡片 + 历史页左右双栏；详见 `docs/fix-4.7.7.md` 的「4.7.9-beta」小节。归属为会话级粘性，新会话会重置。

## 构建 / 打包

```powershell
# 门禁：构建 + 四项验收，任一失败非零退出（推荐每次提交前跑）
powershell -NoProfile -ExecutionPolicy Bypass -File tools\ci-gate.ps1

# 只构建 / 只验收 / 允许先还原
powershell ... -File tools\ci-gate.ps1 -SkipVerify
powershell ... -File tools\ci-gate.ps1 -SkipBuild
powershell ... -File tools\ci-gate.ps1 -Restore

# 打包（默认先跑门禁，失败就不出安装包；-SkipVerify 可绕过，不建议）
powershell -NoProfile -ExecutionPolicy Bypass -File installer/build-installer.ps1
```

构建需要 `danger-full-access`（写 `obj`）；门禁每次会先 `Stop-Process -Name Sentinel.App`。
输出日志在 `tools\out\gate-<时间戳>.log`；验收需要**交互桌面**（锁屏可跑 UIA，但没有 explorer.exe 时会直接判 FAIL 并提示）。

验装机后的程序（或 publish 产物）时，用 `SENTINEL_EXE` 指过去，四个脚本都认：

```powershell
$env:SENTINEL_EXE = 'C:\Program Files\Sentinel\Sentinel.App.exe'
powershell -NoProfile -ExecutionPolicy Bypass -File tools\verify-all.ps1
```

## 自检结论（摘要）

- 105 秒采样无短时内存/句柄单调增长：WS 246.8–249.8 MB、Handles 1959→1944、GDI 55、USER 76、Threads 46→42。
- 进程树 9 个 / 757 MB（Sentinel.App 254 MB + 6 个 msedgewebview2 + cloudflared + conhost）。
- 日志无 ERROR/WARN；单实例有效。
- P1：关闭即退出；`/api/status` 远程误报。
- P2：公网隐私、`MainWindow.xaml:149` 硬编码 `#F5F5F7`、每 2 秒全量枚举进程、`PeerIdentityResolver.cs:133` 先 `ReadToEnd()` 后 `WaitForExit(3000)`。
- P3：托盘 Icon 未 Dispose、WH_MOUSE_LL 死代码、`Local\` Mutex 仅会话级、`/api/auth` 无限流。

## 注意事项

- `PrintWindow` 对 WebView2 优先用 `PW_RENDERFULLCONTENT`（`PrintWindow(h, hdc, 2)`）；实测能取到真实内容帧，仍不要用单帧判断“UI 没更新”。
- 自动化窗口测试前先 `ShowWindow(h, 9)`，确认 `GetWindowRect` 不是 `-32000`，并确认 `WindowFromPoint` 是目标窗口。
- **锁屏影响**：交互会话停在锁屏时，UIA 读树 / `InvokePattern` / `PostMessage` 可用，但 `SetCursorPos`、`mouse_event`、`keybd_event` 不会送到应用窗口。托盘菜单要用 `PostMessage(notifyIconHost, 0x800, notifyIconHost, 0x0205)` 打开（宿主窗口类名以 `WindowsForms10.Window.0.app.0.` 开头）；**紧跟在“关闭到托盘”之后的第一条 PostMessage 有时会被吞掉、菜单弹一下就收**，所以要在 8 次内重发并在每次 700 ms 内快速轮询，菜单项名取各次尝试的并集（`tools/verify-c2t.ps1` 的 `Open-TrayMenu` 就是这么做的）。
- **启动首点延迟**：冷启动后第一次点标题栏按钮会等约 2.0 s（4.7.8 / 4.7.9 都一样），是 WebView2/Blazor 首帧占住 UI 线程，不是 2 秒进程枚举；隐藏本身仍是 38–40 ms。`tools/verify-c2t.ps1` 里“UIA Invoke 耗时”含这段等待，看“Invoke 返回后 Xms”才是真实隐藏耗时。
- 跑脚本/构建前先 `Stop-Process -Name Sentinel.App`：运行中的 exe 会锁 `bin\Debug\...\Sentinel.App.exe`。
- **UIA 找 CloseBtn 要限定“主窗口直属”**：远程占用时弹出的「远程控制登记」(`OperatorPromptWindow`) 是主窗口的 Owned 窗口，在 UIA 树里挂在主窗口下，它也有 `AutomationId=CloseBtn`（点它只是“稍后再说”，窗口不会隐藏）。`tools/verify-c2t.ps1` 的 `Find-ByAutomationId` 已按 NativeWindowHandle 过滤到主窗口自己的那个按钮。
- 窗口刚启动时可能处于最小化（`GetWindowRect=-32000`）：`ShowWindow(h,9)` 后仍为 -32000 就再等 1–2 s 重取，别直接判失败。

- 主题不要改 `config.json` 的 `Theme`：它不驱动 UI，真实主题在 WebView 的 `localStorage['monitor.theme']`，只在界面上点 ◐ 切换。
