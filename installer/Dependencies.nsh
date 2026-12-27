; The build script verifies all three embedded redistributables against
; pinned SHA-256 digests and Microsoft Authenticode signatures.
!macro InstallRuntime File Label Arguments
  DetailPrint "正在安装 ${Label}…"
  InitPluginsDir
  SetOutPath "$PLUGINSDIR"
  SetCompress off
  File "${DEPS}\${File}"
  SetCompress auto
  ClearErrors
  ExecWait '"$PLUGINSDIR\${File}" ${Arguments}' $4
  ${If} ${Errors}
    !insertmacro StopSetup "无法启动 ${Label} 安装程序。请检查权限后重试。"
  ${EndIf}
  ${If} $4 == 3010
    SetRebootFlag true
  ${ElseIf} $4 != 0
    !insertmacro StopSetup "${Label} 安装未完成（返回码 $4）。请先安装该运行库后重试。"
  ${EndIf}
!macroend

Function InstallDependencies
  DetailPrint "正在检查运行库…"
  SetRegView 64
  ReadRegDWORD $0 HKLM "SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64" "Installed"
  ReadRegStr $1 HKLM "SOFTWARE\Microsoft\VisualStudio\14.0\VC\Runtimes\x64" "Version"
  StrCpy $1 $1 "" 1
  ${VersionCompare} "$1" "14.52.37025.0" $2
  ${If} $0 != 1
  ${OrIf} $2 == 2
    !insertmacro InstallRuntime "vc_redist.x64.exe" "Microsoft Visual C++ x64" "/install /passive /norestart"
  ${EndIf}

  ; dotnet x64 records shared framework versions in the 32-bit registry view.
  SetRegView 32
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
      ${If} $3 == $2
      ${AndIf} ${FileExists} "$PROGRAMFILES64\dotnet\shared\Microsoft.NETCore.App\$1\coreclr.dll"
        Goto dotnet_ready
      ${EndIf}
    ${EndIf}
  ${Loop}
  !insertmacro InstallRuntime "dotnet-11.exe" "Microsoft .NET 11 x64" "/install /passive /norestart"
  dotnet_ready:
  SetRegView 64

  ; Check the current user's x64 framework, not another user's or an x86 copy.
  nsExec::ExecToStack /TIMEOUT=20000 `"$SYSDIR\WindowsPowerShell\v1.0\powershell.exe" -NoLogo -NoProfile -NonInteractive -Command "if (Get-AppxPackage Microsoft.WindowsAppRuntime.2 | Where-Object { $$_.Architecture -eq 'X64' -and [version]$$_.Version -ge [version]'2.7.0.0' -and $$_.Status -eq 'Ok' }) { exit 0 } else { exit 1 }"`
  Pop $0
  Pop $1
  ${If} $0 != 0
    !insertmacro InstallRuntime "WindowsAppRuntimeInstall-x64.exe" "Microsoft Windows App Runtime 2.7 x64" "--quiet"
  ${EndIf}
  SetOutPath "$TEMP"
FunctionEnd
