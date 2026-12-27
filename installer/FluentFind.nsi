Unicode true
RequestExecutionLevel user
ManifestDPIAware true
SetFont "Microsoft YaHei UI" 9
SetCompressor lzma
!include "MUI2.nsh"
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
!endif

Name "FluentFind"
OutFile "${OUTPUT}"
BrandingText "FluentFind ${VERSION}   ·   Windows x64"
VIProductVersion "${VERSION}.0"
VIAddVersionKey "FileDescription" "${DESCRIPTION}"
VIAddVersionKey "ProductName" "FluentFind"
VIAddVersionKey "FileVersion" "${VERSION}"
VIAddVersionKey "ProductVersion" "${VERSION}"
VIAddVersionKey "LegalCopyright" "FluentFind contributors"
!define MUI_ICON "..\app\Assets\FluentFind.ico"
!define MUI_UNICON "..\app\Assets\FluentFind.ico"
!define MUI_ABORTWARNING
!define MUI_WELCOMEPAGE_TITLE "安装 FluentFind ${VERSION}"
!define MUI_WELCOMEPAGE_TEXT "为当前用户安装 FluentFind，并在开始菜单中创建快捷方式。$\r$\n$\r$\n如果缺少运行库，安装程序会先安装随附的 Microsoft 组件，Windows 可能会请求授权。$\r$\n$\r$\n请先从托盘退出旧版。你可以在安装后通过“设置 → 快捷键”开启登录时自动启动。"
!insertmacro MUI_PAGE_WELCOME
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!ifndef TEST_BUILD
  !define MUI_FINISHPAGE_RUN "$INSTDIR\FluentFind.exe"
  !define MUI_FINISHPAGE_RUN_TEXT "打开 FluentFind"
  !define MUI_FINISHPAGE_SHOWREADME
  !define MUI_FINISHPAGE_SHOWREADME_NOTCHECKED
  !define MUI_FINISHPAGE_SHOWREADME_TEXT "创建桌面快捷方式"
  !define MUI_FINISHPAGE_SHOWREADME_FUNCTION AddDesktopShortcut
!endif
!insertmacro MUI_PAGE_FINISH
!define MUI_UNCONFIRMPAGE_TEXT_TOP "将移除 FluentFind、快捷方式以及此安装对应的开机启动项。个人设置、索引缓存和共享运行库将保留。请先从托盘退出程序。"
!insertmacro MUI_UNPAGE_CONFIRM
!insertmacro MUI_UNPAGE_INSTFILES
!insertmacro MUI_UNPAGE_FINISH
!insertmacro MUI_LANGUAGE "SimpChinese"

!macro StopSetup Message
  MessageBox MB_OK|MB_ICONSTOP "${Message}" /SD IDOK
  SetErrorLevel 1
  Abort
!macroend

!macro CheckClosed
  !ifndef TEST_BUILD
    System::Call 'kernel32::OpenEventW(i 0x100000, i 0, w "Local\FluentFind.Activate.1") p.r0'
    ${If} $0 P<> 0
      System::Call 'kernel32::CloseHandle(p r0)'
      !insertmacro StopSetup "FluentFind 仍在运行。请先右键托盘图标，选择“退出 FluentFind”，再重试。"
    ${EndIf}
  !endif
  ${If} ${FileExists} "$INSTDIR\.ff-update.lock"
    !insertmacro StopSetup "应用正在更新，请稍后重试。"
  ${EndIf}
!macroend

Function .onInit
  ${IfNot} ${RunningX64}
    !insertmacro StopSetup "请在 64 位 Windows 10 或 Windows 11 上安装。"
  ${EndIf}
  SetRegView 64
  SetShellVarContext current
  ReadRegStr $0 HKLM "SOFTWARE\Microsoft\Windows NT\CurrentVersion" "CurrentBuildNumber"
  ${If} $0 < 19041
    !insertmacro StopSetup "需要 Windows 10 版本 2004 或更高版本。"
  ${EndIf}
  ReadRegStr $0 HKCU "${APPKEY}" "InstallLocation"
  ${If} $0 != ""
    StrCpy $INSTDIR "$0"
  ${EndIf}
