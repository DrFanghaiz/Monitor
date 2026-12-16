# =====================================================================
#  Sentinel close-to-tray 验证（最终版）
#  A) 关闭按钮 -> 窗口隐藏、进程存活、Web API 仍在、HUD 不受影响
#  B) 托盘菜单「退出 Sentinel」 -> 进程真正退出
#
#  说明: 本机会话处于锁屏状态（WindowFromPoint = Windows 默认锁屏界面），
#  真实鼠标/键盘事件打不到应用窗口，因此托盘菜单改为向应用的 NotifyIcon
#  宿主窗口（WinForms 隐藏窗口）投递它自己注册的回调消息 WM_USER+1024，
#  由产品自身的 contextMenu 代码弹出菜单，再用 UIA InvokePattern 点击
#  「退出 Sentinel」。菜单内容与点击处理都是产品真实代码路径。
# =====================================================================
$ErrorActionPreference = 'Continue'
try {
  [Console]::OutputEncoding = [Text.Encoding]::UTF8
  $OutputEncoding = [Text.Encoding]::UTF8
} catch { }

Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes

Add-Type @"
using System; using System.Text; using System.Runtime.InteropServices;
public class V {
  [StructLayout(LayoutKind.Sequential)] public struct NII { public uint cbSize; public IntPtr hWnd; public uint uID; public Guid guidItem; }
  [StructLayout(LayoutKind.Sequential)] public struct RC { public int Left, Top, Right, Bottom; }
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll", CharSet=CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
  [DllImport("user32.dll")] public static extern bool IsWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr h);
  [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr p);
  [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
  [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr h);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RC r);
  [DllImport("user32.dll")] public static extern IntPtr PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern void mouse_event(uint f, int dx, int dy, uint d, IntPtr e);
  [DllImport("user32.dll")] public static extern void keybd_event(byte vk, byte scan, uint flags, IntPtr extra);
  [DllImport("user32.dll")] public static extern bool SetProcessDPIAware();
  [DllImport("shell32.dll")] static extern int Shell_NotifyIconGetRect(ref NII id, out RC loc);
  public delegate bool EnumProc(IntPtr h, IntPtr p);
  public static string Cls(IntPtr h) { var s = new StringBuilder(512); GetClassName(h, s, 512); return s.ToString(); }
  public static string Txt(IntPtr h) { var s = new StringBuilder(512); GetWindowText(h, s, 512); return s.ToString(); }
  public static string RectOf(IntPtr h) { RC r; if (!GetWindowRect(h, out r)) return "n/a"; return string.Format("({0},{1})-({2},{3})", r.Left, r.Top, r.Right, r.Bottom); }
  public static IntPtr FindVisibleByTitle(uint pid, string title) {
    IntPtr found = IntPtr.Zero;
    EnumWindows((h, l) => {
      uint p; GetWindowThreadProcessId(h, out p);
      if (p == pid && Txt(h) == title && IsWindowVisible(h)) {
        RC r;
        if (GetWindowRect(h, out r) && (r.Right - r.Left) > 40) { found = h; return false; }
      }
      return true;
    }, IntPtr.Zero);
    return found;
  }

  public static int CountVisibleByTitle(uint pid, string title) {
    int n = 0;
    EnumWindows((h, p) => {
      uint wp; GetWindowThreadProcessId(h, out wp);
      if (wp == pid && IsWindowVisible(h) && Txt(h) == title) n++;
      return true;
    }, IntPtr.Zero);
    return n;
  }
  public static IntPtr FindByTitle(uint pid, string title) {
    IntPtr f = IntPtr.Zero;
    EnumWindows((h, l) => { uint p; GetWindowThreadProcessId(h, out p); if (p == pid && Txt(h) == title) { f = h; return false; } return true; }, IntPtr.Zero);
    return f;
  }
  public static IntPtr FindByClassPrefix(uint pid, string prefix) {
    IntPtr f = IntPtr.Zero;
    EnumWindows((h, l) => { uint p; GetWindowThreadProcessId(h, out p); if (p == pid && Cls(h).StartsWith(prefix)) { f = h; return false; } return true; }, IntPtr.Zero);
    return f;
  }
  public static int IconRect(IntPtr hwnd, uint uid, out int l, out int t, out int r, out int b) {
    NII id = new NII(); id.cbSize = (uint)Marshal.SizeOf(typeof(NII)); id.hWnd = hwnd; id.uID = uid;
    RC rc; int hr = Shell_NotifyIconGetRect(ref id, out rc);
    l = rc.Left; t = rc.Top; r = rc.Right; b = rc.Bottom;
    return hr;
  }
  public static void Esc() { keybd_event(0x1B, 0, 0, IntPtr.Zero); keybd_event(0x1B, 0, 2, IntPtr.Zero); }
  public static int[] RectN(IntPtr h) { RC r; GetWindowRect(h, out r); return new int[] { r.Left, r.Top, r.Right, r.Bottom }; }
  [StructLayout(LayoutKind.Sequential)] public struct PT { public int X, Y; }
  [DllImport("user32.dll")] public static extern bool GetCursorPos(out PT p);
  public static int[] CursorPos() { PT p; GetCursorPos(out p); return new int[] { p.X, p.Y }; }
}
"@
[void][V]::SetProcessDPIAware()

