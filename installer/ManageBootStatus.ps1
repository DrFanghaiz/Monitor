param(
    [Parameter(Mandatory)]
    [ValidateSet('Capture', 'Stop', 'Register', 'Remove', 'Clear', 'Restore')]
    [string]$Mode,
    [object]$PreviousState
)

$ErrorActionPreference = 'Stop'
$name = 'SentinelBootStatus'
$folder = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'Sentinel'
$exe = Join-Path $folder 'Sentinel.BootHost.exe'
$legacyExe = Join-Path $folder 'Sentinel.App.exe'
$command = '"' + $exe + '"'
$legacyCommand = '"' + $legacyExe + '" --boot-status-service'
$sc = Join-Path $env:WINDIR 'System32\sc.exe'
$registryPath = "HKLM:\SYSTEM\CurrentControlSet\Services\$name"

function Get-BootRegistration {
    if (!(Test-Path -LiteralPath $registryPath)) { return }
    $registration = Get-ItemProperty -LiteralPath $registryPath
    if ($registration.DeleteFlag) {
        throw 'The Sentinel boot service is pending deletion (1072). Close Services and retry, or restart Windows.'
    }
    if ($registration.ImagePath -ne $command -and $registration.ImagePath -ne $legacyCommand) {
        throw 'Unexpected Sentinel boot service path.'
    }
    $registration
}

function Set-BootRuntimeState($Controller, [ValidateSet('Running', 'Stopped')][string]$Target, [int]$TimeoutSeconds) {
    $elapsed = [Diagnostics.Stopwatch]::StartNew()
    $requested = $false
    while ($elapsed.Elapsed.TotalSeconds -lt $TimeoutSeconds) {
        $Controller.Refresh()
        $state = [string]$Controller.Status
        if ($state -eq $Target) { return }
        if (!$requested -and $state -notin @('StartPending', 'StopPending', 'PausePending', 'ContinuePending')) {
            try {
                if ($Target -eq 'Stopped') { $Controller.Stop() }
                elseif ($state -eq 'Stopped') { $Controller.Start() }
                elseif ($state -eq 'Paused') { $Controller.Continue() }
                else { throw "Unexpected Sentinel boot service state: $state." }
                $requested = $true
            } catch {
                $reason = $_.Exception
                while ($reason -and $reason -isnot [ComponentModel.Win32Exception]) { $reason = $reason.InnerException }
                if (!$reason -or $reason.NativeErrorCode -notin @(1056, 1061, 1062)) { throw }
            }
        }
        Start-Sleep -Milliseconds 200
    }
    throw "Timed out waiting for the Sentinel boot service to become $Target."
}

function Clear-BootPublication($Registration) {
    $cleaner = $exe
    if (!(Test-Path -LiteralPath $cleaner -PathType Leaf) -and $Registration.ImagePath -eq $legacyCommand) {
        $cleaner = $legacyExe
    }
    if (!(Test-Path -LiteralPath $cleaner -PathType Leaf)) {
        throw 'Cannot clear Sentinel boot credentials because the installed cleanup executable is missing.'
    }
    if ((Get-Item -LiteralPath $cleaner).Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'The Sentinel cleanup executable is redirected.'
    }
    $cleanup = Start-Process -FilePath $cleaner -ArgumentList '--clear-boot-status' -Wait -PassThru -WindowStyle Hidden
    if ($cleanup.ExitCode) { throw 'Could not remove the Sentinel boot publication credentials.' }
}

function Set-BootRegistration($Registration, [string]$ImagePath, [int]$Start) {
    $startType = switch ($Start) {
        2 { 'Automatic' }
        3 { 'Manual' }
        4 { 'Disabled' }
        default { throw "Unexpected Sentinel boot service start type: $Start." }
    }
    if (!$Registration) {
        New-Service -Name $name -BinaryPathName $ImagePath -DisplayName 'Sentinel Boot Status' -StartupType $startType | Out-Null
        & $sc failure $name 'reset=' '86400' 'actions=' 'restart/10000/restart/30000/restart/60000' | Out-Null
        if ($LASTEXITCODE) { throw 'Could not configure Sentinel boot service recovery.' }
        & $sc failureflag $name 1 | Out-Null
        if ($LASTEXITCODE) { throw 'Could not enable recovery after boot service failures.' }
        return
    }
    if ($Registration.ImagePath -ne $ImagePath) {
        $service = Get-CimInstance -ClassName Win32_Service -Filter "Name='$name'"
        $result = Invoke-CimMethod -InputObject $service -MethodName Change -Arguments @{ PathName = $ImagePath }
        if ($result.ReturnValue -ne 0) { throw 'Could not change the Sentinel service executable.' }
    }
    if ($Registration.Start -ne $Start) { Set-Service -Name $name -StartupType $startType }
}

$registration = Get-BootRegistration
if ($Mode -eq 'Clear') { Clear-BootPublication $registration; return }
$owned = if ($registration) { Get-Service -Name $name -ErrorAction Stop }
try {
    switch ($Mode) {
        'Capture' {
            if ($owned) {
                $owned.Refresh()
                [pscustomobject]@{
                    ImagePath = $registration.ImagePath
                    Start = [int]$registration.Start
                    WasRunning = $owned.Status -in @('Running', 'StartPending', 'ContinuePending')
                }
            }
        }
        'Stop' {
            if ($owned) { Set-BootRuntimeState $owned Stopped 30 }
        }
        'Register' {
            $directory = Get-Item -LiteralPath $folder
            $binary = Get-Item -LiteralPath $exe
            if (!$directory.PSIsContainer -or $binary.PSIsContainer -or
                ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
                ($binary.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
                throw 'Boot service requires the protected, non-redirected Sentinel installation directory.'
            }
            Set-BootRegistration $registration $command 2
            if (!$owned) { $owned = Get-Service -Name $name -ErrorAction Stop }
            Set-BootRuntimeState $owned Running 20
            $registered = Get-BootRegistration
            $owned.Refresh()
            if (!$registered -or $registered.ImagePath -ne $command -or $registered.Start -ne 2 -or $owned.Status -ne 'Running') {
                throw 'The requested Sentinel boot status service is not registered as an automatic, running service.'
            }
        }
        'Remove' {
            if ($owned) {
                Set-BootRuntimeState $owned Stopped 30
                $owned.Dispose()
                $owned = $null
                & $sc delete $name | Out-Null
                if ($LASTEXITCODE) { throw 'Could not remove the Sentinel boot status service.' }
            }
            if ($registration -or (Test-Path -LiteralPath $exe -PathType Leaf)) {
                Clear-BootPublication $registration
            }
        }
        'Restore' {
            if ($PreviousState) {
                if ($PreviousState.ImagePath -ne $command -and $PreviousState.ImagePath -ne $legacyCommand) {
                    throw 'Unexpected original Sentinel boot service path.'
                }
                Set-BootRegistration $registration $PreviousState.ImagePath $PreviousState.Start
                if ($PreviousState.WasRunning) {
                    if (!$owned) { $owned = Get-Service -Name $name -ErrorAction Stop }
                    Set-BootRuntimeState $owned Running 20
                }
            } elseif ($owned) {
                Set-BootRuntimeState $owned Stopped 30
                $owned.Dispose()
                $owned = $null
                & $sc delete $name | Out-Null
                if ($LASTEXITCODE) { throw 'Could not remove the newly created Sentinel boot status service.' }
            }
        }
    }
} finally {
    if ($owned) { $owned.Dispose() }
}
