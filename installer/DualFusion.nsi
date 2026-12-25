Unicode true
RequestExecutionLevel user
ManifestDPIAware true
SetCompressor /SOLID lzma
SetCompressorDictSize 32
SetDatablockOptimize on
CRCCheck force
AutoCloseWindow true
SilentInstall normal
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
Var FailStep
Var FailErr
Var FailAttempts
Var MoveAttempt
Var MoveDelay
Var CleanFindHandle
Var CleanSubDir

; Directory rename with stepped backoff retry for transient Defender / Explorer / handle locks.
; Uses kernel32::MoveFileExW directly so the exact Win32 GetLastError() code is captured on failure.
!macro MoveDirWithRetry src dst stepLabel failLabel
  StrCpy $MoveAttempt 0
  StrCpy $MoveDelay 100
  moveRetry_${stepLabel}:
    IntOp $MoveAttempt $MoveAttempt + 1
    System::Call 'kernel32::MoveFileExW(w "${src}", w "${dst}", i 0) i.r0 ?e'
    Pop $1
    ${If} $0 != 0
      Goto moveDone_${stepLabel}
    ${EndIf}
    ; Retry transient access/sharing/lock errors (5, 32, 33, 145, 183) up to 16 attempts (~5.7s).
    ${If} $MoveAttempt < 16
      ${If} $1 == 5
      ${OrIf} $1 == 32
      ${OrIf} $1 == 33
      ${OrIf} $1 == 145
      ${OrIf} $1 == 183
        Sleep $MoveDelay
        ${If} $MoveDelay < 500
          IntOp $MoveDelay $MoveDelay + 50
        ${EndIf}
        Goto moveRetry_${stepLabel}
      ${EndIf}
    ${EndIf}
    StrCpy $FailStep "${stepLabel}"
    StrCpy $FailErr $1
    StrCpy $FailAttempts $MoveAttempt
    Goto ${failLabel}
  moveDone_${stepLabel}:
