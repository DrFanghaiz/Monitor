# -*- coding: utf-8 -*-
; Sentinel 安装程序（NSIS / MUI2）
; 与常见国产安装包一致的向导：欢迎页 → 选择安装位置 → 数据设置 → 附加任务 → 安装 → 完成。
; Build with build-installer.ps1, which supplies the project version.
; The installer invokes 64-bit PowerShell through Sysnative, which is exposed to 32-bit processes.
Target x86-unicode
Unicode true

!include "MUI2.nsh"
!include "LogicLib.nsh"
!include "nsDialogs.nsh"
!include "FileFunc.nsh"
!include "Sections.nsh"

;--------------------------------------------------------------
; 可由命令行 /D 覆盖的参数
;--------------------------------------------------------------
!ifndef APP_VERSION
  !error "APP_VERSION must come from Monitor.App.csproj via build-installer.ps1."
!endif
!ifndef PUBLISH_DIR
  !define PUBLISH_DIR "..\artifacts\publish\Monitor"
!endif
!ifndef OUT_DIR
  !define OUT_DIR "..\artifacts\installer"
!endif
!ifndef OUT_FILE
  !define OUT_FILE "Sentinel-Setup-${APP_VERSION}-x64.exe"
!endif

!define PRODUCT_NAME "Sentinel"
!define APP_EXE "Sentinel.App.exe"
!define DATA_DIR "$APPDATA\Monitor"   ; SetShellVarContext all 下 $APPDATA == C:\ProgramData
!define UNINST_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\Sentinel"
!define RUN_KEY "Software\Microsoft\Windows\CurrentVersion\Run"
!define STARTUP_TASK "Sentinel - Logon"
!define BOOT_SERVICE "SentinelBootStatus"
!define STARTUP_POWERSHELL "$WINDIR\Sysnative\WindowsPowerShell\v1.0\powershell.exe"
!define PAWNIO_UNINST_KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO"

Name "${PRODUCT_NAME} ${APP_VERSION}"
OutFile "${OUT_DIR}\${OUT_FILE}"
InstallDir "$PROGRAMFILES64\Sentinel"
InstallDirRegKey HKLM "${UNINST_KEY}" "InstallLocation"
RequestExecutionLevel admin
SetCompressor /SOLID zlib
ShowInstDetails nevershow
ShowUninstDetails nevershow
XPStyle on

;--------------------------------------------------------------
; 向导外观
;--------------------------------------------------------------
!define MUI_WELCOMEPAGE_TITLE "安装 Sentinel ${APP_VERSION}"
!define MUI_WELCOMEPAGE_TEXT "配置桌面监测与公网状态页。$\r$\n$\r$\n覆盖安装时，向导会尝试自动退出正在运行的 Sentinel，并备份本机配置与历史记录。$\r$\n$\r$\n点击「下一步」选择安装位置。"
!define MUI_ABORTWARNING
!define MUI_ICON "..\src\Monitor.App\Assets\monitor-icon.ico"
!define MUI_UNICON "..\src\Monitor.App\Assets\monitor-icon.ico"
!define MUI_WELCOMEFINISHPAGE_BITMAP "assets\welcome.bmp"
!define MUI_UNWELCOMEFINISHPAGE_BITMAP "assets\welcome.bmp"
!define MUI_HEADERIMAGE
!define MUI_HEADERIMAGE_BITMAP "assets\header.bmp"
!define MUI_HEADERIMAGE_RIGHT
!define MUI_FINISHPAGE_RUN "$INSTDIR\${APP_EXE}"
!define MUI_FINISHPAGE_RUN_TEXT "立即启动 Sentinel"
!define MUI_FINISHPAGE_RUN_FUNCTION LaunchSentinel
!define MUI_FINISHPAGE_NOREBOOTSUPPORT
!define MUI_FINISHPAGE_TITLE "Sentinel ${APP_VERSION} 已安装"
!define MUI_FINISHPAGE_TEXT "启动 Sentinel 后，可在「设置 → 访问与公网」查看开机恢复配置。$\r$\n$\r$\n覆盖安装时，Sentinel 会检查本地监测和公网访问。"

!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_DIRECTORY
Page custom DataPageCreate DataPageLeave
Page custom InstallOptionsCreate SaveInstallOptions
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH

!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES

!insertmacro MUI_LANGUAGE "SimpChinese"

