# 依次跑完 4.7.7 的四个验收脚本，输出汇总结果
# 用法：powershell -NoProfile -ExecutionPolicy Bypass -File tools\verify-all.ps1
$ErrorActionPreference = 'Continue'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)

$root = Split-Path -Parent $PSScriptRoot
$results = New-Object Collections.ArrayList

function Run-One([string]$name, [string]$script) {
    Write-Host ''
    Write-Host ('=' * 60)
    Write-Host "▶ $name  ($script)"
    Write-Host ('=' * 60)
    $path = Join-Path $root $script
    & powershell -NoProfile -ExecutionPolicy Bypass -File $path
    $code = $LASTEXITCODE
    $script:results.Add([pscustomobject]@{ name = $name; script = $script; code = $code }) | Out-Null
}

Run-One '关闭到托盘 + 托盘退出' 'tools/verify-c2t.ps1'
Run-One '公网隐私最小化' 'tools/verify-pub.ps1'
Run-One '深色模式 6px 边' 'tools/verify-theme.ps1'
Run-One '登录限流按来源分桶' 'tools/verify-auth.ps1'

Write-Host ''
Write-Host ('=' * 60)
Write-Host '汇总'
Write-Host ('=' * 60)
$failed = 0
foreach ($r in $results) {
    $tag = if ($r.code -eq 0) { 'PASS' } else { 'FAIL'; }
    if ($r.code -ne 0) { $failed++ }
    Write-Host ("  [{0}] {1}  ({2})" -f $tag, $r.name, $r.script)
}
Write-Host ''
Write-Host ("RESULT: {0}  {1}/{2} 项通过" -f $(if ($failed -eq 0) { 'PASS' } else { 'FAIL' }), ($results.Count - $failed), $results.Count)
exit $(if ($failed -eq 0) { 0 } else { 1 })
