Unicode true
!include MUI2.nsh
!include LogicLib.nsh
!include x64.nsh

!ifdef LOCAL_TEST
  RequestExecutionLevel user
  !define APP "喵悟工作台试用（本地验收）"
  !define PRODUCT "MiaoWuWorkbenchPreviewLocalTest"
  InstallDir "$LOCALAPPDATA\${PRODUCT}"
  OutFile "MiaoWu-Workbench-Preview-LocalTest-Setup-x64.exe"
!else
  RequestExecutionLevel admin
  !define APP "喵悟工作台试用"
  !define PRODUCT "MiaoWuWorkbenchPreview"
  InstallDir "$PROGRAMFILES64\${PRODUCT}"
  OutFile "MiaoWu-Workbench-Preview-Setup-x64.exe"
!endif
!define KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\${PRODUCT}"
!define EXE "mw_workbench_preview.exe"
Name "${APP}"
SetCompressor /SOLID lzma
CRCCheck force
!define MUI_ICON "MiaoWu.ico"
!define MUI_UNICON "MiaoWu.ico"
!define MUI_WELCOMEPAGE_TITLE "安装喵悟工作台试用版"
!define MUI_WELCOMEPAGE_TEXT "安装或更新喵悟工作台试用版。首次打开时设置工作空间，模型可暂不配置。进入工作台后按 F2 显示操作栏和侧栏。"
!insertmacro MUI_PAGE_WELCOME
!define MUI_PAGE_CUSTOMFUNCTION_LEAVE CheckUpdateDirectory
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!define MUI_FINISHPAGE_TEXT "安装已完成。请从开始菜单打开「${APP}」。"
!insertmacro MUI_PAGE_FINISH
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "SimpChinese"
!include "windows_install_update.nsh"

Function .onInit
  ${IfNot} ${RunningX64}
    MessageBox MB_OK|MB_ICONSTOP "此试用版需要 64 位 Windows。" /SD IDOK
    SetErrorLevel 1
    Abort
  ${EndIf}
  SetRegView 64
  ReadRegStr $PreviousInstall HKCU "${KEY}" "InstallLocation"
  Call UsePreviousInstall
FunctionEnd

Section "工作台试用版"
  SetRegView 64
  SetShellVarContext current
  Call CommitUpdate
  CreateDirectory "$SMPROGRAMS\${APP}"
  CreateShortcut "$SMPROGRAMS\${APP}\${APP}.lnk" "$INSTDIR\${EXE}"
  WriteRegStr HKCU "${KEY}" "DisplayName" "${APP}"
  WriteRegStr HKCU "${KEY}" "DisplayIcon" "$INSTDIR\${EXE}"
  WriteRegStr HKCU "${KEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${KEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegDWORD HKCU "${KEY}" "NoModify" 1
  WriteRegDWORD HKCU "${KEY}" "NoRepair" 1
SectionEnd

Section "Uninstall"
  SetRegView 64
  SetShellVarContext current
  ReadRegStr $0 HKCU "${KEY}" "InstallLocation"
  StrCmp $0 "$INSTDIR" +2
  Abort
  ClearErrors
  Delete "$INSTDIR\${EXE}"
  ${If} ${Errors}
    MessageBox MB_OK|MB_ICONEXCLAMATION "请先退出喵悟工作台试用版。" /SD IDOK
    SetErrorLevel 1
    Abort
  ${EndIf}
  !include "uninstall-files.nsh"
  Delete "$SMPROGRAMS\${APP}\${APP}.lnk"
  RMDir "$SMPROGRAMS\${APP}"
  DeleteRegKey HKCU "${KEY}"
  Delete "$INSTDIR\Uninstall.exe"
  SetOutPath "$TEMP"
  RMDir "$INSTDIR"
SectionEnd
