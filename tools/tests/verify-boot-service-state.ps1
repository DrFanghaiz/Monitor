$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '..\..')).Path
$manager = Join-Path $repo 'installer\ManageBootStatus.ps1'
$tokens = $null
$errorsFound = $null
$ast = [System.Management.Automation.Language.Parser]::ParseFile($manager, [ref]$tokens, [ref]$errorsFound)
if ($errorsFound) { throw ($errorsFound -join [Environment]::NewLine) }
$helper = $ast.Find({ param($node) $node -is [System.Management.Automation.Language.FunctionDefinitionAst] -and $node.Name -eq 'Set-BootRuntimeState' }, $false)
. ([scriptblock]::Create($helper.Extent.Text))

$passed = 0
function Check([string]$Description, [bool]$PassedCheck) {
    if (!$PassedCheck) { throw "FAIL $Description" }
    $script:passed++
    "PASS $Description"
}

function New-Controller([string[]]$Samples) {
    $controller = [pscustomobject]@{
        Status = 'Unknown'
        Samples = [Collections.Generic.Queue[string]]::new($Samples)
        Calls = [Collections.Generic.List[string]]::new()
    }
    $controller | Add-Member ScriptMethod Refresh {
        if ($this.Samples.Count) { $this.Status = $this.Samples.Dequeue() }
    }
    $controller | Add-Member ScriptMethod Start { $this.Calls.Add('Start') }
    $controller | Add-Member ScriptMethod Stop { $this.Calls.Add('Stop') }
    $controller | Add-Member ScriptMethod Continue { $this.Calls.Add('Continue') }
    $controller | Add-Member ScriptMethod Dispose { }
    $controller
}

$controller = New-Controller @('StartPending', 'Running')
Set-BootRuntimeState $controller Running 2
Check 'StartPending settles without issuing another Start' ($controller.Calls.Count -eq 0)

$controller = New-Controller @('StopPending', 'Stopped')
Set-BootRuntimeState $controller Stopped 2
Check 'StopPending settles without issuing another Stop' ($controller.Calls.Count -eq 0)

$controller = New-Controller @('StopPending', 'Stopped', 'StartPending', 'Running')
Set-BootRuntimeState $controller Running 2
Check 'resume waits for StopPending then issues Start once' (($controller.Calls -join ',') -eq 'Start')

$controller = New-Controller @('StartPending', 'Running', 'StopPending', 'Stopped')
Set-BootRuntimeState $controller Stopped 2
Check 'stop waits for StartPending then issues Stop once' (($controller.Calls -join ',') -eq 'Stop')

& {
    $defaultDir = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) 'Sentinel'
    $legacy = '"' + (Join-Path $defaultDir 'Sentinel.App.exe') + '" --boot-status-service'
    $modern = '"' + (Join-Path $defaultDir 'Sentinel.BootHost.exe') + '"'
    $mockRegistration = [pscustomobject]@{ ImagePath = $modern; Start = 2; DeleteFlag = 1; Exists = $true; ReadsLeft = -1 }
    $mockController = New-Controller @('Stopped','StartPending','Running')
    $mockTrace = [Collections.Generic.List[string]]::new()
    function Test-Path {
        param([string]$LiteralPath)
        if ($LiteralPath -like 'HKLM:*') {
            if ($mockRegistration.ReadsLeft -eq 0) { return $false }
            if ($mockRegistration.ReadsLeft -gt 0) { $mockRegistration.ReadsLeft-- }
            return $mockRegistration.Exists
        }
        $LiteralPath -eq (Join-Path $defaultDir 'Sentinel.BootHost.exe')
    }
    function Get-ItemProperty { param([string]$LiteralPath); $mockRegistration }
    function Get-Service { param([string]$Name); $mockTrace.Add('GetService'); $mockController }
    function Get-CimInstance { param([string]$ClassName, [string]$Filter); [pscustomobject]@{ Name = 'SentinelBootStatus' } }
    function Invoke-CimMethod {
        param($InputObject, [string]$MethodName, [hashtable]$Arguments)
        $mockRegistration.ImagePath = $Arguments.PathName
        [pscustomobject]@{ ReturnValue = 0 }
    }
    function Set-Service {
        param([string]$Name, [string]$StartupType)
        if ($StartupType -ne 'Manual') { throw "Unexpected startup type $StartupType" }
        $mockRegistration.Start = 3
    }
    $pending = $false
    try { & $manager -Mode Capture }
    catch { $pending = $_.Exception.Message -match '1072' }
    Check 'pending deletion is rejected before a controller is opened' ($pending -and $mockTrace.Count -eq 0)
    $mockRegistration.DeleteFlag = 0
    & $manager -Mode Restore -PreviousState ([pscustomobject]@{ ImagePath = $legacy; Start = 3; WasRunning = $true })
    Check 'production restore restores ImagePath and startup type before resuming' (
        $mockRegistration.ImagePath -eq $legacy -and $mockRegistration.Start -eq 3 -and
        ($mockController.Calls -join ',') -eq 'Start')

    function Get-Item {
        param([string]$LiteralPath)
        [pscustomobject]@{ Attributes = [IO.FileAttributes]::Normal; PSIsContainer = $LiteralPath -eq $defaultDir }
    }
    $mockRegistration.ImagePath = $modern
    $mockRegistration.Start = 2
    $mockController = New-Controller @('Stopped','Running','Running')
    & $manager -Mode Register
    Check 'registration confirms the service is still automatic and running after startup' (
        $mockController.Status -eq 'Running' -and ($mockController.Calls -join ',') -eq 'Start')

    $mockRegistration.ReadsLeft = 1
    $mockController = New-Controller @('Stopped','Running','Running')
    $missing = $false
    try { & $manager -Mode Register }
    catch { $missing = $_.Exception.Message -match 'not registered as an automatic, running service' }
    Check 'registration fails if the service disappears after startup' $missing

    $mockRegistration.Exists = $false
    $mockTrace.Clear()
    function Start-Process {
        param([string]$FilePath, [string[]]$ArgumentList, [switch]$Wait, [switch]$PassThru, [string]$WindowStyle)
        $mockTrace.Add(($ArgumentList -join ' '))
        [pscustomobject]@{ ExitCode = 0 }
    }
    & $manager -Mode Remove
    Check 'removal can retry credential cleanup after the service registration is gone' (
        ($mockTrace -join ',') -eq '--clear-boot-status')
}

"RESULT passed=$passed, failed=0, skipped=0"
