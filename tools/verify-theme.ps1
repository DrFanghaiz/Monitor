# 4.7.7 P2-2 深色模式 6px 浅边验证（真实用户路径：点标题栏 ◐ 切换主题）
# 说明：UI 主题的真实来源是 WebView 里 localStorage['monitor.theme']，所以不能靠改 config.json，
#       必须像用户那样点 ThemeBtn。点完后由页面 postMessage 驱动宿主 ApplyTitleBarTheme。
param([string]$Exe = $env:SENTINEL_EXE)  # 可用 -Exe 或 SENTINEL_EXE 指向装机后的 exe
if (-not $Exe) { $Exe = 'E:\Projects\Monitor\src\Monitor.App\bin\Debug\net8.0-windows\Sentinel.App.exe' }
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes

Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
using System.Text;
public class Cap2 {
    [StructLayout(LayoutKind.Sequential)] public struct RC { public int L, T, R, B; }
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RC r);
    [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
    [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr h, StringBuilder sb, int n);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetClassName(IntPtr h, StringBuilder sb, int n);
    public delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr l);
    public static string Txt(IntPtr h) { var sb = new StringBuilder(512); GetWindowText(h, sb, 512); return sb.ToString(); }
    public static string Cls(IntPtr h) { var sb = new StringBuilder(512); GetClassName(h, sb, 512); return sb.ToString(); }
}
'@

[Cap2]::SetProcessDPIAware() | Out-Null

$fail = 0
$rows = New-Object Collections.ArrayList
function Check($name, $ok, $detail) {
    $script:rows.Add([pscustomobject]@{ ok = [bool]$ok; name = $name; detail = $detail }) | Out-Null
    if (-not $ok) { $script:fail++ }
}

# ---------- 启动 ----------
Get-Process Sentinel.App -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 800
Start-Process -FilePath $Exe | Out-Null
for ($i = 0; $i -lt 60; $i++) {
    Start-Sleep -Milliseconds 500
    try { $r = Invoke-WebRequest -UseBasicParsing 'http://127.0.0.1:8080/api/status' -TimeoutSec 2; if ($r.StatusCode -eq 200) { break } } catch {}
}
Start-Sleep -Seconds 3

# ---------- 找主窗口 ----------
$script:mainHwnd = [IntPtr]::Zero
$cb = [Cap2+EnumProc]{
    param($h, $l)
    if ([Cap2]::IsWindowVisible($h)) {
        if ([Cap2]::Txt($h) -eq 'Sentinel' -and [Cap2]::Cls($h).StartsWith('HwndWrapper[Sentinel.App')) { $script:mainHwnd = $h }
    }
    return $true
}
[Cap2]::EnumWindows($cb, [IntPtr]::Zero) | Out-Null
$h = $script:mainHwnd
if ($h -eq [IntPtr]::Zero) { Write-Host 'FAIL 找不到主窗口'; exit 1 }
Check '主窗口已就绪' $true ("hwnd=0x{0:X}" -f $h.ToInt64())

$rc = New-Object 'Cap2+RC'
[Cap2]::GetWindowRect($h, [ref]$rc) | Out-Null
$w = $rc.R - $rc.L; $ht = $rc.B - $rc.T

function Capture($tag) {
    # 4.7.33：窗口最小化或被遮挡时 PrintWindow(WebView2) 会返回纯黑，后续亮度断言全部读到 0。
    # 抓图前先把窗口恢复到前台并等一帧，让合成器真正渲染。
    [Cap2]::ShowWindow($h, 9) | Out-Null
    [Cap2]::SetForegroundWindow($h) | Out-Null
    Start-Sleep -Milliseconds 700
    $bmp = New-Object Drawing.Bitmap $w, $ht
    $g = [Drawing.Graphics]::FromImage($bmp)
    $hdc = $g.GetHdc()
    $ok = [Cap2]::PrintWindow($h, $hdc, 2)
    $g.ReleaseHdc($hdc); $g.Dispose()
    $outDir = 'E:\Projects\Monitor\tools\out'
    New-Item -ItemType Directory -Force -Path $outDir | Out-Null
    $png = Join-Path $outDir ("theme-" + $tag + ".png")
    $bmp.Save($png, [Drawing.Imaging.ImageFormat]::Png)
    return @{ bmp = $bmp; png = $png; ok = $ok }
}
function Px($bmp, $x, $y) { $c = $bmp.GetPixel($x, $y); return ('#{0:X2}{1:X2}{2:X2}' -f $c.R, $c.G, $c.B) }
function Lum($bmp, $x, $y) { $c = $bmp.GetPixel($x, $y); return [int](0.2126 * $c.R + 0.7152 * $c.G + 0.0722 * $c.B) }

$titleH = 57
$midY = [int](($titleH + $ht) / 2)
$points = [ordered]@{
    '标题栏'      = @(200, 20)
    '左 6px 边'   = @(3, $midY)
    '右 6px 边'   = @(($w - 4), $midY)
    '底 6px 边'   = @([int]($w / 2), ($ht - 4))
    '内容区'      = @([int]($w / 2), $midY)
}

