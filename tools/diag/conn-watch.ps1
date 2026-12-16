$dir = 'C:\ProgramData\Monitor\diag'
$out = Join-Path $dir 'conn-watch.tsv'
New-Item -ItemType Directory -Path $dir -Force | Out-Null
if (-not (Test-Path $out)) { "time`tsession`tproc`tpid`testab_remote`tendpoints" | Set-Content $out -Encoding UTF8 }
$names = @('AweSun','SunloginClient','GameViewer','GameViewerServer','ToDesk','uuyc-mux')
$sid = (Get-Process -Id $PID).SessionId
$deadline = (Get-Date).AddMinutes(180)
while ((Get-Date) -lt $deadline) {
  $stamp = (Get-Date).ToString('yyyy-MM-dd HH:mm:ss')
  $found = $false
  foreach ($proc in (Get-Process -ErrorAction SilentlyContinue)) {
    if ($names -notcontains $proc.Name) { continue }
    $found = $true
    $est = @()
    try {
      $est = Get-NetTCPConnection -OwningProcess $proc.Id -ErrorAction SilentlyContinue |
             Where-Object { $_.State -eq 'Established' -and $_.RemoteAddress -ne '127.0.0.1' -and $_.RemoteAddress -ne '::1' }
    } catch { }
    $eps = ($est | ForEach-Object { "$($_.RemoteAddress):$($_.RemotePort)" } | Sort-Object) -join '|'
    Add-Content $out -Value "$stamp`t$sid`t$($proc.Name)`t$($proc.Id)`t$(@($est).Count)`t$eps" -Encoding UTF8
  }
  if (-not $found) { Add-Content $out -Value "$stamp`t$sid`t(none)`t0`t0`t" -Encoding UTF8 }
  Start-Sleep -Seconds 30
}