;--------------------------------------------------------------
; 变量
;--------------------------------------------------------------
Var DataRadioKeep
Var DataRadioRemove
Var DeleteData
Var PawnIoFound
Var UpgradeInstall
Var InstallBootAction
Var InstallDesktopGuard
Var ClearBootPublicationArg
Var StartupChoice
Var BootChoice
Var EnableBootService
Var DesktopChoice
Var PawnIoChoice

;--------------------------------------------------------------
; 数据设置页
;--------------------------------------------------------------
Function DataPageCreate
  !insertmacro MUI_HEADER_TEXT "本机数据" "覆盖升级时建议保留数据。"
  nsDialogs::Create 1018
  Pop $0
  ${If} $0 == error
    Abort
  ${EndIf}

  ${NSD_CreateRadioButton} 0 8u 100% 14u "保留已有数据（推荐）"
  Pop $DataRadioKeep
  ${NSD_CreateLabel} 12u 25u 94% 24u "保留历史记录、设置和备份，安装完成后继续使用。"
  Pop $1
  ${NSD_CreateRadioButton} 0 58u 100% 14u "清空数据并重新设置"
  Pop $DataRadioRemove
  ${NSD_CreateLabel} 12u 75u 94% 26u "删除本机历史记录、设置和备份。继续前需要再次确认。"
  Pop $1

  ${If} $DeleteData == "1"
    ${NSD_Check} $DataRadioRemove
  ${Else}
    ${NSD_Check} $DataRadioKeep
  ${EndIf}
  nsDialogs::Show
FunctionEnd

Function DataPageLeave
  StrCpy $DeleteData "0"
  ${NSD_GetState} $DataRadioRemove $0
  ${If} $0 == ${BST_CHECKED}
    MessageBox MB_YESNO|MB_DEFBUTTON2 "将删除 C:\ProgramData\Monitor 中的全部数据（历史记录、配置和备份），删除后无法恢复。$\r$\n$\r$\n是否继续？" IDYES +2
    Abort
    StrCpy $DeleteData "1"
  ${EndIf}
FunctionEnd

; 数据清理与程序清理不能指向同一目录树（也覆盖旧版本保存的自定义安装位置）。
!macro RejectDirectoryAncestor ANCESTOR DESCENDANT
  ; Win32 规范化允许目录尚不存在；末尾分隔符避免把 data2 当成 data 的子目录。
  System::Call 'kernel32::GetFullPathNameW(w "${ANCESTOR}\", i ${NSIS_MAX_STRLEN}, w .r0, p 0) i .r2'
  System::Call 'kernel32::GetFullPathNameW(w "${DESCENDANT}\", i ${NSIS_MAX_STRLEN}, w .r1, p 0) i .r3'
  ${If} $2 == 0
  ${OrIf} $3 == 0
  ${OrIf} $2 >= ${NSIS_MAX_STRLEN}
  ${OrIf} $3 >= ${NSIS_MAX_STRLEN}
    MessageBox MB_OK|MB_ICONSTOP "无法解析安装或数据目录，已中止本次操作。" /SD IDOK
    SetErrorLevel 1
    Abort
  ${EndIf}
  StrLen $2 $0
  StrCpy $1 $1 $2
  ${If} $0 == $1
    MessageBox MB_OK|MB_ICONSTOP "安装目录和数据目录不能相同或互相包含。为避免误删，已中止本次操作。$\r$\n请将程序安装到独立目录（例如 C:\Program Files\Sentinel）。" /SD IDOK
    SetErrorLevel 1
    Abort
  ${EndIf}
!macroend

Function DetectPawnIO
  StrCpy $PawnIoFound "0"
  SetRegView 64
  ClearErrors
  ReadRegStr $0 HKLM "${PAWNIO_UNINST_KEY}" "DisplayVersion"
  ${IfNot} ${Errors}
    StrCpy $PawnIoFound "1"
  ${EndIf}
  ClearErrors
  ReadRegStr $0 HKLM "SYSTEM\CurrentControlSet\Services\PawnIO" "ImagePath"
  ${IfNot} ${Errors}
    StrCpy $PawnIoFound "1"
  ${EndIf}
  SetRegView 32
  ClearErrors
  ReadRegStr $0 HKLM "${PAWNIO_UNINST_KEY}" "DisplayVersion"
  ${IfNot} ${Errors}
    StrCpy $PawnIoFound "1"
  ${EndIf}
