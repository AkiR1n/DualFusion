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
InstallDir "${BASE}"
InstallDirRegKey HKCU "${KEY}" "InstallLocation"
!define MUI_ICON "..\src\controller.ico"
!define MUI_UNICON "..\src\controller.ico"
!define MUI_PAGE_HEADER_TEXT "选择安装位置"
!define MUI_PAGE_HEADER_SUBTEXT "选择 DualFusion 的安装目录（配置文件与游戏方案仍保存在 %LocalAppData%\DualFusion）。"
!define MUI_DIRECTORYPAGE_TEXT_TOP "安装程序将把 DualFusion 安装到以下文件夹。可点击「浏览」选择其他磁盘目录（如 D:\DualFusion）；若此前已安装，默认沿用原安装目录并自动同步自启动路径。"
!define MUI_DIRECTORYPAGE_TEXT_DESTINATION "目标文件夹"
!define MUI_PAGE_CUSTOMFUNCTION_PRE DirectoryPre
!define MUI_PAGE_CUSTOMFUNCTION_LEAVE DirectoryLeave
!insertmacro MUI_PAGE_DIRECTORY
!define MUI_PAGE_HEADER_TEXT "正在安装 DualFusion"
!define MUI_PAGE_HEADER_SUBTEXT "正在为当前用户安装，完成后将自动启动到系统托盘。"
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
Var SetupLock
Var CmdParams
Var PrevDir
Var Relocating
Var BackedUpTarget
Var PromotedStage
Var StageRolledBack
Var ShortcutExistedBefore
Var CreatedShortcut
Var WroteRegistry
Var RegBackedUp
Var RestoredRegistry
Var RegRollbackFailed
Var RegInstallInvalid
Var WarnedInvalidReg
Var OldInstallLocation
Var UpdatedRunKey
Var OldRunValue
Var UpdatedTask
Var TaskSnapshotFile
Var TaskRollbackFailed
Var IsElevatedUpdate
Var HasExplicitD
Var LevelErr
Var ValErrCode
Var ValErrMsg
Var Result
Var FailStep
Var FailErr
Var FailAttempts
Var MoveAttempt
Var MoveDelay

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

; Reparse-point-safe nested deletion & directory removal shared by both installer and uninstaller.
; Walks every directory segment from $RemoveRoot down to the parent/target and skips removal if any
; directory component is a junction/symlink (FILE_ATTRIBUTE_REPARSE_POINT = 0x400).
!macro DefineSafeNestedRemove un
Function ${un}HasReparseInRelDir
  Exch $R0 ; $R0 = relative dir chain under $RemoveRoot (e.g. "drivers" or "Microsoft.UI.Xaml\Assets")
  Push $R1
  Push $R2
  Push $R3
  Push $R4
  Push $R5

  ; Verify $RemoveRoot itself is inspectable and not a reparse point (fail closed on attribute error).
  StrCpy $R4 "$RemoveRoot"
  System::Call 'kernel32::GetFileAttributesW(w R4) i.R5'
  ${If} $R5 == -1
    Goto ${un}reparseUnsafe
  ${EndIf}
  IntOp $R5 $R5 & 0x400
  ${If} $R5 != 0
    Goto ${un}reparseUnsafe
  ${EndIf}

  StrCmp $R0 "" ${un}reparseSafe
  StrLen $R2 $R0
  StrCpy $R1 0
  ${un}reparseScan:
    IntCmp $R1 $R2 ${un}reparseCheckSeg 0 ${un}reparseSafe
    StrCpy $R3 $R0 1 $R1
    StrCmp $R3 "\" ${un}reparseCheckSeg
    IntOp $R1 $R1 + 1
    Goto ${un}reparseScan
  ${un}reparseCheckSeg:
    StrCpy $R3 $R0 $R1
    StrCmp $R3 "" ${un}reparseAdvance
    StrCpy $R4 "$RemoveRoot\$R3"
    System::Call 'kernel32::GetFileAttributesW(w R4) i.R5'
    ${If} $R5 == -1
      Goto ${un}reparseUnsafe
    ${EndIf}
    IntOp $R5 $R5 & 0x400
    ${If} $R5 != 0
      Goto ${un}reparseUnsafe
    ${EndIf}
  ${un}reparseAdvance:
    IntCmp $R1 $R2 ${un}reparseSafe 0 ${un}reparseSafe
    IntOp $R1 $R1 + 1
    Goto ${un}reparseScan

  ${un}reparseUnsafe:
    StrCpy $R0 1
    Goto ${un}reparseDone
  ${un}reparseSafe:
    StrCpy $R0 0
  ${un}reparseDone:
    Pop $R5
    Pop $R4
    Pop $R3
    Pop $R2
    Pop $R1
    Exch $R0
FunctionEnd

Function ${un}SafeDeleteNested
  Exch $R0 ; $R0 = relative file path containing "\" (e.g. "drivers\hidusbf.sys")
  Push $R1
  Push $R2
  Push $R3
  StrLen $R1 $R0
  ${un}sdFindSlash:
    IntOp $R1 $R1 - 1
    IntCmp $R1 0 ${un}sdNoParent ${un}sdNoParent 0
    StrCpy $R2 $R0 1 $R1
    StrCmp $R2 "\" 0 ${un}sdFindSlash
  StrCpy $R3 $R0 $R1
  Push $R3
  Call ${un}HasReparseInRelDir
  Pop $R2
  ${If} $R2 == 0
    Delete "$RemoveRoot\$R0"
  ${EndIf}
  Goto ${un}sdDone
  ${un}sdNoParent:
    Delete "$RemoveRoot\$R0"
  ${un}sdDone:
    Pop $R3
    Pop $R2
    Pop $R1
    Pop $R0
FunctionEnd

Function ${un}SafeRMDirNested
  Exch $R0 ; $R0 = relative dir path (e.g. "drivers" or "Microsoft.UI.Xaml\Assets")
  Push $R1
  Push $R0
  Call ${un}HasReparseInRelDir
  Pop $R1
  ${If} $R1 == 0
    RMDir "$RemoveRoot\$R0"
  ${EndIf}
  Pop $R1
  Pop $R0
FunctionEnd
!macroend

!insertmacro DefineSafeNestedRemove ""
!insertmacro DefineSafeNestedRemove "un."

!macro SafeDeleteNested un relPath
  Push "${relPath}"
  Call ${un}SafeDeleteNested
!macroend

!macro SafeRMDirNested un relPath
  Push "${relPath}"
  Call ${un}SafeRMDirNested
!macroend

; Removes exact WinUI MUI resource files inside a single known non-zh-CN/en-US locale directory,
; skipping directory reparse points and never traversing or deleting unknown user files.
Function CleanKnownLocaleDir
  Exch $R0 ; $R0 = locale tag (e.g. "ja-JP")
  Push $R1
  Push $R2
  StrCpy $R1 "$RemoveRoot\$R0"
  System::Call 'kernel32::GetFileAttributesW(w R1) i.R2'
  ${If} $R2 != -1
    IntOp $R0 $R2 & 0x400
    ${If} $R0 == 0
      IntOp $R0 $R2 & 0x10
      ${If} $R0 != 0
        Delete "$R1\Microsoft.ui.xaml.dll.mui"
        Delete "$R1\Microsoft.UI.Xaml.Phone.dll.mui"
        RMDir "$R1"
      ${EndIf}
    ${EndIf}
  ${EndIf}
  Pop $R2
  Pop $R1
  Pop $R0
FunctionEnd

!macro CleanLocaleTag loc
  Push "${loc}"
  Call CleanKnownLocaleDir
!macroend