$exe      = if ($env:SENTINEL_EXE) { $env:SENTINEL_EXE } else { 'E:/Projects/Monitor/src/Monitor.App/bin/Debug/net8.0-windows/Sentinel.App.exe' }  # SENTINEL_EXE 可指向装机后的 exe
Write-Host "被测程序: $exe" -ForegroundColor DarkGray

$logDir   = 'C:\ProgramData\Monitor\logs'
$api      = 'http://127.0.0.1:8080/api/status'
$exitText = '退出 Sentinel'

$script:results = New-Object System.Collections.ArrayList
function Check([string]$name, [bool]$ok, [string]$detail) {
  [void]$script:results.Add([pscustomobject]@{ Name = $name; Ok = $ok; Detail = $detail })
  Write-Host ("[{0}] {1} — {2}" -f $(if ($ok) { 'PASS' } else { 'FAIL' }), $name, $detail)
}

function Find-ByAutomationId([IntPtr]$hwnd, [string]$id) {
  $el = [System.Windows.Automation.AutomationElement]::FromHandle($hwnd)
  if ($null -eq $el) { return $null }
  $cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::AutomationIdProperty, $id)
  # 只在“本窗口直属”的子树里找：WPF 的 Owned 窗口（远程占用时的「远程控制登记」对话框）
  # 在 UIA 树里挂在主窗口下面，它也有一个 AutomationId=CloseBtn 的按钮（点了只是“稍后再说”）。
  # 直接 FindFirst 会先命中那个按钮，导致“关闭按钮没反应”的假失败。
  $all = $el.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond)
  $walker = [System.Windows.Automation.TreeWalker]::ControlViewWalker
  $target = $hwnd.ToInt64()
  foreach ($cand in $all) {
    $cur = $cand
    while ($cur -ne $null) {
      if ($cur.Current.ControlType -eq [System.Windows.Automation.ControlType]::Window) {
        if ($cur.Current.NativeWindowHandle -eq $target) { return $cand }
        break
      }
      $cur = $walker.GetParent($cur)
    }
  }
  if ($all.Count -gt 0) { return $all[0] }
  return $null
}

# 托盘菜单是 WinForms 弹出菜单，UIA 里只在显示期间存在；弹出后可能因为焦点变化被收起，
# 所以必须在"找到退出项的那一次遍历"里把看到的项名一并记下来，不能事后重新枚举。
function Wait-MenuGone([uint32]$procId, [int]$timeoutMs = 2000) {
  $sw = [Diagnostics.Stopwatch]::StartNew()
  while ($sw.ElapsedMilliseconds -lt $timeoutMs) {
    if ([V]::FindVisibleByTitle($procId, 'Sentinel 托盘菜单') -eq [IntPtr]::Zero) { return $true }
    Start-Sleep -Milliseconds 50
  }
  return $false
}

function Get-TrayMenuHwnd([uint32]$procId, [IntPtr]$hostHwnd, [int]$attempts = 6) {
  # 自绘菜单是 WPF 窗口（标题 Sentinel 托盘菜单）。打开前先等上一次的菜单消失，避免点到正在关闭的旧窗口。
  for ($a = 1; $a -le $attempts; $a++) {
    [void](Wait-MenuGone $procId 1500)
    [void][V]::PostMessage($hostHwnd, 0x800, $hostHwnd, [IntPtr]0x0205)
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt 2000) {
      $m = [V]::FindVisibleByTitle($procId, 'Sentinel 托盘菜单')
      if ($m -ne [IntPtr]::Zero) { return @{ Hwnd = $m; Attempts = $a } }
      Start-Sleep -Milliseconds 50
    }
    Start-Sleep -Milliseconds 120
  }
  return @{ Hwnd = [IntPtr]::Zero; Attempts = $attempts }
}

