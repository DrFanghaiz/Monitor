# Sentinel 4.7.36 交付记录（fix/4.7.7-audit）

- 基线提交：`5028d95`（2026-11-20，父提交 `c0d7933` 4.7.35）
- 源码版本：`4.7.36`（`Version` / `FileVersion` 4.7.36，`AssemblyVersion` 4.7.36.0）
- 安装器脚本版本：`4.7.36-beta`（`installer/build-installer.ps1`、`installer/Monitor.nsi` 兜底值）
- 最后验收候选：`artifacts/candidates/Sentinel-4.7.36-rc.15-20261118/Sentinel-Setup-4.7.36-rc.15-x64.exe`
  - 大小：100,727,233 B
  - SHA-256：`57afb77fe0e1951da1d6119d6ca94b54378a4b7d25679afa3a977f512bb9fe34`
  - NSIS CRC：`8FA981B6`；签名：`NotSigned`
  - 候选源码快照：`e904a5770d03e7b16ef5fd4ecb6beef6e60466d5235cfe6bc182400852437843`（599 个输入文件）
  - 候选源码归档 SHA-256：`b01516ed1c6bcb7992dd3f97d74f0903e747900bcf8ddb4a0f63392ec636465f`

本文件记录 4.7.36 的范围、验证证据和遗留项。4.7.33–4.7.35 的提交见 `git log`；4.7.7–4.7.32 的历史记录见 [`fix-4.7.7.md`](fix-4.7.7.md)。

---

## 1. 本版范围

### 1.1 远控身份与占用

- 取消远控连接时弹出“选择使用人”窗口；普通使用人不能在控制台或公网页面自行选名。
- 后台识别控制端设备：UU 使用控制端设备号（`deviceId`）+ 设备名；设备与成员的绑定由管理员维护。
- 新增独立管理员绑定页 `/admin/devices`：输入管理员密码后可查看最近确认的控制端设备、选择成员并保存绑定；会话断开后也可绑定。
- 未识别到设备、未绑定或多控制端无法唯一确认时，页面只显示“正在被控”，不显示姓名。
- 向日葵 / ToDesk 目前只能给出被控状态，控制端唯一身份尚未接入（见“遗留项”）。

### 1.2 管理员门禁

- 桌面端除控制台外，`历史记录`、`成员与设备`、`统计`、`设置` 均要求管理员密码。
- 公网访客自行登记姓名的入口关闭；登记码不再能写入操作人或绑定设备。
- `/api/auth` 与管理员接口按真实来源分桶限流；回环隧道场景校验 `CF-Connecting-IP` 合法性。

### 1.3 计算监控

- 每个计算进程显示其使用的 Conda 环境（读取解释器路径并用 `conda-meta/history` 确认；读不到时留空）。
- 移除“整机 CPU 达到阈值即判定正在计算”的规则；CPU 使用率仅展示。
- 新增 `ComputeProcessTracker`：记录进程生命周期与每进程归属候选，支持管理员手动确认/清除归属。
- 计算任务仍按白名单进程判定（`ComputeJobProcesses` 含 python / matlab 等）；11/18 讨论的“仅 PyCharm / VS Code / MATLAB 且有执行证据”尚未实现。

### 1.4 安装器与静默自启

- 安装器改为 NSIS（`installer/Monitor.nsi`），支持：安装位置、保留/清空数据、登录后静默自启、桌面快捷方式、可选 PawnIO 2.2.0 驱动。
- 新增 `installer/ManageStartupTask.ps1`：由任务计划程序创建/删除当前登录用户的 `Sentinel` 登录任务，任务以管理员权限运行。
- 升级安装会结束 Sentinel 自身进程树，不误杀其他 `cloudflared.exe`；卸载默认保留 `C:\ProgramData\Monitor` 数据。
- rc.15 修复：rc.14 的静默自启命令在安装器传参时被引号截断，导致创建登录任务语法错误；rc.15 使用完整 `-File` 命令重新打包。

### 1.5 公网状态页

- 公网 `/api/status` 仅返回白名单字段；`/api/remote/sessions/public` 仅保留时间信息。
- 状态页按同门使用视角重排；底部提供“管理员绑定”入口。
- Cloudflare / ngrok 隧道启动、健康检查、错误提示和 token 处理修复（详见 4.7.36 期间提交）。

### 1.6 构建与版本

