; Both Windows editions share the same staged, file-by-file update.
; The generated macros expand over the exact payload plus the uninstaller.
!include "update-files.nsh"
Var PreviousInstall
Var UpdateRecoveryFailed

!define UPDATE ".mw-install-stage"

!macro CheckUpdatePath FILE MASK FAIL
  System::Call 'kernel32::GetFileAttributesW(w "$INSTDIR\${FILE}") i.r7'
  ${If} $7 != -1
    IntOp $7 $7 & ${MASK}
    ${If} $7 != 0
      Goto ${FAIL}
    ${EndIf}
  ${EndIf}
!macroend

!macro BackupUpdateFile FILE
  ${If} ${FileExists} "$INSTDIR\${FILE}"
    ClearErrors
    Rename "$INSTDIR\${FILE}" "$INSTDIR\${UPDATE}\old\${FILE}"
    IfErrors backup_failed
  ${EndIf}
!macroend

!macro InstallUpdateFile FILE
  ClearErrors
  Rename "$INSTDIR\${UPDATE}\new\${FILE}" "$INSTDIR\${FILE}"
  IfErrors commit_failed
!macroend

!macro RemovePartialUpdate FILE
  ${IfNot} ${FileExists} "$INSTDIR\${UPDATE}\new\${FILE}"
    ClearErrors
    Delete "$INSTDIR\${FILE}"
    ${If} ${Errors}
      StrCpy $UpdateRecoveryFailed 1
    ${EndIf}
  ${EndIf}
!macroend

!macro RestoreUpdateFile FILE
  ${If} ${FileExists} "$INSTDIR\${UPDATE}\old\${FILE}"
    ClearErrors
    Rename "$INSTDIR\${UPDATE}\old\${FILE}" "$INSTDIR\${FILE}"
    ${If} ${Errors}
      StrCpy $UpdateRecoveryFailed 1
    ${EndIf}
  ${EndIf}
!macroend

!macro DeleteStagedUpdateFile FILE
  Delete "$INSTDIR\${UPDATE}\old\${FILE}"
  Delete "$INSTDIR\${UPDATE}\new\${FILE}"
!macroend

!macro RemoveStagedUpdateDirectory DIR
  RMDir "$INSTDIR\${UPDATE}\old\${DIR}"
  RMDir "$INSTDIR\${UPDATE}\new\${DIR}"
!macroend

!macro CreateUpdateDirectory DIR
  CreateDirectory "$INSTDIR\${UPDATE}\old\${DIR}"
  CreateDirectory "$INSTDIR\${DIR}"
!macroend

!macro CheckDestinationDirectory DIR
  !insertmacro CheckUpdatePath "${DIR}" 1024 occupied
!macroend

!macro CheckDestinationFile FILE
  !insertmacro CheckUpdatePath "${FILE}" 1040 occupied
!macroend

!macro CheckUpdateFileWritable FILE
  ${If} ${FileExists} "$INSTDIR\${FILE}"
    System::Call 'kernel32::CreateFileW(w "$INSTDIR\${FILE}", i 0x40000000, i 7, p 0, i 3, i 0x80, p 0) p.r6'
    ${If} $6 == -1
      Goto busy
    ${EndIf}
    System::Call 'kernel32::CloseHandle(p r6)'
  ${EndIf}
!macroend