FunctionEnd

;--------------------------------------------------------------
; 安装
;--------------------------------------------------------------
!macro ApplyStartupTask MODE ERROR_TEXT
  InitPluginsDir
  ClearErrors
  File "/oname=$PLUGINSDIR\SentinelStartup.ps1" "ManageStartupTask.ps1"
  ${If} ${Errors}
    DetailPrint "无法提取 Sentinel 登录自启脚本。"
    MessageBox MB_OK|MB_ICONSTOP "${ERROR_TEXT}。无法提取自启脚本。" /SD IDOK
    SetErrorLevel 1
    Abort
  ${EndIf}

  nsExec::ExecToStack '"${STARTUP_POWERSHELL}" -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "$PLUGINSDIR\SentinelStartup.ps1" -Mode ${MODE} -TaskName "${STARTUP_TASK}" -ExecutableName "${APP_EXE}"'
  Pop $0
  Pop $1
  ${If} $0 != "0"
    DetailPrint "$1"
    MessageBox MB_OK|MB_ICONSTOP "${ERROR_TEXT}（$0）。" /SD IDOK
    SetErrorLevel 1
    Abort
  ${EndIf}
!macroend

!macro ApplyBootStatus MODE ERROR_TEXT
  InitPluginsDir
  ClearErrors
  File "/oname=$PLUGINSDIR\SentinelBootStatus.ps1" "ManageBootStatus.ps1"
  ${If} ${Errors}
    MessageBox MB_OK|MB_ICONSTOP "${ERROR_TEXT}。" /SD IDOK
    SetErrorLevel 1
    Abort
  ${EndIf}
  nsExec::ExecToStack '"${STARTUP_POWERSHELL}" -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "$PLUGINSDIR\SentinelBootStatus.ps1" -Mode ${MODE}'
  Pop $0
  Pop $1
  ${If} $0 != "0"
    DetailPrint "$1"
    MessageBox MB_OK|MB_ICONSTOP "${ERROR_TEXT}（$0）。$\r$\n$1" /SD IDOK
    SetErrorLevel 1
    Abort
  ${EndIf}
!macroend

!macro DefineAcquireDesktopGuard PREFIX
Function ${PREFIX}AcquireDesktopGuard
  waitForDesktopExit:
  System::Call 'kernel32::SetLastError(i 0)'
  System::Call 'kernel32::CreateMutexW(p 0, i 0, w "Global\Sentinel.App.SingleInstance") p .r0 ?e'
  Pop $1
  ${If} $0 != 0
  ${AndIf} $1 != 183
    Return
  ${EndIf}
  ${If} $0 != 0
    System::Call 'kernel32::CloseHandle(p r0)'
  ${ElseIf} $1 != 5
    MessageBox MB_OK|MB_ICONSTOP "无法确认 Sentinel 已退出（错误 $1）。" /SD IDOK
    SetErrorLevel 1
    Abort
  ${EndIf}
  MessageBox MB_RETRYCANCEL|MB_ICONEXCLAMATION "请在 Windows 托盘菜单选择「退出 Sentinel」，等程序正常退出后点击重试。" /SD IDCANCEL IDRETRY waitForDesktopExit
  SetErrorLevel 1
  Abort
FunctionEnd
!macroend

!insertmacro DefineAcquireDesktopGuard ""
!insertmacro DefineAcquireDesktopGuard "un."

Function ReleaseInstallDesktopGuard
  ${If} $InstallDesktopGuard != ""
    System::Call 'kernel32::CloseHandle(p $InstallDesktopGuard)'
    StrCpy $InstallDesktopGuard ""
  ${EndIf}
FunctionEnd

Function LaunchSentinel
  ${If} $UpgradeInstall == "1"
    Exec '"$INSTDIR\${APP_EXE}" --verify-upgrade'
  ${Else}
    Exec '"$INSTDIR\${APP_EXE}"'
  ${EndIf}
FunctionEnd

