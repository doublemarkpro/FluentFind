; Collect every missing component first. No helper or network access until consent.
Var Missing
Var MissingList
!define VC 1
!define DOTNET 2
!define WINAPP 4

Function DetectDependencies
  StrCpy $Missing 0
  SetRegView 64
  ReadRegDWORD $0 HKLM "SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64" "Installed"
  ReadRegStr $1 HKLM "SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64" "Version"
  StrCpy $1 $1 "" 1
  ${VersionCompare} "$1" "14.52.37025.0" $2
  ${If} $0 != 1
  ${OrIf} $2 == 2
  ${OrIfNot} ${FileExists} "$WINDIR\Sysnative\vcruntime140.dll"
    IntOp $Missing $Missing | ${VC}
  ${EndIf}

  ; dotnet x64 records shared framework versions in the 32-bit registry view.
  SetRegView 32
  ReadRegStr $4 HKLM "SOFTWARE\dotnet\Setup\InstalledVersions\x64" "InstallLocation"
  ${If} $4 == ""
    StrCpy $4 "$PROGRAMFILES64\dotnet"
  ${EndIf}
  StrCpy $0 0
  ${Do}
    ClearErrors
    EnumRegValue $1 HKLM "SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.NETCore.App" $0
    ${If} ${Errors}
      ${Break}
    ${EndIf}
    IntOp $0 $0 + 1
    StrCpy $2 $1 5
    ${If} $2 == "11.0."
      StrCpy $2 $1 "" 5
      IntOp $3 $2 + 0
      ${If} $3 S== $2
      ${AndIf} ${FileExists} "$4\shared\Microsoft.NETCore.App\$1\coreclr.dll"
        Goto dotnet_ready
      ${EndIf}
    ${EndIf}
  ${Loop}
  IntOp $Missing $Missing | ${DOTNET}
  dotnet_ready:
  SetRegView 64

  ; A blocked PowerShell/AppX query is not evidence that the runtime is missing.
  nsExec::ExecToStack /TIMEOUT=20000 `"$SYSDIR\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -NonInteractive -Command "try { if (Get-AppxPackage Microsoft.WindowsAppRuntime.2 -ErrorAction Stop | Where-Object { $$_.Architecture -eq 'X64' -and [version]$$_.Version -ge [version]'2.7.0.0' -and $$_.Status -eq 'Ok' }) { exit 0 }; exit 10 } catch { exit 11 }"`
  Pop $0
  Pop $1
  ${If} $0 == 10
    IntOp $Missing $Missing | ${WINAPP}
  ${ElseIf} $0 != 0
    !insertmacro StopSetup "无法检查 Windows App Runtime。请确认系统允许使用 Windows PowerShell 和 Get-AppxPackage，再重试。"
  ${EndIf}
FunctionEnd

; Use the same selection and labels for the prompt, download and installation.
!macro Runtimes Action
  !insertmacro ${Action} ${VC} vc "Visual C++ x64" "18.0" "vc_redist.x64.exe" "/install /passive /norestart"
  !insertmacro ${Action} ${DOTNET} dotnet ".NET 11 x64" "31.5" "dotnet-11.exe" "/install /passive /norestart"
  !insertmacro ${Action} ${WINAPP} winapp "Windows App Runtime 2.7 x64" "119.7" "WindowsAppRuntimeInstall-x64.exe" "--quiet"
!macroend

!macro ListMissing Bit Kind Label Size File Arguments
  ${If} $Missing & ${Bit}
    StrCpy $MissingList "$MissingList$\r$\n    ${Label}（约 ${Size} MiB）"
  ${EndIf}
!macroend

!macro DownloadMissing Bit Kind Label Size File Arguments
  ${If} $Missing & ${Bit}
    retry_${Kind}:
    DetailPrint "正在下载并验证 ${Label}…"
    ClearErrors
    ExecWait '"$PLUGINSDIR\RuntimeDownload.exe" ${Kind}' $0
    ${If} ${Errors}
      !insertmacro StopSetup "无法启动下载程序。请检查本机 .NET Framework 4.8 后重试。"
    ${EndIf}
    ${If} $0 == 2
      Goto declined
    ${EndIf}
    ${If} $0 != 0
    ${OrIfNot} ${FileExists} "$PLUGINSDIR\${File}"
      MessageBox MB_RETRYCANCEL|MB_ICONEXCLAMATION "${Label} 下载或验证失败。请检查网络和可用空间后重试，或自行从微软安装该运行库再运行向导。" /SD IDCANCEL IDRETRY retry_${Kind}
      SetErrorLevel 1
      Abort
    ${EndIf}
  ${EndIf}
!macroend

!macro InstallMissing Bit Kind Label Size File Arguments
  ${If} $Missing & ${Bit}
    DetailPrint "正在安装 ${Label}…"
    ClearErrors
    ExecWait '"$PLUGINSDIR\${File}" ${Arguments}' $0
    ${If} ${Errors}
      !insertmacro StopSetup "无法启动 ${Label} 安装程序。请检查权限后重试。"
    ${EndIf}
    ${If} $0 == 3010
      SetRebootFlag true
    ${ElseIf} $0 != 0
      !insertmacro StopSetup "${Label} 安装未完成（返回码 $0）。请先安装该运行库后重试。"
    ${EndIf}
  ${EndIf}
!macroend

Function InstallDependencies
  DetailPrint "正在检查运行库…"
  !ifdef TEST_BUILD
    ${GetParameters} $0
    ClearErrors
    ${GetOptions} $0 "/TESTMISSING=" $Missing
    ${If} ${Errors}
      Call DetectDependencies
    ${EndIf}
  !else
    Call DetectDependencies
  !endif
  ${If} $Missing == 0
    Return
  ${EndIf}
  StrCpy $MissingList ""
  !insertmacro Runtimes ListMissing
  MessageBox MB_YESNO|MB_ICONQUESTION|MB_DEFBUTTON2 "以下运行库缺失或版本过低。$MissingList$\r$\n$\r$\n是否从微软下载并安装以上组件？Windows 可能会请求授权。$\r$\n选择“否”将停止安装。" /SD IDNO IDNO declined
  !ifdef TEST_BUILD
    ; Never install machine-wide runtimes during isolated tests.
    Goto declined
  !else
    InitPluginsDir
    SetOutPath "$PLUGINSDIR"
    File /oname=RuntimeDownload.exe "${DOWNLOADER}"
    ; Cancellation or verification failure must leave all shared runtimes untouched.
    !insertmacro Runtimes DownloadMissing
    !insertmacro Runtimes InstallMissing
    SetOutPath "$TEMP"
    ${IfNot} ${RebootFlag}
      Call DetectDependencies
      ${If} $Missing != 0
        !insertmacro StopSetup "运行库尚未就绪。请重启 Windows 后再次运行安装程序。"
      ${EndIf}
    ${EndIf}
    Return
  !endif
  declined:
  SetErrorLevel 2
  Abort "已取消安装，未安装任何组件。"
FunctionEnd