!macroend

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
  ${If} $2 != 0
    MessageBox MB_ICONSTOP "DualFusion 提权安装未完成（错误码：$2）。$\r$\n请关闭正在运行的 DualFusion 或放行驱动安装提示后重试，也可查看 %LocalAppData%\DualFusion\setup.log。" /SD IDOK
  ${EndIf}
  SetErrorLevel $2
  Quit
  levelError:
    MessageBox MB_ICONSTOP "无法初始化 DualFusion 安装程序（权限检查失败或安全软件拦截）。请以标准用户重试，或查看 %LocalAppData%\DualFusion\setup.log。" /SD IDOK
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
  StrCpy $Result 0
  StrCpy $FailStep ""
  StrCpy $FailErr 0
  StrCpy $FailAttempts 0
  ClearErrors
  GetFullPathName $0 "$INSTDIR\.."
  CreateDirectory "$0"
  GetTempFileName $Stage "$0"
  IfErrors 0 +3
    StrCpy $FailStep "create_stage"
    Goto failed
  Delete "$Stage"
  CreateDirectory "$Stage"
  IfErrors 0 +3
    StrCpy $FailStep "create_stage"
    Goto failed
  SetOutPath "$Stage"
  SetOverwrite on
  File /r "${PAYLOAD}\*.*"
  IfErrors 0 +3
    StrCpy $FailStep "extract_payload"
    Goto failed
  WriteUninstaller "$Stage\Uninstall.exe"
  IfErrors 0 +3
    StrCpy $FailStep "write_uninstaller"
    Goto failed
  SetOutPath "$PLUGINSDIR"
  ${If} $Verify == 1
    File "${HOSTDIR}\SetupHost.exe"
  ${EndIf}
  File "${HOSTDIR}\ViGEmBus.exe"
  File "${HOSTDIR}\HidHide.exe"
  IfErrors 0 +3
    StrCpy $FailStep "extract_drivers"
    Goto failed
  ${If} $Verify == 1
    ExecWait '"$PLUGINSDIR\SetupHost.exe" verify' $0
    IfErrors 0 +3
      StrCpy $FailStep "verify_drivers"
      Goto failed
    ${If} $0 > 3
      StrCpy $FailStep "verify_drivers"
      StrCpy $FailErr $0
      Goto failed
    ${EndIf}
  ${Else}
    ExecWait '"$PLUGINSDIR\SetupHost.exe" prepare ${VERSION}' $Result
    IfErrors 0 +3
      StrCpy $FailStep "prepare"
      Goto failed
    ${If} $Result != 0
    ${AndIf} $Result != 10
    ${AndIf} $Result != 11
      StrCpy $FailStep "prepare"
      StrCpy $FailErr $Result
      Goto failed
    ${EndIf}
    System::Call 'kernel32::CreateMutexW(p 0, i 0, w "Local\DualFusion.Desktop") p.r0 ?e'
    Pop $1
    StrCpy $Lock $0
    ${If} $0 == 0
    ${OrIf} $1 == 183
      StrCpy $FailStep "lock_app"
      StrCpy $FailErr $1
      Goto failed
    ${EndIf}
  ${EndIf}
  StrCpy $RemoveRoot "$Stage.previous"
  IfFileExists "$INSTDIR\*.*" 0 moveNew
    !insertmacro MoveDirWithRetry "$INSTDIR" "$RemoveRoot" backup_old failed
  moveNew:
    !insertmacro MoveDirWithRetry "$Stage" "$INSTDIR" promote_stage restore
    SetOutPath "$INSTDIR"
    ClearErrors
    CreateShortcut "$Shortcut" "$INSTDIR\DualFusion.exe" "" "$INSTDIR\controller.ico" 0
    IfErrors 0 +3
      StrCpy $FailStep "create_shortcut"
      Goto registrationFailed
    ${If} $Verify == 1
      Goto done
    ${EndIf}
    ClearErrors
    WriteRegStr HKCU "${KEY}" "DisplayName" "DualFusion"
    WriteRegStr HKCU "${KEY}" "DisplayVersion" "${VERSION}"
    WriteRegStr HKCU "${KEY}" "Publisher" "DualFusion"
    WriteRegStr HKCU "${KEY}" "InstallLocation" "$INSTDIR"
    WriteRegStr HKCU "${KEY}" "DisplayIcon" "$INSTDIR\DualFusion.exe,0"
    WriteRegStr HKCU "${KEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
    WriteRegDWORD HKCU "${KEY}" "NoModify" 1
    WriteRegDWORD HKCU "${KEY}" "NoRepair" 1
    WriteRegDWORD HKCU "${KEY}" "EstimatedSize" ${SIZEKB}
    IfErrors 0 +3
      StrCpy $FailStep "write_registry"
      Goto registrationFailed
    SetOutPath "$PLUGINSDIR"
    StrCpy $0 $Lock
    System::Call 'kernel32::CloseHandle(p r0)'
    StrCpy $Lock 0
    ClearErrors
    ExecWait '"$PLUGINSDIR\SetupHost.exe" launch $Result ${VERSION}' $0
    IfErrors 0 +3
      StrCpy $FailStep "launch"
      Goto registrationFailed
    StrCmp $0 0 launched
    StrCmp $0 1460 startupUnknown
    StrCpy $FailStep "launch"
    StrCpy $FailErr $0
    Goto registrationFailed
  launched:
    ; Refresh only this app's Shell items after the new version starts successfully.
    System::Call 'shell32::SHChangeNotify(i 0x2000, i 0x0005, w "$INSTDIR\controller.ico", p 0)'
    System::Call 'shell32::SHChangeNotify(i 0x2000, i 0x0005, w "$INSTDIR\DualFusion.exe", p 0)'
    System::Call 'shell32::SHChangeNotify(i 0x2000, i 0x0005, w "$Shortcut", p 0)'
    IfFileExists "$RemoveRoot\Uninstall.exe" 0 done
    !insertmacro RemovePayload
    ; Previous self-contained Windows App SDK builds shipped these optional/unused files.
    Delete "$RemoveRoot\onnxruntime.dll"
    Delete "$RemoveRoot\DirectML.dll"
    Delete "$RemoveRoot\Microsoft.ML.OnnxRuntime.dll"
    Delete "$RemoveRoot\onnxruntime_providers_shared.dll"
    Delete "$RemoveRoot\NpuDetect\NPUDetect.dll"
    RMDir "$RemoveRoot\NpuDetect"
    Delete "$RemoveRoot\Microsoft.DiaSymReader.Native.amd64.dll"
    Delete "$RemoveRoot\mscordaccore.dll"
    Delete "$RemoveRoot\mscordbi.dll"
    Delete "$RemoveRoot\createdump.exe"
    Delete "$RemoveRoot\WebView2Loader.dll"
    Delete "$RemoveRoot\Microsoft.Web.WebView2.Core.dll"
    Delete "$RemoveRoot\Microsoft.Web.WebView2.Core.Projection.dll"
    Delete "$RemoveRoot\Microsoft.Windows.Widgets.dll"
    Delete "$RemoveRoot\Microsoft.Windows.Widgets.Projection.dll"
    Delete "$RemoveRoot\Microsoft.Windows.Widgets.winmd"
    Delete "$RemoveRoot\Microsoft.Windows.AI.*.dll"
    Delete "$RemoveRoot\Microsoft.Windows.AI.*.winmd"
    Delete "$RemoveRoot\Microsoft.Windows.AI.winmd"
    Delete "$RemoveRoot\Microsoft.Windows.Workloads*.dll"
    Delete "$RemoveRoot\Microsoft.Windows.Workloads.winmd"
    Delete "$RemoveRoot\Microsoft.Windows.Private.Workloads.*.winmd"
    Delete "$RemoveRoot\workloads*.json"
    Delete "$RemoveRoot\Microsoft.Windows.Vision*.winmd"
    Delete "$RemoveRoot\Microsoft.Windows.Internal.Vision.winmd"
    Delete "$RemoveRoot\Microsoft.Windows.SemanticSearch.winmd"
    Delete "$RemoveRoot\Microsoft.Graphics.ImagingInternal*.winmd"
    Delete "$RemoveRoot\Microsoft.Security.Authentication.OAuth.Projection.dll"
    Delete "$RemoveRoot\Microsoft.Security.Authentication.OAuth.winmd"
    Delete "$RemoveRoot\Microsoft.Windows.AppNotifications*.dll"
    Delete "$RemoveRoot\Microsoft.Windows.AppNotifications*.winmd"
    Delete "$RemoveRoot\Microsoft.Windows.PushNotifications*.dll"
    Delete "$RemoveRoot\Microsoft.Windows.PushNotifications*.winmd"
    Delete "$RemoveRoot\PushNotificationsLongRunningTask.ProxyStub.dll"
    ; Remove legacy non-zh-CN/en-US WinUI MUI files only (never touch unknown user files).
    FindFirst $CleanFindHandle $CleanSubDir "$RemoveRoot\*"
    cleanMuiLoop:
      StrCmp $CleanSubDir "" cleanMuiDone
      StrCmp $CleanSubDir "." cleanMuiNext
      StrCmp $CleanSubDir ".." cleanMuiNext
      IfFileExists "$RemoveRoot\$CleanSubDir\*.*" 0 cleanMuiNext
        Delete "$RemoveRoot\$CleanSubDir\Microsoft.ui.xaml.dll.mui"
        Delete "$RemoveRoot\$CleanSubDir\Microsoft.UI.Xaml.Phone.dll.mui"
        RMDir "$RemoveRoot\$CleanSubDir"
      cleanMuiNext:
        FindNext $CleanFindHandle $CleanSubDir
        Goto cleanMuiLoop
    cleanMuiDone:
    FindClose $CleanFindHandle
    Delete "$RemoveRoot\Uninstall.exe"
    RMDir "$RemoveRoot"
    Goto done
  startupUnknown:
    SetErrorLevel 1460
    Abort
  registrationFailed:
    SetOutPath "$PLUGINSDIR"
    IfFileExists "$RemoveRoot\Uninstall.exe" 0 failed
    !insertmacro MoveDirWithRetry "$INSTDIR" "$Stage" rollback_stage failed
  restore:
    SetOutPath "$PLUGINSDIR"
    IfFileExists "$RemoveRoot\Uninstall.exe" 0 failed
    !insertmacro MoveDirWithRetry "$RemoveRoot" "$INSTDIR" rollback_restore failed
    WriteRegStr HKCU "${KEY}" "DisplayVersion" "$OldVersion"
    WriteRegDWORD HKCU "${KEY}" "EstimatedSize" $OldSize
  failed:
    SetOutPath "$TEMP"
    StrCpy $0 $Lock
    StrCmp $0 "" +2
      System::Call 'kernel32::CloseHandle(p r0)'
    ${If} $Verify != 1
      ExecWait '"$PLUGINSDIR\SetupHost.exe" error $Result "$FailStep" $FailErr $FailAttempts'
      ${If} $Result == 10
      ${OrIf} $Result == 11
        IfFileExists "$INSTDIR\DualFusion.exe" 0 +2
          Exec '"$INSTDIR\DualFusion.exe" --tray'
      ${EndIf}
    ${EndIf}
    StrCmp $Stage "" showFailMsg
    StrCpy $RemoveRoot "$Stage"
    !insertmacro RemovePayload
    Delete "$Stage\Uninstall.exe"
    RMDir "$Stage"
  showFailMsg:
    ${If} $Verify != 1
      MessageBox MB_ICONSTOP "DualFusion 安装未完成（阶段：$FailStep，错误码：$FailErr）。$\r$\n请关闭正在运行的 DualFusion 或放行驱动安装提示后重试，也可查看 %LocalAppData%\DualFusion\setup.log。" /SD IDOK
    ${EndIf}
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
  ; Remove legacy & SID-scoped elevated Task Scheduler auto-start entries using structured Schedule.Service COM
  ; (distinguishes absent 0x80070002/3 from access-denied 0x80070005, preserves original user SID across UAC,
  ; and removes the \DualFusion task folder only when no tasks or subfolders remain).
  nsExec::ExecToStack `"$SYSDIR\WindowsPowerShell\v1.0\powershell.exe" -NoProfile -NonInteractive -Command "$$sid=[System.Security.Principal.WindowsIdentity]::GetCurrent().User.Value; $$leaf='AutoStart-'+($$sid -replace '[^A-Za-z0-9-]',''); $$need=$$false; function Test-Absent($$e){ $$x=if($$e.InnerException){$$e.InnerException}else{$$e}; $$x.HResult -in @(-2147024894,-2147024893) }; try{ $$ts=New-Object -ComObject Schedule.Service; $$ts.Connect(); try{ $$f=$$ts.GetFolder('\DualFusion') }catch{ if(!(Test-Absent $$_.Exception)){ $$need=$$true }; $$f=$$null }; if($$f){ foreach($$n in @('AutoStart',$$leaf)){ try{ $$f.DeleteTask($$n,0) }catch{ if(!(Test-Absent $$_.Exception)){ $$need=$$true } } }; if(!$$need){ try{ if($$f.GetTasks(1).Count -eq 0 -and $$f.GetFolders(0).Count -eq 0){ $$ts.GetFolder('\').DeleteFolder('DualFusion',0) } }catch{} } } }catch{ $$need=$$true }; Write-Output $$sid; if($$need){ exit 5 } else { exit 0 }"`
  Pop $0
  Pop $1
  ${If} $0 == 5
    ; Trim trailing CR/LF from captured original user SID so elevated UAC under another admin deletes the right task.
    trimSid:
      StrCpy $2 $1 1 -1
      StrCmp $2 "$\r" stripSid
      StrCmp $2 "$\n" stripSid trimSidDone
    stripSid:
      StrCpy $1 $1 -1
      Goto trimSid
    trimSidDone:
    ExecShellWait "runas" "$SYSDIR\WindowsPowerShell\v1.0\powershell.exe" `-NoProfile -NonInteractive -WindowStyle Hidden -Command "$$leaf='AutoStart-'+('$1' -replace '[^A-Za-z0-9-]',''); try{ $$ts=New-Object -ComObject Schedule.Service; $$ts.Connect(); $$f=$$ts.GetFolder('\DualFusion'); foreach($$n in @('AutoStart',$$leaf)){ try{ $$f.DeleteTask($$n,0) }catch{} }; try{ if($$f.GetTasks(1).Count -eq 0 -and $$f.GetFolders(0).Count -eq 0){ $$ts.GetFolder('\').DeleteFolder('DualFusion',0) } }catch{} }catch{}"` SW_HIDE
  ${EndIf}
  DeleteRegKey HKCU "${KEY}"
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR"
SectionEnd
