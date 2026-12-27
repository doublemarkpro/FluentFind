Unicode true
RequestExecutionLevel user
ManifestDPIAware true
SetCompressor lzma
!include "LogicLib.nsh"
!include "FileFunc.nsh"
!include "WordFunc.nsh"
!include "x64.nsh"

!ifdef TEST_BUILD
  !define APPKEY "Software\FluentFindSetupTests\Uninstall"
  !define RUNKEY "Software\FluentFindSetupTests\Run"
  !define MENU "$INSTDIR\TestMenu"
  !define DESCRIPTION "FluentFind Setup TEST_BUILD"
  InstallDir "$TEMP\FluentFindSetupTests"
!else
  !define APPKEY "Software\Microsoft\Windows\CurrentVersion\Uninstall\FluentFind"
  !define RUNKEY "Software\Microsoft\Windows\CurrentVersion\Run"
  !define MENU "$SMPROGRAMS"
  !define DESCRIPTION "FluentFind Setup"
  InstallDir "$LOCALAPPDATA\Programs\FluentFind"
  Var MakeDesktop
!endif
; An explicit /D= must take priority so a conflicting path can be rejected.
InstallDirRegKey HKCU "${APPKEY}" "InstallLocation"
Var Probe

Name "FluentFind"
OutFile "${OUTPUT}"
Icon "..\app\Assets\FluentFind.ico"
UninstallIcon "..\app\Assets\FluentFind.ico"
LoadLanguageFile "${NSISDIR}\Contrib\Language files\SimpChinese.nlf"
VIProductVersion "${VERSION}.0"
VIAddVersionKey "FileDescription" "${DESCRIPTION}"
VIAddVersionKey "ProductName" "FluentFind"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "ProductVersion" "${VERSION}"
VIAddVersionKey "LegalCopyright" "FluentFind contributors"

!macro ExitWith Code
  SetErrorLevel ${Code}
  Quit
!macroend

!macro CheckWrite
  ${If} ${Errors}
    !insertmacro ExitWith 29
  ${EndIf}
!macroend

; Only /S reaches a section. The interactive parent waits for WPF to finish
; its own silent child calls, then propagates its exit code without installing.
!macro RunWizard Action Target
  ${IfNot} ${Silent}
    SetSilent silent
    SetErrorLevel 29
    ClearErrors
    InitPluginsDir
    SetOutPath "$PLUGINSDIR"
    File /oname=Wizard.exe "${WIZARD}"
    !insertmacro CheckWrite

    ; Double trailing backslashes before the closing Windows argument quote.
    StrCpy $1 "$INSTDIR"
    StrCpy $2 1
    ${Do}
      StrCpy $3 "$INSTDIR" 1 -$2
      ${If} $3 != "\"
        ${Break}
      ${EndIf}
      StrCpy $1 "$1\"
      IntOp $2 $2 + 1
    ${Loop}
    ClearErrors
    ExecWait '"$PLUGINSDIR\Wizard.exe" ${Action} "${Target}" "$1" "${VERSION}" "${KIB}"' $0
    ${If} ${Errors}
      MessageBox MB_OK|MB_ICONSTOP "无法打开安装向导。请检查 Windows 的 .NET Framework 4.8 组件是否可用。"
      !insertmacro ExitWith 1
    ${EndIf}
    SetOutPath "$TEMP"
    !if "${Action}" == "uninstall"
      ; _?= ran in place, so only this outer process can delete the image.
      ReadRegStr $1 HKCU "${APPKEY}" "InstallLocation"
      ${If} $0 == 0
      ${AndIf} $1 == ""
        Delete "$INSTDIR\Uninstall.exe"
        RMDir "$INSTDIR"
      ${EndIf}
    !endif
    !insertmacro ExitWith $0
  ${EndIf}
!macroend