function Get-TrayButtonsRetry([IntPtr]$hwnd, [int]$tries = 12) {
  # 4.7.22：自绘菜单是分层（AllowsTransparency）窗口，刚 Show 出来的头几百毫秒
  # UIA 有时枚举不到子元素，实测偶发 "items 为空" 的假失败；这里重试到有结果为止。
  for ($i = 0; $i -lt $tries; $i++) {
    $r = @(Get-TrayButtons $hwnd)
    if ($r.Count -gt 0) { return $r }
    Start-Sleep -Milliseconds 200
  }
  return @()
}

function Get-TrayButtons([IntPtr]$hwnd) {
  if ($hwnd -eq [IntPtr]::Zero) { return @() }
  $el = [System.Windows.Automation.AutomationElement]::FromHandle($hwnd)
  if ($null -eq $el) { return @() }
  $cond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)
  return @($el.FindAll([System.Windows.Automation.TreeScope]::Descendants, $cond))
}

function Invoke-TrayItem([IntPtr]$hwnd, [string]$name) {
  foreach ($b in (Get-TrayButtonsRetry $hwnd)) {
    if ($b.Current.Name -eq $name) {
      $p = $null
      if ($b.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$p)) { $p.Invoke(); return $true }
    }
  }
  return $false
}

function Get-TrayItemState([IntPtr]$hwnd, [string]$name) {
  foreach ($b in (Get-TrayButtonsRetry $hwnd)) {
    if ($b.Current.Name -eq $name) { return $b.Current.ItemStatus }
  }
  return ''
}

function Wait-HudState([uint32]$procId, [bool]$wantVisible, [int]$timeoutMs = 4000) {
  $sw = [Diagnostics.Stopwatch]::StartNew()
  while ($sw.ElapsedMilliseconds -lt $timeoutMs) {
    $h = [V]::FindByTitle($procId, 'Sentinel HUD')
    $vis = ($h -ne [IntPtr]::Zero) -and [V]::IsWindowVisible($h)
    if ($vis -eq $wantVisible) { return $true }
    Start-Sleep -Milliseconds 80
  }
  return $false
}


Write-Host "==== Sentinel close-to-tray 验证 ===="
Get-Process -Name 'Sentinel.App' -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 600
$logBefore = @(Get-ChildItem $logDir -Filter 'app*.log' -ErrorAction SilentlyContinue | Select-Object -ExpandProperty FullName)
$env:SENTINEL_UI_TRACE = '1'
$proc = Start-Process -FilePath $exe -PassThru
Write-Host "已启动 Sentinel.App pid=$($proc.Id)"
Start-Sleep -Seconds 7
# 冷启动时窗口比 Kestrel 先出现：先等 Web 服务就绪，避免把“还没起来”判成“隐藏后不可访问”
$apiReady = $false
for ($i = 0; $i -lt 50; $i++) {
  try { $r = Invoke-WebRequest -Uri $api -UseBasicParsing -TimeoutSec 2
        if ($r.StatusCode -eq 200) { $apiReady = $true; break } } catch { }
  Start-Sleep -Milliseconds 500
}
Write-Host ("Web 服务就绪: {0}" -f $apiReady)
$procId = [uint32]$proc.Id

$main = [V]::FindByTitle($procId, 'Sentinel')
Check '主窗口已创建' ($main -ne [IntPtr]::Zero) ("hwnd=0x{0:x}" -f [int64]$main)
if ($main -eq [IntPtr]::Zero) { Get-Process -Id $proc.Id -ErrorAction SilentlyContinue | Stop-Process -Force; exit 1 }

[void][V]::ShowWindow($main, 9)
[void][V]::SetForegroundWindow($main)
Start-Sleep -Milliseconds 800
$rectText = [V]::RectOf($main)
$vis = [V]::IsWindowVisible($main)
Check '主窗口可见且坐标有效' ($vis -and ($rectText -notmatch '-32000')) ("visible={0} rect={1}" -f $vis, $rectText)

