# Sentinel 项目结构与维护入口

## 当前基线

- 当前工作区源码版本为 **5.0**，以 [桌面项目](src/Monitor.App/Monitor.App.csproj) 的 `Version` 为准。后续升级在干净工作区上按需求做小步提交。
- [artifacts/installer/](artifacts/installer/) 存放当前版本的 NSIS 安装包及 SHA-256 校验文件。各版本安装状态以服务器验收为准。
- [HANDOFF.md](HANDOFF.md) 和 [docs/](docs/) 保存历史交接、审计和设计记录。

## 修改入口

| 修改范围 | 源码入口 | 优先验证 |
| --- | --- | --- |
| UU、向日葵和远控归属 | `src/Monitor.App/Infrastructure/System/`、`Services/RemoteMonitorService.cs` | `-Scope remote`（`RemoteIdentityFix`、`IdentityLifecycle` 等 6 套） |
| 浮条和 WPF 交互 | `src/Monitor.App/MiniStatusWindow.xaml`、`Ui/MiniOverlayState.cs` | `-Scope overlay`（`MiniWindowLifecycle`） |
| 计算任务归属、会话历史 | `src/Monitor.App/Services/ComputeMonitorService.cs`、`Repositories/` | `-Scope compute`（`ComputeLifecycle`、`GpuSelection`） |
| 公开状态页与 API | `src/Monitor.App/Api/`、`Components/`、`wwwroot/` | `-Scope web`（`WebBoundary`） |
| 安装升级与登录前状态 | `installer/`、`src/Monitor.BootHost/` | `-Scope boot`、`verify-install-payload.ps1`、`verify-boot-service-state.ps1` |

统一使用 [tools/run-tests.ps1](tools/run-tests.ps1) 运行全量或分组回归测试：

```powershell
# 全量 13 套 Release 回归
powershell -NoProfile -ExecutionPolicy Bypass -File tools\run-tests.ps1

# 按模块运行（all / remote / overlay / compute / web / boot）
powershell -NoProfile -ExecutionPolicy Bypass -File tools\run-tests.ps1 -Scope remote
```

桌面验收门禁见 [installer/README.md](installer/README.md)。门禁会退出本机被测程序，日常修改优先跑上表对应分组测试。

## 发布与存放

| 位置 | 用途 |
| --- | --- |
| `src/` | 桌面端和启动服务源码。项目下的 `bin/`、`obj/` 由 .NET 生成，不入库。 |
| `installer/` | 安装定义、升级脚本和随包依赖。根目录的 `cloudflared.exe` 也是构建输入。 |
| `tools/` | 一键测试脚本（`run-tests.ps1`）、13 个定向测试项目（`tests/`）、验收脚本与诊断脚本。`tools/nsis/` 为本机打包工具，`tools/out/` 为验收输出。 |
| `artifacts/installer/` | 存放当前构建生成的安装包与 SHA-256 校验文件（不入库）。 |
| `artifacts/releases/` | 按需使用安装脚本 `-OutputDirectory` 将单版本发布文件、安装包和校验文件集中输出到独立目录。 |

## 整理与瘦身记录

- 已完成 `artifacts/` 彻底瘦身：清理旧候选归档（`candidates/`）、旧发布目录（`publish/`、`releases/4.38~4.41`）、旧版安装包及 60+ 历史临时验证目录，仅保留 `4.48` 与 `4.47` 交付文件（6 个文件、约 **194.8 MB**），并复核两份安装包 SHA-256 一致。
- 清理根目录残留 `debug.log` 及旧 `.NET` 生成目录后，本轮释放约 **19.6 GiB** 真实磁盘空间（叠加前期清理累计节省超 **27 GiB**），工作区主体仅保留源码、测试、安装脚本与必要构建依赖（约 **120 MB**）。