Section "-Sentinel" SEC_MAIN
  !insertmacro RejectDirectoryAncestor "$INSTDIR" "${DATA_DIR}"
  !insertmacro RejectDirectoryAncestor "${DATA_DIR}" "$INSTDIR"
  Call ValidateStartupDirectory
  Call SelectBootAction
  StrCpy $UpgradeInstall "0"
  ${If} ${FileExists} "$INSTDIR\${APP_EXE}"
  ${OrIf} ${FileExists} "${DATA_DIR}\config.json"
  ${OrIf} ${FileExists} "${DATA_DIR}\monitor.db"
    StrCpy $UpgradeInstall "1"
  ${EndIf}

  ; 从临时目录运行新版备份逻辑，旧程序与数据此时都还没有被覆盖。
  InitPluginsDir
  ClearErrors
  SetOutPath "$PLUGINSDIR\SentinelPayload"
  File /r "${PUBLISH_DIR}\*.*"
  ${If} ${Errors}
    MessageBox MB_OK|MB_ICONSTOP "无法准备安装文件，已中止安装。" /SD IDOK
    SetErrorLevel 1
    Abort
  ${EndIf}

  sentinelPrepareUpgrade:
  DetailPrint "正在退出 Sentinel 并准备升级前备份…"
  nsExec::ExecToStack '"$PLUGINSDIR\SentinelPayload\${APP_EXE}" --prepare-upgrade "$INSTDIR\${APP_EXE}"'
  Pop $0
  Pop $1
  ${If} $0 == "2"
    DetailPrint "$1"
    MessageBox MB_RETRYCANCEL|MB_ICONEXCLAMATION "Sentinel 仍在运行。请在 Windows 托盘菜单选择「退出 Sentinel」，再点击重试。$\r$\n$1" /SD IDCANCEL IDRETRY sentinelPrepareUpgrade
    SetErrorLevel 1
    Abort
  ${ElseIf} $0 != "0"
    DetailPrint "$1"
    MessageBox MB_OK|MB_ICONSTOP "升级前备份未完成（$0），已中止安装。$\r$\n$1" /SD IDOK
    SetErrorLevel 1
    Abort
  ${EndIf}

  ; 同盘换位与开机服务切换共用回滚，成功后才写入新版登记。
  SetOutPath "$PLUGINSDIR"
  ClearErrors
  File /oname=SentinelInstallPayload.ps1 "InstallPayload.ps1"
  File /oname=SentinelBootStatus.ps1 "ManageBootStatus.ps1"
  ${If} ${Errors}
    MessageBox MB_OK|MB_ICONSTOP "无法准备程序换位，已中止安装。" /SD IDOK
    SetErrorLevel 1
    Abort
  ${EndIf}
  Call AcquireDesktopGuard
  StrCpy $InstallDesktopGuard $0
  StrCpy $ClearBootPublicationArg ""
  ${If} $DeleteData == "1"
  ${AndIf} $INSTDIR == "$PROGRAMFILES64\Sentinel"
    ; 开机服务发现此互斥体时保持空闲，直到旧凭据和旧数据清理完成。
    StrCpy $ClearBootPublicationArg "-ClearBootPublication"
  ${EndIf}
  nsExec::ExecToStack '"${STARTUP_POWERSHELL}" -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "$PLUGINSDIR\SentinelInstallPayload.ps1" -InstallDirectory "$INSTDIR" -PayloadDirectory "$PLUGINSDIR\SentinelPayload" -BootServiceScript "$PLUGINSDIR\SentinelBootStatus.ps1" -BootAction "$InstallBootAction" $ClearBootPublicationArg'
  Pop $0
  Pop $1
  ${If} $0 != "0"
    Call ReleaseInstallDesktopGuard
    DetailPrint "$1"
    MessageBox MB_OK|MB_ICONSTOP "未能完成程序和开机服务切换。$\r$\n$1" /SD IDOK
    SetErrorLevel 1
    Abort
  ${EndIf}
  SetOutPath "$INSTDIR"

  ${If} $DeleteData == "1"
    ClearErrors
    RMDir /r "${DATA_DIR}"
    ${If} ${Errors}
      Call ReleaseInstallDesktopGuard
      MessageBox MB_OK|MB_ICONSTOP "未能完全删除本机数据，请关闭占用文件的程序后重试。"
      SetErrorLevel 1
      Abort
    ${EndIf}
  ${EndIf}
  Call ReleaseInstallDesktopGuard

  Delete "$DESKTOP\卸载 Sentinel.lnk"
  WriteUninstaller "$INSTDIR\uninstall.exe"

  CreateDirectory "$SMPROGRAMS\Sentinel"
  CreateShortcut "$SMPROGRAMS\Sentinel\Sentinel.lnk" "$INSTDIR\${APP_EXE}"
  CreateShortcut "$SMPROGRAMS\Sentinel\卸载 Sentinel.lnk" "$INSTDIR\uninstall.exe"

  WriteRegStr HKLM "${UNINST_KEY}" "DisplayName" "${PRODUCT_NAME}"
  WriteRegStr HKLM "${UNINST_KEY}" "DisplayVersion" "${APP_VERSION}"
  WriteRegStr HKLM "${UNINST_KEY}" "DisplayIcon" "$INSTDIR\${APP_EXE}"
  WriteRegStr HKLM "${UNINST_KEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKLM "${UNINST_KEY}" "UninstallString" '"$INSTDIR\uninstall.exe"'
  WriteRegStr HKLM "${UNINST_KEY}" "QuietUninstallString" '"$INSTDIR\uninstall.exe" /S'
  WriteRegDWORD HKLM "${UNINST_KEY}" "BootServiceRequested" $EnableBootService
  WriteRegDWORD HKLM "${UNINST_KEY}" "NoModify" 1
  WriteRegDWORD HKLM "${UNINST_KEY}" "NoRepair" 1
  ${GetSize} "$INSTDIR" "/S=0K" $0 $1 $2
  IntFmt $0 "0x%08X" $0
  WriteRegDWORD HKLM "${UNINST_KEY}" "EstimatedSize" "$0"