- `src/Monitor.App/Monitor.App.csproj`：`4.7.36` / `4.7.36` / `4.7.36.0`。
- `installer/build-installer.ps1`：`$appVersion = '4.7.36-beta'`。
- `installer/Monitor.nsi`：兜底 `APP_VERSION "4.7.36-beta"`。
- `installer/vendor/PawnIO_setup-2.2.0.exe` 已纳入仓库，构建前校验 SHA-256 `1F519A22E47187F70A1379A48CA604981C4FCF694F4E65B734AAA74A9FBA3032`。

---

## 2. 验证记录

### 2.1 构建

```powershell
dotnet build src/Monitor.App/Monitor.App.csproj -c Debug --no-restore
```

结果：**0 警告，0 错误**。

### 2.2 回归测试

三组独立测试项目全部通过：

| 测试项目 | 通过 | 失败 | 跳过 |
|---|---:|---:|---:|
| `tools/tests/ComputeLifecycle` | 54 | 0 | 0 |
| `tools/tests/IdentityLifecycle` | 69 | 0 | 0 |
| `tools/tests/WebBoundary` | 127 | 0 | 0 |
| **合计** | **250** | **0** | **0** |

覆盖：计算会话生命周期、归属粘性/手动改判、设备确认与绑定、多控制端、公网字段白名单、管理员登录/限流、隧道状态机、安装器数据保留与卸载条件。

### 2.3 rc.15 安装包

`artifacts/candidates/Sentinel-4.7.36-rc.15-20261118/manifest.json` 记录：

- `release_publish`：passed
- `installer_build`：passed
- `source_payload_sha256`：passed
- `installer_crc`：passed
- `installer_and_uninstaller_commands`：passed（从最终安装包解码核对）
- `windows_powershell_5_1_startup_tests`：5 passed / 0 failed（任务计划程序使用 mock）
- `live_server_install`：not run（当时未在服务器实装；后续由用户完成安装）

### 2.4 线上核查（2026-11-20）

- `https://fanghaiz.top/status` → HTTP 200；页面底部存在“管理员绑定”入口。
- `https://fanghaiz.top/admin/devices` → HTTP 200，显示管理员密码登录页。
- 状态页最近远程记录到 2026-11-19 09:35:47。
- 结论：服务器运行的 4.7.36 程序内容已生效（rc.14 与 rc.15 程序文件相同，rc.15 仅修安装器自启命令）。

### 2.5 一致性核查

- 当前工作区与 rc.15 `snapshot-inputs.json` 的 599 个源文件逐一计算 SHA-256：**599/599 全部一致，0 缺失，0 不匹配**。
- 4.7.36 基线提交：76 个文件，5,879 行新增，1,430 行删除。

---

## 3. 遗留项

1. **向日葵 / ToDesk 控制端身份未接入**：目前只有 UU 能稳定拿到控制端设备号；向日葵、ToDesk 识别到占用时只显示“正在被控”，无法按设备绑定成员。需要账号级记录/API 或人工补录路径。
2. **计算任务判定仍是白名单进程**：`ComputeMonitorService` 当前 `busy = jobs.Count > 0`，只要命中 `ComputeJobProcesses` 就判为计算；尚未实现“仅 PyCharm/VSCode/MATLAB 启动且有执行证据”的规则。
3. **安装包未签名**：Windows 会提示未知发布者；当前仅自用/少量自管电脑，可先用 SHA-256 核对候选包。
4. **服务器全链路实测**：登录后静默自启（真实重启）、管理员门禁、远控设备绑定仍需在服务器上按真实路径验收；`manifest.json` 的 `live_server_install` 仍为 `not run`。
5. **文档历史**：`HANDOFF.md` 的 4.7.7 段落保留为历史；本文件是 4.7.36 的权威记录。

---

## 4. 复现与打包

```powershell
# 常规构建（会先跑 tools/ci-gate.ps1；需要管理员权限）
powershell -NoProfile -ExecutionPolicy Bypass -File installer\build-installer.ps1

# 只编译
dotnet build src/Monitor.App/Monitor.App.csproj -c Debug --no-restore

# 复现 rc.15 候选（在候选目录内执行；先校验 source/payload 哈希）
powershell -NoProfile -ExecutionPolicy Bypass -File artifacts\candidates\Sentinel-4.7.36-rc.15-20261118\build-installer-local.ps1
```

验收脚本仍按 `HANDOFF.md` 中的 `tools/verify-all.ps1` / `tools/ci-gate.ps1` 使用；跑之前先 `Stop-Process -Name Sentinel.App`。