# ---------- A) 关闭按钮 ----------
$btn = Find-ByAutomationId $main 'CloseBtn'
Check '找到关闭按钮(CloseBtn)' ($null -ne $btn) $(if ($btn) { "enabled=$($btn.Current.IsEnabled) rect=$($btn.Current.BoundingRectangle)" } else { 'not found' })

$invokeMs = -1; $invoked = $false
if ($null -ne $btn) {
  $swI = [Diagnostics.Stopwatch]::StartNew()
  $pat = $null
  if ($btn.TryGetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern, [ref]$pat)) { $pat.Invoke(); $invoked = $true }
  else {
    $br = $btn.Current.BoundingRectangle
    [void][V]::SetCursorPos([int]($br.X + $br.Width / 2), [int]($br.Y + $br.Height / 2))
    Start-Sleep -Milliseconds 100
    [V]::mouse_event(0x0002, 0, 0, 0, [IntPtr]::Zero); [V]::mouse_event(0x0004, 0, 0, 0, [IntPtr]::Zero)
    $invoked = $true
  }
  $invokeMs = $swI.ElapsedMilliseconds
}
Check '已触发关闭按钮' $invoked $(if ($invoked) { "UIA Invoke 耗时 ${invokeMs}ms" } else { 'n/a' })

$hiddenMs = -1
$swH = [Diagnostics.Stopwatch]::StartNew()
while ($swH.ElapsedMilliseconds -lt 5000) {
  if (-not [V]::IsWindowVisible($main)) { $hiddenMs = $swH.ElapsedMilliseconds; break }
  Start-Sleep -Milliseconds 25
}
Check '主窗口已隐藏（IsWindowVisible=false）' ($hiddenMs -ge 0) $(if ($hiddenMs -ge 0) { "Invoke 返回后 ${hiddenMs}ms；合计 $($invokeMs + $hiddenMs)ms" } else { '5s 内仍可见' })

$alive = $null -ne (Get-Process -Id $proc.Id -ErrorAction SilentlyContinue)
Check '关闭后进程仍存活（没有退出）' $alive "pid=$($proc.Id)"

$apiOk = $false; $apiDetail = ''
try {
  $resp = Invoke-WebRequest -Uri $api -UseBasicParsing -TimeoutSec 5
  $apiOk = ($resp.StatusCode -eq 200); $apiDetail = "HTTP $($resp.StatusCode), $($resp.RawContentLength) bytes"
} catch { $apiDetail = "异常: $($_.Exception.Message)" }
Check '隐藏后 Web API 仍可访问' $apiOk $apiDetail

$hud = [V]::FindByTitle($procId, 'Sentinel HUD')
# 迷你悬浮窗的显隐由配置决定：关掉主窗口不应影响它，所以断言「与配置一致」而不是「一定可见」
$cfgMini = $true
try { $cfgMini = [bool]([System.IO.File]::ReadAllText('C:\ProgramData\Monitor\config.json') | ConvertFrom-Json).MiniWindowEnabled } catch { }
$hudVisible = ($hud -ne [IntPtr]::Zero) -and [V]::IsWindowVisible($hud)
Check 'HUD 状态未受关闭影响（与配置一致）' ($hudVisible -eq $cfgMini) ("HUD hwnd=0x{0:x} visible={1} 配置启用={2} rect={3}" -f [int64]$hud, $hudVisible, $cfgMini, [V]::RectOf($hud))

# ---------- B) 托盘图标 + 自绘托盘菜单 ----------
$trayHwnd = [IntPtr]::Zero; $tl = 0; $tt = 0; $tr = 0; $tb = 0
foreach ($c in @([V]::FindByClassPrefix($procId, 'WindowsForms10.Window.0.app'), [V]::FindByClassPrefix($procId, 'HwndWrapper'))) {
  if ($c -eq [IntPtr]::Zero) { continue }
  if ([V]::IconRect($c, [uint32]1, [ref]$tl, [ref]$tt, [ref]$tr, [ref]$tb) -eq 0) { $trayHwnd = $c; break }
}
Check '托盘图标已注册（Shell_NotifyIconGetRect 可定位）' ($trayHwnd -ne [IntPtr]::Zero) $(if ($trayHwnd -ne [IntPtr]::Zero) { "宿主 hwnd=0x{0:x} rect=({1},{2})-({3},{4})" -f [int64]$trayHwnd, $tl, $tt, $tr, $tb } else { '未找到' })

