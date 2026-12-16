# 一键运行 Sentinel 源码定向测试集。
# 用法：
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\run-tests.ps1
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\run-tests.ps1 -Scope remote
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\run-tests.ps1 -Scope overlay
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\run-tests.ps1 -Scope compute
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\run-tests.ps1 -Scope web
#   powershell -NoProfile -ExecutionPolicy Bypass -File tools\run-tests.ps1 -Scope boot
param(
    [ValidateSet('all', 'remote', 'overlay', 'compute', 'web', 'boot')]
    [string]$Scope = 'all',
    [ValidateSet('Release', 'Debug')]
    [string]$Configuration = 'Release',
    [switch]$NoRestore
)

$ErrorActionPreference = 'Continue'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)

$repoRoot = Split-Path -Parent $PSScriptRoot

$groups = [ordered]@{
    remote  = @(
        'tools/tests/RemoteIdentityFix/RemoteIdentityFix.csproj',
        'tools/tests/IdentityLifecycle/IdentityLifecycle.csproj',
        'tools/tests/IdentityLifecycle/Resolver/Resolver.csproj',
        'tools/tests/UuDetection/UuDetection.csproj',
        'tools/tests/UuDeviceCatalog/UuDeviceCatalog.csproj',
        'tools/tests/UuControlPopup/UuControlPopup.csproj',
        'tools/tests/UuReaderLifecycle/UuReaderLifecycle.csproj',
        'tools/tests/SunloginDetection/SunloginDetection.csproj'
    )
    overlay = @(
        'tools/tests/MiniWindowLifecycle/MiniWindowLifecycle.csproj'
    )
    compute = @(
        'tools/tests/ComputeLifecycle/ComputeLifecycle.csproj',
        'tools/tests/GpuSelection/GpuSelection.csproj'
    )
    web     = @(
        'tools/tests/WebBoundary/WebBoundary.csproj'
    )
    boot    = @(
        'tools/tests/BootStatusLifecycle/BootStatusLifecycle.csproj'
    )
}

$selected = if ($Scope -eq 'all') {
    $groups.Values | ForEach-Object { $_ }
} else {
    $groups[$Scope]
}

$summary = @()
$failedSuites = 0
$totalPassed = 0
$totalFailed = 0
$totalSkipped = 0

Write-Host "Sentinel 定向测试 (Scope=$Scope, Config=$Configuration, Suites=$($selected.Count))" -ForegroundColor Cyan

foreach ($relPath in $selected) {
    $fullPath = Join-Path $repoRoot $relPath
    $name = [System.IO.Path]::GetFileNameWithoutExtension($relPath)
    if (-not (Test-Path -LiteralPath $fullPath)) {
        Write-Host "[FAIL] 缺少测试项目: $relPath" -ForegroundColor Red
        $failedSuites++
        $summary += [PSCustomObject]@{ Suite = $name; Status = 'MISSING'; Passed = 0; Failed = 1; Skipped = 0; Seconds = 0 }
        continue
    }

    Write-Host ""
    Write-Host ">>> $name ($relPath)" -ForegroundColor Yellow
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $dotnetArgs = @('run', '--project', $fullPath, '-c', $Configuration)
    if ($NoRestore) { $dotnetArgs += '--no-restore' }
    if ($name -eq 'WebBoundary') { $dotnetArgs += @('--', $repoRoot) }

    $output = & dotnet @dotnetArgs 2>&1
    $exitCode = $LASTEXITCODE
    $sw.Stop()

    $resultLine = $output | Where-Object { $_ -match '^RESULT\s+' } | Select-Object -Last 1
    $passed = 0; $failed = 0; $skipped = 0
    if ($resultLine -and $resultLine -match 'passed=(\d+),\s*failed=(\d+)(?:,\s*skipped=(\d+))?') {
        $passed = [int]$Matches[1]
        $failed = [int]$Matches[2]
        if ($Matches[3]) { $skipped = [int]$Matches[3] }
    }

    if ($exitCode -ne 0 -or $failed -gt 0) {
        $failedSuites++
        $output | ForEach-Object { Write-Host $_ }
        Write-Host "[FAIL] $name (exit=$exitCode, $($sw.Elapsed.TotalSeconds.ToString('F1'))s)" -ForegroundColor Red
        $status = 'FAIL'
    } else {
        Write-Host "[PASS] $name  passed=$passed failed=$failed skipped=$skipped ($($sw.Elapsed.TotalSeconds.ToString('F1'))s)" -ForegroundColor Green
        $status = 'PASS'
    }

    $totalPassed += $passed
    $totalFailed += $failed
    $totalSkipped += $skipped
    $summary += [PSCustomObject]@{
        Suite   = $name
        Status  = $status
        Passed  = $passed
        Failed  = $failed
        Skipped = $skipped
        Seconds = [Math]::Round($sw.Elapsed.TotalSeconds, 1)
    }
}

Write-Host ""
Write-Host "==================== 测试汇总 ====================" -ForegroundColor Cyan
$summary | Format-Table -AutoSize
Write-Host ("TOTAL suites={0}, failed_suites={1}, passed={2}, failed={3}, skipped={4}" -f $selected.Count, $failedSuites, $totalPassed, $totalFailed, $totalSkipped) -ForegroundColor $(if ($failedSuites -eq 0) { 'Green' } else { 'Red' })

if ($failedSuites -gt 0) {
    exit 1
}
exit 0