FunctionEnd

Function un.onInit
  SetRegView 64
  SetShellVarContext current
  ReadRegStr $0 HKCU "${APPKEY}" "InstallLocation"
  ${If} $0 != $INSTDIR
    !insertmacro StopSetup "卸载目录与安装记录不一致，请检查当前用户和安装路径。"
  ${EndIf}
FunctionEnd

!ifndef TEST_BUILD
Function AddDesktopShortcut
  ${IfNot} ${FileExists} "$DESKTOP\FluentFind.lnk"
    CreateShortCut "$DESKTOP\FluentFind.lnk" "$INSTDIR\FluentFind.exe"
    WriteRegDWORD HKCU "${APPKEY}" "DesktopShortcut" 1
  ${EndIf}
FunctionEnd
!include "Dependencies.nsh"
!endif

Section "FluentFind"
  !insertmacro CheckClosed
  StrLen $1 "$INSTDIR"
  ${If} $1 > 160
    !insertmacro StopSetup "请选择较短的安装路径，为增量更新保留足够的路径长度。"
  ${EndIf}
  ReadRegStr $0 HKCU "${APPKEY}" "InstallLocation"
  ${If} $0 != ""
    ${If} $0 != $INSTDIR
      !insertmacro StopSetup "若要更改安装位置，请先卸载当前版本。个人设置和索引会保留。"
    ${EndIf}
    ${If} ${FileExists} "$INSTDIR\FluentFind.exe"
      ${GetFileVersion} "$INSTDIR\FluentFind.exe" $1
      ${VersionCompare} "$1" "${VERSION}.0" $2
      ${If} $2 == 1
        !insertmacro StopSetup "已安装更高版本的 FluentFind。"
      ${EndIf}
    ${EndIf}
  ${Else}
    FindFirst $1 $2 "$INSTDIR\*"
    ${DoWhile} $2 != ""
      ${If} $2 != "."
      ${AndIf} $2 != ".."
        FindClose $1
        !insertmacro StopSetup "首次安装请选择空文件夹。请保留原便携版目录，确认安装成功后再自行处理。"
      ${EndIf}
      FindNext $1 $2
    ${Loop}
    FindClose $1
    ${If} ${FileExists} "${MENU}\FluentFind.lnk"
      !insertmacro StopSetup "开始菜单中已有同名快捷方式，请先检查并重命名。"
    ${EndIf}
  ${EndIf}
  !ifndef TEST_BUILD
    Call InstallDependencies
    !insertmacro CheckClosed
  !endif
  SetOverwrite on
  !include "${PAYLOAD}"
  SetOutPath "$INSTDIR"
  WriteUninstaller "$INSTDIR\Uninstall.exe"
  CreateDirectory "${MENU}"
  CreateShortCut "${MENU}\FluentFind.lnk" "$INSTDIR\FluentFind.exe"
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
SectionEnd

Section "Uninstall"
  !insertmacro CheckClosed
  ReadRegStr $0 HKCU "${RUNKEY}" "FluentFind"
  ${If} $0 == '"$INSTDIR\FluentFind.exe" --startup'
    DeleteRegValue HKCU "${RUNKEY}" "FluentFind"
  ${EndIf}
  Delete "${MENU}\FluentFind.lnk"
  !ifdef TEST_BUILD
    RMDir "${MENU}"
  !else
    ReadRegDWORD $0 HKCU "${APPKEY}" "DesktopShortcut"
    ${If} $0 == 1
      Delete "$DESKTOP\FluentFind.lnk"
    ${EndIf}
  !endif
  !include "${REMOVAL}"
  Delete "$INSTDIR\Uninstall.exe"
  DeleteRegKey HKCU "${APPKEY}"
  RMDir "$INSTDIR\Assets"
  RMDir "$INSTDIR\updater"
  RMDir "$INSTDIR"
SectionEnd