Write-Host "-- 触发托盘右键菜单（NotifyIcon 回调 WM_USER+1024） --"
# 把光标摆到托盘图标上，模拟真实右键位置：菜单必须贴着图标弹出（4.7.18 DPI 缩放的回归点）
if ($trayHwnd -ne [IntPtr]::Zero) { [void][V]::SetCursorPos([int](($tl + $tr) / 2), [int](($tt + $tb) / 2)); Start-Sleep -Milliseconds 400 }
$menuOpen = Get-TrayMenuHwnd $procId $trayHwnd 8
Write-Host ("   第 {0} 次 PostMessage 后拿到菜单 hwnd=0x{1:x}" -f $menuOpen.Attempts, [int64]$menuOpen.Hwnd)
Check '托盘右键菜单弹出（自绘 WPF 菜单窗口）' ($menuOpen.Hwnd -ne [IntPtr]::Zero) ("hwnd=0x{0:x} rect={1}" -f [int64]$menuOpen.Hwnd, [V]::RectOf($menuOpen.Hwnd))

# 位置断言：@125% 缩放下曾经把物理像素当 DIP 用，菜单跑到屏幕另一头
if ($menuOpen.Hwnd -ne [IntPtr]::Zero -and $trayHwnd -ne [IntPtr]::Zero) {
  # 菜单刚 Show 出来时还在跑布局，位置可能还没最终确定；等一帧再读，并取两次中稳定的一次。
  # 菜单刚 Show 出来时还在跑布局，GetWindowRect 可能返回 0x0；轮询到有尺寸为止（最多 2.5s）。
  $mr = [V]::RectN($menuOpen.Hwnd)
  for ($w = 0; $w -lt 25 -and (($mr[2] - $mr[0]) -le 0); $w++) {
    Start-Sleep -Milliseconds 100
    $mr = [V]::RectN($menuOpen.Hwnd)
  }
  Start-Sleep -Milliseconds 150
  $mr = [V]::RectN($menuOpen.Hwnd)
  $cur = [V]::CursorPos()
  $icx = $cur[0]; $icy = $cur[1]
  # 4.7.19：原来只要求「在图标上方 160px 内、水平 ±80/160」，对 1200px 的横向偏移也是 PASS，
  # 等于没测。改成贴着图标上沿（底边落在图标顶边上下 8~40px）且右边与图标中心相差 ≤48px。
  # 4.7.22：改成校验「菜单贴住光标」这一真正的不变量（right = x+16、bottom = y-8）。
  # 之前用托盘图标矩形当参照，但 SetCursorPos 在无人值守/锁屏会话里不一定生效，
  # 菜单其实是按当时的真实光标定位的，于是同一份代码会时对时错（实测过一次 -171,-386 的假失败）。
  # 校验两点：① 菜单确实贴着光标（横向差 ≤40px；纵向允许出现在光标上方或下方，
  # 顶部空间不足时产品会翻到下方展开）；② 完整落在屏幕内。仍能抓住「跑到另一块屏 / 缩放错位」。
  $onScreen = ($mr[0] -ge -10) -and ($mr[1] -ge -10) -and ($mr[2] -le 5000) -and ($mr[3] -le 3000)
  # 4.7.23 产品规则：菜单右边缘对齐**托盘图标**右缘 +4，底边落在图标上沿附近
  # （图标在任务栏里、位于工作区之外，因此底边会被夹到工作区底部 = 图标顶边）。
  # 之前按光标 x+16 校验，而产品已改为按图标矩形定位，光标位置不再是参照物。
  $onScreen = ($mr[0] -ge -10) -and ($mr[1] -ge -10) -and ($mr[2] -le 5000) -and ($mr[3] -le 3000)
  $rightDelta = $mr[2] - ($tr + 4)
  $bottomGap = $tt - $mr[3]
  $near = $onScreen -and ([Math]::Abs($rightDelta) -le 12) -and ($bottomGap -ge -8) -and ($bottomGap -le 48)
  $detail = "菜单 rect=({0},{1})-({2},{3}) 图标 rect=({4},{5})-({6},{7}) 右缘差={8} 底边距图标顶={9}" -f $mr[0], $mr[1], $mr[2], $mr[3], $tl, $tt, $tr, $tb, [int]$rightDelta, [int]$bottomGap
  Check '托盘菜单右缘对齐图标、底边贴图标上沿（误差 ≤12px）' $near $detail
}

