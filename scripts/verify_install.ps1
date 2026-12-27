#requires -Version 7.4
# pwsh -NoProfile -File scripts\verify_install.ps1 [-Slow]
# Build a headless app stand-in and the real installer. No released app, index
# or user data is needed. -Slow also exercises the 30 s startup timeout.
[CmdletBinding()]
param([switch]$Slow)
$ErrorActionPreference = 'Stop'
$repo = (Resolve-Path -LiteralPath "$PSScriptRoot\..").Path
$artifacts = [IO.Directory]::CreateDirectory("$repo\artifacts")
if ($artifacts.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Unexpected artifacts link' }
$sandbox = (New-Item -ItemType Directory -Path "$artifacts\verify-install-$([guid]::NewGuid().ToString('N'))").FullName
$template = "$sandbox\template"

function Assert-Install([bool]$condition, [string]$message) {
    if (!$condition) { throw "$case - $message" }
}
function Wait-Marker([string]$path) {
    for ($i = 0; $i -lt 200; $i++) {
        if ([IO.File]::Exists($path)) { return }
        Start-Sleep -Milliseconds 25
    }
    throw "$case - missing $path"
}
function Publish-Fixture([string]$project, [string]$destination) {
    dotnet publish $project -c Release -r win-x64 --self-contained false -o $destination --nologo --verbosity quiet --artifacts-path "$sandbox\build" "-p:RestoreConfigFile=$sandbox\NuGet.Config" -p:NuGetAudit=false
    if ($LASTEXITCODE) { throw "Failed to build $project" }
}

try {
    [IO.File]::WriteAllText("$sandbox\NuGet.Config", '<configuration><packageSources><clear /></packageSources></configuration>')
    [IO.File]::WriteAllText("$sandbox\FluentFind.csproj", @'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>WinExe</OutputType>
    <TargetFramework>net11.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
  </PropertyGroup>
</Project>
'@)
    [IO.File]::WriteAllText("$sandbox\Program.cs", @'
string home = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
if (args is ["parent"])
{
    File.WriteAllText(Path.Join(home, "ready"), "");
    for (int i = 0; i < 600 && !File.Exists(Path.Join(home, "stop")); i++) Thread.Sleep(25);
    return 0;
}
string work = Environment.GetEnvironmentVariable("FLUENTFIND_UPDATE_WORK");
if (args.Length != 0 || Path.GetDirectoryName(work) != home || Environment.CurrentDirectory != home) return 9;
string version = File.ReadAllText(Path.Join(home, "App.xbf"));
File.WriteAllText(Path.Join(work, version + ".launched"), Environment.ProcessId.ToString());
if (version == "early") return 10;
if (version == "slow")
{
    for (int i = 0; i < 1800 && !File.Exists(Path.Join(home, "stop")); i++) Thread.Sleep(25);
    File.WriteAllText(Path.Join(work, "survived"), "");
    return 0;
}
File.Open(Path.Join(work, "started.ok"), FileMode.CreateNew).Dispose();
return version == "crash" ? 11 : 0;
'@)
    Publish-Fixture "$sandbox\FluentFind.csproj" $template
    Publish-Fixture "$repo\updater\FluentFind.Update.csproj" "$template\updater"
    [IO.File]::WriteAllText("$template\App.xbf", 'old')
    [IO.File]::WriteAllText("$template\fluentfind-engine.exe", 'engine')
    [IO.File]::WriteAllText("$template\fluentfind-ntfs.exe", 'ntfs')
    $paths = @(Get-ChildItem -LiteralPath $template -File -Recurse | ForEach-Object {
        [IO.Path]::GetRelativePath($template, $_.FullName).Replace('\', '/')
    }) + 'PINYIN-NOTICE.txt', 'Assets/Logo.png'
    $cases = 'apply', 'crash', 'early', 'bad-app', 'tamper', 'unchanged', 'duplicate', 'escape', 'unknown',
        'broken-plan', 'missing-plan', 'incomplete', 'junction', 'busy', 'bad-work'
    if ($Slow) { $cases += 'locked', 'slow' }
    foreach ($case in $cases) {
        $install = "$sandbox\$case"
        $work = "$install\.ff-update-$([guid]::NewGuid().ToString('N'))"
        if ($case -eq 'bad-work') { $work = "$install\.ff-update-bad" }
        $payload = "$work\payload"
        $gate = "$install\.ff-update.lock"
        Copy-Item -LiteralPath $template -Destination $install -Recurse
        [void][IO.Directory]::CreateDirectory("$payload\updater")
        [void][IO.Directory]::CreateDirectory("$payload\Assets")
        Copy-Item -LiteralPath "$install\updater" -Destination "$work\helper" -Recurse
        [IO.File]::WriteAllText("$install\private.txt", 'private')
        [IO.File]::WriteAllText("$payload\App.xbf", $case)
        [IO.File]::WriteAllText("$payload\fluentfind-engine.exe", 'updated')
        [IO.File]::WriteAllText("$payload\updater\FluentFind.Update.pdb", 'symbols')
        [IO.File]::WriteAllText("$payload\PINYIN-NOTICE.txt", 'new')
        [IO.File]::WriteAllText("$payload\Assets\Logo.png", 'logo')
        Copy-Item -LiteralPath "$install\FluentFind.exe","$install\FluentFind.dll" -Destination $payload
        if ($case -eq 'bad-app') { [IO.File]::WriteAllText("$payload\FluentFind.exe", 'invalid') }

        $files = @(foreach ($path in $paths) {
            $file = if ([IO.File]::Exists("$payload\$path")) { "$payload\$path" } else { "$install\$path" }
            @{path=$path; size=(Get-Item -LiteralPath $file).Length; sha256=(Get-FileHash -LiteralPath $file).Hash}
        })
        switch ($case) {
            'duplicate' { $files += $files[0] }
            'incomplete' { $files = @($files | Where-Object path -ne 'fluentfind-ntfs.exe') }
            'tamper'    { [IO.File]::WriteAllText("$payload\App.xbf", 'forged') }
            'unchanged' { [IO.File]::WriteAllText("$install\fluentfind-ntfs.exe", 'ntfX') }
        }
        if ($case -in 'escape', 'unknown') {
            $extra = if ($case -eq 'escape') { 'Assets/../private.txt' } else { 'private.txt' }
            [IO.File]::WriteAllText("$payload\private.txt", 'modified')
            $files += @{path=$extra; size=8; sha256=(Get-FileHash -LiteralPath "$payload\private.txt").Hash}
        }
        $plan = @{version='0.6.0'; files=$files} | ConvertTo-Json -Compress -Depth 5
        if ($case -eq 'broken-plan') { $plan = '{"version":' }
        if ($case -ne 'missing-plan') { [IO.File]::WriteAllText("$work\plan.json", $plan) }
        $lock = $parent = $junction = $null
        try {
            $parentId = [int]::MaxValue # already gone
            if ($case -eq 'junction') {
                [void][IO.Directory]::CreateDirectory("$sandbox\outside")
                $junction = New-Item -ItemType Junction -Path "$install\Assets" -Target "$sandbox\outside"
            }
            if ($case -eq 'busy') { $lock = [IO.File]::Open($gate, 'CreateNew', 'Write', 'None') }
            if ($case -eq 'locked') { $lock = [IO.File]::Open("$install\fluentfind-engine.exe", 'Open', 'Read', 'Read') }
            if ($case -eq 'apply') {
                $parent = Start-Process "$install\FluentFind.exe" -ArgumentList parent -WindowStyle Hidden -PassThru
                Wait-Marker "$install\ready"
                $parentId = $parent.Id
                $lock = [IO.File]::Open("$install\fluentfind-engine.exe", 'Open', 'Read', 'Read')
            }
            $update = Start-Process "$work\helper\FluentFind.Update.exe" -ArgumentList $parentId -WindowStyle Hidden -PassThru
            if ($parent) {
                Wait-Marker $gate
                Start-Sleep -Milliseconds 300
                Assert-Install (!$update.HasExited -and ![IO.Directory]::Exists("$work\backup")) 'did not wait for parent'
                [IO.File]::WriteAllText("$install\stop", '')
                Assert-Install ($parent.WaitForExit(5000)) 'parent still active'
                Wait-Marker "$work\backup\fluentfind-engine.exe"
                Start-Sleep -Milliseconds 350
                $lock.Dispose()
            }
            Assert-Install ($update.WaitForExit(40000)) 'installer timed out'
            if ($case -eq 'busy') { Assert-Install ([IO.File]::Exists($gate)) 'competing lock removed' }
            else { Assert-Install (![IO.File]::Exists($gate)) 'lock leaked' }
        }
        finally {
            if ($parent -or $case -eq 'slow') { [IO.File]::WriteAllText("$install\stop", '') }
            if ($lock) { $lock.Dispose() }
            if ($junction) { [IO.Directory]::Delete($junction.FullName) }
        }
        $errorFile = "$install\.ff-update-error.txt"
        $message = if ([IO.File]::Exists($errorFile)) { [IO.File]::ReadAllText($errorFile) } else { '' }
        $success = $case -eq 'apply'
        Assert-Install (($update.ExitCode -eq 0) -eq $success) "unexpected exit $($update.ExitCode) $message"
        Assert-Install (([IO.File]::ReadAllText("$install\private.txt")) -eq 'private') 'unrelated file changed'
        Assert-Install (![IO.File]::Exists("$sandbox\outside\Logo.png")) 'followed junction'
        if ($case -notin 'apply','bad-work') { Assert-Install ($message.Length -gt 0) 'missing failure report' }
        if ($success -or $case -eq 'slow') {
            Assert-Install ([IO.File]::Exists("$work\$case.launched")) 'new app not started'
            foreach ($entry in $files) {
                Assert-Install ((Get-FileHash -LiteralPath "$install\$($entry.path)").Hash -eq $entry.sha256) 'target digest'
            }
            if ($success) { Wait-Marker "$work\finished.ok" }
            else {
                Wait-Marker "$work\survived"
                Assert-Install (![IO.File]::Exists("$work\finished.ok")) 'unconfirmed update marked complete'
            }
        }
        else {
            Assert-Install (([IO.File]::ReadAllText("$install\App.xbf")) -eq 'old') 'app not restored'
            Assert-Install (([IO.File]::ReadAllText("$install\fluentfind-engine.exe")) -eq 'engine') 'engine not restored'
            Assert-Install (![IO.File]::Exists("$install\PINYIN-NOTICE.txt")) 'new file left behind'
            if ($case -notin 'junction','busy','bad-work') {
                Wait-Marker "$work\old.launched"
                if ($case -ne 'missing-plan') { Wait-Marker "$work\finished.ok" }
                if ($case -eq 'crash') { Wait-Marker "$work\failed-start.ok" }
            }
        }
        if ($case -in 'apply','crash','early','bad-app','locked') {
            Assert-Install (([IO.File]::ReadAllText("$work\backup\App.xbf")) -eq 'old') 'missing backup'
        }
        Write-Host "PASS $case"
    }
}
finally {
    $root = Get-Item -LiteralPath $sandbox
    if ($root.Parent.FullName -eq $artifacts.FullName -and $root.Name -match '^verify-install-[0-9a-f]{32}$' -and
        !($root.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        Remove-Item -LiteralPath $root.FullName -Recurse -Force
    }
}