!macro CheckClosed
  !ifndef TEST_BUILD
    System::Call 'kernel32::OpenEventW(i 0x100000, i 0, w "Local\FluentFind.Activate.1") p.r0'
    ${If} $0 P<> 0
      System::Call 'kernel32::CloseHandle(p r0)'
      !insertmacro ExitWith 20
    ${EndIf}
  !endif
  ${If} ${FileExists} "$INSTDIR\.ff-update.lock"
    !insertmacro ExitWith 21
  ${EndIf}
!macroend

!include "Dependencies.nsh"

; Consume whole flags only. NSIS normally removes /D= and everything after
; it from $CMDLINE. Never interpret tokens within an install path as switches.
Function ReadOptions
  ${GetParameters} $0
  StrCpy $1 0
  ${Do}
    IntOp $1 $1 + 1
    ${WordFind} "$0 " " " "E+$1" $2
    ${If} ${Errors}
      ${Break}
    ${EndIf}
    StrCpy $3 $2 3
    ${If} $3 == "/D="
      ${Break}
    ${EndIf}
    ${If} $2 == "/PROBE"
      StrCpy $Probe 1
    !ifdef TEST_BUILD
    ${Else}
      StrCpy $3 $2 13
      ${If} $3 == "/TESTMISSING="
        StrCpy $Missing $2 "" 13
        IntOp $3 $Missing & 7
        ${If} $3 S!= $Missing
          !insertmacro ExitWith 1
        ${EndIf}
      ${EndIf}
    !else
    ${ElseIf} $2 == "/DESKTOP"
      StrCpy $MakeDesktop 1
    !endif
    ${EndIf}
  ${Loop}
FunctionEnd

Function .onInit
  SetRegView 64
  SetShellVarContext current
  ${IfNot} ${RunningX64}
    MessageBox MB_OK|MB_ICONSTOP "请在 64 位 Windows 10 或 Windows 11 上安装。" /SD IDOK
    !insertmacro ExitWith 1
  ${EndIf}
  ReadRegStr $0 HKLM "SOFTWARE\Microsoft\Windows NT\CurrentVersion" "CurrentBuildNumber"
  ${If} $0 < 19041
    MessageBox MB_OK|MB_ICONSTOP "需要 Windows 10 版本 2004 或更高版本。" /SD IDOK
    !insertmacro ExitWith 1
  ${EndIf}
  !insertmacro RunWizard install "$EXEPATH"
  Call ReadOptions
FunctionEnd

Function un.onInit
  SetRegView 64
  SetShellVarContext current
  ReadRegStr $0 HKCU "${APPKEY}" "InstallLocation"
  ${If} $0 != $INSTDIR
    MessageBox MB_OK|MB_ICONSTOP "卸载目录与安装记录不一致，请检查当前用户和安装路径。" /SD IDOK
    !insertmacro ExitWith 28
  ${EndIf}
  !insertmacro RunWizard uninstall "$INSTDIR\Uninstall.exe"
FunctionEnd

!ifndef TEST_BUILD
Function AddDesktopShortcut
  ${IfNot} ${FileExists} "$DESKTOP\FluentFind.lnk"
    CreateShortCut "$DESKTOP\FluentFind.lnk" "$INSTDIR\FluentFind.exe"
    !insertmacro CheckWrite
    WriteRegDWORD HKCU "${APPKEY}" "DesktopShortcut" 1
    !insertmacro CheckWrite
  ${EndIf}
FunctionEnd
!endif

