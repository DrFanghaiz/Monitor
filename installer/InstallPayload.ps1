param(
    [Parameter(Mandatory)][string]$InstallDirectory,
    [Parameter(Mandatory)][string]$PayloadDirectory,
    [Parameter(Mandatory)][string]$BootServiceScript,
    [Parameter(Mandatory)][ValidateSet('Register', 'Remove')][string]$BootAction,
    [switch]$ClearBootPublication
)

$ErrorActionPreference = 'Stop'
$destination = [IO.Path]::GetFullPath($InstallDirectory).TrimEnd('\')
$source = (Resolve-Path -LiteralPath $PayloadDirectory).Path.TrimEnd('\')
$parent = Split-Path -Parent $destination
if (!$parent -or $destination -eq [IO.Path]::GetPathRoot($destination).TrimEnd('\') -or
    ($destination + '\').StartsWith($source + '\', [StringComparison]::OrdinalIgnoreCase) -or
    ($source + '\').StartsWith($destination + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Invalid install or staging directory.'
}
foreach ($name in @('Sentinel.App.exe', 'Sentinel.App.dll', 'Sentinel.App.deps.json', 'Sentinel.App.runtimeconfig.json',
                    'Sentinel.BootHost.exe', 'Sentinel.BootHost.dll', 'Sentinel.BootHost.deps.json', 'Sentinel.BootHost.runtimeconfig.json')) {
    if (!(Test-Path -LiteralPath (Join-Path $source $name) -PathType Leaf)) { throw "Missing payload file: $name" }
}

$backup = $destination + '.sentinel-previous'
$stage = $destination + '.sentinel-stage-' + [Guid]::NewGuid().ToString('N')
foreach ($candidate in @($stage, $backup)) {
    if ((Split-Path -Parent ([IO.Path]::GetFullPath($candidate))) -ne $parent) { throw 'Unsafe sibling path.' }
}
if (Test-Path -LiteralPath $backup) {
    if ((Test-Path -LiteralPath $destination) -or
        ((Get-Item -LiteralPath $backup).Attributes -band [IO.FileAttributes]::ReparsePoint) -or
        !(Test-Path -LiteralPath (Join-Path $backup 'Sentinel.App.exe') -PathType Leaf)) {
        throw "A previous installation rollback was retained at $backup. Inspect it before replacing this directory."
    }
    [IO.Directory]::Move($backup, $destination)
}
$hadDirectory = Test-Path -LiteralPath $destination -PathType Container
if ((Test-Path -LiteralPath $destination) -and (!$hadDirectory -or
    ((Get-Item -LiteralPath $destination).Attributes -band [IO.FileAttributes]::ReparsePoint))) {
    throw 'The install destination is redirected or is not a directory.'
}
if ($hadDirectory -and !(Test-Path -LiteralPath (Join-Path $destination 'Sentinel.App.exe') -PathType Leaf) -and
    (Get-ChildItem -LiteralPath $destination -Force | Select-Object -First 1)) {
    throw 'The install destination contains files from another application.'
}

function Remove-VerifiedSibling([string]$path) {
    if (!(Test-Path -LiteralPath $path)) { return }
    $resolved = (Resolve-Path -LiteralPath $path).Path
    if ($resolved -ne $path -or (Split-Path -Parent $resolved) -ne $parent -or
        ((Get-Item -LiteralPath $resolved).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Unsafe cleanup path: $resolved"
    }
    Remove-Item -LiteralPath $resolved -Recurse -Force
}

$previousService = $null
$serviceTouched = $false
$oldMoved = $false
$newMoved = $false
try {
    New-Item -ItemType Directory -Path $stage -Force | Out-Null
    Get-ChildItem -LiteralPath $source -Force | ForEach-Object {
        Copy-Item -LiteralPath $_.FullName -Destination $stage -Recurse -Force
    }
    $previousService = & $BootServiceScript -Mode Capture
    if ($previousService) {
        $serviceTouched = $true
        & $BootServiceScript -Mode Stop
    }
    if ($hadDirectory) {
        Get-ChildItem -LiteralPath $destination -Filter 'boot-status*.log' -File | ForEach-Object {
            Copy-Item -LiteralPath $_.FullName -Destination $stage
        }
        [IO.Directory]::Move($destination, $backup)
        $oldMoved = $true
    }
    [IO.Directory]::Move($stage, $destination)
    $newMoved = $true
    $serviceTouched = $true
    & $BootServiceScript -Mode $BootAction
    if ($ClearBootPublication -and $BootAction -eq 'Register') {
        # The installer holds the desktop guard, so the new service cannot publish while its old credentials remain.
        & $BootServiceScript -Mode Clear
    }
} catch {
    $failure = $_
    $rollbackErrors = @()
    if ($newMoved) {
        try { & $BootServiceScript -Mode Stop }
        catch { $rollbackErrors += "Could not stop the replacement service: $_" }
    }
    $filesRestored = $false
    try {
        if ($newMoved) { [IO.Directory]::Move($destination, $stage) }
        if ($oldMoved) { [IO.Directory]::Move($backup, $destination) }
        $filesRestored = $true
    } catch {
        $rollbackErrors += "Could not restore the old program directory. Previous files may remain at $backup. $_"
    }
    if ($serviceTouched -and $filesRestored) {
        try { & $BootServiceScript -Mode Restore -PreviousState $previousService }
        catch { $rollbackErrors += "Could not restore the previous boot service: $_" }
    }
    if ($rollbackErrors.Count -gt 0) {
        throw "Installation failed. $failure. $($rollbackErrors -join ' ')"
    }
    throw $failure
} finally {
    try { Remove-VerifiedSibling $stage } catch { Write-Warning $_.Exception.Message }
}
if ($oldMoved) {
    try { Remove-VerifiedSibling $backup } catch { Write-Warning "Previous files retained at $backup. $($_.Exception.Message)" }
}