# 4.7.20 回归：连续右键只能有一个菜单（旧逻辑的 `_activatedOnce` 门槛会让失焦关闭永不触发，
# 实测表现为“点多少次右键就叠多少个菜单窗口”）。
$stackCounts = @()
if ($trayHwnd -ne [IntPtr]::Zero) {
  for ($i = 0; $i -lt 3; $i++) {
    [void][V]::PostMessage($trayHwnd, 0x800, $trayHwnd, 0x0205)
    Start-Sleep -Milliseconds 700
    $stackCounts += [V]::CountVisibleByTitle($procId, 'Sentinel 托盘菜单')
  }
  $menuOpen = @{ Hwnd = [V]::FindVisibleByTitle($procId, 'Sentinel 托盘菜单'); Attempts = 1 }
}
$stackMax = if ($stackCounts.Count -gt 0) { ($stackCounts | Measure-Object -Maximum).Maximum } else { 0 }
Check '连续右键只保留一个托盘菜单（不叠加）' ($stackMax -eq 1) ("每次点击后可见菜单数=" + ($stackCounts -join ', ') + " 当前 hwnd=0x" + ('{0:x}' -f [int64]$menuOpen.Hwnd))

$buttons = Get-TrayButtonsRetry $menuOpen.Hwnd
$menuNames = @($buttons | ForEach-Object { $_.Current.Name } | Where-Object { $_ })
# 4.7.24：门禁里偶发「窗口找到了但一个按钮都读不到」，手快的失焦守卫可能已经把这个窗口关掉了，
# 手里拿的是正在销毁的句柄。此时重新右键一次、换一个新鲜窗口再读，最多 3 轮。
for ($try = 0; $try -lt 2 -and $menuNames.Count -eq 0 -and $trayHwnd -ne [IntPtr]::Zero; $try++) {
  Start-Sleep -Milliseconds 400
  [void][V]::PostMessage($trayHwnd, 0x800, $trayHwnd, 0x0205)
  Start-Sleep -Milliseconds 700
  $menuOpen = @{ Hwnd = [V]::FindVisibleByTitle($procId, 'Sentinel 托盘菜单'); Attempts = 1 }
  $buttons = Get-TrayButtonsRetry $menuOpen.Hwnd
  $menuNames = @($buttons | ForEach-Object { $_.Current.Name } | Where-Object { $_ })
}
Write-Host ("   菜单项: " + ($menuNames -join ' | '))
Check '托盘菜单包含「打开控制台」「显示迷你悬浮窗」「退出 Sentinel」' (($menuNames -contains '打开控制台') -and ($menuNames -contains '显示迷你悬浮窗') -and ($menuNames -contains '退出 Sentinel')) ($menuNames -join ' | ')

$classicMenu = $null
if ($menuOpen.Hwnd -ne [IntPtr]::Zero) {
  $menuEl = [System.Windows.Automation.AutomationElement]::FromHandle($menuOpen.Hwnd)
  if ($null -ne $menuEl) {
    $miCond = New-Object System.Windows.Automation.PropertyCondition([System.Windows.Automation.AutomationElement]::ControlTypeProperty, [System.Windows.Automation.ControlType]::MenuItem)
    $classicMenu = $menuEl.FindFirst([System.Windows.Automation.TreeScope]::Descendants, $miCond)
  }
}
Check '不再使用 Windows 经典菜单（菜单内无 MenuItem 控件）' ($null -eq $classicMenu) $(if ($null -eq $classicMenu) { '仅自定义 Button 行' } else { '仍存在 MenuItem' })
Check '「显示迷你悬浮窗」状态可读' ((Get-TrayItemState $menuOpen.Hwnd '显示迷你悬浮窗') -ne '') ("state=" + (Get-TrayItemState $menuOpen.Hwnd '显示迷你悬浮窗'))