; Exact manifest + exact historical WinAppSDK file list (zero wildcards, zero arbitrary subdir traversal,
; and directory reparse-point protection across all nested paths).
!macro CleanInstalledFiles
  !insertmacro RemovePayload ""
  ; Exact historical files shipped by earlier self-contained Windows App SDK 1.8 builds.
  Delete "$RemoveRoot\onnxruntime.dll"
  Delete "$RemoveRoot\DirectML.dll"
  Delete "$RemoveRoot\Microsoft.ML.OnnxRuntime.dll"
  Delete "$RemoveRoot\onnxruntime_providers_shared.dll"
  StrCpy $0 "$RemoveRoot\NpuDetect"
  System::Call 'kernel32::GetFileAttributesW(w r0) i.r1'
  ${If} $1 != -1
    IntOp $2 $1 & 0x400
    ${If} $2 == 0
      Delete "$RemoveRoot\NpuDetect\NPUDetect.dll"
      RMDir "$RemoveRoot\NpuDetect"
    ${EndIf}
  ${EndIf}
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
  Delete "$RemoveRoot\Microsoft.Windows.AI.AICapabilities.dll"
  Delete "$RemoveRoot\Microsoft.Windows.AI.ContentModerationInternal.winmd"
  Delete "$RemoveRoot\Microsoft.Windows.AI.ContentSafety.dll"
  Delete "$RemoveRoot\Microsoft.Windows.AI.ContentSafety.Projection.dll"
  Delete "$RemoveRoot\Microsoft.Windows.AI.ContentSafety.winmd"
  Delete "$RemoveRoot\Microsoft.Windows.AI.Foundation.Projection.dll"
  Delete "$RemoveRoot\Microsoft.Windows.AI.Foundation.winmd"
  Delete "$RemoveRoot\Microsoft.Windows.AI.FoundationInternal.winmd"
  Delete "$RemoveRoot\Microsoft.Windows.AI.GenerativeInternal.winmd"
  Delete "$RemoveRoot\Microsoft.Windows.AI.Imaging.dll"
  Delete "$RemoveRoot\Microsoft.Windows.AI.Imaging.Projection.dll"
  Delete "$RemoveRoot\Microsoft.Windows.AI.Imaging.winmd"
  Delete "$RemoveRoot\Microsoft.Windows.AI.MachineLearning.dll"
  Delete "$RemoveRoot\Microsoft.Windows.AI.MachineLearning.Projection.dll"
  Delete "$RemoveRoot\Microsoft.Windows.AI.MachineLearning.winmd"
  Delete "$RemoveRoot\Microsoft.Windows.AI.Projection.dll"
  Delete "$RemoveRoot\Microsoft.Windows.AI.Text.dll"
  Delete "$RemoveRoot\Microsoft.Windows.AI.Text.Projection.dll"
  Delete "$RemoveRoot\Microsoft.Windows.AI.Text.winmd"
  Delete "$RemoveRoot\Microsoft.Windows.AI.winmd"
  Delete "$RemoveRoot\Microsoft.Windows.Internal.AI.ContentModeration.winmd"
  Delete "$RemoveRoot\Microsoft.Windows.Internal.AI.Generative.winmd"
  Delete "$RemoveRoot\Microsoft.Windows.Internal.Vision.winmd"
  Delete "$RemoveRoot\Microsoft.Windows.Workloads.dll"
  Delete "$RemoveRoot\Microsoft.Windows.Workloads.pri"
  Delete "$RemoveRoot\Microsoft.Windows.Workloads.Resources.dll"
  Delete "$RemoveRoot\Microsoft.Windows.Workloads.Resources_ec.dll"
  Delete "$RemoveRoot\Microsoft.Windows.Workloads.winmd"
  Delete "$RemoveRoot\Microsoft.Windows.Private.Workloads.SessionManager.winmd"
  Delete "$RemoveRoot\workloads.json"
  Delete "$RemoveRoot\workloads.365.json"
  Delete "$RemoveRoot\workloads.j32.json"
  Delete "$RemoveRoot\workloads.lnl.json"
  Delete "$RemoveRoot\workloads.qnn.json"
  Delete "$RemoveRoot\workloads.stx.json"
  Delete "$RemoveRoot\Microsoft.Windows.Vision.winmd"
  Delete "$RemoveRoot\Microsoft.Windows.VisionInternal.winmd"
  Delete "$RemoveRoot\Microsoft.Windows.SemanticSearch.winmd"
  Delete "$RemoveRoot\Microsoft.Graphics.ImagingInternal.winmd"
  Delete "$RemoveRoot\Microsoft.Graphics.ImagingInternal.ImageObjectRemover.winmd"
  Delete "$RemoveRoot\Microsoft.Security.Authentication.OAuth.Projection.dll"
  Delete "$RemoveRoot\Microsoft.Security.Authentication.OAuth.winmd"
  Delete "$RemoveRoot\Microsoft.Windows.AppNotifications.Builder.Projection.dll"
  Delete "$RemoveRoot\Microsoft.Windows.AppNotifications.Builder.winmd"
  Delete "$RemoveRoot\Microsoft.Windows.AppNotifications.Projection.dll"
  Delete "$RemoveRoot\Microsoft.Windows.AppNotifications.winmd"
  Delete "$RemoveRoot\Microsoft.Windows.BadgeNotifications.Projection.dll"
  Delete "$RemoveRoot\Microsoft.Windows.BadgeNotifications.winmd"
  Delete "$RemoveRoot\Microsoft.Windows.PushNotifications.Projection.dll"
  Delete "$RemoveRoot\Microsoft.Windows.PushNotifications.winmd"
  Delete "$RemoveRoot\PushNotificationsLongRunningTask.ProxyStub.dll"
  ; Exact 84 non-zh-CN/en-US WinUI 3 locale directories shipped by Microsoft.WindowsAppSDK.WinUI 1.8.
  !insertmacro CleanLocaleTag "af-ZA"
  !insertmacro CleanLocaleTag "am-ET"
  !insertmacro CleanLocaleTag "ar-SA"
  !insertmacro CleanLocaleTag "as-IN"
  !insertmacro CleanLocaleTag "az-Latn-AZ"
  !insertmacro CleanLocaleTag "bg-BG"
  !insertmacro CleanLocaleTag "bn-IN"
  !insertmacro CleanLocaleTag "bs-Latn-BA"
  !insertmacro CleanLocaleTag "ca-ES"
  !insertmacro CleanLocaleTag "ca-Es-VALENCIA"
  !insertmacro CleanLocaleTag "cs-CZ"
  !insertmacro CleanLocaleTag "cy-GB"
  !insertmacro CleanLocaleTag "da-DK"
  !insertmacro CleanLocaleTag "de-DE"
  !insertmacro CleanLocaleTag "el-GR"
  !insertmacro CleanLocaleTag "en-GB"
  !insertmacro CleanLocaleTag "es-ES"
  !insertmacro CleanLocaleTag "es-MX"
  !insertmacro CleanLocaleTag "et-EE"
  !insertmacro CleanLocaleTag "eu-ES"
  !insertmacro CleanLocaleTag "fa-IR"
  !insertmacro CleanLocaleTag "fi-FI"
  !insertmacro CleanLocaleTag "fil-PH"
  !insertmacro CleanLocaleTag "fr-CA"
  !insertmacro CleanLocaleTag "fr-FR"
  !insertmacro CleanLocaleTag "ga-IE"
  !insertmacro CleanLocaleTag "gd-gb"
  !insertmacro CleanLocaleTag "gl-ES"
  !insertmacro CleanLocaleTag "gu-IN"
  !insertmacro CleanLocaleTag "he-IL"
  !insertmacro CleanLocaleTag "hi-IN"
  !insertmacro CleanLocaleTag "hr-HR"
  !insertmacro CleanLocaleTag "hu-HU"
  !insertmacro CleanLocaleTag "hy-AM"
  !insertmacro CleanLocaleTag "id-ID"
  !insertmacro CleanLocaleTag "is-IS"
  !insertmacro CleanLocaleTag "it-IT"
  !insertmacro CleanLocaleTag "ja-JP"
  !insertmacro CleanLocaleTag "ka-GE"
  !insertmacro CleanLocaleTag "kk-KZ"
  !insertmacro CleanLocaleTag "km-KH"
  !insertmacro CleanLocaleTag "kn-IN"
  !insertmacro CleanLocaleTag "kok-IN"
  !insertmacro CleanLocaleTag "ko-KR"
  !insertmacro CleanLocaleTag "lb-LU"
  !insertmacro CleanLocaleTag "lo-LA"
  !insertmacro CleanLocaleTag "lt-LT"
  !insertmacro CleanLocaleTag "lv-LV"
  !insertmacro CleanLocaleTag "mi-NZ"
  !insertmacro CleanLocaleTag "mk-MK"
  !insertmacro CleanLocaleTag "ml-IN"
  !insertmacro CleanLocaleTag "mr-IN"
  !insertmacro CleanLocaleTag "ms-MY"
  !insertmacro CleanLocaleTag "mt-MT"
  !insertmacro CleanLocaleTag "nb-NO"
  !insertmacro CleanLocaleTag "ne-NP"
  !insertmacro CleanLocaleTag "nl-NL"
  !insertmacro CleanLocaleTag "nn-NO"
  !insertmacro CleanLocaleTag "or-IN"
  !insertmacro CleanLocaleTag "pa-IN"
  !insertmacro CleanLocaleTag "pl-PL"
  !insertmacro CleanLocaleTag "pt-BR"
  !insertmacro CleanLocaleTag "pt-PT"
  !insertmacro CleanLocaleTag "quz-PE"
  !insertmacro CleanLocaleTag "ro-RO"
  !insertmacro CleanLocaleTag "ru-RU"
  !insertmacro CleanLocaleTag "sk-SK"
  !insertmacro CleanLocaleTag "sl-SI"
  !insertmacro CleanLocaleTag "sq-AL"
  !insertmacro CleanLocaleTag "sr-Cyrl-BA"
  !insertmacro CleanLocaleTag "sr-Cyrl-RS"
  !insertmacro CleanLocaleTag "sr-Latn-RS"
  !insertmacro CleanLocaleTag "sv-SE"
  !insertmacro CleanLocaleTag "ta-IN"
  !insertmacro CleanLocaleTag "te-IN"
  !insertmacro CleanLocaleTag "th-TH"
  !insertmacro CleanLocaleTag "tr-TR"
  !insertmacro CleanLocaleTag "tt-RU"
  !insertmacro CleanLocaleTag "ug-CN"
  !insertmacro CleanLocaleTag "uk-UA"
  !insertmacro CleanLocaleTag "ur-PK"
  !insertmacro CleanLocaleTag "uz-Latn-UZ"
  !insertmacro CleanLocaleTag "vi-VN"
  !insertmacro CleanLocaleTag "zh-TW"
  Delete "$RemoveRoot\Uninstall.exe"
  RMDir "$RemoveRoot"
