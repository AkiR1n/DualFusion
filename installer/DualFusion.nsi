Unicode true
RequestExecutionLevel user
ManifestDPIAware true
SetCompressor /SOLID lzma
SetCompressorDictSize 32
SetDatablockOptimize on
CRCCheck force
AutoCloseWindow true
SilentInstall silent
SilentUnInstall normal
Name "DualFusion"
Caption "安装 DualFusion"
UninstallCaption "卸载 DualFusion"
OutFile "${OUTPUT}"
ShowInstDetails nevershow
ShowUninstDetails nevershow
VIProductVersion "${NUMERIC}"
VIAddVersionKey "ProductName" "DualFusion"
VIAddVersionKey "ProductVersion" "${VERSION}"
VIAddVersionKey "FileDescription" "DualFusion 安装程序"
VIAddVersionKey "FileVersion" "${NUMERIC}"
VIAddVersionKey "LegalCopyright" "DualFusion contributors"

!include MUI2.nsh
!include LogicLib.nsh
!include x64.nsh
!include FileFunc.nsh
!include "${MANIFEST}"
!define KEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\DualFusion"
!define BASE "$LOCALAPPDATA\Programs\DualFusion"
!define MUI_ICON "..\src\controller.ico"
!define MUI_UNICON "..\src\controller.ico"
!define MUI_PAGE_HEADER_TEXT "正在安装 DualFusion"
!define MUI_PAGE_HEADER_SUBTEXT "正在为当前用户安装，完成后将自动打开快捷面板。"
!insertmacro MUI_PAGE_INSTFILES
!define MUI_UNCONFIRMPAGE_TEXT_TOP "将移除 DualFusion 和开始菜单快捷方式。游戏方案、外观设置与日志会保留。"
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_LANGUAGE "SimpChinese"

Var RemoveRoot
Var Stage
Var Shortcut
Var Verify
Var Lock
Var OldVersion
Var OldSize
Var Result

!macro LockApp
  retryLock:
    System::Call 'kernel32::CreateMutexW(p 0, i 0, w "Local\DualFusion.Desktop") p.r0 ?e'
    Pop $1
    StrCpy $Lock $0
    ${If} $0 == 0
    ${OrIf} $1 == 183
      System::Call 'kernel32::CloseHandle(p r0)'
      MessageBox MB_RETRYCANCEL|MB_ICONINFORMATION "DualFusion 正在运行。请从系统托盘退出，再点「重试」。" /SD IDCANCEL IDRETRY retryLock
      SetErrorLevel 32
      Abort
    ${EndIf}
!macroend

Function .onInit
  SetShellVarContext current
  SetRegView 64
  ${IfNot} ${RunningX64}
    MessageBox MB_ICONSTOP "DualFusion 需要 64 位 Windows。" /SD IDOK
    SetErrorLevel 1
    Abort
  ${EndIf}
  StrCpy $INSTDIR "${BASE}"
  StrCpy $Shortcut "$SMPROGRAMS\DualFusion.lnk"
  ${GetParameters} $0
  ; Isolated payload validation. Never use system shortcuts, user registry or the real app.
  ${If} $0 == "/S /VERIFY"
    StrCpy $Verify 1
    StrCpy $INSTDIR "$EXEDIR\DualFusion-check"
    StrCpy $Shortcut "$INSTDIR\DualFusion.lnk"
    IfFileExists "$INSTDIR" 0 +3
      SetErrorLevel 80
      Abort
    Return
  ${EndIf}
  InitPluginsDir
  SetOutPath "$PLUGINSDIR"
  File "${HOSTDIR}\SetupHost.exe"
  ClearErrors
  ExecWait '"$PLUGINSDIR\SetupHost.exe" level' $0
  IfErrors levelError
  StrCmp $0 0 levelOK
  StrCmp $0 740 0 levelError
  ${GetParameters} $1
  StrCmp $1 "/S /UPDATE" levelError
  ; Only the active elevated instance needs a matching integrity level.
  ClearErrors
  ExecShellWait "runas" "$EXEPATH" '/S /UPDATE' SW_SHOWNORMAL $2
  IfErrors levelError
  StrCmp $2 0 0 reportChild
  ReadRegStr $3 HKCU "${KEY}" "DisplayVersion"
  StrCmp $3 "${VERSION}" reportChild
    StrCpy $2 32
  reportChild:
  SetErrorLevel $2
  Quit
  levelError:
    SetErrorLevel 740
    Quit
  levelOK:
  System::Call 'kernel32::CreateMutexW(p 0, i 0, w "Local\DualFusion.Setup") p.r0 ?e'
  Pop $1
  ${If} $0 == 0
  ${OrIf} $1 == 183
    SetErrorLevel 1618
    Abort
  ${EndIf}
  ReadRegStr $OldVersion HKCU "${KEY}" "DisplayVersion"
  ReadRegDWORD $OldSize HKCU "${KEY}" "EstimatedSize"
  ClearErrors
  IfFileExists "$INSTDIR\*.*" 0 ready
  IfFileExists "$INSTDIR\DualFusion.exe" ready
  IfFileExists "$INSTDIR\Uninstall.exe" 0 foreign
  ReadRegStr $0 HKCU "${KEY}" "InstallLocation"
  StrCmp $0 $INSTDIR ready
  foreign:
    MessageBox MB_ICONSTOP "安装目录已被其他文件占用，请先检查 $INSTDIR。" /SD IDOK
    SetErrorLevel 80
    Abort
  ready:
