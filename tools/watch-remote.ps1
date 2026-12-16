# 采样 /api/status，监控远程状态误报与字段口径（默认 120 秒，每 5 秒一次）
param([int]$Seconds = 120, [int]$IntervalSec = 5, [string]$Token = $env:SENTINEL_API_TOKEN)
if ([string]::IsNullOrWhiteSpace($Token)) {
    throw '完整诊断需要登录令牌。先调用 /api/auth，再通过 -Token 或 SENTINEL_API_TOKEN 传入令牌。'
}
$headers = @{ Authorization = 'Bearer ' + $Token }
$ErrorActionPreference = 'Continue'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }

$bad = 0
$n = 0
$end = (Get-Date).AddSeconds($Seconds)
while ((Get-Date) -lt $end) {
    $n++
    try {
        $raw = (Invoke-WebRequest -UseBasicParsing 'http://127.0.0.1:8080/api/status' -Headers $headers -TimeoutSec 10).Content
        $s = $raw | ConvertFrom-Json
        $rc = $s.remote_control
        if ($rc.PSObject.Properties.Name -notcontains 'matched_signals') {
            throw '未取得完整诊断，请检查令牌是否有效或已过期。'
        }
        $tools = @($rc.running_tools)
        $count = [int]$rc.active_tool_count
        $sig = ($rc.matched_signals -join ',')
        $flags = @()
        if ($rc.is_remote -and $tools.Count -eq 0) { $flags += '误报: is_remote=true 但 running_tools 为空' }
        if ($rc.is_remote -and $count -ne $tools.Count) { $flags += "口径: active_tool_count=$count 但 running_tools=$($tools.Count)" }
        if ($rc.is_remote) { $flags += '注意: 当前判定为远程占用（若无人控制即为误报）' }
        if ($flags.Count -gt 0) { $bad++ }
        $tag = if ($flags.Count -gt 0) { '[!]' } else { '[ok]' }
        "{0} {1} #{2} computer={3} remote={4} status={5} count={6} tools=[{7}] signals=[{8}] {9}" -f `
            $tag, (Get-Date -Format 'HH:mm:ss'), $n, $s.computer_status, $rc.is_remote, $rc.status, $count, ($tools -join '/'), $sig, ($flags -join ' | ')
    }
    catch {
        "{0} #{1} 请求失败: {2}" -f (Get-Date -Format 'HH:mm:ss'), $n, $_.Exception.Message
        $bad++
    }
    Start-Sleep -Seconds $IntervalSec
}
"`n采样结束: 共 $n 次，异常 $bad 次"
if ($bad -gt 0) { exit 1 } else { exit 0 }
