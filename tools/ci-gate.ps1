# 4.7.7 验收门禁：先构建，再跑验收脚本，任一失败即非零退出。
# 用法：
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\ci-gate.ps1
#   powershell ... -File tools\ci-gate.ps1 -SkipBuild          # 只跑验收（复用现有二进制）
#   powershell ... -File tools\ci-gate.ps1 -SkipVerify         # 只做构建检查
#   powershell ... -File tools\ci-gate.ps1 -Restore            # 允许先做 NuGet 还原
#   powershell ... -File tools\ci-gate.ps1 -VerifyScript tools/verify-c2t.ps1   # 只跑单项
param(
    [switch]$SkipBuild,
    [switch]$SkipVerify,
    [switch]$Restore,
    [string]$BuildConfig = 'Debug',
    [string]$VerifyScript = 'tools/verify-all.ps1',
    [string]$LogDir
)

$ErrorActionPreference = 'Continue'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)

$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src\Monitor.App\Monitor.App.csproj'
if (-not $LogDir) { $LogDir = Join-Path $root 'tools\out' }
New-Item -ItemType Directory -Path $LogDir -Force | Out-Null
$logPath = Join-Path $LogDir ('gate-' + (Get-Date -Format 'yyyyMMdd_HHmmss') + '.log')

function Say([string]$line, [string]$color = 'Gray') {
    Write-Host $line -ForegroundColor $color
    Add-Content -LiteralPath $logPath -Value $line -Encoding UTF8
}

Say ''
Say '============================================================' 'Cyan'
Say ' Sentinel CI 门禁' 'Cyan'
Say '============================================================' 'Cyan'
Say ("日志: {0}" -f $logPath)

if (-not (Test-Path $project)) {
    Say ("[FAIL] 找不到工程文件: {0}" -f $project) 'Red'
    Say 'GATE: FAIL' 'Red'
    exit 1
}

$failed = $false

# ---- 1. 构建 ----
if (-not $SkipBuild) {
    Say ''
    Say ("[1/2] 构建 {0}（先停掉运行中的实例，否则 exe 被锁）" -f $BuildConfig) 'Yellow'
    Get-Process Sentinel.App -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 500

    $dotnetArgs = @('build', $project, '-c', $BuildConfig)
    if (-not $Restore) { $dotnetArgs += '--no-restore' }
    & dotnet @dotnetArgs 2>&1 | ForEach-Object {
        Write-Host $_
        Add-Content -LiteralPath $logPath -Value $_ -Encoding UTF8
    }
    $buildExit = $LASTEXITCODE
    if ($buildExit -ne 0) {
        Say ("[FAIL] 构建失败 (dotnet exit {0})" -f $buildExit) 'Red'
        if (-not $Restore) { Say '       如果只是缺包，加 -Restore 再试一次。' 'DarkGray' }
        $failed = $true
    } else {
        Say '[PASS] 构建 0 错误' 'Green'
    }
} else {
    Say ''
    Say '[1/2] 跳过构建（-SkipBuild）' 'DarkGray'
}

# ---- 2. 验收 ----
if (-not $failed -and -not $SkipVerify) {
    $verifyPath = Join-Path $root $VerifyScript
    if (-not (Test-Path $verifyPath)) {
        Say ("[FAIL] 找不到验收脚本: {0}" -f $verifyPath) 'Red'
        $failed = $true
    } elseif (-not (Get-Process explorer -ErrorAction SilentlyContinue)) {
        Say '[WARN] 当前会话没有 explorer.exe（无交互桌面）：UIA/截图类验收会失败。' 'Yellow'
        Say '       如果用 -SkipVerify 跳过，请说明本次没有做 UI 验收。' 'DarkGray'
        Say ("[FAIL] 验收未执行: {0}" -f $VerifyScript) 'Red'
        $failed = $true
    } else {
        Say ''
        Say ("[2/2] 验收: {0}" -f $VerifyScript) 'Yellow'
        & powershell -NoProfile -ExecutionPolicy Bypass -File $verifyPath 2>&1 | ForEach-Object {
            Write-Host $_
            Add-Content -LiteralPath $logPath -Value $_ -Encoding UTF8
        }
        $verifyExit = $LASTEXITCODE
        if ($verifyExit -ne 0) {
            Say ("[FAIL] 验收失败 (exit {0})" -f $verifyExit) 'Red'
            $failed = $true
        } else {
            Say '[PASS] 验收通过' 'Green'
        }
    }
} else {
    Say ''
    Say '[2/2] 跳过验收（-SkipVerify 或构建已失败）' 'DarkGray'
}

Say ''
Say '============================================================' 'Cyan'
if ($failed) {
    Say 'GATE: FAIL —— 不要打包/发布' 'Red'
    exit 1
}
Say 'GATE: PASS' 'Green'
exit 0