Function CheckUpdateDirectory
  ${If} $INSTDIR == ""
    Goto occupied
  ${EndIf}
  ClearErrors
  GetFullPathName $0 "$INSTDIR"
  ${If} ${Errors}
    ; NSIS resolves existing paths only. Normalize a fresh destination without opening it.
    System::Call 'kernel32::GetFullPathNameW(w "$INSTDIR", i ${NSIS_MAX_STRLEN}, w .r0, p 0) i.r7'
    ${If} $7 <= 0
    ${OrIf} $7 >= ${NSIS_MAX_STRLEN}
      Goto occupied
    ${EndIf}
  ${EndIf}
  StrCpy $INSTDIR $0
  ClearErrors
  System::Call 'kernel32::GetFileAttributesW(w "$INSTDIR") i.r7 ?e'
  Pop $8
  ${If} $7 == -1
    ${If} $PreviousInstall == ""
      ${If} $8 == 2
      ${OrIf} $8 == 3
        Return
      ${EndIf}
    ${EndIf}
    Goto occupied
  ${EndIf}
  IntOp $7 $7 & 1040 ; DIRECTORY or REPARSE_POINT
  ${If} $7 != 16
    Goto occupied
  ${EndIf}
  !insertmacro CheckUpdateDirectories
  !insertmacro CheckUpdateFiles
  ${If} ${FileExists} "$INSTDIR\${UPDATE}"
    MessageBox MB_OK|MB_ICONSTOP "发现未完成的安装事务。旧文件副本仍在安装目录下。请先恢复上次更新。" /SD IDOK
    SetErrorLevel 1
    Abort
  ${EndIf}
  ${If} $PreviousInstall != ""
    ${If} $INSTDIR != $PreviousInstall
      Goto occupied
    ${EndIf}
    ${IfNot} ${FileExists} "$INSTDIR\${EXE}"
    ${OrIfNot} ${FileExists} "$INSTDIR\Uninstall.exe"
      Goto occupied
    ${EndIf}
    Return
  ${EndIf}
  ClearErrors
  FindFirst $0 $1 "$INSTDIR\*"
  ${While} $1 != ""
    ${If} $1 != "."
    ${AndIf} $1 != ".."
      FindClose $0
      Goto occupied
    ${EndIf}
    FindNext $0 $1
  ${EndWhile}
  FindClose $0
  Return
occupied:
  MessageBox MB_OK|MB_ICONEXCLAMATION "安装位置必须是空目录或已登记的同版型喵悟目录。请检查现有安装和路径。" /SD IDOK
  SetErrorLevel 1
  Abort
FunctionEnd

Function UsePreviousInstall
  ${If} $PreviousInstall != ""
    ClearErrors
    GetFullPathName $0 "$PreviousInstall"
    ${IfNot} ${Errors}
      StrCpy $PreviousInstall $0
    ${EndIf}
    StrCpy $INSTDIR $PreviousInstall
  ${EndIf}
FunctionEnd

Function CommitUpdate
  Call CheckUpdateDirectory
  !insertmacro CheckWritableUpdateFiles
  StrCpy $UpdateRecoveryFailed 0
  ClearErrors
  CreateDirectory "$INSTDIR\${UPDATE}\new"
  IfErrors stage_failed
  SetOutPath "$INSTDIR\${UPDATE}\new"
  SetOverwrite on
  AllowSkipFiles off
  File /r "payload\*"
  IfErrors stage_failed
  WriteUninstaller "$INSTDIR\${UPDATE}\new\Uninstall.exe"
  IfErrors stage_failed
  CreateDirectory "$INSTDIR\${UPDATE}\old"
  !insertmacro CreateUpdateDirectories
  IfErrors stage_failed
  SetOutPath "$INSTDIR"
  !insertmacro BackupUpdateFiles
  !insertmacro InstallUpdateFiles
  Call CleanUpdateStage
  Return
commit_failed:
  !insertmacro RemovePartialUpdateFiles
backup_failed:
  !insertmacro RestoreUpdateFiles
  ${If} $UpdateRecoveryFailed == "1"
    MessageBox MB_OK|MB_ICONSTOP "安装未完成。请保留安装目录下的 .mw-install-stage，其中含原版程序文件。" /SD IDOK
    SetErrorLevel 1
    Abort
  ${EndIf}
stage_failed:
  SetOutPath "$INSTDIR"
  Call CleanUpdateStage
  MessageBox MB_OK|MB_ICONSTOP "更新未完成。请退出所有喵悟窗口及后台进程，并检查可用空间后重试。" /SD IDOK
  SetErrorLevel 1
  Abort
busy:
  MessageBox MB_OK|MB_ICONEXCLAMATION "更新文件正在使用或无法写入。请退出喵悟后重试。" /SD IDOK
  SetErrorLevel 1
  Abort
FunctionEnd

Function CleanUpdateStage
  !insertmacro DeleteStagedUpdateFiles
  !insertmacro RemoveStagedUpdateDirectories
  RMDir "$INSTDIR\${UPDATE}\old"
  RMDir "$INSTDIR\${UPDATE}\new"
  RMDir "$INSTDIR\${UPDATE}"
FunctionEnd
