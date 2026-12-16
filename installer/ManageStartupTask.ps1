param(
    [Parameter(Mandatory)]
    [ValidateSet('Register', 'Remove')]
    [string]$Mode,

    [Parameter(Mandatory)]
    [string]$TaskName,

    [Parameter(Mandatory)]
    [string]$ExecutableName
)

$ErrorActionPreference = 'Stop'

if ($Mode -eq 'Remove') {
    Get-ScheduledTask | Where-Object {
        $_.TaskPath -eq '\' -and $_.TaskName -eq $TaskName
    } | Unregister-ScheduledTask -Confirm:$false
    return
}

$account = [Security.Principal.WindowsIdentity]::GetCurrent().Name
$directory = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'Sentinel'
$executable = Join-Path $directory $ExecutableName
if (-not (Test-Path -LiteralPath $executable -PathType Leaf)) {
    throw "Sentinel executable not found: $executable"
}

$action = New-ScheduledTaskAction -Execute $executable -Argument '--startup' -WorkingDirectory $directory
$trigger = New-ScheduledTaskTrigger -AtLogOn -User $account
$principal = New-ScheduledTaskPrincipal -UserId $account -LogonType Interactive -RunLevel Highest
$settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries
Register-ScheduledTask -TaskName $TaskName -TaskPath '\' -Action $action -Trigger $trigger -Principal $principal -Settings $settings -Force | Out-Null
