param(
    [switch]$SkipVerify,
    [string]$OutputDirectory
)

$ErrorActionPreference = 'Stop'

$scriptRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$repoRoot = [System.IO.Path]::GetFullPath((Join-Path $scriptRoot '..'))
$repoPrefix = $repoRoot.TrimEnd('\') + '\'

$projectPath = Join-Path $repoRoot 'src\Monitor.App\Monitor.App.csproj'
$bootProjectPath = Join-Path $repoRoot 'src\Monitor.BootHost\Monitor.BootHost.csproj'
$publishDir = Join-Path $repoRoot 'artifacts\publish\Monitor'
$installerDir = Join-Path $repoRoot 'artifacts\installer'
$cloudflaredPath = Join-Path $repoRoot 'cloudflared.exe'
$pawnIoPath = Join-Path $scriptRoot 'vendor\PawnIO_setup-2.2.0.exe'
$pawnIoSha256 = '1F519A22E47187F70A1379A48CA604981C4FCF694F4E65B734AAA74A9FBA3032'
$nsiPath = Join-Path $scriptRoot 'Monitor.nsi'

function Assert-WorkspacePath([string]$path) {
    $fullPath = [System.IO.Path]::GetFullPath($path)
    if (-not $fullPath.StartsWith($repoPrefix, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw "Refusing to touch path outside workspace: $fullPath"
    }
}

$isolatedRoot = $null
if ($OutputDirectory) {
    $target = if ([System.IO.Path]::IsPathRooted($OutputDirectory)) { $OutputDirectory } else { Join-Path $repoRoot $OutputDirectory }
    $isolatedRoot = [System.IO.Path]::GetFullPath($target)
    Assert-WorkspacePath $isolatedRoot
    if (Test-Path -LiteralPath $isolatedRoot) {
        throw "Output directory already exists: $isolatedRoot"
    }
    $publishDir = Join-Path $isolatedRoot 'publish'
    $installerDir = Join-Path $isolatedRoot 'installer'
}
Assert-WorkspacePath $publishDir
Assert-WorkspacePath $installerDir

if (-not (Test-Path $projectPath)) {
    throw "Project file not found: $projectPath"
}
$appVersion = ([xml](Get-Content -LiteralPath $projectPath -Raw -Encoding UTF8)).Project.PropertyGroup.Version

if (-not (Test-Path $cloudflaredPath)) {
    throw "cloudflared.exe not found: $cloudflaredPath"
}

if (-not (Test-Path -LiteralPath $pawnIoPath)) {
    throw "Official PawnIO installer not found: $pawnIoPath"
}
if ((Get-FileHash -LiteralPath $pawnIoPath -Algorithm SHA256).Hash -ne $pawnIoSha256) {
    throw 'PawnIO installer SHA-256 mismatch; do not build with an unverified installer.'
}

if (-not $SkipVerify) {
    Write-Host ''
    Write-Host 'Verification gate: build + acceptance checks (tools/ci-gate.ps1)'
    # 4.7.26：4.7.25 起程序清单要求管理员，非提权会话连 Stop-Process 都做不了
    # （Access is denied），所以验收必须在提权上下文里跑，否则一律假失败。
    $gateScript = Join-Path $repoRoot 'tools\ci-gate.ps1'
    $principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
    $isAdmin = $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
    if ($isAdmin) {
        & powershell -NoProfile -ExecutionPolicy Bypass -File $gateScript
        if ($LASTEXITCODE -ne 0) {
            throw 'Verification gate failed, installer not built. Re-run with -SkipVerify only if you really mean to ship untested.'
        }
    }
    else {
        Write-Host 'Not elevated: relaunching the gate with administrative rights...'
        $proc = Start-Process powershell -Verb RunAs -PassThru -Wait -ArgumentList @(
            '-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', $gateScript)
        if ($proc.ExitCode -ne 0) {
            throw 'Verification gate failed (run elevated), installer not built.'
        }
    }
}

if ($isolatedRoot) {
    New-Item -ItemType Directory -Path $isolatedRoot | Out-Null
}
elseif (Test-Path $publishDir) {
    Remove-Item -LiteralPath $publishDir -Recurse -Force
}

New-Item -ItemType Directory -Path $publishDir -Force | Out-Null
New-Item -ItemType Directory -Path $installerDir -Force | Out-Null

Write-Host "Publishing self-contained win-x64 build..."
& dotnet publish $projectPath `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishSingleFile=false `
    -p:SatelliteResourceLanguages=zh-Hans `
    -p:DebugType=None `
    -p:DebugSymbols=false `
    -o $publishDir

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed"
}

Write-Host "Publishing the separate Windows service entry point..."
& dotnet publish $bootProjectPath -c Release -r win-x64 --self-contained true "-p:Version=$appVersion" -p:PublishSingleFile=false -p:SatelliteResourceLanguages=zh-Hans -p:DebugType=None -p:DebugSymbols=false -o $publishDir
if ($LASTEXITCODE -ne 0 -or !(Test-Path -LiteralPath (Join-Path $publishDir 'Sentinel.BootHost.exe'))) {
    throw "Sentinel boot host publish failed"
}

if (-not (Test-Path (Join-Path $publishDir 'cloudflared.exe'))) {
    Copy-Item -LiteralPath $cloudflaredPath -Destination (Join-Path $publishDir 'cloudflared.exe') -Force
}

$makerCandidates = @()
$makerCommand = Get-Command makensis.exe -ErrorAction SilentlyContinue
if ($makerCommand) { $makerCandidates += $makerCommand.Source }
$makerCandidates += @(
    (Join-Path $repoRoot 'tools/nsis/ext/nsis-3.11/makensis.exe'),
    (Join-Path ${env:ProgramFiles(x86)} 'NSIS/makensis.exe'),
    (Join-Path $env:ProgramFiles 'NSIS/makensis.exe')
)

$makerPath = $makerCandidates | Where-Object { $_ -and (Test-Path -LiteralPath $_) } | Select-Object -First 1
if (-not $makerPath) {
    throw "NSIS (makensis.exe) not found. Expected tools/nsis/ext/nsis-3.11/makensis.exe or an installed NSIS."
}

Write-Host "Compiling installer (NSIS)..."
& $makerPath -V2 "-DAPP_VERSION=$appVersion" "-DPUBLISH_DIR=$publishDir" "-DOUT_DIR=$installerDir" "-DOUT_FILE=Sentinel-Setup-$appVersion-x64.exe" $nsiPath

if ($LASTEXITCODE -ne 0) {
    throw "NSIS compile failed"
}

$setupPath = Join-Path $installerDir "Sentinel-Setup-$appVersion-x64.exe"
if (-not (Test-Path $setupPath)) {
    throw "Installer not generated: $setupPath"
}

Write-Host "Installer created: $setupPath"
$sha256 = (Get-FileHash -LiteralPath $setupPath -Algorithm SHA256).Hash.ToLowerInvariant()
$checksumFile = $setupPath + '.sha256'
$checksumLine = $sha256 + ' *' + [System.IO.Path]::GetFileName($setupPath) + [Environment]::NewLine
[System.IO.File]::WriteAllText($checksumFile, $checksumLine, [System.Text.UTF8Encoding]::new($false))
Write-Host "Checksum created: $checksumFile"
Write-Host ('Authenticode status: ' + (Get-AuthenticodeSignature -LiteralPath $setupPath).Status)