!macroend

!macro RestoreUninstallRegistryExact
  ${If} $RestoredRegistry == 0
    ClearErrors
    StrCpy $0 32
    ${If} $RegBackedUp == 1
      ExecWait '"$PLUGINSDIR\SetupHost.exe" restore-reg "$PLUGINSDIR\reg-backup.xml"' $0
      IfErrors 0 +2
        StrCpy $0 32
    ${EndIf}
    ${If} $0 == 0
      StrCpy $RestoredRegistry 1
      StrCpy $RegRollbackFailed 0
    ${Else}
      StrCpy $RegRollbackFailed 1
      ExecWait '"$PLUGINSDIR\SetupHost.exe" error $Result "rollback_reg" $0 0'
    ${EndIf}
  ${EndIf}
!macroend

; Canonicalizes a local drive path (strips quotes/whitespace/trailing slash while preserving "X:\").
; Rejects empty/relative/UNC paths, invalid characters, and non-existent or CD-ROM drives.
!macro DefineNormalizeDir un
Function ${un}NormalizeDir
  Exch $R0
  Push $R1
  Push $R2
  Push $R3
  Push $R4
  Push $R5

  ${un}normLead:
    StrCpy $R1 $R0 1
    StrCmp $R1 "" ${un}normInvalid
    StrCmp $R1 " " ${un}normStripLead
    StrCmp $R1 "$\t" ${un}normStripLead
    StrCmp $R1 '"' ${un}normStripLead ${un}normTrail
  ${un}normStripLead:
    StrCpy $R0 $R0 "" 1
    Goto ${un}normLead

  ${un}normTrail:
    StrCpy $R1 $R0 1 -1
    StrCmp $R1 "" ${un}normInvalid
    StrCmp $R1 " " ${un}normStripTrail
    StrCmp $R1 "$\t" ${un}normStripTrail
    StrCmp $R1 '"' ${un}normStripTrail ${un}normCheckRoot
  ${un}normStripTrail:
    StrCpy $R0 $R0 -1
    Goto ${un}normTrail

  ${un}normCheckRoot:
    StrLen $R4 $R0
    IntCmp $R4 3 0 ${un}normInvalid 0
    StrCpy $R1 $R0 1 0
    StrCpy $R2 $R0 1 1
    StrCpy $R3 $R0 1 2
    StrCmp $R2 ":" 0 ${un}normInvalid
    StrCmp $R3 "\" ${un}normCheckDrive
    StrCmp $R3 "/" ${un}normCheckDrive ${un}normInvalid

  ${un}normCheckDrive:
    StrCpy $R2 "$R1:\"
    System::Call 'kernel32::GetDriveTypeW(w R2) i.R5'
    IntCmp $R5 0 ${un}normInvalid
    IntCmp $R5 1 ${un}normInvalid
    IntCmp $R5 5 ${un}normInvalid

  StrCpy $R4 $R0 "" 2
  StrCpy $R5 0
  ${un}normScanChar:
    StrCpy $R1 $R4 1 $R5
    StrCmp $R1 "" ${un}normFull
    StrCmp $R1 '"' ${un}normInvalid
    StrCmp $R1 '*' ${un}normInvalid
    StrCmp $R1 '?' ${un}normInvalid
    StrCmp $R1 '<' ${un}normInvalid
    StrCmp $R1 '>' ${un}normInvalid
    StrCmp $R1 '|' ${un}normInvalid
    StrCmp $R1 ':' ${un}normInvalid
    IntOp $R5 $R5 + 1
    Goto ${un}normScanChar

  ${un}normFull:
    System::Call 'kernel32::GetFullPathNameW(w R0, i ${NSIS_MAX_STRLEN}, t.R4, p 0) i.R5'
    IntCmp $R5 0 ${un}normInvalid
    IntCmp $R5 ${NSIS_MAX_STRLEN} ${un}normInvalid 0 ${un}normInvalid
    StrCpy $R0 $R4
    StrCmp $R0 "" ${un}normInvalid
    StrCpy $R2 $R0 1 1
    StrCpy $R3 $R0 1 2
    StrCmp $R2 ":" 0 ${un}normInvalid
    StrCmp $R3 "\" 0 ${un}normInvalid

  ${un}normStripSlash:
    StrLen $R4 $R0
    IntCmp $R4 3 ${un}normDone ${un}normInvalid 0
    StrCpy $R1 $R0 1 -1
    StrCmp $R1 "\" 0 ${un}normDone
    StrCpy $R0 $R0 -1
    Goto ${un}normStripSlash

  ${un}normInvalid:
    StrCpy $R0 ""

  ${un}normDone:
    Pop $R5
    Pop $R4
    Pop $R3
    Pop $R2
    Pop $R1
    Exch $R0
FunctionEnd
!macroend

!insertmacro DefineNormalizeDir ""
!insertmacro DefineNormalizeDir "un."

; Reads the unmodified Win32 command line (GetCommandLineW) because NSIS's startup truncates
; $CMDLINE at /D= before .onInit (and silently ignores invalid /D= like /D=C:\ or relative paths).
; Sets $HasExplicitD (1 if /D= present, else 0) and returns the raw path tail on stack.
Function ExtractExplicitDParam
  Push $R0
  Push $R1
  Push $R2
  Push $R3
  Push $R4
  StrCpy $HasExplicitD 0
  System::Call 'kernel32::GetCommandLineW() t.R0'
  StrCpy $R1 0
  StrLen $R2 $R0
  StrCpy $R4 $R0 1 0
  StrCmp $R4 '"' dSkipQuoted dSkipUnquoted
  dSkipQuoted:
    IntOp $R1 $R1 + 1
    IntCmp $R1 $R2 dNotFound 0 dNotFound
    StrCpy $R4 $R0 1 $R1
    StrCmp $R4 '"' 0 dSkipQuoted
    IntOp $R1 $R1 + 1
    Goto dScanLoop
  dSkipUnquoted:
    IntCmp $R1 $R2 dNotFound 0 dNotFound
    StrCpy $R4 $R0 1 $R1
    StrCmp $R4 " " dScanLoop
    StrCmp $R4 "$\t" dScanLoop
    IntOp $R1 $R1 + 1
    Goto dSkipUnquoted
  dScanLoop:
    IntCmp $R1 $R2 dNotFound 0 dNotFound
    IntCmp $R1 0 dCheckTok
    IntOp $R3 $R1 - 1
    StrCpy $R4 $R0 1 $R3
    StrCmp $R4 " " dCheckTok
    StrCmp $R4 "$\t" dCheckTok dScanNext
  dCheckTok:
    StrCpy $R4 $R0 3 $R1
    StrCmp $R4 "/D=" 0 dScanNext
    IntOp $R3 $R1 + 3
    StrCpy $R0 $R0 "" $R3
    StrCpy $HasExplicitD 1
    dTrimTrail:
      StrCpy $R4 $R0 1 -1
      StrCmp $R4 " " dStripTrail
      StrCmp $R4 "$\t" dStripTrail dDone
    dStripTrail:
      StrCpy $R0 $R0 -1
      Goto dTrimTrail
  dScanNext:
    IntOp $R1 $R1 + 1
    Goto dScanLoop
  dNotFound:
    StrCpy $R0 ""
  dDone:
    Pop $R4
    Pop $R3
    Pop $R2
    Pop $R1
    Exch $R0
FunctionEnd

; Usage: Push $Child ; Push $Parent ; Call IsSameOrSubPath ; Pop $Result (1 or 0)
Function IsSameOrSubPath
  Exch $R1
  Exch
  Exch $R0
  Push $R2
  Push $R3
  StrCmp $R0 "" isSubFalse
  StrCmp $R1 "" isSubFalse
  StrCmp $R0 $R1 isSubTrue
  StrCpy $R2 "$R1\"
  StrLen $R3 $R2
  StrCpy $R2 $R0 $R3
  StrCmp $R2 "$R1\" isSubTrue isSubFalse
  isSubTrue:
    StrCpy $R0 1
    Goto isSubDone
  isSubFalse:
    StrCpy $R0 0
  isSubDone:
    Pop $R3
    Pop $R2
    Exch $R0
    Exch
    Pop $R1
FunctionEnd

; Usage: Push $Dir ; Call IsDirEmpty ; Pop $Result (1 if empty, 0 if non-empty or unreadable)
Function IsDirEmpty
  Exch $R0
  Push $R1
  Push $R2
  StrCpy $R1 0
  ClearErrors
  FindFirst $R2 $R0 "$R0\*"
  IfErrors dirEmptyDone
  StrCpy $R1 1
  dirEmptyLoop:
    StrCmp $R0 "" dirEmptyClose
    StrCmp $R0 "." dirEmptyNext
    StrCmp $R0 ".." dirEmptyNext
    StrCpy $R1 0
    Goto dirEmptyClose
  dirEmptyNext:
    FindNext $R2 $R0
    Goto dirEmptyLoop
  dirEmptyClose:
    FindClose $R2
  dirEmptyDone:
    StrCpy $R0 $R1
    Pop $R2
    Pop $R1
    Exch $R0
FunctionEnd

; Validates and normalizes $INSTDIR (lexical, writeability, canonical filesystem identity & strict ownership).
; Sets $ValErrCode (0 on success, 80 invalid/occupied/alias, 5 access denied) and $ValErrMsg.
Function ValidateInstallDir
  Push $R0
  Push $R1
  Push $R2
  Push $R3
  Push $R4
  StrCpy $ValErrCode 0
  StrCpy $ValErrMsg ""

  Push $INSTDIR
  Call NormalizeDir
  Pop $R0
  ${If} $R0 == ""
    StrCpy $ValErrCode 80
    StrCpy $ValErrMsg "请选择有效的本地磁盘安装目录（例如 D:\DualFusion）。"
    Goto valDone
  ${EndIf}
  StrLen $R1 $R0
  ${If} $R1 <= 3
    StrCpy $ValErrCode 80
    StrCpy $ValErrMsg "不能直接安装到磁盘根目录（$R0），请指定子文件夹（例如 D:\DualFusion）。"
    Goto valDone
  ${EndIf}
  StrCpy $INSTDIR $R0

  ; Protect user config/data folder (%LocalAppData%\DualFusion) and its ancestors.
  Push "$LOCALAPPDATA\DualFusion"
  Call NormalizeDir
  Pop $R1
  ${If} $R1 != ""
    Push $INSTDIR
    Push $R1
    Call IsSameOrSubPath
    Pop $R2
    ${If} $R2 == 1
      StrCpy $ValErrCode 80
      StrCpy $ValErrMsg "不能安装到 DualFusion 配置数据目录（$R1）或其子目录，请另选目录。"
      Goto valDone
    ${EndIf}
    Push $R1
    Push $INSTDIR
    Call IsSameOrSubPath
    Pop $R2
    ${If} $R2 == 1
      StrCpy $ValErrCode 80
      StrCpy $ValErrMsg "不能将安装目录设在配置数据目录的上级文件夹，请指定独立的 DualFusion 子目录。"
      Goto valDone
    ${EndIf}
  ${EndIf}

  ; Prevent installing onto or above the folder containing the running Setup.exe.
  Push "$EXEDIR"
  Call NormalizeDir
  Pop $R1
  ${If} $R1 != ""
    Push $R1
    Push $INSTDIR
    Call IsSameOrSubPath
    Pop $R2
    ${If} $R2 == 1
      StrCpy $ValErrCode 80
      StrCpy $ValErrMsg "不能安装到当前安装程序所在目录（$R1），请另选其他目录。"
      Goto valDone
    ${EndIf}
  ${EndIf}

  ; When relocating from an existing install directory, forbid lexical nesting inside/above the old install dir.
  ${If} $PrevDir != ""
    StrCmp $PrevDir $INSTDIR valCheckTarget
    Push $INSTDIR
    Push $PrevDir
    Call IsSameOrSubPath
    Pop $R2
    ${If} $R2 == 1
      StrCpy $ValErrCode 80
      StrCpy $ValErrMsg "新安装目录不能位于原安装目录（$PrevDir）内部，请另选目录。"
      Goto valDone
    ${EndIf}
    Push $PrevDir
    Push $INSTDIR
    Call IsSameOrSubPath
    Pop $R2
    ${If} $R2 == 1
      StrCpy $ValErrCode 80
      StrCpy $ValErrMsg "新安装目录不能是原安装目录（$PrevDir）的上级目录，请另选目录。"
      Goto valDone
    ${EndIf}
  ${EndIf}

  valCheckTarget:
  ; Inspect existing target path via GetFileAttributesW (handles empty dirs, files, reparse points, and NTFS roots).
  StrCpy $R2 "$INSTDIR"
  System::Call 'kernel32::GetFileAttributesW(w R2) i.R3'
  ${If} $R3 != -1
    IntOp $R4 $R3 & 0x400
    ${If} $R4 != 0
      StrCpy $ValErrCode 80
      StrCpy $ValErrMsg "不支持直接安装到符号链接或目录联接点，请选择真实本地文件夹：$INSTDIR。"
      Goto valDone
    ${EndIf}
    IntOp $R4 $R3 & 0x10
    ${If} $R4 == 0
      StrCpy $ValErrCode 80
      StrCpy $ValErrMsg "所选路径已存在同名文件，无法作为安装目录：$INSTDIR。"
      Goto valDone
    ${EndIf}
    IfFileExists "$INSTDIR\portable.flag" 0 valNotPortable
      StrCpy $ValErrCode 80
      StrCpy $ValErrMsg "所选目录是 DualFusion 便携版目录，请另选安装目录以避免覆盖便携版数据。"
      Goto valDone
    valNotPortable:
    Push $INSTDIR
    Call IsDirEmpty
    Pop $R2
    ${If} $R2 == 1
      Goto valCheckCanonical
    ${EndIf}
    IfFileExists "$INSTDIR\DualFusion.exe" valCheckCanonical
    StrCpy $ValErrCode 80
    StrCpy $ValErrMsg "安装目录已被其他文件占用，请选择空目录或新建子文件夹：$INSTDIR。"
    Goto valDone
  ${EndIf}

  valCheckCanonical:
  ; Canonical volume-GUID identity & positive DualFusion ownership verification across junctions, substs, and aliases.
  ClearErrors
  ExecWait '"$PLUGINSDIR\SetupHost.exe" check-paths "$INSTDIR" "$PrevDir" "$EXEDIR"' $R3
  IfErrors valCanonicalFail
  ${If} $R3 == 81
    StrCpy $ValErrCode 80
    StrCpy $ValErrMsg "所选路径与原安装目录指向同一物理文件夹（存在符号链接或映射盘），请直接使用原路径或另选独立目录。"
    Goto valDone
  ${ElseIf} $R3 == 82
    StrCpy $ValErrCode 80
    StrCpy $ValErrMsg "不支持直接安装到符号链接或目录联接点，请选择真实本地文件夹：$INSTDIR。"
    Goto valDone
  ${ElseIf} $R3 != 0
    valCanonicalFail:
    StrCpy $ValErrCode 80
    StrCpy $ValErrMsg "安装目录无效、被非本程序文件占用或与现有目录存在路径别名冲突，请另选目录：$INSTDIR。"
    Goto valDone
  ${EndIf}

  ; Walk up from $INSTDIR\.. using GetFullPathNameW (works even when intermediate parents do not exist yet).
  StrCpy $R2 "$INSTDIR\.."
  System::Call 'kernel32::GetFullPathNameW(w R2, i ${NSIS_MAX_STRLEN}, t.R1, p 0) i.R3'
  IntCmp $R3 0 valBadParent
  IntCmp $R3 ${NSIS_MAX_STRLEN} valBadParent 0 valBadParent
  valWalkParent:
    System::Call 'kernel32::GetFileAttributesW(w R1) i.R3'
    ${If} $R3 != -1
      IntOp $R4 $R3 & 0x10
      ${If} $R4 == 0
        StrCpy $ValErrCode 80
        StrCpy $ValErrMsg "上级路径存在同名文件，无法创建目录：$R1。"
        Goto valDone
      ${EndIf}
      Goto valProbeParent
    ${EndIf}
    StrCpy $R4 "$R1\.."
    System::Call 'kernel32::GetFullPathNameW(w R4, i ${NSIS_MAX_STRLEN}, t.R2, p 0) i.R3'
    IntCmp $R3 0 valBadParent
    StrCmp $R2 $R1 valBadParent
    StrCpy $R1 $R2
    Goto valWalkParent

  valBadParent:
    StrCpy $ValErrCode 80
    StrCpy $ValErrMsg "目标驱动器或上级路径不可用，请重新选择安装目录。"
    Goto valDone

  valProbeParent:
    ClearErrors
    GetTempFileName $R2 "$R1"
    IfErrors valNoWrite
    Delete "$R2"

  ; If $INSTDIR already exists as a directory, also verify write access inside it.
  StrCpy $R2 "$INSTDIR"
  System::Call 'kernel32::GetFileAttributesW(w R2) i.R3'
  ${If} $R3 != -1
    ClearErrors
    GetTempFileName $R2 "$INSTDIR"
    IfErrors valNoWrite
    Delete "$R2"
  ${EndIf}
  Goto valDone

  valNoWrite:
    StrCpy $ValErrCode 5
    StrCpy $ValErrMsg "当前用户没有该目录的写入权限（如 C:\Program Files 等系统受保护目录）。请选择用户可写目录（如 D:\DualFusion），或右键以管理员身份运行安装程序。"

  valDone:
    Pop $R4
    Pop $R3
    Pop $R2
    Pop $R1
    Pop $R0
FunctionEnd

Function ReleaseSetupLock
  StrCmp $SetupLock "" releaseSetupDone
  StrCmp $SetupLock "0" releaseSetupDone
    StrCpy $0 $SetupLock
    System::Call 'kernel32::CloseHandle(p r0)'
    StrCpy $SetupLock 0
  releaseSetupDone:
FunctionEnd

; Checks if the currently installed DualFusion or a relocated elevated startup task requires elevation.
; Returns 0 to continue, returns 740 if user declined UAC in interactive mode (stay on Directory page),
; or Quits after spawning the elevated child / on fatal level check errors (preserving exact error code).
Function CheckElevationLevel
  StrCpy $LevelErr 740
  ClearErrors
  ExecWait '"$PLUGINSDIR\SetupHost.exe" level "$PrevDir" "$INSTDIR"' $0
  IfErrors levelError
  StrCmp $0 0 levelOK
  ${If} $0 != 740
    StrCpy $LevelErr $0
    Goto levelError
  ${EndIf}
  StrCmp $IsElevatedUpdate 1 levelError
  ; Release single-instance setup mutex before spawning elevated child.
  Call ReleaseSetupLock
  ; Only the active elevated instance or elevated task relocation needs matching integrity level.
  ClearErrors
  ExecShellWait "runas" "$EXEPATH" '/S /UPDATE /D=$INSTDIR' SW_SHOWNORMAL $2
  IfErrors uacDeclined
  StrCmp $2 0 0 reportChild
  ReadRegStr $3 HKCU "${KEY}" "DisplayVersion"
  StrCmp $3 "${VERSION}" 0 childIncomplete
  ReadRegStr $4 HKCU "${KEY}" "InstallLocation"
  Push $4
  Call NormalizeDir
  Pop $4
  StrCmp $4 $INSTDIR reportChild
  childIncomplete:
    StrCpy $2 32
  reportChild:
  ${If} $2 != 0
    MessageBox MB_ICONSTOP "DualFusion 提权安装未完成（错误码：$2）。$\r$\n请关闭正在运行的 DualFusion 或放行驱动安装提示后重试，也可查看 %LocalAppData%\DualFusion\setup.log。" /SD IDOK
  ${EndIf}
  SetErrorLevel $2
  Quit
  uacDeclined:
    ${If} ${Silent}
      SetErrorLevel 740
      Quit
    ${EndIf}
    System::Call 'kernel32::CreateMutexW(p 0, i 0, w "Local\DualFusion.Setup") p.r0 ?e'
    Pop $1
    StrCpy $SetupLock $0
    ${If} $0 == 0
    ${OrIf} $1 == 183
      ${If} $0 != 0
        System::Call 'kernel32::CloseHandle(p r0)'
      ${EndIf}
      StrCpy $SetupLock 0
      SetErrorLevel 1618
      Quit
    ${EndIf}
    MessageBox MB_ICONINFORMATION "当前运行的 DualFusion 或管理员开机自启任务需要管理员权限才能更新，请同意权限提示，或先从系统托盘退出 DualFusion 后重试。"
    Push 740
    Return
  levelError:
    MessageBox MB_ICONSTOP "无法初始化 DualFusion 安装程序（权限检查失败，错误码：$LevelErr）。请关闭正在运行的 DualFusion 后以标准用户重试，或查看 %LocalAppData%\DualFusion\setup.log。" /SD IDOK
    SetErrorLevel $LevelErr
    Quit
  levelOK:
    Push 0
FunctionEnd

Function .onInit
  SetShellVarContext current
  SetRegView 64
  ${IfNot} ${RunningX64}
    MessageBox MB_ICONSTOP "DualFusion 需要 64 位 Windows。" /SD IDOK
    SetErrorLevel 1
    Abort
  ${EndIf}
  StrCpy $Verify 0
  StrCpy $SetupLock 0
  StrCpy $Lock 0
  StrCpy $CmdParams ""
  StrCpy $PrevDir ""
  StrCpy $Relocating 0
  StrCpy $BackedUpTarget 0
  StrCpy $PromotedStage 0
  StrCpy $StageRolledBack 0
  StrCpy $ShortcutExistedBefore 0
  StrCpy $CreatedShortcut 0
  StrCpy $WroteRegistry 0
  StrCpy $RegBackedUp 0
  StrCpy $RestoredRegistry 0
  StrCpy $RegRollbackFailed 0
  StrCpy $RegInstallInvalid 0
  StrCpy $WarnedInvalidReg 0
  StrCpy $OldInstallLocation ""
  StrCpy $UpdatedRunKey 0
  StrCpy $OldRunValue ""
  StrCpy $UpdatedTask 0
  StrCpy $TaskSnapshotFile ""
  StrCpy $TaskRollbackFailed 0
  StrCpy $IsElevatedUpdate 0
  StrCpy $HasExplicitD 0
  StrCpy $LevelErr 0
  StrCpy $Shortcut "$SMPROGRAMS\DualFusion.lnk"
  ${GetParameters} $CmdParams
  ; Isolated payload validation. Never use system shortcuts, user registry or the real app.
  ${If} $CmdParams == "/S /VERIFY"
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

  ; Acquire single-instance setup lock BEFORE snapshotting registration metadata or validating paths.
  System::Call 'kernel32::CreateMutexW(p 0, i 0, w "Local\DualFusion.Setup") p.r0 ?e'
  Pop $1
  StrCpy $SetupLock $0
  ${If} $0 == 0
  ${OrIf} $1 == 183
    ${If} $0 != 0
      System::Call 'kernel32::CloseHandle(p r0)'
    ${EndIf}
    StrCpy $SetupLock 0
    ${IfNot} ${Silent}
      MessageBox MB_ICONINFORMATION "已有 DualFusion 安装程序正在运行。" /SD IDOK
    ${EndIf}
    SetErrorLevel 1618
    Abort
  ${EndIf}

  ; Detect /UPDATE recursion guard from preserved $CmdParams (never clobbered by System::Call).
  ClearErrors
  ${GetOptions} $CmdParams "/UPDATE" $1
  IfErrors +2
    StrCpy $IsElevatedUpdate 1

  ; Detect explicit /D=... override directly from Win32 GetCommandLineW() so invalid /D= values
  ; (e.g. drive root /D=C:\ or relative paths ignored by NSIS's default parser) are rejected rather
  ; than silently falling back to the default install directory.
  Call ExtractExplicitDParam
  Pop $1

  ; Snapshot exact Uninstall registry state (9 installer-owned values) while holding setup lock;
  ; abort BEFORE any mutations if the backup cannot be established.
  ReadRegStr $OldInstallLocation HKCU "${KEY}" "InstallLocation"
  ClearErrors
  StrCpy $2 32
  ExecWait '"$PLUGINSDIR\SetupHost.exe" backup-reg "$PLUGINSDIR\reg-backup.xml"' $2
  IfErrors regBackupFail
  StrCmp $2 0 regBackupOk regBackupFail
  regBackupFail:
    ExecWait '"$PLUGINSDIR\SetupHost.exe" error 0 "backup_reg" $2 0'
    ${IfNot} ${Silent}
      MessageBox MB_ICONSTOP "无法备份当前安装注册信息（错误码：$2），已中止安装以保护现有配置。请查看 %LocalAppData%\DualFusion\setup.log。" /SD IDOK
    ${EndIf}
    SetErrorLevel 32
    Abort
  regBackupOk:
    StrCpy $RegBackedUp 1

  ; Three-state InstallLocation query aligned with CoreRuntime.ReadRegisteredInstallLocation:
  ; 0=confirmed absent, 10=present & valid (UTF-16LE file), 80=empty/wrong-type/invalid/unavailable/unreadable.
  ClearErrors
  ExecWait '"$PLUGINSDIR\SetupHost.exe" read-reg "$PLUGINSDIR\reg-loc.txt"' $2
  IfErrors regReadInvalid
  ${If} $2 == 10
    ClearErrors
    FileOpen $3 "$PLUGINSDIR\reg-loc.txt" r
    IfErrors regReadInvalid
    FileReadUTF16LE $3 $PrevDir
    IfErrors regReadCloseInvalid
    FileClose $3
    Delete "$PLUGINSDIR\reg-loc.txt"
    Push $PrevDir
    Call NormalizeDir
    Pop $PrevDir
    StrLen $3 $PrevDir
    ${If} $PrevDir == ""
    ${OrIf} $3 <= 3
      Goto regReadInvalid
    ${EndIf}
  ${ElseIf} $2 == 0
    IfFileExists "${BASE}\DualFusion.exe" 0 +3
      IfFileExists "${BASE}\portable.flag" +2 0
        StrCpy $PrevDir "${BASE}"
  ${Else}
    Goto regReadInvalid
  ${EndIf}
  Goto regReadDone

  regReadCloseInvalid:
    FileClose $3
    Delete "$PLUGINSDIR\reg-loc.txt"
  regReadInvalid:
    StrCpy $PrevDir ""
    StrCpy $RegInstallInvalid 1
  regReadDone:

  ${If} $HasExplicitD == 1
    StrCpy $INSTDIR $1
  ${Else}
    ${If} $RegInstallInvalid == 1
      ${If} ${Silent}
        ExecWait '"$PLUGINSDIR\SetupHost.exe" error 0 "validate_reg" 80 0'
        SetErrorLevel 80
        Abort
      ${EndIf}
      StrCpy $INSTDIR "${BASE}"
    ${ElseIf} $PrevDir != ""
      StrCpy $INSTDIR $PrevDir
    ${Else}
      StrCpy $INSTDIR "${BASE}"
    ${EndIf}
  ${EndIf}

  ${If} ${Silent}
    Call ValidateInstallDir
    ${If} $ValErrCode != 0
      ExecWait '"$PLUGINSDIR\SetupHost.exe" error 0 "validate_dir" $ValErrCode 0'
      SetErrorLevel $ValErrCode
      Abort
    ${EndIf}
    Call CheckElevationLevel
    Pop $0
    ${If} $0 != 0
      SetErrorLevel $0
      Abort
    ${EndIf}
  ${EndIf}
FunctionEnd

Function DirectoryPre
  ${If} $RegInstallInvalid == 1
  ${AndIf} $HasExplicitD == 0
  ${AndIf} $WarnedInvalidReg == 0
    StrCpy $WarnedInvalidReg 1
    MessageBox MB_ICONEXCLAMATION "检测到原已注册的安装目录（$OldInstallLocation）当前不可用或无效。请确认目标盘符已连接，或在下方重新选择安装目录。"
  ${EndIf}
FunctionEnd

Function DirectoryLeave
  Call ValidateInstallDir
  ${If} $ValErrCode != 0
    MessageBox MB_ICONEXCLAMATION "$ValErrMsg"
    Abort
  ${EndIf}
  Call CheckElevationLevel
  Pop $0
  ${If} $0 != 0
    Abort
  ${EndIf}
FunctionEnd

Section "DualFusion"
  ; Stage beside the destination so updates can use same-volume directory renames.
  InitPluginsDir
  StrCpy $Result 0
  StrCpy $FailStep ""
  StrCpy $FailErr 0
  StrCpy $FailAttempts 0
  StrCpy $RemoveRoot ""
  StrCpy $BackedUpTarget 0
  StrCpy $PromotedStage 0
  StrCpy $StageRolledBack 0
  StrCpy $ShortcutExistedBefore 0
  StrCpy $CreatedShortcut 0
  StrCpy $WroteRegistry 0
  StrCpy $RestoredRegistry 0
  StrCpy $RegRollbackFailed 0
  StrCpy $Relocating 0
  StrCpy $UpdatedRunKey 0
  StrCpy $OldRunValue ""
  StrCpy $UpdatedTask 0
  StrCpy $TaskSnapshotFile ""
  StrCpy $TaskRollbackFailed 0
  ${If} $Verify != 1
  ${AndIf} $PrevDir != ""
    StrCmp $PrevDir $INSTDIR +2 0
      StrCpy $Relocating 1
  ${EndIf}
  ClearErrors
  StrCpy $1 "$INSTDIR\.."
  System::Call 'kernel32::GetFullPathNameW(w r1, i ${NSIS_MAX_STRLEN}, t.r0, p 0) i.r2'
  ${If} $2 == 0
  ${OrIf} $2 >= ${NSIS_MAX_STRLEN}
    StrCpy $FailStep "create_stage"
    Goto failed
  ${EndIf}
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
    ExecWait '"$PLUGINSDIR\SetupHost.exe" prepare ${VERSION} "$INSTDIR" "$PrevDir"' $Result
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
  StrCpy $1 "$INSTDIR"
  System::Call 'kernel32::GetFileAttributesW(w r1) i.r0'
  ${If} $0 != -1
    StrCpy $RemoveRoot "$Stage.previous"
    !insertmacro MoveDirWithRetry "$INSTDIR" "$RemoveRoot" backup_old failed
    StrCpy $BackedUpTarget 1
  ${EndIf}
  !insertmacro MoveDirWithRetry "$Stage" "$INSTDIR" promote_stage restore
  StrCpy $PromotedStage 1
  IfFileExists "$Shortcut" 0 +2
    StrCpy $ShortcutExistedBefore 1
  SetOutPath "$INSTDIR"
  ClearErrors
  CreateShortcut "$Shortcut" "$INSTDIR\DualFusion.exe" "" "$INSTDIR\controller.ico" 0
  IfErrors 0 +3
    StrCpy $FailStep "create_shortcut"
    Goto registrationFailed
  StrCpy $CreatedShortcut 1
  ${If} $Verify == 1
    Goto done
  ${EndIf}
  StrCpy $WroteRegistry 1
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
  ; Transactional startup migration BEFORE launch so startup pointers stay strictly consistent
  ; on commit, timeout, and rollback.
  ${If} $Relocating == 1
    ReadRegStr $0 HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "DualFusion"
    StrCmp $0 '"$PrevDir\DualFusion.exe" --login' 0 runSyncDone
      StrCpy $OldRunValue $0
      ClearErrors
      WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "DualFusion" '"$INSTDIR\DualFusion.exe" --login'
      IfErrors 0 +4
        StrCpy $FailStep "sync_run"
        StrCpy $FailErr 1010
        Goto registrationFailed
      StrCpy $UpdatedRunKey 1
    runSyncDone:
    ; Allocate a 128-bit GUID durable per-transaction snapshot path under %LocalAppData%\DualFusion
    ; BEFORE mutating tasks; SetupHost reserves it atomically via FileMode.CreateNew so an ExecWait
    ; failure during rollback cannot lose recovery state and collisions can never overwrite an older record.
    CreateDirectory "$LOCALAPPDATA\DualFusion"
    ClearErrors
    StrCpy $0 ""
    StrCpy $1 1
    System::Call 'ole32::CoCreateGuid(g.r0) i.r1'
    ${If} $1 != 0
    ${OrIf} $0 == ""
      Goto taskSnapPathFail
    ${EndIf}
    StrCpy $TaskSnapshotFile "$LOCALAPPDATA\DualFusion\task-rollback-$0.pending.xml"
    ClearErrors
    StrCpy $0 32
    ExecWait '"$PLUGINSDIR\SetupHost.exe" sync-task "$PrevDir" "$INSTDIR" "$TaskSnapshotFile"' $0
    IfErrors taskSyncExecFail
    ${If} $0 == 20
      StrCpy $UpdatedTask 1
    ${ElseIf} $0 == 21
      ; Partial mutation occurred and internal compensation failed; durable snapshot is preserved at $TaskSnapshotFile.
      StrCpy $UpdatedTask 1
      StrCpy $FailStep "sync_task_partial"
      StrCpy $FailErr 21
      Goto registrationFailed
    ${ElseIf} $0 != 0
      StrCpy $TaskSnapshotFile ""
      StrCpy $FailStep "sync_task"
      StrCpy $FailErr $0
      Goto registrationFailed
    ${Else}
      ; No matching task existed; no snapshot file was created.
      StrCpy $TaskSnapshotFile ""
    ${EndIf}
    Goto taskSyncDone
    taskSnapPathFail:
      StrCpy $TaskSnapshotFile ""
      StrCpy $FailStep "sync_task_snap"
      StrCpy $FailErr 32
      Goto registrationFailed
    taskSyncExecFail:
      StrCpy $TaskSnapshotFile ""
      StrCpy $FailStep "sync_task"
      StrCpy $FailErr 32
      Goto registrationFailed
    taskSyncDone:
  ${EndIf}
  SetOutPath "$PLUGINSDIR"
  StrCpy $0 $Lock
  System::Call 'kernel32::CloseHandle(p r0)'
  StrCpy $Lock 0
  ClearErrors
  ExecWait '"$PLUGINSDIR\SetupHost.exe" launch $Result ${VERSION} "$INSTDIR"' $0
  IfErrors 0 +3
    StrCpy $FailStep "launch"
    Goto registrationFailed
  StrCmp $0 0 launched
  StrCmp $0 1460 startupUnknown
  StrCpy $FailStep "launch"
  StrCpy $FailErr $0
  Goto registrationFailed
  launched:
    ; Remove ONLY this transaction's task snapshot when this transaction migrated a task;
    ; never touch any pre-existing pending recovery snapshot from an earlier unrelated failure.
    ${If} $UpdatedTask == 1
    ${AndIf} $TaskSnapshotFile != ""
      Delete "$TaskSnapshotFile"
    ${EndIf}
    ; Refresh only this app's Shell items after the new version starts successfully.
    System::Call 'shell32::SHChangeNotify(i 0x2000, i 0x0005, w "$INSTDIR\controller.ico", p 0)'
    System::Call 'shell32::SHChangeNotify(i 0x2000, i 0x0005, w "$INSTDIR\DualFusion.exe", p 0)'
    System::Call 'shell32::SHChangeNotify(i 0x2000, i 0x0005, w "$Shortcut", p 0)'
    ${If} $BackedUpTarget == 1
    ${AndIf} $RemoveRoot != ""
      IfFileExists "$RemoveRoot\Uninstall.exe" 0 cleanEmptyBackup
        !insertmacro CleanInstalledFiles
        Goto cleanPrevCheck
      cleanEmptyBackup:
        RMDir "$RemoveRoot"
    ${EndIf}
    cleanPrevCheck:
    ${If} $Relocating == 1
      ; Positively verify ownership, non-portable status, and physical distinctness before cleaning $PrevDir.
      ClearErrors
      ExecWait '"$PLUGINSDIR\SetupHost.exe" verify-prev "$PrevDir" "$INSTDIR"' $0
      IfErrors done
      ${If} $0 == 0
        StrCpy $RemoveRoot "$PrevDir"
        !insertmacro CleanInstalledFiles
      ${EndIf}
    ${EndIf}
    Goto done
  startupUnknown:
    ${If} $UpdatedTask == 1
    ${AndIf} $TaskSnapshotFile != ""
      Delete "$TaskSnapshotFile"
    ${EndIf}
    ; All registration & startup pointers are already consistently committed to $INSTDIR.
    ; Refresh Shell items, record the timeout, and retain previous backup/dir safely without destructive removal.
    System::Call 'shell32::SHChangeNotify(i 0x2000, i 0x0005, w "$INSTDIR\controller.ico", p 0)'
    System::Call 'shell32::SHChangeNotify(i 0x2000, i 0x0005, w "$INSTDIR\DualFusion.exe", p 0)'
    System::Call 'shell32::SHChangeNotify(i 0x2000, i 0x0005, w "$Shortcut", p 0)'
    ExecWait '"$PLUGINSDIR\SetupHost.exe" error $Result "launch_timeout" 1460 0'
    SetErrorLevel 1460
    Abort
  registrationFailed:
    SetOutPath "$PLUGINSDIR"
    StrCpy $StageRolledBack 0
    ${If} $PromotedStage == 1
      !insertmacro MoveDirWithRetry "$INSTDIR" "$Stage" rollback_stage rollbackAfterDirMove
      StrCpy $StageRolledBack 1
    ${EndIf}
    rollbackAfterDirMove:
    ; Verification mode is strictly isolated: never touch user registry, startup, or real shortcuts.
    ${If} $Verify == 1
      Goto failed
    ${EndIf}
    ; Restore registration & startup whenever the new dir was rolled back OR relocating (where $PrevDir remains intact).
    ${If} $StageRolledBack == 1
    ${OrIf} $Relocating == 1
      ${If} $UpdatedTask == 1
        ClearErrors
        StrCpy $0 32
        ExecWait '"$PLUGINSDIR\SetupHost.exe" restore-task "$TaskSnapshotFile"' $0
        IfErrors 0 +2
          StrCpy $0 32
        ${If} $0 != 0
          StrCpy $TaskRollbackFailed 1
          ExecWait '"$PLUGINSDIR\SetupHost.exe" error $Result "rollback_task" $0 0'
        ${EndIf}
      ${EndIf}
      ${If} $UpdatedRunKey == 1
        WriteRegStr HKCU "Software\Microsoft\Windows\CurrentVersion\Run" "DualFusion" "$OldRunValue"
      ${EndIf}
      ${If} $WroteRegistry == 1
        !insertmacro RestoreUninstallRegistryExact
      ${EndIf}
      ${If} $CreatedShortcut == 1
        ${If} $ShortcutExistedBefore == 0
          Delete "$Shortcut"
        ${ElseIf} $Relocating == 1
          IfFileExists "$PrevDir\DualFusion.exe" 0 +2
            CreateShortcut "$Shortcut" "$PrevDir\DualFusion.exe" "" "$PrevDir\controller.ico" 0
        ${EndIf}
      ${EndIf}
    ${EndIf}
    ${If} $StageRolledBack != 1
      Goto failed
    ${EndIf}
  restore:
    SetOutPath "$PLUGINSDIR"
    ${If} $BackedUpTarget == 1
    ${AndIf} $RemoveRoot != ""
      !insertmacro MoveDirWithRetry "$RemoveRoot" "$INSTDIR" rollback_restore failed
      ${If} $Verify != 1
      ${AndIf} $WroteRegistry == 1
        !insertmacro RestoreUninstallRegistryExact
      ${EndIf}
    ${EndIf}
  failed:
    SetOutPath "$TEMP"
    ; Durable $TaskSnapshotFile is already removed by RestoreTaskSnapshot ONLY upon confirmed restoration;
    ; if task rollback failed (or was skipped), leave $TaskSnapshotFile intact for recovery.
    StrCpy $0 $Lock
    StrCmp $0 "" +3
    StrCmp $0 "0" +2
      System::Call 'kernel32::CloseHandle(p r0)'
    StrCpy $Lock 0
    ${If} $Verify != 1
      ExecWait '"$PLUGINSDIR\SetupHost.exe" error $Result "$FailStep" $FailErr $FailAttempts'
      ${If} $Result == 10
      ${OrIf} $Result == 11
        ${If} $Relocating == 1
          IfFileExists "$PrevDir\DualFusion.exe" 0 +2
            Exec '"$PrevDir\DualFusion.exe" --tray'
        ${Else}
          IfFileExists "$INSTDIR\DualFusion.exe" 0 +2
            Exec '"$INSTDIR\DualFusion.exe" --tray'
        ${EndIf}
      ${EndIf}
    ${EndIf}
    StrCmp $Stage "" showFailMsg
    StrCpy $1 "$Stage"
    System::Call 'kernel32::GetFileAttributesW(w r1) i.r0'
    ${If} $0 != -1
      StrCpy $RemoveRoot "$Stage"
      !insertmacro RemovePayload ""
      Delete "$Stage\Uninstall.exe"
      RMDir "$Stage"
    ${EndIf}
  showFailMsg:
    ${If} $Verify != 1
      ${If} $TaskRollbackFailed == 1
        StrCpy $1 "未找到可用的任务恢复快照，请查看 %LocalAppData%\DualFusion\setup.log 并检查任务计划程序中的 \DualFusion。"
        ${If} $TaskSnapshotFile != ""
          IfFileExists "$TaskSnapshotFile" 0 +2
            StrCpy $1 "已保留恢复快照 $TaskSnapshotFile，请以管理员重新打开 DualFusion 或检查任务计划程序中的 \DualFusion。"
        ${EndIf}
        ${If} $RegRollbackFailed == 1
          MessageBox MB_ICONSTOP "DualFusion 安装未完成（阶段：$FailStep，错误码：$FailErr），且开机启动任务与卸载注册表回滚均未完全确认。$\r$\n$1" /SD IDOK
        ${Else}
          MessageBox MB_ICONSTOP "DualFusion 安装未完成（阶段：$FailStep，错误码：$FailErr），且开机启动任务回滚未完全确认。$\r$\n$1" /SD IDOK
        ${EndIf}
      ${ElseIf} $RegRollbackFailed == 1
        MessageBox MB_ICONSTOP "DualFusion 安装未完成（阶段：$FailStep，错误码：$FailErr），且卸载注册表回滚未完全确认。$\r$\n请查看 %LocalAppData%\DualFusion\setup.log 并重新运行安装程序修复。" /SD IDOK
      ${Else}
        MessageBox MB_ICONSTOP "DualFusion 安装未完成（阶段：$FailStep，错误码：$FailErr）。$\r$\n请关闭正在运行的 DualFusion 或放行驱动安装提示后重试，也可查看 %LocalAppData%\DualFusion\setup.log。" /SD IDOK
      ${EndIf}
    ${EndIf}
    ${If} $TaskRollbackFailed == 1
    ${OrIf} $RegRollbackFailed == 1
      SetErrorLevel 1627
    ${ElseIf} $FailStep == "prepare"
    ${AndIf} $FailErr == 1638
      SetErrorLevel 1638
    ${ElseIf} $FailStep == "prepare"
    ${AndIf} $FailErr == 32
      SetErrorLevel 32
    ${ElseIf} $FailStep == "lock_app"
    ${AndIf} $FailErr == 183
      SetErrorLevel 32
    ${ElseIf} $FailStep == "sync_run"
      SetErrorLevel 1010
    ${ElseIf} $FailStep == "sync_task"
    ${AndIf} $FailErr == 5
      SetErrorLevel 740
    ${ElseIf} $FailStep == "sync_task"
    ${OrIf} $FailStep == "sync_task_partial"
    ${OrIf} $FailStep == "sync_task_snap"
      SetErrorLevel 1627
    ${Else}
      SetErrorLevel 1
    ${EndIf}
    Quit
  done:
SectionEnd

Function un.onInit
  SetShellVarContext current
  SetRegView 64
  Push $INSTDIR
  Call un.NormalizeDir
  Pop $R0
  ${If} $R0 == ""
    MessageBox MB_ICONSTOP "未检测到有效的 DualFusion 安装目录，已取消卸载。" /SD IDOK
    SetErrorLevel 1
    Abort
  ${EndIf}
  StrCpy $INSTDIR $R0
  StrLen $R1 $INSTDIR
  ${If} $R1 <= 3
    MessageBox MB_ICONSTOP "未检测到有效的 DualFusion 安装目录，已取消卸载。" /SD IDOK
    SetErrorLevel 1
    Abort
  ${EndIf}
  StrCpy $R2 "$INSTDIR"
  System::Call 'kernel32::GetFileAttributesW(w R2) i.R3'
  ${If} $R3 == -1
    Goto unInvalidDir
  ${EndIf}
  IntOp $R4 $R3 & 0x400
  ${If} $R4 != 0
    Goto unInvalidDir
  ${EndIf}
  IfFileExists "$INSTDIR\portable.flag" unInvalidDir
  ReadRegStr $0 HKCU "${KEY}" "InstallLocation"
  ${If} $0 != ""
    Push $0
    Call un.NormalizeDir
    Pop $0
    StrCmp $INSTDIR $0 unDirOk unInvalidDir
  ${Else}
    Push "${BASE}"
    Call un.NormalizeDir
    Pop $0
    StrCmp $INSTDIR $0 unDirOk unInvalidDir
  ${EndIf}
  unInvalidDir:
    MessageBox MB_ICONSTOP "当前目录与 DualFusion 注册的安装位置不匹配，已取消卸载。" /SD IDOK
    SetErrorLevel 1
    Abort
  unDirOk:
  !insertmacro LockApp
FunctionEnd

Section "Uninstall"
  SetOutPath "$TEMP"
  StrCpy $RemoveRoot "$INSTDIR"
  !insertmacro RemovePayload "un."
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
