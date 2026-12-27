; The WPF wizard owns downloads and installation. Probes only return a bit mask.
Var Missing
!define VC 1
!define DOTNET 2
!define WINAPP 4

Function DetectDependencies
  !ifdef TEST_BUILD
    ${If} $Missing != ""
      Return
    ${EndIf}
  !endif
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
    !insertmacro ExitWith 27
  ${EndIf}
FunctionEnd