SectionEnd

Section "登录 Windows 后静默启动 Sentinel" SEC_STARTUP
SectionEnd

Function SelectBootAction
  ${If} $EnableBootService == ${BST_CHECKED}
    StrCpy $InstallBootAction "Register"
  ${Else}
    StrCpy $InstallBootAction "Remove"
  ${EndIf}
FunctionEnd

Section "-应用自启设置"
  ${If} ${SectionIsSelected} ${SEC_STARTUP}
    ; 带管理员权限的任务只指向系统保护的默认安装路径。
    !insertmacro ApplyStartupTask Register "无法创建 Sentinel 登录自启任务"
    WriteRegDWORD HKLM "${UNINST_KEY}" "SilentStartup" 1
  ${Else}
    !insertmacro ApplyStartupTask Remove "无法移除 Sentinel 登录自启任务"
    WriteRegDWORD HKLM "${UNINST_KEY}" "SilentStartup" 0
  ${EndIf}
  DeleteRegValue HKLM "${RUN_KEY}" "Sentinel"
SectionEnd

Section "创建桌面快捷方式" SEC_DESKTOP
  CreateShortcut "$DESKTOP\Sentinel.lnk" "$INSTDIR\${APP_EXE}"
SectionEnd

Section /o "PawnIO 驱动（可选）" SEC_PAWNIO
  ; A second check avoids replacing a driver installed after the wizard opened.
  Call DetectPawnIO
  ${If} $PawnIoFound == "1"
    DetailPrint "检测到现有 PawnIO，跳过安装。"
  ${Else}
    InitPluginsDir
    SetOutPath "$PLUGINSDIR"
    File /oname=PawnIO_setup.exe "vendor\PawnIO_setup-2.2.0.exe"
    ClearErrors
    ExecWait '"$PLUGINSDIR\PawnIO_setup.exe" -install -silent' $0
    ${If} ${Errors}
      MessageBox MB_OK|MB_ICONEXCLAMATION "Sentinel 已安装，但无法启动 PawnIO 安装程序。CPU 等传感器可能不可用。" /SD IDOK
      SetErrorLevel 1
      Abort
    ${EndIf}
    ${If} $0 == 3010
      MessageBox MB_OK|MB_ICONINFORMATION "PawnIO 安装程序要求重启 Windows。请在方便时手动重启，再检查传感器读数。" /SD IDOK
    ${ElseIf} $0 == 0
      Call DetectPawnIO
      ${If} $PawnIoFound != "1"
        MessageBox MB_OK|MB_ICONEXCLAMATION "Sentinel 已安装，但未检测到 PawnIO 安装登记。请检查驱动安装情况。" /SD IDOK
        SetErrorLevel 1
        Abort
      ${EndIf}
    ${Else}
      MessageBox MB_OK|MB_ICONEXCLAMATION "Sentinel 已安装，但 PawnIO 安装失败（退出代码 $0）。CPU 等传感器可能不可用。" /SD IDOK
      SetErrorLevel 1
      Abort
    ${EndIf}
  ${EndIf}
