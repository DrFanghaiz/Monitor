# 本机直连发送的来源头不受信任。真实隧道来源的识别由 WebBoundary 验证。
param([string]$Exe = $env:SENTINEL_EXE, [ValidateRange(1,65535)][int]$Port = 8080)
if (-not $Exe) { $Exe = 'E:\Projects\Monitor\src\Monitor.App\bin\Debug\net8.0-windows\Sentinel.App.exe' }
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)

$Base = "http://127.0.0.1:$Port"
$fail = 0
$rows = New-Object Collections.ArrayList
function Check($name, $ok, $detail) {
    $script:rows.Add([pscustomobject]@{ ok = [bool]$ok; name = $name; detail = $detail }) | Out-Null
    if (-not $ok) { $script:fail++ }
}

function TryLogin([string]$ip, [string]$password) {
    $h = @{}
    if ($ip) { $h['CF-Connecting-IP'] = $ip }
    try {
        $r = Invoke-WebRequest -UseBasicParsing -Method Post -Uri "$Base/api/auth" `
            -ContentType 'application/json' -Headers $h -Body (@{ password = $password } | ConvertTo-Json) -TimeoutSec 5
        return [int]$r.StatusCode
    } catch {
        if ($_.Exception.Response) { return [int]$_.Exception.Response.StatusCode }
        return -1
    }
}

# ---------- 启动干净实例（失败计数在内存里，重启即清零） ----------
# 自定义端口指向已启动的隔离测试实例，不管理其生命周期。
if ($Port -eq 8080) {
    Get-Process Sentinel.App -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 700
    Start-Process -FilePath $Exe | Out-Null
}
$up = $false
for ($i = 0; $i -lt 60; $i++) {
    Start-Sleep -Milliseconds 500
    try { $r = Invoke-WebRequest -UseBasicParsing "$Base/api/status" -TimeoutSec 2; if ($r.StatusCode -eq 200) { $up = $true; break } } catch {}
}
Check '服务已就绪' $up $Base

$ipA = '198.51.100.7'   # 本机发送的第一个来源头
$ipB = '198.51.100.8'   # 同一本机改用另一个来源头

# ---------- 同一来源连续失败 ----------
$codes = @()
for ($i = 1; $i -le 6; $i++) { $codes += (TryLogin $ipA "wrong-$i") }
Check '前五次返回 401，第六次返回 429' (($codes -join ',') -eq '401,401,401,401,401,429') ($codes -join ',')
$codeB = TryLogin $ipB 'wrong-b1'
Check '更换未受信任的来源头仍限流' ($codeB -eq 429) ("状态码=$codeB")
$codeLocal = TryLogin '' 'wrong-local-1'
Check '移除来源头仍限流' ($codeLocal -eq 429) ("状态码=$codeLocal")

if ($Port -eq 8080) {
    Get-Process Sentinel.App -ErrorAction SilentlyContinue | Stop-Process -Force
}

Write-Host ''
Write-Host '=== 结果 ==='
foreach ($r in $rows) {
    $tag = if ($r.ok) { 'PASS' } else { 'FAIL' }
    Write-Host ("[{0}] {1}  {2}" -f $tag, $r.name, $r.detail)
}
$pass = $rows.Count - $fail
Write-Host ("`nRESULT: {0} {1}/{2}" -f $(if ($fail -eq 0) { 'PASS' } else { 'FAIL' }), $pass, $rows.Count)
exit $(if ($fail -eq 0) { 0 } else { 1 })
