$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$deploy = Join-Path $repo 'installer\InstallPayload.ps1'
$fixture = Join-Path $repo ('artifacts\install-payload-fixture-' + [Guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $fixture -Force | Out-Null
$prior = $env:SENTINEL_PAYLOAD_FIXTURE
$env:SENTINEL_PAYLOAD_FIXTURE = $fixture
Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
public static class SentinelFixtureLock
{
    private static SafeFileHandle held;
    public static void Hold(string path)
    {
        held = CreateFile(path, 0x80000000, 3, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (held.IsInvalid) throw new Win32Exception(Marshal.GetLastWin32Error());
    }
    public static void Release()
    {
        if (held != null) held.Dispose();
        held = null;
    }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share,
        IntPtr security, uint disposition, uint flags, IntPtr template);
}
'@
$service = Join-Path $fixture 'Fixture-Service.ps1'
@'
param([string]$Mode, [object]$PreviousState)
$root = $env:SENTINEL_PAYLOAD_FIXTURE
$stateFile = Join-Path $root 'service-state.json'
Add-Content -LiteralPath (Join-Path $root 'service-events') -Value $Mode
if ($Mode -eq 'Capture') {
    if (Test-Path -LiteralPath $stateFile) { Get-Content -Raw -LiteralPath $stateFile | ConvertFrom-Json }
}
if ($Mode -eq 'Stop') {
    if (Test-Path -LiteralPath $stateFile) {
        $state = Get-Content -Raw -LiteralPath $stateFile | ConvertFrom-Json
        $state.WasRunning = $false
        $state | ConvertTo-Json | Set-Content -LiteralPath $stateFile
    }
    if (Test-Path -LiteralPath (Join-Path $root 'block-swap')) {
        $stage = Get-ChildItem -LiteralPath $root -Directory -Filter 'app.sentinel-stage-*' | Select-Object -First 1
        [SentinelFixtureLock]::Hold($stage.FullName)
        Add-Content -LiteralPath (Join-Path $root 'service-events') -Value 'stage-locked'
    }
}
if ($Mode -eq 'Register') {
    if (!(Test-Path -LiteralPath (Join-Path $root 'app\Sentinel.BootHost.exe'))) {
        throw 'The new payload must be installed before registering its service.'
    }
    $shouldFail = Test-Path -LiteralPath (Join-Path $root 'block-register')
    @{ ImagePath = 'new-image'; Start = 2; WasRunning = !$shouldFail } | ConvertTo-Json | Set-Content -LiteralPath $stateFile
    if ($shouldFail) {
        Add-Content -LiteralPath (Join-Path $root 'service-events') -Value 'image-path-changed'
        throw 'Simulated start failure after ImagePath changed.'
    }
}
if ($Mode -eq 'Clear') {
    if (Test-Path -LiteralPath (Join-Path $root 'block-clear')) { throw 'Simulated boot credential cleanup failure.' }
    Remove-Item -LiteralPath (Join-Path $root 'boot-credential')
}
if ($Mode -eq 'Restore') {
    [SentinelFixtureLock]::Release()
    if ($PreviousState) {
        $PreviousState | ConvertTo-Json | Set-Content -LiteralPath $stateFile
        if ($PreviousState.WasRunning) {
            Add-Content -LiteralPath (Join-Path $root 'service-events') -Value 'Resume'
        }
    } elseif (Test-Path -LiteralPath $stateFile) {
        Remove-Item -LiteralPath $stateFile
    }
}
'@ | Set-Content -LiteralPath $service -Encoding utf8
$destination = Join-Path $fixture 'app'
$payload = Join-Path $fixture 'payload'
$passed = 0
function Check([string]$description, [bool]$ok) {
    if (!$ok) { throw "FAIL $description" }
    $script:passed++
    "PASS $description"
}
try {
    New-Item -ItemType Directory $payload, $destination | Out-Null
    foreach ($name in @('Sentinel.App.exe', 'Sentinel.App.dll', 'Sentinel.App.deps.json', 'Sentinel.App.runtimeconfig.json',
                        'Sentinel.BootHost.exe', 'Sentinel.BootHost.dll', 'Sentinel.BootHost.deps.json', 'Sentinel.BootHost.runtimeconfig.json')) {
        Set-Content -LiteralPath (Join-Path $payload $name) -Value 'new'
    }
    Set-Content -LiteralPath (Join-Path $destination 'Sentinel.App.exe') -Value 'old'
    Set-Content -LiteralPath (Join-Path $destination 'obsolete.dll') -Value 'old'
    Set-Content -LiteralPath (Join-Path $destination 'boot-status-fixture.log') -Value 'previous logs'
    $stateFile = Join-Path $fixture 'service-state.json'
    $oldService = @{ ImagePath = 'legacy-image'; Start = 3; WasRunning = $true }
    $oldService | ConvertTo-Json | Set-Content -LiteralPath $stateFile
    $block = Join-Path $fixture 'block-swap'
    Set-Content -LiteralPath $block -Value 'test'
    $threw = $false
    try { & $deploy -InstallDirectory $destination -PayloadDirectory $payload -BootServiceScript $service -BootAction Register }
    catch { $threw = $true; "Observed staged move rejection: $($_.Exception.Message)" }
    $events = Get-Content -LiteralPath (Join-Path $fixture 'service-events')
    Check 'locked staged directory forces rollback and restores the old program' ($threw -and $events -contains 'stage-locked' -and
        (Get-Content -LiteralPath (Join-Path $destination 'Sentinel.App.exe')) -eq 'old' -and
        (Test-Path -LiteralPath (Join-Path $destination 'obsolete.dll')) -and
        !(Test-Path -LiteralPath ($destination + '.sentinel-previous')))
    Check 'previously running service is resumed after rollback' ($events[-1] -eq 'Resume')
    Remove-Item -LiteralPath $block
    $credential = Join-Path $fixture 'boot-credential'
    Set-Content -LiteralPath $credential -Value 'fixture credential'
    $blockRegister = Join-Path $fixture 'block-register'
    Set-Content -LiteralPath $blockRegister -Value 'test'
    $threw = $false
    try { & $deploy -InstallDirectory $destination -PayloadDirectory $payload -BootServiceScript $service -BootAction Register -ClearBootPublication }
    catch { $threw = $_.Exception.Message -match 'Simulated start failure' }
    $events = Get-Content -LiteralPath (Join-Path $fixture 'service-events')
    $restored = Get-Content -Raw -LiteralPath $stateFile | ConvertFrom-Json
    Check 'failure after the service executable changed restores the old program and service configuration' (
        $threw -and $events -contains 'image-path-changed' -and $events[-1] -eq 'Resume' -and
        $restored.ImagePath -eq 'legacy-image' -and $restored.Start -eq 3 -and $restored.WasRunning -and
        (Get-Content -LiteralPath (Join-Path $destination 'Sentinel.App.exe')) -eq 'old' -and
        !(Test-Path -LiteralPath ($destination + '.sentinel-previous')))
    Check 'a clean reinstall that fails to start the service preserves the old credentials' (
        (Test-Path -LiteralPath $credential) -and $events -notcontains 'Clear')
    Move-Item -LiteralPath $destination -Destination (Join-Path $fixture 'old-install')
    Remove-Item -LiteralPath $stateFile
    $threw = $false
    try { & $deploy -InstallDirectory $destination -PayloadDirectory $payload -BootServiceScript $service -BootAction Register }
    catch { $threw = $_.Exception.Message -match 'Simulated start failure' }
    Check 'failed first install removes the partially registered new service and program directory' (
        $threw -and !(Test-Path -LiteralPath $destination) -and !(Test-Path -LiteralPath $stateFile))
    Move-Item -LiteralPath (Join-Path $fixture 'old-install') -Destination $destination
    $oldService | ConvertTo-Json | Set-Content -LiteralPath $stateFile
    Remove-Item -LiteralPath $blockRegister
    $blockClear = Join-Path $fixture 'block-clear'
    Set-Content -LiteralPath $blockClear -Value 'test'
    $threw = $false
    try { & $deploy -InstallDirectory $destination -PayloadDirectory $payload -BootServiceScript $service -BootAction Register -ClearBootPublication }
    catch { $threw = $_.Exception.Message -match 'Simulated boot credential cleanup failure' }
    $restored = Get-Content -Raw -LiteralPath $stateFile | ConvertFrom-Json
    Check 'failed credential cleanup restores the old program and service and leaves the old credentials' (
        $threw -and (Get-Content -LiteralPath (Join-Path $destination 'Sentinel.App.exe')) -eq 'old' -and
        $restored.ImagePath -eq 'legacy-image' -and $restored.WasRunning -and (Test-Path -LiteralPath $credential))
    Remove-Item -LiteralPath $blockClear
    & $deploy -InstallDirectory $destination -PayloadDirectory $payload -BootServiceScript $service -BootAction Register
    Check 'successful replacement removes obsolete payload files and keeps the logs' (
        (Get-Content -LiteralPath (Join-Path $destination 'Sentinel.App.exe')) -eq 'new' -and
        !(Test-Path -LiteralPath (Join-Path $destination 'obsolete.dll')) -and
        (Test-Path -LiteralPath (Join-Path $destination 'boot-status-fixture.log')) -and
        !(Test-Path -LiteralPath ($destination + '.sentinel-previous')))
    Check 'an upgrade that keeps data preserves the old credentials' (Test-Path -LiteralPath $credential)
    $eventLog = Join-Path $fixture 'service-events'
    Clear-Content -LiteralPath $eventLog
    & $deploy -InstallDirectory $destination -PayloadDirectory $payload -BootServiceScript $service -BootAction Register -ClearBootPublication
    Check 'a clean reinstall clears the credentials after registration and before completing the transaction' (
        ((Get-Content -LiteralPath $eventLog) -join ',') -eq 'Capture,Stop,Register,Clear' -and
        !(Test-Path -LiteralPath $credential) -and !(Test-Path -LiteralPath ($destination + '.sentinel-previous')))
    "RESULT passed=$passed, failed=0, skipped=0"
} finally {
    [SentinelFixtureLock]::Release()
    $env:SENTINEL_PAYLOAD_FIXTURE = $prior
    $resolved = (Resolve-Path -LiteralPath $fixture).Path
    if ($resolved -ne $fixture -or !$resolved.StartsWith((Join-Path $repo 'artifacts\'), [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Unexpected fixture cleanup path.'
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