SectionEnd

!macro InstallOption CONTROL TOP DESCRIPTION_TOP TITLE DESCRIPTION
  ${NSD_CreateCheckbox} 0 ${TOP} 100% 14u "${TITLE}"
  Pop ${CONTROL}
  ${NSD_OnClick} ${CONTROL} OnInstallOptionClick
  ${NSD_CreateLabel} 12u ${DESCRIPTION_TOP} 94% 15u "${DESCRIPTION}"
  Pop $0
!macroend

!macro InstallSectionOption SECTION CONTROL TOP DESCRIPTION_TOP TITLE DESCRIPTION
  !insertmacro InstallOption ${CONTROL} ${TOP} ${DESCRIPTION_TOP} "${TITLE}" "${DESCRIPTION}"
  ${If} ${SectionIsSelected} ${SECTION}
    ${NSD_Check} ${CONTROL}
  ${EndIf}
!macroend

Function InstallOptionsCreate
  !insertmacro MUI_HEADER_TEXT "启动与桌面选项" "按这台电脑的使用方式选择。"
  nsDialogs::Create 1018
  Pop $0
  ${If} $0 == error
    Abort
  ${EndIf}
  !insertmacro InstallSectionOption ${SEC_STARTUP} $StartupChoice 2u 17u "登录后自动启动 Sentinel" "登录 Windows 后，在托盘启动监测。需要使用默认安装目录。"
  !insertmacro InstallOption $BootChoice 34u 49u "无人登录时恢复公网状态页" "重启后无需登录即可发布状态页。需要默认安装目录和固定域名。"
  ${NSD_SetState} $BootChoice $EnableBootService
  !insertmacro InstallSectionOption ${SEC_DESKTOP} $DesktopChoice 66u 81u "创建桌面快捷方式" "从桌面打开 Sentinel 控制台。"
  ${If} $PawnIoFound == "1"
    !insertmacro InstallSectionOption ${SEC_PAWNIO} $PawnIoChoice 98u 113u "PawnIO 驱动（已安装）" "保留当前驱动。"
    EnableWindow $PawnIoChoice 0
  ${Else}
    !insertmacro InstallSectionOption ${SEC_PAWNIO} $PawnIoChoice 98u 113u "安装 PawnIO 传感器驱动" "读取部分 CPU 温度、频率和功耗数据。"
  ${EndIf}
  nsDialogs::Show
FunctionEnd

!macro SaveInstallOption CONTROL SECTION
  ${NSD_GetState} ${CONTROL} $0
  ${If} $0 == ${BST_CHECKED}
    !insertmacro SelectSection ${SECTION}
  ${Else}
    !insertmacro UnselectSection ${SECTION}
  ${EndIf}
!macroend

Function OnInstallOptionClick
  Pop $0 ; nsDialogs 传入刚被点击的控件句柄。
  Call SaveInstallOptions
FunctionEnd

Function SaveInstallOptions
  System::Call 'user32::IsWindow(p $BootChoice) i .r0'
  ${If} $0 == 0
    MessageBox MB_OK|MB_ICONSTOP "无法读取开机状态服务选项，请返回上一页后重试。" /SD IDOK
    Abort
  ${EndIf}
  ${NSD_GetState} $BootChoice $EnableBootService
  !insertmacro SaveInstallOption $StartupChoice ${SEC_STARTUP}
  !insertmacro SaveInstallOption $DesktopChoice ${SEC_DESKTOP}
  ${If} $PawnIoFound != "1"
    !insertmacro SaveInstallOption $PawnIoChoice ${SEC_PAWNIO}
  ${EndIf}
FunctionEnd

;--------------------------------------------------------------
; 卸载
;--------------------------------------------------------------
Function un.onInit
  SetShellVarContext all
  !insertmacro RejectDirectoryAncestor "$INSTDIR" "${DATA_DIR}"
  !insertmacro RejectDirectoryAncestor "${DATA_DIR}" "$INSTDIR"
  StrCpy $DeleteData "0"
  ${IfNot} ${Silent}
    MessageBox MB_YESNO|MB_DEFBUTTON2 "是否同时删除本机数据？$\r$\n$\r$\n选择“是”删除历史记录、配置和备份，删除后无法恢复。$\r$\n选择“否”仅卸载程序，数据保留在 C:\ProgramData\Monitor。" IDNO +2
    StrCpy $DeleteData "1"
  ${EndIf}
