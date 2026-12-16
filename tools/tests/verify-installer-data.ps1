# 仅运行数据清理测试壳：从生产脚本抽取目录保护与删除块，不含安装、注册表或进程操作。
param([Parameter(Mandatory)][string]$WorkDirectory)
$ErrorActionPreference = 'Stop'
$root = Split-Path (Split-Path $PSScriptRoot -Parent) -Parent
$compiler = Join-Path $root 'tools/nsis/ext/nsis-3.11/makensis.exe'
$nsi = [IO.File]::ReadAllText((Join-Path $root 'installer/Monitor.nsi')).Replace("`r`n", "`n")
$guard = [regex]::Match($nsi, '(?ms)^!macro RejectDirectoryAncestor .*?^!macroend$').Value
$release = [regex]::Match($nsi, '(?ms)^Function ReleaseInstallDesktopGuard$.*?^FunctionEnd$').Value
$blocks = [regex]::Matches($nsi, '(?ms)^  \$\{If\} \$DeleteData == "1"\n    ClearErrors\n    RMDir /r "\$\{DATA_DIR\}".*?^  \$\{EndIf\}$')
if (-not $guard -or -not $release -or $blocks.Count -ne 2) { throw '未找到生产目录保护、解锁函数或安装和卸载两处删除逻辑' }
$passed = 0
$work = [IO.Path]::GetFullPath($WorkDirectory)
New-Item -ItemType Directory -Path $work -Force | Out-Null
foreach ($stage in 'install','uninstall') {
    $deletion = if ($stage -eq 'install') { $blocks[0].Value } else { $blocks[1].Value }
    $helper = if ($stage -eq 'install') { "Var InstallDesktopGuard`n$release" } else { '' }
    # 只为测试壳添加静默确认，删除失败仍由退出码和数据标记判为失败。
    $deletion = [regex]::Replace($deletion, '(?m)^(\s*MessageBox .*)$', '$1 /SD IDOK')
    foreach ($case in @(
        @{ Name = 'keep'; Install = 'app'; Data = 'data'; Delete = 0; Block = $false },
        @{ Name = 'sibling-prefix'; Install = 'data2'; Data = 'data'; Delete = 0; Block = $false },
        @{ Name = 'remove'; Install = 'app'; Data = 'data'; Delete = 1; Block = $false },
        @{ Name = 'absent-data'; Install = 'app'; Data = 'data'; Delete = 1; Block = $false; Absent = $true },
        @{ Name = 'same-directory'; Install = 'data'; Data = 'data'; Delete = 0; Block = $true },
        @{ Name = 'case-insensitive'; Install = 'DATA'; Data = 'data'; Delete = 0; Block = $true },
        @{ Name = 'install-ancestor'; Install = 'tree'; Data = 'tree/data'; Delete = 0; Block = $true },
        @{ Name = 'data-ancestor'; Install = 'tree/app'; Data = 'tree'; Delete = 1; Block = $true },
        @{ Name = 'normalized-path'; Install = 'tree/app/..'; Data = 'tree/data'; Delete = 0; Block = $true }
    )) {
        # 每次使用新子目录；先核实绝对路径，测试壳中的递归删除仅可触及该目录。
        $caseDir = Join-Path $work ($stage + '-' + $case.Name + '-' + [Guid]::NewGuid().ToString('N'))
        $install = Join-Path $caseDir $case.Install
        $data = Join-Path $caseDir $case.Data
        if (-not [IO.Path]::GetFullPath($install).StartsWith($caseDir + '\', [StringComparison]::OrdinalIgnoreCase) -or
            -not [IO.Path]::GetFullPath($data).StartsWith($caseDir + '\', [StringComparison]::OrdinalIgnoreCase)) {
            throw '测试路径超出了独立用例目录'
        }
        New-Item -ItemType Directory -Path $caseDir -Force | Out-Null
        $marker = Join-Path $data 'preserve.txt'
        if (-not $case.Absent) {
            New-Item -ItemType Directory -Path $data -Force | Out-Null
            [IO.File]::WriteAllText($marker, 'must be retained unless explicitly selected')
        }
        $exe = Join-Path $caseDir 'data-test.exe'
        $script = @'
    Unicode true
    !include "LogicLib.nsh"
    !include "FileFunc.nsh"
    Name "Sentinel data boundary test"
    RequestExecutionLevel user
    SilentInstall silent
    OutFile "@EXE@"
    !define DATA_DIR "@DATA@"
    Var DeleteData
    @RELEASE@
    @GUARD@
    Section
      StrCpy $INSTDIR "@INSTALL@"
      StrCpy $DeleteData "@DELETE@"
      !insertmacro RejectDirectoryAncestor "$INSTDIR" "${DATA_DIR}"
      !insertmacro RejectDirectoryAncestor "${DATA_DIR}" "$INSTDIR"
    @DELETION@
    SectionEnd
'@
        $script = $script.Replace('@EXE@', $exe).Replace('@DATA@', $data).Replace('@INSTALL@', $install).
            Replace('@DELETE@', [string]$case.Delete).Replace('@GUARD@', $guard).Replace('@RELEASE@', $helper).Replace('@DELETION@', $deletion)
        $source = Join-Path $caseDir 'data-test.nsi'
        [IO.File]::WriteAllText($source, $script, [Text.UTF8Encoding]::new($true))
        & $compiler '/V2' $source
        if ($LASTEXITCODE -ne 0) { throw "编译测试壳失败：$($case.Name)" }
        $process = Start-Process -FilePath $exe -Wait -PassThru -WindowStyle Hidden
        $expectedCode = if ($case.Block) { 1 } else { 0 }
        $expectMarker = -not $case.Absent -and ($case.Block -or $case.Delete -eq 0)
        if ($process.ExitCode -ne $expectedCode -or (Test-Path -LiteralPath $marker) -ne $expectMarker) {
            throw "FAIL $($case.Name): exit=$($process.ExitCode), marker=$(Test-Path -LiteralPath $marker)"
        }
        $passed++
        Write-Output "PASS isolated $stage data boundary: $($case.Name)"
    }
}
Write-Output "RESULT passed=$passed, failed=0, skipped=0"
