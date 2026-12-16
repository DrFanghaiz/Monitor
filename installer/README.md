# Sentinel 安装包构建

正式版本按一个目录交付。将下面路径中的版本替换为本次版本。

```powershell
.\installer\build-installer.ps1 -OutputDirectory 'artifacts/releases/Sentinel-4.49'
```

脚本会完成三件事：

1. 发布 `win-x64` 自包含版本。
2. 把 `cloudflared.exe` 放入发布目录。
3. 调用 NSIS（makensis）生成安装包与 SHA-256 文件。指定输出目录时，目录下的 `publish/` 是发布内容，`installer/` 是安装包和校验文件。

`-OutputDirectory` 取仓库内一个尚不存在的目录。省略该参数时，脚本沿用历史路径 `artifacts/publish/Monitor` 与 `artifacts/installer`。默认运行本机验收门禁，会退出被测程序。仅做隔离构建验证时可以使用 `-SkipVerify`，交付时记录实际验证范围。

前提：

- 已安装 `.NET 8 SDK`
- NSIS 3：优先用仓库自带便携版 `tools\nsis\ext\nsis-3.11\makensis.exe`（把 `tools\nsis\nsis.zip` 解压到 `tools\nsis\ext` 即可），或已安装的 NSIS
- 仓库根目录存在 `cloudflared.exe`
- 存在原样保存的 `installer/vendor/PawnIO_setup-2.2.0.exe`；构建脚本校验官方 SHA-256，来源见同目录 README

## 安装流程（4.7.23 起）

| 向导页 | 问的是什么 | 默认值 |
| --- | --- | --- |
| 选择安装位置 | 装到哪 | `C:\Program Files\Sentinel` |
| 本机数据 | 保留已有数据，或确认后清空并重新设置 | 保留 |
| 启动与桌面选项 | 登录后启动 / 无人登录时恢复公网状态页 / 桌面快捷方式 / PawnIO 驱动 | 首次默认勾选登录后启动和桌面快捷方式 |
| 安装中 | 请求运行中的 Sentinel 退出、生成升级前备份、安装程序文件 | — |
| 完成 | 是否立即启动 | 勾选 |

要点：

- 未发现现有 PawnIO 时可选装官方 2.2.0 驱动，默认不勾选；检测到安装登记或驱动服务时标记跳过，不覆盖已有驱动。
- 驱动安装失败会明确提示且返回失败；如安装器要求重启，手动重启后再检查传感器。静默安装默认不装 PawnIO。卸载 Sentinel 不会卸载共享的 PawnIO。
- 检测到安装登记不代表驱动一定运行正常，安装成功也不保证所有硬件传感器均有读数。

- **覆盖升级**：安装器会请求当前 Windows 会话中、位于所选安装目录的 Sentinel 正常退出。若程序拒绝退出、无响应或运行在另一 Windows 会话，请在原会话从托盘退出后重试。程序退出后备份配置和数据库，再切换程序目录与开机服务。切换失败会尝试还原旧目录和服务配置，并报告还原失败的步骤。保留的旧目录位于安装目录旁的 `.sentinel-previous` 目录。
- **回退版本**：如果启用了开机状态服务，必须先用当前版的卸载程序卸载并选择保留本机数据，使开机服务和它的凭据一并清理。再用上一个版本的安装包选择「保留已有数据」重新安装，在备份管理里恢复对应的「升级前备份」。旧版本的界面可能将它显示为手动备份，文件名以 `manual_backup_upgrade_` 开头。
- **清空数据从“附加任务”里挪出来了**：旧版把它和“开机自启”并列，容易误勾；现在是独立一页的二选一，勾“清空”还会二次确认，并明确写出会删哪些东西。
- **桌面图标改为可选**（原来是强制创建）。
- **登录后静默自启**：安装所用的 Windows 账户登录后，由任务计划程序启动 Sentinel。监控服务在后台运行，托盘图标可打开控制台。升级沿用自启选择，取消勾选或卸载会移除任务。任务以管理员权限运行，因此需要使用受系统保护的默认安装目录。
- **无人登录时恢复公网状态页**：使用默认安装目录时可勾选同名选项。升级后保留数据并用原 Windows 账户启动一次 Sentinel，在「设置 → 公网发布」确认开机发布配置已保存。功能沿用已启用的 Cloudflare 固定域名。开机服务先提供只读状态页，登录后由原桌面监测接管。
- 安装前检查 `WebView2 Runtime`，缺失时给出可操作的提示而不是静默失败。
- 向导语言用 NSIS 官方 SimpChinese 语言包，按钮与页面文案与常见国产安装包一致（下一步(N) / 取消(C) / 浏览(B)...）。

## 卸载流程（4.7.23 起）

1. 先结束 Sentinel 自身进程树，不会按进程名全局结束其他 `cloudflared.exe`。
2. 询问是否同时删除本机数据，**默认“否”**：
   - 是：删除 `C:\ProgramData\Monitor`（历史记录、配置、备份、成员设备绑定）。
   - 否：只删程序，数据保留；卸载结束后会弹一个提示，告诉用户数据在哪、怎么彻底删。
3. 静默卸载（`/VERYSILENT`）默认保留数据，方便部署脚本。

## 手工验证

安装包需要管理员权限，普通会话无法直接跑完整流程。可用的无管理员验证办法：

1. 复制 `Monitor.nsi`，把 `RequestExecutionLevel` 改成 `user`、`InstallDir` 指向 `$TEMP\SentinelUITest`，再用 `/DOUT_DIR` `/DOUT_FILE` 输出到 `tools\out`；
2. 编译后只走到向导页截图（不点“安装”），确认文案与顺序。

已用这种方式核对过（截图已入库）：

- `docs/installer-ux/install-dir.png`（安装位置页）
- `docs/installer-ux/install-data.png`（数据选项页）

### 无人登录验收

1. 确认固定域名能正常访问。安装时勾选「无人登录时恢复公网状态页」，保留本机数据。
2. 安装后启动一次 Sentinel，确认「设置 → 公网发布」显示开机发布配置已保存。
3. 在无运行任务时重启 Windows。登录前用另一台设备访问原 `/status`，应显示「设备在线 · 状态待确认」。
4. 登录原 Windows 账户并启动 Sentinel。同一地址应恢复显示远控和计算检测，网页管理员入口也应恢复。

设置页与安装器的版本都以 `Monitor.App.csproj` 中的 `Version` 为准。「检查更新」只查询 GitHub 的公开正式版。安装包签名可用 `Get-AuthenticodeSignature` 检查，文件校验值可用 `Get-FileHash -Algorithm SHA256` 核对。

## 压缩方式（4.7.32 起）

`SetCompressor /SOLID zlib`。原因：`/SOLID lzma` 打出的 72 MB 包在本机与服务器上都会报
「Installer integrity check has failed」（NSIS 自带 CRC 校验失败），加上 `/NCRC` 才能安装；
换成 zlib 后同样的内容用 `/S` 静默安装返回 0，CRC 校验通过。代价是体积从 72 MB 涨到约 93 MiB。
若以后要压回去，应先验证非 solid 的 `SetCompressor lzma` 是否也能通过 CRC 校验，再换。