FunctionEnd

Section "DualFusion"
  ; Stage beside the destination so updates can use same-volume directory renames.
  InitPluginsDir
  ClearErrors
  GetFullPathName $0 "$INSTDIR\.."
  CreateDirectory "$0"
  GetTempFileName $Stage "$0"
  IfErrors failed
  Delete "$Stage"
  CreateDirectory "$Stage"
  IfErrors failed
  SetOutPath "$Stage"
  SetOverwrite on
  File /r "${PAYLOAD}\*.*"
  IfErrors failed
  WriteUninstaller "$Stage\Uninstall.exe"
  IfErrors failed
  SetOutPath "$PLUGINSDIR"
  ${If} $Verify == 1
    File "${HOSTDIR}\SetupHost.exe"
  ${EndIf}
  File "${HOSTDIR}\ViGEmBus.exe"
  File "${HOSTDIR}\HidHide.exe"
  IfErrors failed
  ${If} $Verify == 1
    ExecWait '"$PLUGINSDIR\SetupHost.exe" verify' $0
    IfErrors failed
    ${If} $0 > 3
      Goto failed
    ${EndIf}
  ${Else}
    ExecWait '"$PLUGINSDIR\SetupHost.exe" prepare ${VERSION}' $Result
    IfErrors failed
    ${If} $Result != 0
    ${AndIf} $Result != 10
    ${AndIf} $Result != 11
      Goto failed
    ${EndIf}
    System::Call 'kernel32::CreateMutexW(p 0, i 0, w "Local\DualFusion.Desktop") p.r0 ?e'
    Pop $1
    StrCpy $Lock $0
    ${If} $0 == 0
    ${OrIf} $1 == 183
      Goto failed
    ${EndIf}
  ${EndIf}
  StrCpy $RemoveRoot "$Stage.previous"
  IfFileExists "$INSTDIR\*.*" 0 moveNew
    Rename "$INSTDIR" "$RemoveRoot"
    IfErrors failed
  moveNew:
    Rename "$Stage" "$INSTDIR"
    IfErrors restore
    SetOutPath "$INSTDIR"
    CreateShortcut "$Shortcut" "$INSTDIR\DualFusion.exe" "" "$INSTDIR\controller.ico" 0
    IfErrors registrationFailed
    ${If} $Verify == 1
      Goto done
    ${EndIf}
    WriteRegStr HKCU "${KEY}" "DisplayName" "DualFusion"
    WriteRegStr HKCU "${KEY}" "DisplayVersion" "${VERSION}"
    WriteRegStr HKCU "${KEY}" "Publisher" "DualFusion"
    WriteRegStr HKCU "${KEY}" "InstallLocation" "$INSTDIR"
    WriteRegStr HKCU "${KEY}" "DisplayIcon" "$INSTDIR\DualFusion.exe,0"
    WriteRegStr HKCU "${KEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
    WriteRegDWORD HKCU "${KEY}" "NoModify" 1
    WriteRegDWORD HKCU "${KEY}" "NoRepair" 1
    WriteRegDWORD HKCU "${KEY}" "EstimatedSize" ${SIZEKB}
    IfErrors registrationFailed
    SetOutPath "$PLUGINSDIR"
    StrCpy $0 $Lock
    System::Call 'kernel32::CloseHandle(p r0)'
    StrCpy $Lock 0
    ClearErrors
    ExecWait '"$PLUGINSDIR\SetupHost.exe" launch $Result ${VERSION}' $0
    IfErrors registrationFailed
    StrCmp $0 0 launched
    StrCmp $0 1460 startupUnknown
    Goto registrationFailed
  launched:
    ; Refresh only this app's Shell items after the new version starts successfully.
    System::Call 'shell32::SHChangeNotify(i 0x2000, i 0x0005, w "$INSTDIR\controller.ico", p 0)'
    System::Call 'shell32::SHChangeNotify(i 0x2000, i 0x0005, w "$INSTDIR\DualFusion.exe", p 0)'
    System::Call 'shell32::SHChangeNotify(i 0x2000, i 0x0005, w "$Shortcut", p 0)'
    IfFileExists "$RemoveRoot\Uninstall.exe" 0 done
    !insertmacro RemovePayload
    ; Previous self-contained Windows App SDK builds shipped these optional files.
    Delete "$RemoveRoot\onnxruntime.dll"
    Delete "$RemoveRoot\DirectML.dll"
    Delete "$RemoveRoot\Uninstall.exe"
    RMDir "$RemoveRoot"
    Goto done
  startupUnknown:
    SetErrorLevel 1460
    Abort
  registrationFailed:
    SetOutPath "$PLUGINSDIR"
    IfFileExists "$RemoveRoot\Uninstall.exe" 0 failed
    ClearErrors
    Rename "$INSTDIR" "$Stage"
    IfErrors failed
  restore:
    IfFileExists "$RemoveRoot\Uninstall.exe" 0 failed
    ClearErrors
    Rename "$RemoveRoot" "$INSTDIR"
    IfErrors failed
    WriteRegStr HKCU "${KEY}" "DisplayVersion" "$OldVersion"
    WriteRegDWORD HKCU "${KEY}" "EstimatedSize" $OldSize
  failed:
    SetOutPath "$TEMP"
    StrCpy $0 $Lock
    StrCmp $0 "" +2
      System::Call 'kernel32::CloseHandle(p r0)'
    ${If} $Verify != 1
      ExecWait '"$PLUGINSDIR\SetupHost.exe" error $Result'
      ${If} $Result == 10
      ${OrIf} $Result == 11
        IfFileExists "$INSTDIR\DualFusion.exe" 0 +2
          Exec '"$INSTDIR\DualFusion.exe" --tray'
      ${EndIf}
    ${EndIf}
    StrCmp $Stage "" stop
    StrCpy $RemoveRoot "$Stage"
    !insertmacro RemovePayload
    Delete "$Stage\Uninstall.exe"
    RMDir "$Stage"
  stop:
    SetErrorLevel 1
    Quit
  done:
SectionEnd

Function un.onInit
  SetShellVarContext current
  SetRegView 64
  StrCmp $INSTDIR "${BASE}" +3
    SetErrorLevel 1
    Abort
  !insertmacro LockApp
FunctionEnd

Section "Uninstall"
  SetOutPath "$TEMP"
  StrCpy $RemoveRoot "$INSTDIR"
  !insertmacro RemovePayload
  Delete "$SMPROGRAMS\DualFusion.lnk"
  ReadRegStr $0 HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "DualFusion"
  StrCmp $0 '"$INSTDIR\DualFusion.exe" --login' 0 +2
    DeleteRegValue HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "DualFusion"
  DeleteRegKey HKCU "${KEY}"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
SectionEnd
