; Built with Installer\Build.ps1. Keep these paths consistent with Core\WindowsApps.cs.
Unicode true
RequestExecutionLevel user
ManifestDPIAware true
ManifestSupportedOS all
SetCompressor /SOLID lzma
SetCompressorDictSize 32
CRCCheck force
ShowInstDetails nevershow
ShowUninstDetails nevershow
!include "MUI2.nsh"
!include "nsDialogs.nsh"
!include "LogicLib.nsh"
!include "x64.nsh"
!include "WinVer.nsh"
!include "FileFunc.nsh"
!include "WordFunc.nsh"

!define PRODUCT "桌面收纳 Dock"
!define APP "桌面收纳-Dock.exe"
!define REMOVE "Uninstall-DesktopOrganizer.exe"
!define LEGAL "DesktopOrganizer-NOTICES.txt"
!ifdef TESTID
  !define APPDIR "${TESTROOT}\安装目录"
  !define STARTLINK "${TESTROOT}\开始菜单.lnk"
  !define DESKLINK "${TESTROOT}\桌面.lnk"
  !define REGKEY "Software\DesktopOrganizerInstallerTests\${TESTID}\Uninstall"
  !define RUNKEY "Software\DesktopOrganizerInstallerTests\${TESTID}\Run"
!else
  !define APPDIR "$LOCALAPPDATA\Programs\DesktopOrganizer"
  !define STARTLINK "$SMPROGRAMS\${PRODUCT}.lnk"
  !define DESKLINK "$DESKTOP\${PRODUCT}.lnk"
  !define REGKEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\DesktopOrganizer"
  !define RUNKEY "Software\Microsoft\Windows\CurrentVersion\Run"
!endif

Name "${PRODUCT}"
Caption "安装${PRODUCT}  ${VERSION}"
UninstallCaption "卸载${PRODUCT}"
BrandingText "桌面收纳  ·  ${VERSION}  x64"
OutFile "${OUTPUT}"
InstallDir "${APPDIR}"
VIProductVersion "${VERSION}.0"
VIAddVersionKey /LANG=2052 "ProductName" "${PRODUCT}"
VIAddVersionKey /LANG=2052 "FileDescription" "${PRODUCT} 安装程序"
VIAddVersionKey /LANG=2052 "FileVersion" "${VERSION}.0"
VIAddVersionKey /LANG=2052 "ProductVersion" "${VERSION}"
VIAddVersionKey /LANG=2052 "LegalCopyright" "桌面收纳"
!define MUI_ICON "${ICONFILE}"
!define MUI_UNICON "${ICONFILE}"
!define MUI_ABORTWARNING
!define MUI_FINISHPAGE_TITLE "安装完成"
!define MUI_FINISHPAGE_TEXT "可以从 Windows 开始菜单打开「${PRODUCT}」。$\r$\n$\r$\n单击底栏中间的图标即可打开启动台。在托盘图标上单击右键，可以调整设置或退出。"
!define MUI_FINISHPAGE_RUN "$INSTDIR\${APP}"
!define MUI_FINISHPAGE_RUN_TEXT "立即打开${PRODUCT}"
!define MUI_UNCONFIRMPAGE_TEXT_TOP "卸载前，请右键单击系统托盘中的桌面收纳图标并选择「退出桌面收纳」。$\r$\n$\r$\n卸载会移除程序和安装时创建的快捷方式。桌面文件、布局、收藏和启动脚本都会保留。"
Page custom Options OptionsLeave
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "SimpChinese"

Var LinkBox
Var CreateDesktop
Var Stage
Var MutexHandle

!macro BeginSetup
  SetShellVarContext current
  SetRegView 64
  StrCpy $INSTDIR "${APPDIR}"
  System::Call 'kernel32::CreateMutexW(p 0,i 0,w "Local\DesktopOrganizer.Installer")p.r0 ?e'
  Pop $1
  StrCpy $MutexHandle $0
  ${If} $1 == 183
    MessageBox MB_OK|MB_ICONEXCLAMATION "另一个安装或卸载程序正在运行，请稍后重试。" /SD IDOK
    SetErrorLevel 1618
    Abort
  ${EndIf}
!macroend

Function .onInit
  ${IfNot} ${RunningX64}
  ${OrIfNot} ${AtLeastBuild} 19041
    MessageBox MB_OK|MB_ICONSTOP "需要 64 位 Windows 10 版本 2004 或更高版本。" /SD IDOK
    SetErrorLevel 1633
    Abort
  ${EndIf}
  !insertmacro BeginSetup
  StrCpy $CreateDesktop 0
  IfFileExists "$INSTDIR\${APP}" 0 done
  ${GetFileVersion} "$INSTDIR\${APP}" $0
  ${VersionCompare} "$0" "${VERSION}.0" $1
  ${If} $1 == 1
    MessageBox MB_OK|MB_ICONEXCLAMATION "已安装的版本比 ${VERSION} 更新，本次安装已取消。" /SD IDOK
    SetErrorLevel 1638
    Abort
  ${EndIf}