Section "FluentFind"
  !insertmacro CheckClosed
  StrLen $1 "$INSTDIR"
  ${If} $1 > 160
    !insertmacro ExitWith 22
  ${EndIf}
  ReadRegStr $0 HKCU "${APPKEY}" "InstallLocation"
  ${If} $0 != ""
    ${If} $0 != $INSTDIR
      !insertmacro ExitWith 23
    ${EndIf}
    ${If} ${FileExists} "$INSTDIR\FluentFind.exe"
      ${GetFileVersion} "$INSTDIR\FluentFind.exe" $1
      ${VersionCompare} "$1" "${VERSION}.0" $2
      ${If} $2 == 1
        !insertmacro ExitWith 24
      ${EndIf}
    ${EndIf}
  ${Else}
    FindFirst $1 $2 "$INSTDIR\*"
    ${DoWhile} $2 != ""
      ${If} $2 != "."
      ${AndIf} $2 != ".."
        FindClose $1
        !insertmacro ExitWith 25
      ${EndIf}
      FindNext $1 $2
    ${Loop}
    FindClose $1
    ${If} ${FileExists} "${MENU}\FluentFind.lnk"
      !insertmacro ExitWith 26
    ${EndIf}
  ${EndIf}
  Call DetectDependencies
  !insertmacro CheckClosed
  ${If} $Probe == 1
    IntOp $0 10 + $Missing
    !insertmacro ExitWith $0
  ${EndIf}
  ${If} $Missing != 0
    !insertmacro ExitWith 2
  ${EndIf}

  ; File extraction itself can abort in silent mode before returning to us.
  SetErrorLevel 29
  ClearErrors
  SetOverwrite on
  !include "${PAYLOAD}"
  !insertmacro CheckWrite
  SetOutPath "$INSTDIR"
  WriteUninstaller "$INSTDIR\Uninstall.exe"
  CreateDirectory "${MENU}"
  CreateShortCut "${MENU}\FluentFind.lnk" "$INSTDIR\FluentFind.exe"
  !insertmacro CheckWrite
  WriteRegStr HKCU "${APPKEY}" "DisplayName" "FluentFind"
  WriteRegStr HKCU "${APPKEY}" "DisplayVersion" "${VERSION}"
  WriteRegStr HKCU "${APPKEY}" "DisplayIcon" "$INSTDIR\FluentFind.exe"
  WriteRegStr HKCU "${APPKEY}" "InstallLocation" "$INSTDIR"
  WriteRegStr HKCU "${APPKEY}" "Publisher" "doublemarkpro"
  WriteRegStr HKCU "${APPKEY}" "URLInfoAbout" "https://github.com/doublemarkpro/FluentFind"
  WriteRegStr HKCU "${APPKEY}" "UninstallString" '"$INSTDIR\Uninstall.exe"'
  WriteRegStr HKCU "${APPKEY}" "QuietUninstallString" '"$INSTDIR\Uninstall.exe" /S'
  WriteRegDWORD HKCU "${APPKEY}" "EstimatedSize" ${KIB}
  WriteRegDWORD HKCU "${APPKEY}" "NoModify" 1
  WriteRegDWORD HKCU "${APPKEY}" "NoRepair" 1
  !insertmacro CheckWrite
  !ifndef TEST_BUILD
    ${If} $MakeDesktop == 1
      Call AddDesktopShortcut
    ${EndIf}
  !endif
  SetErrorLevel 0
SectionEnd

Section "Uninstall"
  !insertmacro CheckClosed
  ReadRegStr $0 HKCU "${RUNKEY}" "FluentFind"
  ClearErrors
  ${If} $0 == '"$INSTDIR\FluentFind.exe" --startup'
    DeleteRegValue HKCU "${RUNKEY}" "FluentFind"
  ${EndIf}
  Delete "${MENU}\FluentFind.lnk"
  !insertmacro CheckWrite
  !ifdef TEST_BUILD
    RMDir "${MENU}"
  !else
    ReadRegDWORD $0 HKCU "${APPKEY}" "DesktopShortcut"
    ${If} $0 == 1
      Delete "$DESKTOP\FluentFind.lnk"
      !insertmacro CheckWrite
    ${EndIf}
  !endif
  ClearErrors
  !include "${REMOVAL}"
  !insertmacro CheckWrite
  DeleteRegKey HKCU "${APPKEY}"
  !insertmacro CheckWrite
  ; In-place uninstallers and directories containing user data can remain.
  Delete "$INSTDIR\Uninstall.exe"
  RMDir "$INSTDIR\Assets"
  RMDir "$INSTDIR\updater"
  RMDir "$INSTDIR"
  SetErrorLevel 0
SectionEnd