# ---------- 切换前（浅色基线） ----------
$before = Capture 'light-before'
Write-Host ("=== 切换前 窗口 {0}x{1} ===" -f $w, $ht)
foreach ($k in $points.Keys) {
    $p = $points[$k]
    Write-Host ("  {0,-10} {1}  亮度={2}" -f $k, (Px $before.bmp $p[0] $p[1]), (Lum $before.bmp $p[0] $p[1]))
}
$beforeLum = Lum $before.bmp 3 $midY
# 主题记在 WebView 的 localStorage 里，上次运行可能是深色：起点不是浅色就先切回浅色，再做验收
if ($beforeLum -le 200) {
    Write-Host '  起点是深色，先点一次主题按钮切回浅色'
    $nRoot = [System.Windows.Automation.AutomationElement]::FromHandle($h)
    $nCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'ThemeBtn')
    for ($k = 0; $k -lt 3 -and $beforeLum -le 200; $k++) {
        $nBtn = $nRoot.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $nCond)
        if ($null -eq $nBtn) { break }
        try { $nBtn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() } catch { }
        for ($i = 0; $i -lt 15; $i++) {
            Start-Sleep -Milliseconds 400
            $t = Capture 'normalize-light'
            $nLum = Lum $t.bmp 3 $midY
            $t.bmp.Dispose()
            if ($nLum -gt 200) { break }
        }
        try { $before.bmp.Dispose() } catch { }
        $before = Capture 'light-before'
        $beforeLum = Lum $before.bmp 3 $midY
    }
    Check '回到浅色基线（主题会记住上次选择）' ($beforeLum -gt 200) ("亮度=$beforeLum")
} else {
    Check '浅色基线（左侧 6px 为浅色）' $true ("亮度=$beforeLum")
}

# ---------- 通过 UIA 点标题栏 ◐（真实用户路径） ----------
$root = [System.Windows.Automation.AutomationElement]::FromHandle($h)
$cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, 'ThemeBtn')
$btn = $root.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $cond)
if ($null -eq $btn) { Check '找到标题栏主题按钮 ThemeBtn' $false '未找到'; }
else {
    Check '找到标题栏主题按钮 ThemeBtn' $true ("name={0} enabled={1}" -f $btn.Current.Name, $btn.Current.IsEnabled)
    $inv = $btn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern)
    $sw = [Diagnostics.Stopwatch]::StartNew()
    $inv.Invoke()
    $sw.Stop()
    Check '已点击「切换深浅色」' $true ("UIA Invoke 耗时 {0}ms" -f $sw.ElapsedMilliseconds)
}

# ---------- 等待宿主跟随主题 ----------
$after = $null
$waited = 0
for ($i = 0; $i -lt 20; $i++) {
    Start-Sleep -Milliseconds 400
    $waited += 400
    $t = Capture 'dark-after'
    if ((Lum $t.bmp 200 20) -lt 90) { $after = $t; break }
    $t.bmp.Dispose()
}
if ($null -eq $after) { $after = Capture 'dark-after' }

Write-Host ("=== 切换后（等待 {0}ms）截图 {1} ===" -f $waited, $after.png)
foreach ($k in $points.Keys) {
    $p = $points[$k]
    Write-Host ("  {0,-10} {1}  亮度={2}" -f $k, (Px $after.bmp $p[0] $p[1]), (Lum $after.bmp $p[0] $p[1]))
}

$titleLum = Lum $after.bmp 200 20
$leftLum = Lum $after.bmp 3 $midY
$rightLum = Lum $after.bmp ($w - 4) $midY
$bottomLum = Lum $after.bmp ([int]($w / 2)) ($ht - 4)

Check '深色模式：标题栏已变深' ($titleLum -lt 90) ("亮度=$titleLum")
Check '深色模式：左侧 6px 无浅边' ($leftLum -lt 90) ("亮度=$leftLum")
Check '深色模式：右侧 6px 无浅边' ($rightLum -lt 90) ("亮度=$rightLum")
Check '深色模式：底部 6px 无浅边' ($bottomLum -lt 90) ("亮度=$bottomLum")

# ---------- 切回浅色，确认可逆 ----------
if ($null -ne $btn) {
    try { $btn.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke() } catch {}
    $back = $null
    for ($i = 0; $i -lt 20; $i++) {
        Start-Sleep -Milliseconds 400
        $t = Capture 'light-back'
        if ((Lum $t.bmp 3 $midY) -gt 200) { $back = $t; break }
        $t.bmp.Dispose()
    }
    if ($null -eq $back) { $back = Capture 'light-back' }
    $backLum = Lum $back.bmp 3 $midY
    Check '切回浅色：6px 边恢复浅色' ($backLum -gt 200) ("亮度=$backLum")
}

Write-Host ''
Write-Host '=== 结果 ==='
foreach ($r in $rows) {
    $tag = if ($r.ok) { 'PASS' } else { 'FAIL' }
    Write-Host ("[{0}] {1}  {2}" -f $tag, $r.name, $r.detail)
}
$pass = $rows.Count - $fail
Write-Host ("\nRESULT: {0} {1}/{2}" -f $(if ($fail -eq 0) { 'PASS' } else { 'FAIL' }), $pass, $rows.Count)

# 收尾：确保停在浅色（用户原状态是浅色）
exit $(if ($fail -eq 0) { 0 } else { 1 })