FunctionEnd

Section "Uninstall"
  ; 句柄由卸载进程持有到退出，避免清理期间重新打开桌面程序。
  Call un.AcquireDesktopGuard
  !insertmacro ApplyStartupTask Remove "无法移除 Sentinel 登录自启任务，卸载已中止"
  !insertmacro ApplyBootStatus Remove "无法移除开机状态服务，卸载已中止"

  SetOutPath "$TEMP"
  ClearErrors
  RMDir /r "$INSTDIR"
  ${If} ${Errors}
    MessageBox MB_OK|MB_ICONSTOP "无法清理全部程序文件，残留文件位于：$\r$\n$INSTDIR" /SD IDOK
    SetErrorLevel 1
    Abort
  ${EndIf}

  Delete "$DESKTOP\Sentinel.lnk"
  Delete "$DESKTOP\卸载 Sentinel.lnk"
  Delete "$SMPROGRAMS\Sentinel\Sentinel.lnk"
  Delete "$SMPROGRAMS\Sentinel\卸载 Sentinel.lnk"
  RMDir "$SMPROGRAMS\Sentinel"

  DeleteRegValue HKLM "${RUN_KEY}" "Sentinel"
  DeleteRegKey HKLM "${UNINST_KEY}"

  ${If} $DeleteData == "1"
    ClearErrors
    RMDir /r "${DATA_DIR}"
    ${If} ${Errors}
      MessageBox MB_OK|MB_ICONSTOP "未能完全删除本机数据，部分文件仍保留在：$\r$\n${DATA_DIR}"
      Abort
    ${EndIf}
  ${Else}
    ${IfNot} ${Silent}
      MessageBox MB_OK "本机数据已保留：$\r$\n${DATA_DIR}"
    ${EndIf}
  ${EndIf}
SectionEnd

Function ValidateStartupDirectory
  ${IfNot} ${SectionIsSelected} ${SEC_STARTUP}
    ${If} $EnableBootService != ${BST_CHECKED}
      Return
    ${EndIf}
  ${EndIf}
  System::Call 'kernel32::GetFileAttributesW(w "$INSTDIR") i .r0'
  IntOp $1 $0 & 0x400
  ${If} $INSTDIR == "$PROGRAMFILES64\Sentinel"
    ${If} $0 == -1
    ${OrIf} $1 == 0
      Return
    ${EndIf}
  ${EndIf}
  MessageBox MB_OK|MB_ICONSTOP "自启和开机状态服务需要受 Windows 保护的默认安装目录。请选择默认路径，或取消勾选这两项。" /SD IDOK
  SetErrorLevel 1
  Abort
FunctionEnd

; 安装到所有用户（快捷方式进公共开始菜单/桌面，$APPDATA 指向 C:\ProgramData）
Function .onInit
  SetShellVarContext all
  StrCpy $DeleteData "0"
  StrCpy $EnableBootService ${BST_UNCHECKED}
  ReadRegStr $3 HKLM "SYSTEM\CurrentControlSet\Services\${BOOT_SERVICE}" "ImagePath"
  ${If} $3 != ""
    StrCpy $EnableBootService ${BST_CHECKED}
  ${EndIf}
  ReadRegStr $0 HKLM "${UNINST_KEY}" "InstallLocation"
  ${If} $0 != ""
    ClearErrors
    ReadRegDWORD $1 HKLM "${UNINST_KEY}" "SilentStartup"
    ${If} ${Errors}
      ReadRegStr $2 HKLM "${RUN_KEY}" "Sentinel"
      ${If} $2 == ""
        !insertmacro UnselectSection ${SEC_STARTUP}
      ${EndIf}
    ${ElseIf} $1 == 0
      !insertmacro UnselectSection ${SEC_STARTUP}
    ${EndIf}
  ${EndIf}
  Call DetectPawnIO
  ${If} $PawnIoFound == "1"
    SectionSetFlags ${SEC_PAWNIO} ${SF_RO}
  ${EndIf}
FunctionEnd
