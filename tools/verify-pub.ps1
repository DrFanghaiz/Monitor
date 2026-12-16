# 默认关闭访客详情时，检查所有匿名路由及历史表。
param([ValidateRange(1,65535)][int]$Port = 8080)
$base = "http://127.0.0.1:$Port"
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
function Q($url, $headers) {
    if ($headers) { $r = Invoke-WebRequest -UseBasicParsing $url -Headers $headers -TimeoutSec 5 }
    else { $r = Invoke-WebRequest -UseBasicParsing $url -TimeoutSec 5 }
    return $r.Content
}

# 本脚本假定服务已在跑；没跑就先拉起来，避免把"页面长度 15"误判成隐私回归
$Exe = if ($env:SENTINEL_EXE) { $env:SENTINEL_EXE } else { 'E:/Projects/Monitor/src/Monitor.App/bin/Debug/net8.0-windows/Sentinel.App.exe' }  # SENTINEL_EXE 可指向装机后的 exe
Write-Host "被测程序: $Exe" -ForegroundColor DarkGray

$ready = $false
for ($i = 0; $i -lt 40; $i++) {
    try { $r = Invoke-WebRequest -UseBasicParsing "$base/api/status" -TimeoutSec 2; if ($r.StatusCode -eq 200) { $ready = $true; break } } catch { }
    if ($Port -eq 8080 -and $i -eq 3 -and -not (Get-Process Sentinel.App -ErrorAction SilentlyContinue)) { Start-Process -FilePath $Exe | Out-Null }
    Start-Sleep -Milliseconds 500
}
if (-not $ready) { Write-Host 'FAIL 服务未就绪，无法验证'; exit 1 }

$local = Q "$base/api/status" $null
$pub   = Q "$base/api/status" @{ 'CF-Connecting-IP' = '203.0.113.9' }
$minimal = Q "$base/api/status/public" $null
$sess  = Q "$base/api/remote/sessions/public" $null
$page  = Q "$base/" $null

$publicLeakKeys = @('peer_device_name','peer_device_id','peer_ip','remote_type',
                    'running_tools','matched_signals','current_user','working_set_mb')

Write-Host "=== 1. 匿名本地直连 /api/status（应返回公开字段）==="
$bad = 0
foreach ($k in $publicLeakKeys) {
    if ($local -match [regex]::Escape($k)) { Write-Host "  [!! 泄露] $k"; $bad++ }
}
foreach ($body in @($local, $pub, $minimal)) {
    $status = $body | ConvertFrom-Json -ErrorAction Stop
    # 访客详情默认关闭。仅允许 compute.processes 是空数组，其他位置的同名字段也须拦截。
    if ($status.compute.show_details -ne $false -or $status.compute.processes -isnot [array] -or
        $status.compute.processes.Count -ne 0 -or [regex]::Matches($body, '"processes"\s*:').Count -ne 1) {
        Write-Host '  [!! 异常] 请确认已关闭访客进程详情，匿名响应应仅包含一个空进程列表'
        $bad++
    }
}
Write-Host "=== 2. 带 CF-Connecting-IP 的 /api/status（公网）==="
foreach ($k in $publicLeakKeys) {
    if ($pub -match [regex]::Escape($k)) { Write-Host "  [!! 泄露] $k"; $bad++ } else { Write-Host "  [已剔除] $k" }
}
Write-Host "  公网长度: $($pub.Length)"

Write-Host "=== 3. /api/status/public ==="
$pubObj = $minimal | ConvertFrom-Json
Write-Host "  computer_status=$($pubObj.computer_status) registration_key_required=$($pubObj.registration_key_required)"
Write-Host "  remote: is_remote=$($pubObj.remote_control.is_remote) status=$($pubObj.remote_control.status) operator_registered=$($pubObj.remote_control.operator_registered) active_tool_count=$($pubObj.remote_control.active_tool_count)"
Write-Host "  顶层 keys: $((($pubObj.PSObject.Properties | ForEach-Object Name) -join ','))"
Write-Host "  remote keys: $((($pubObj.remote_control.PSObject.Properties | ForEach-Object Name) -join ','))"
Write-Host "  compute keys: $((($pubObj.compute.PSObject.Properties | ForEach-Object Name) -join ','))"
foreach ($k in @('web_server','tunnel','today_records')) {
    if ($pubObj.PSObject.Properties.Name -contains $k) { Write-Host "  [!! 泄露] $k"; $bad++ }
}

Write-Host "=== 4. /api/remote/sessions/public ==="
$sessObj = $sess | ConvertFrom-Json
if ($sessObj.sessions -and $sessObj.sessions.Count -gt 0) {
    $s0 = $sessObj.sessions[0]
    Write-Host "  session keys: $((($s0.PSObject.Properties | ForEach-Object Name) -join ','))"
    foreach ($k in @('remote_type','peer_device_name','peer_device_id')) {
        if ($s0.PSObject.Properties.Name -contains $k) { Write-Host "  [!! 泄露] $k"; $bad++ }
    }
} else { Write-Host '  (无历史记录，跳过字段检查)' }

Write-Host "=== 5. 页面 HTML ==="
if ($page -match 'id="regKey"') { Write-Host '  [有问题] 未配置登记码却渲染了输入框'; $bad++ }
else { Write-Host '  [正确] 未配置登记码时不渲染登记码输入框' }
if ($page -match '<th\b[^>]*id="historyOperator"[^>]*>使用人</th>\s*<th\b[^>]*>开始</th>\s*<th\b[^>]*>结束</th>\s*<th\b[^>]*>时长</th>') { Write-Host '  [正确] 记录表包含使用人、开始、结束与时长' }
else { Write-Host '  [!! 异常] 记录表列头不符'; $bad++ }
if ($page -match 'peer_device_name|peer_device_id|remote_type|cprocesses\(') {
    Write-Host '  [!! 异常] 页面脚本仍读取设备/工具/进程字段'; $bad++
} else { Write-Host '  [正确] 页面脚本不读取设备/工具/进程字段' }
Write-Host "  页面长度: $($page.Length)"

Write-Host ''
if ($bad -eq 0) { Write-Host 'RESULT: PASS 匿名状态仅公开允许的姓名及摘要字段'; exit 0 } else { Write-Host "RESULT: FAIL 共 $bad 处问题"; exit 1 }