done:
FunctionEnd

Function un.onInit
  !insertmacro BeginSetup
  ReadRegStr $0 HKCU "${REGKEY}" "InstallLocation"
  ${If} $0 != $INSTDIR
    MessageBox MB_OK|MB_ICONEXCLAMATION "找不到此安装记录，已取消卸载。" /SD IDOK
    SetErrorLevel 1605
    Abort
  ${EndIf}
FunctionEnd

Function Options
  !insertmacro MUI_HEADER_TEXT "安装${PRODUCT}" "仅为当前 Windows 用户安装，无需管理员权限。"
  nsDialogs::Create 1018
  Pop $0
  ${If} $0 == error
    Abort
  ${EndIf}
  ${NSD_CreateIcon} 0 4u 25u 25u ""
  Pop $0
  ${NSD_SetIconFromInstaller} $0 $R9
  ${NSD_CreateLabel} 31u 3u 96% 13u "${PRODUCT}    ${VERSION}"
  Pop $0
  CreateFont $1 "Microsoft YaHei UI" 11 700
  SendMessage $0 ${WM_SETFONT} $1 1
  ${NSD_CreateLabel} 31u 20u 88% 13u "Windows x64  ·  已包含 .NET 10 桌面运行库"
  Pop $0
  ${NSD_CreateLabel} 0 42u 100% 12u "安装位置"
  Pop $0
  ${NSD_CreateLabel} 0 56u 100% 23u "$INSTDIR"
  Pop $0
  ${NSD_CreateLabel} 0 83u 100% 27u "安装后可从开始菜单打开应用。更新时会保留布局和收藏。$\r$\n如果程序正在运行，请先从系统托盘退出。"
  Pop $0
  ${NSD_CreateCheckbox} 0 117u 100% 14u "创建桌面快捷方式"
  Pop $LinkBox
  IfFileExists "${DESKLINK}" 0 show
  ${NSD_Check} $LinkBox
  EnableWindow $LinkBox 0
show:
  nsDialogs::Show
  ${NSD_FreeIcon} $R9
FunctionEnd

Function OptionsLeave
  ${NSD_GetState} $LinkBox $CreateDesktop
FunctionEnd

; Test the exact installed file. Never kill an app or close an unrelated copy.
!macro RequireClosed
check:
  IfFileExists "$INSTDIR\${APP}" 0 available
  System::Call 'kernel32::CreateFileW(w "$INSTDIR\${APP}",i 0x10000,i 0,p 0,i 3,i 0,p 0)p.r0'
  ${If} $0 == -1
    MessageBox MB_RETRYCANCEL|MB_ICONEXCLAMATION "无法替换正在使用的程序。请右键单击托盘图标，选择「退出桌面收纳」，然后重试。" /SD IDCANCEL IDRETRY check
    SetErrorLevel 32
    Abort
  ${EndIf}
  System::Call 'kernel32::CloseHandle(p r0)'
available:
!macroend

; Only remove named staging files. Never remove an installation tree recursively.
Function CleanStage
  SetOutPath "$INSTDIR"
  Delete "$Stage\${APP}"
  Delete "$Stage\${REMOVE}"
  Delete "$Stage\${LEGAL}"
  RMDir "$Stage"
FunctionEnd

!macro CreateLink path key
  IfFileExists "${path}" +5
  ClearErrors
  CreateShortcut "${path}" "$INSTDIR\${APP}" "" "$INSTDIR\${APP}" 0
  IfErrors +2
  WriteRegDWORD HKCU "${REGKEY}" "${key}" 1
!macroend

