from pathlib import Path
import os
import re
import subprocess
import sys

root = Path(__file__).resolve().parents[3]
source = (root / 'installer/Monitor.nsi').read_text(encoding='utf-8-sig').replace('\r\n', '\n')
match = re.search(r'(?ms)^Section /o "PawnIO.*?" SEC_PAWNIO\n(.*?)^SectionEnd$', source)
assert match, 'production PawnIO section missing or no longer optional'
section = match.group(1)
detect = re.search(r'(?ms)^Function DetectPawnIO\n(.*?)^FunctionEnd$', source).group(1)
init = re.search(r'(?ms)^Function \.onInit\n(.*?)^FunctionEnd$', source).group(1)
assert detect.count('ReadRegStr') == 3 and 'SetRegView 64' in detect and 'SetRegView 32' in detect
assert detect.rfind('SetRegView 32') > detect.rfind('SetRegView 64'), 'restore original 32-bit registry view'
assert 'Call DetectPawnIO' in init and 'SectionSetFlags ${SEC_PAWNIO} ${SF_RO}' in init
uninstall = source[source.index('Function un.onInit'):source.index('Function .onInit')]
assert 'PawnIO' not in uninstall, 'Sentinel uninstall must not remove the shared driver'
assert 'PawnIO_setup-2.2.0.exe' in section and "-install -silent" in section

output = Path(os.environ.get('SENTINEL_PAWNIO_TEST_OUTPUT', root / 'artifacts/review-pawnio/harness'))
output.mkdir(parents=True, exist_ok=True)
compiler = root / 'tools/nsis/ext/nsis-3.11/makensis.exe'
cases = [
    ('existing', 1, 1, '0', False, ['detect:1', 'skip', 'success'], 0),
    ('install_ok', 0, 1, '0', False, ['detect:0', 'exec', 'detect:1', 'success'], 0),
    ('missing_registration', 0, 0, '0', False, ['detect:0', 'exec', 'detect:0', 'missing-registration', 'failed'], 1),
    ('reboot_required', 0, 0, '3010', False, ['detect:0', 'exec', 'reboot', 'success'], 0),
    ('installer_error', 0, 0, '5', False, ['detect:0', 'exec', 'exit-error', 'failed'], 1),
    ('launch_failed', 0, 0, '0', True, ['detect:0', 'exec', 'launch-error', 'failed'], 1),
]

for name, before, after, exit_code, launch_failed, expected, expected_code in cases:
    trace = str(output / (name + '.trace'))
    exe = str(output / (name + '.exe'))
    harness = section
    harness = harness.replace('    File /oname=PawnIO_setup.exe "vendor\\PawnIO_setup-2.2.0.exe"', '    DetailPrint "stub payload"')
    original = '''    ExecWait '"$PLUGINSDIR\\PawnIO_setup.exe" -install -silent' $0'''
    assert harness.count(original) == 1
    fake = f'''    FileWrite $Trace "exec$\\r$\\n"
    StrCpy $SimPresent "{after}"
    StrCpy $0 "{exit_code}"
    {'SetErrors' if launch_failed else 'ClearErrors'}'''
    harness = harness.replace(original, fake)
    harness = harness.replace('    DetailPrint "检测到现有 PawnIO，跳过安装。"', '    FileWrite $Trace "skip$\\r$\\n"')
    for phrase, tag in [('无法启动 PawnIO', 'launch-error'), ('要求重启 Windows', 'reboot'), ('未检测到 PawnIO 安装登记', 'missing-registration'), ('PawnIO 安装失败', 'exit-error')]:
        lines = harness.splitlines()
        found = [i for i, line in enumerate(lines) if 'MessageBox ' in line and phrase in line]
        assert len(found) == 1, (name, phrase)
        lines[found[0]] = f'      FileWrite $Trace "{tag}$\\r$\\n"'
        harness = '\n'.join(lines) + '\n'
    script = f'''Unicode true
!include "LogicLib.nsh"
Name "PawnIO branch fixture"
OutFile "{exe}"
RequestExecutionLevel user
SilentInstall silent
Var PawnIoFound
Var SimPresent
Var Trace
Function .onInit
  FileOpen $Trace "{trace}" w
  StrCpy $SimPresent "{before}"
FunctionEnd
Function DetectPawnIO
  StrCpy $PawnIoFound $SimPresent
  FileWrite $Trace "detect:$PawnIoFound$\\r$\\n"
FunctionEnd
Section
{harness}
SectionEnd
Function .onInstSuccess
  FileWrite $Trace "success$\\r$\\n"
  FileClose $Trace
FunctionEnd
Function .onInstFailed
  FileWrite $Trace "failed$\\r$\\n"
  FileClose $Trace
FunctionEnd
'''
    script_file = output / (name + '.nsi')
    script_file.write_text(script, encoding='utf-8')
    build = subprocess.run([str(compiler), '-V2', str(script_file)], capture_output=True, text=True, errors='replace')
    if build.returncode != 0:
        print(build.stdout, build.stderr)
        raise RuntimeError(f'{name}: harness compilation failed')
    result = subprocess.run([exe, '/S'], capture_output=True, timeout=30)
    assert Path(trace).exists(), f'{name}: fixture trace missing; exit={result.returncode}, stderr={result.stderr!r}'
    lines = Path(trace).read_text(encoding='utf-8-sig').splitlines()
    ok = lines == expected and result.returncode == expected_code
    print(('PASS' if ok else 'FAIL'), name, lines, 'exit=', result.returncode)
    if not ok:
        sys.exit(1)
print(f'RESULT passed={len(cases)}, failed=0, skipped=0; production section with simulated external boundaries')