# 切换迷你悬浮窗：关 -> HUD 隐藏；再开 -> HUD 回来
# 先保证起始状态是「已开启」：如果用户本来关着（配置 MiniWindowEnabled=false），先打开一次再测，
# 这样脚本不依赖上一次运行留下的配置，也不会改掉用户的设置（最后会切回起始状态）。
$hudStateBefore = (Get-TrayItemState $menuOpen.Hwnd '显示迷你悬浮窗')
if ($hudStateBefore -eq '已关闭') {
  [void](Invoke-TrayItem $menuOpen.Hwnd '显示迷你悬浮窗')
  [void](Wait-HudState $procId $true 5000)
  [void](Wait-MenuGone $procId 2000)
  $menuOpen = Get-TrayMenuHwnd $procId $trayHwnd 8
  $hudStateBefore = (Get-TrayItemState $menuOpen.Hwnd '显示迷你悬浮窗')
  Write-Host ("   起始为关闭，已先打开一次：state={0}" -f $hudStateBefore)
}
$toggled = Invoke-TrayItem $menuOpen.Hwnd '显示迷你悬浮窗'
$hudAfterOff = Wait-HudState $procId $false 5000
[void](Wait-MenuGone $procId 2000)
Check '「显示迷你悬浮窗」可关闭（HUD 随之隐藏）' ($toggled -and $hudAfterOff -and $hudStateBefore -eq '已开启') ("before=$hudStateBefore hidHud=$hudAfterOff")

$menu2 = Get-TrayMenuHwnd $procId $trayHwnd 8
$stateOff = Get-TrayItemState $menu2.Hwnd '显示迷你悬浮窗'
$toggledBack = Invoke-TrayItem $menu2.Hwnd '显示迷你悬浮窗'
$hudAfterOn = Wait-HudState $procId $true 5000
[void](Wait-MenuGone $procId 2000)
Check '「显示迷你悬浮窗」可再打开（状态与 HUD 同步恢复）' ($stateOff -eq '已关闭' -and $toggledBack -and $hudAfterOn) ("state=$stateOff hudBack=$hudAfterOn")

# 退出
$menu3 = Get-TrayMenuHwnd $procId $trayHwnd 8
$exited = $false; $exitMs = -1; $exitCode = ''
$sw2 = [Diagnostics.Stopwatch]::StartNew()
$invoked = Invoke-TrayItem $menu3.Hwnd $exitText
while ($sw2.ElapsedMilliseconds -lt 10000) {
  if ($null -eq (Get-Process -Id $proc.Id -ErrorAction SilentlyContinue)) { $exited = $true; $exitMs = $sw2.ElapsedMilliseconds; break }
  Start-Sleep -Milliseconds 50
}
try { $proc.Refresh(); if ($proc.HasExited) { $exitCode = "exitCode=$($proc.ExitCode)" } } catch { }
Check '「退出 Sentinel」真正结束进程' ($invoked -and $exited) $(if ($exited) { "进程在 ${exitMs}ms 内退出 $exitCode" } else { '进程仍在运行' })
Check '退出后主窗口已销毁' ([V]::IsWindow($main) -eq $false) ("IsWindow(main)=$([V]::IsWindow($main))")

if (-not $exited) { [V]::Esc(); Get-Process -Id $proc.Id -ErrorAction SilentlyContinue | Stop-Process -Force }

Write-Host "`n-- 本次运行的 UI 追踪日志 --"
$logAfter = @(Get-ChildItem $logDir -Filter 'app*.log' -ErrorAction SilentlyContinue | Select-Object -ExpandProperty FullName)
$newLogs = @($logAfter | Where-Object { $logBefore -notcontains $_ })
if ($newLogs.Count -eq 0 -and $logAfter.Count -gt 0) { $newLogs = @(($logAfter | Sort-Object LastWriteTime -Descending)[0]) }
foreach ($lg in $newLogs) {
  Write-Host "日志: $lg"
  Get-Content $lg -ErrorAction SilentlyContinue | Where-Object { $_ -match 'UITRACE|UI trace enabled' } | Select-Object -Last 14 | ForEach-Object { Write-Host "  $_" }
}

Write-Host "`n==== 结果汇总 ===="
$fail = 0
foreach ($r in $script:results) { if (-not $r.Ok) { $fail++ } }
foreach ($r in $script:results) { Write-Host ("  {0}  {1}  ({2})" -f $(if ($r.Ok) { 'PASS' } else { 'FAIL' }), $r.Name, $r.Detail) }
Write-Host ("通过 {0}/{1}" -f ($script:results.Count - $fail), $script:results.Count)
if ($fail -eq 0) { Write-Host "RESULT: PASS" } else { Write-Host "RESULT: FAIL ($fail)" }
exit $(if ($fail -eq 0) { 0 } else { 1 })