Section "桌面收纳"
  !insertmacro RequireClosed
  ClearErrors
  SetOutPath "$INSTDIR"
  IfErrors failed
  GetTempFileName $Stage "$INSTDIR"
  IfErrors failed
  Delete "$Stage"
  CreateDirectory "$Stage"
  IfErrors failed
  SetOutPath "$Stage"
  IfErrors failed
  File "/oname=${APP}" "${BINARY}"
  File "/oname=${LEGAL}" "${NOTICES}"
  WriteUninstaller "$Stage\${REMOVE}"
  SetOutPath "$INSTDIR"
  IfErrors cleanup

  ; Keep the old files until all replacements have been put into place.
  IfFileExists "$INSTDIR\${APP}" 0 +2
  Rename "$INSTDIR\${APP}" "$Stage\previous.exe"
  IfErrors cleanup
  IfFileExists "$INSTDIR\${REMOVE}" 0 +2
  Rename "$INSTDIR\${REMOVE}" "$Stage\previous-uninstall.exe"
  IfErrors restoreApp
  IfFileExists "$INSTDIR\${LEGAL}" 0 +2
  Rename "$INSTDIR\${LEGAL}" "$Stage\previous-notices.txt"
  IfErrors restoreUninstaller
  Rename "$Stage\${APP}" "$INSTDIR\${APP}"
  IfErrors restoreNotices
  Rename "$Stage\${REMOVE}" "$INSTDIR\${REMOVE}"
  IfErrors undoApp
  Rename "$Stage\${LEGAL}" "$INSTDIR\${LEGAL}"
  IfErrors undoUninstaller

  ClearErrors
  WriteRegStr HKCU "${REGKEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${REGKEY}" "DisplayName" "${PRODUCT}"
  WriteRegStr HKCU "${REGKEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "${REGKEY}" "DisplayIcon" '"$INSTDIR\${APP}",0'
  WriteRegStr HKCU "${REGKEY}" "UninstallString" '"$INSTDIR\${REMOVE}"'
  WriteRegDWORD HKCU "${REGKEY}" "NoModify" 1
  WriteRegDWORD HKCU "${REGKEY}" "NoRepair" 1
  WriteRegDWORD HKCU "${REGKEY}" "EstimatedSize" ${SIZEKB}
  IfErrors undoNotices
  Delete "$Stage\previous.exe"
  Delete "$Stage\previous-uninstall.exe"
  Delete "$Stage\previous-notices.txt"
  Call CleanStage

  !insertmacro CreateLink "${STARTLINK}" "StartLink"
  ${If} $CreateDesktop == ${BST_CHECKED}
    !insertmacro CreateLink "${DESKLINK}" "DesktopLink"
  ${EndIf}

  ; Preserve opt-in only for an existing Dock login command.
  ReadRegStr $0 HKCU "${RUNKEY}" "DesktopOrganizer"
  ${GetFileName} "$0" $1
  ${If} $1 == 'DesktopOrganizer.exe" --silent'
  ${OrIf} $1 == '${APP}" --silent'
    WriteRegStr HKCU "${RUNKEY}" "DesktopOrganizer" '"$INSTDIR\${APP}" --silent'
  ${EndIf}
  Goto done

undoNotices:
  Delete "$INSTDIR\${LEGAL}"
undoUninstaller:
  Delete "$INSTDIR\${REMOVE}"
undoApp:
  Delete "$INSTDIR\${APP}"
restoreNotices:
  IfFileExists "$Stage\previous-notices.txt" 0 +2
  Rename "$Stage\previous-notices.txt" "$INSTDIR\${LEGAL}"
restoreUninstaller:
  IfFileExists "$Stage\previous-uninstall.exe" 0 +2
  Rename "$Stage\previous-uninstall.exe" "$INSTDIR\${REMOVE}"
restoreApp:
  IfFileExists "$Stage\previous.exe" 0 +2
  Rename "$Stage\previous.exe" "$INSTDIR\${APP}"
cleanup:
  Call CleanStage
failed:
  MessageBox MB_OK|MB_ICONSTOP "无法完成安装。请检查可用空间，并确认桌面收纳已经退出。" /SD IDOK
  SetErrorLevel 1603
  Abort
done:
SectionEnd

Section "Uninstall"
  !insertmacro RequireClosed
  ClearErrors
  Delete "$INSTDIR\${APP}"
  IfErrors 0 +4
  MessageBox MB_OK|MB_ICONSTOP "无法移除程序，请退出桌面收纳后重试。" /SD IDOK
  SetErrorLevel 1603
  Abort
  ReadRegDWORD $0 HKCU "${REGKEY}" "StartLink"
  ${If} $0 == 1
    Delete "${STARTLINK}"
  ${EndIf}
  ReadRegDWORD $0 HKCU "${REGKEY}" "DesktopLink"
  ${If} $0 == 1
    Delete "${DESKLINK}"
  ${EndIf}
  ReadRegStr $0 HKCU "${RUNKEY}" "DesktopOrganizer"
  ${If} $0 == '"$INSTDIR\${APP}" --silent'
    DeleteRegValue HKCU "${RUNKEY}" "DesktopOrganizer"
  ${EndIf}
  DeleteRegKey HKCU "${REGKEY}"
  Delete "$INSTDIR\${LEGAL}"
  Delete "$INSTDIR\${REMOVE}"
  SetOutPath "$TEMP"
  RMDir "$INSTDIR"
SectionEnd
