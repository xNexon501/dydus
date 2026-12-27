# Builds the release files into <Out>\release: the installer, the portable exe, the command line on its own and SHA256SUMS
# over them.
# Used by the release workflow and runnable locally:
#   ./installer/build.ps1 -Iscc "<path to ISCC.exe>" [-Out artifacts] [-Tag v<version>]
# The version comes from Directory.Build.props; -Tag (the release workflow's tag) must name the same version.
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Iscc,
    [string] $Out = 'artifacts',
    [string] $Tag
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$root = Split-Path -Parent $PSScriptRoot
$Out = [IO.Path]::GetFullPath((Join-Path $root $Out))

function Invoke-Checked([string] $FilePath, [string[]] $Arguments) {
    & $FilePath @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$FilePath failed with exit code $LASTEXITCODE" }
}

# Makes a published exe's version resource name the exe. WHY: the compiler writes the assembly's name (Dydus.dll) into
# OriginalFilename and InternalName, and the SDK copies that resource into the exe as it is. VirusTotal then lists the
# portable exe as "Dydus.dll", which looks like a disguised file. Both names have the same length, so the bytes are
# replaced in place and nothing in the file moves (a single-file exe finds its bundled files by their offsets). Only the
# first two: the exe's own resource comes before the files bundled into it, and Dydus.dll among them has a resource too.
function Set-EmbeddedExeName([string] $Path) {
    $exeName = [IO.Path]::GetFileName($Path)
    $dllName = [IO.Path]::ChangeExtension($exeName, '.dll')
    $latin1 = [Text.Encoding]::GetEncoding(28591) # one char per byte, so string positions are file offsets
    $bytes = [IO.File]::ReadAllBytes($Path)
    $text = $latin1.GetString($bytes)
    $old = $latin1.GetString([Text.Encoding]::Unicode.GetBytes($dllName))
    $new = [Text.Encoding]::Unicode.GetBytes($exeName)
    $count = 0
    for ($at = $text.IndexOf($old, [StringComparison]::Ordinal); $at -ge 0 -and $count -lt 2; $at = $text.IndexOf($old, $at + $old.Length, [StringComparison]::Ordinal)) {
        [Array]::Copy($new, 0, $bytes, $at, $new.Length)
        $count++
    }
    if ($count -ne 2) { throw "$Path names $dllName $count times, expected 2 (OriginalFilename and InternalName)" }
    [IO.File]::WriteAllBytes($Path, $bytes)
    $info = [Diagnostics.FileVersionInfo]::GetVersionInfo($Path)
    if ($info.OriginalFilename -cne $exeName -or $info.InternalName -cne $exeName) {
        throw "$Path still names '$($info.OriginalFilename)' / '$($info.InternalName)' in its version resource"
    }
}

# WinUI's native files are found only through this variable in the exe's manifest. The Windows App SDK writes it there for a
# single-file publish; its incremental build doesn't look at that setting, so a stale manifest would go unnoticed here and
# the app would not start.
function Assert-FindsWinUI([string] $Path) {
    $text = [Text.Encoding]::GetEncoding(28591).GetString([IO.File]::ReadAllBytes($Path))
    if ($text.IndexOf('loadFrom="%MICROSOFT_WINDOWSAPPRUNTIME_BASE_DIRECTORY%', [StringComparison]::Ordinal) -lt 0) {
        throw "The manifest of $Path doesn't say where WinUI's files are"
    }
}

# One program as one exe. WHY the package lists of the publish before are deleted: the SDK writes a new one only when an input
# it knows has changed, and where .NET's files lie is not one of them. The exe would look for them in the wrong folder.
function Publish-Program([string] $Name, [string] $Folder, [string[]] $Options) {
    $built = Join-Path $root "src/$Name/obj/Release"
    if (Test-Path $built) { Get-ChildItem $built -Recurse -Filter '*.deps.json' | Remove-Item }
    Invoke-Checked dotnet (@('publish', (Join-Path $root "src/$Name/$Name.csproj"), '-o', $Folder, '-p:PublishSingleFile=true') + $Options + $common)
}

# The installed programs run with administrator rights and share the .NET in their own folder. Any program of the user can set
# these variables: DOTNET_ROOT names another .NET (here a folder without one), DOTNET_ADDITIONAL_DEPS more libraries (here a
# file nobody can read). A program that looks at one of them does not start.
function Assert-IgnoresVariables([string] $Path, [string] $Expected) {
    $trap = Join-Path $Out 'trap'
    New-Item -ItemType Directory -Force $trap | Out-Null
    [IO.File]::WriteAllText((Join-Path $trap 'trap.deps.json'), 'not a package list')
    $variables = @{
        DOTNET_ROOT = $trap; DOTNET_ROOT_X64 = $trap; DOTNET_SHARED_STORE = $trap
        DOTNET_ADDITIONAL_DEPS = Join-Path $trap 'trap.deps.json'; DOTNET_STARTUP_HOOKS = Join-Path $trap 'trap.dll'
    }
    $before = @(Get-ChildItem Env: | Where-Object Name -in $variables.Keys)
    try {
        foreach ($name in $variables.Keys) { Set-Item "Env:$name" $variables[$name] }
        $answer = & $Path --version
        if ($LASTEXITCODE -ne 0 -or $answer -notlike "*$Expected") { throw "$Path does not start on its own .NET alone (exit code $LASTEXITCODE): $answer" }
    } finally {
        foreach ($name in $variables.Keys) { Remove-Item "Env:$name" }
        foreach ($variable in $before) { Set-Item "Env:$($variable.Name)" $variable.Value }
    }
}

[xml] $props = Get-Content -Raw (Join-Path $root 'Directory.Build.props')
$version = $props.SelectSingleNode("/Project/PropertyGroup/Version").InnerText.Trim()
if ($version -notmatch '^(\d+\.\d+\.\d+)(-[0-9A-Za-z.-]+)?$') { throw "Unexpected version '$version'" }
$numeric = $Matches[1]
Write-Host "Version $version"
if ($Tag -and $Tag -cne "v$version") { throw "Tag $Tag does not match the version $version in Directory.Build.props" }
if ($env:GITHUB_OUTPUT) { "version=$version" | Out-File -Append -Encoding utf8 $env:GITHUB_OUTPUT }

if (Test-Path $Out) { Remove-Item -Recurse -Force $Out }
$publish = Join-Path $Out 'publish'
$installed = Join-Path $Out 'installed'
$release = Join-Path $Out 'release'
New-Item -ItemType Directory -Force $publish, $installed, $release | Out-Null

# No PDBs in what users download: stack traces in crash logs still name the methods.
$common = @('-c', 'Release', '-r', 'win-x64', '-p:DebugType=none', '--nologo')

# Installed form: the app, the notifier and the CLI, each as one exe with our code, on one .NET in dotnet\ (src/OneExe.targets).
# The app and the notifier also share the signed files of the Windows App SDK next to them. The CLI is in cli\ (dydus.exe and
# Dydus.exe are the same name on Windows), so its publish folder has the layout of the app's folder too: cli\ and dotnet\.
# .NET's version is the one that comes with the SDK in global.json: a newer SDK there brings its security updates.
Publish-Program 'Dydus.App' "$publish/app" @('-p:AppHostRelativeDotNet=dotnet')
Publish-Program 'Dydus.Notifier' "$publish/notifier" @('-p:AppHostRelativeDotNet=dotnet')
Publish-Program 'Dydus.Cli' "$publish/cli/cli" @('--self-contained', '-p:AppHostRelativeDotNet=..\dotnet', '-p:AllInOneExe=true')

# For the SBOM: the package lists that a single-file publish puts inside the exe files, where no scanner finds them.
$packages = Join-Path $Out 'packages'
New-Item -ItemType Directory -Force $packages | Out-Null
foreach ($project in 'Dydus.App', 'Dydus.Notifier', 'Dydus.Cli') {
    $lists = @(Get-ChildItem (Join-Path $root "src/$project/obj/Release") -Recurse -Filter '*.deps.json' | Where-Object { $_.Directory.Name -eq 'win-x64' })
    if ($lists.Count -ne 1) { throw "$project has $($lists.Count) package lists, expected 1" }
    New-Item -ItemType Directory -Force "$packages/$project" | Out-Null
    Copy-Item $lists[0].FullName "$packages/$project/"
}

foreach ($exe in 'app/Dydus.exe', 'notifier/dydus-notifier.exe', 'cli/cli/dydus.exe') { Set-EmbeddedExeName (Join-Path $publish $exe) }

Assert-FindsWinUI "$publish/app/Dydus.exe"

# The same file names must have the same content, .NET's above all: the three programs load the same files.
Copy-Item -Recurse "$publish/app/*" $installed
foreach ($program in 'notifier', 'cli') {
    $folder = (Resolve-Path "$publish/$program").Path
    foreach ($file in Get-ChildItem -Recurse -File $folder) {
        $relative = $file.FullName.Substring($folder.Length + 1)
        $target = Join-Path $installed $relative
        if (Test-Path $target) {
            if ((Get-FileHash $target).Hash -ne (Get-FileHash $file.FullName).Hash) {
                throw "The app and the $program ship different files named $relative"
            }
        } else {
            New-Item -ItemType Directory -Force (Split-Path -Parent $target) | Out-Null
            Copy-Item $file.FullName $target
        }
    }
}
$cliFiles = @(Get-ChildItem -Recurse -File "$installed/cli")
if ($cliFiles.Count -ne 1 -or $cliFiles[0].Name -ne 'dydus.exe') { throw "The installed CLI is not one dydus.exe: $($cliFiles.Name)" }
foreach ($required in 'Dydus.exe', 'dydus-notifier.exe', 'dotnet/hostfxr.dll', 'dotnet/hostpolicy.dll', 'dotnet/coreclr.dll', 'dotnet/System.Private.CoreLib.dll') {
    if (-not (Test-Path (Join-Path $installed $required))) { throw "$required is missing from the installed form" }
}
# .NET doesn't look whether a file of its own is there, except when DOTNET_SHARED_STORE is set: then it takes a missing one from
# the folder named there. So every file a program expects in dotnet\ has to ship.
foreach ($list in Get-ChildItem $packages -Recurse -Filter '*.deps.json') {
    $libraries = (Get-Content -Raw $list.FullName | ConvertFrom-Json).targets.PSObject.Properties.Value.PSObject.Properties
    $runtime = @($libraries | Where-Object Name -like 'runtimepack.Microsoft.NETCore.App.Runtime.*')
    if ($runtime.Count -ne 1) { throw "$($list.Name) names $($runtime.Count) versions of .NET, expected 1" }
    $expected = @(foreach ($kind in 'runtime', 'native') { if ($runtime[0].Value.PSObject.Properties[$kind]) { $runtime[0].Value.$kind.PSObject.Properties.Name } })
    $missing = @($expected | Where-Object { $_ -notmatch '^(\.\./)?dotnet/[^/]+$' -or -not (Test-Path (Join-Path $installed "dotnet/$(Split-Path -Leaf $_)")) })
    if ($expected.Count -lt 100 -or $missing.Count) { throw "$($list.Name) names $($expected.Count) files of .NET, not in dotnet\: $missing" }
    Write-Host "$($list.Name): $($runtime[0].Name), $($expected.Count) files in dotnet\"
}
foreach ($binary in Get-ChildItem -File "$installed/dotnet") {
    if ((Get-AuthenticodeSignature $binary.FullName).Status -ne 'Valid') { throw "$($binary.Name) in dotnet\ has no valid signature" }
}
Assert-IgnoresVariables "$installed/cli/dydus.exe" $version
# Every file the installed form ships, relative to the app's folder: after an update the installer deletes the files
# of an earlier version that are not listed (Dydus.iss).
$shippedList = 'dydus-files.txt'
$installedFolder = (Resolve-Path $installed).Path
$shipped = @(Get-ChildItem -Recurse -File $installedFolder | ForEach-Object { $_.FullName.Substring($installedFolder.Length + 1) }) + $shippedList
[IO.File]::WriteAllText((Join-Path $installed $shippedList), ((($shipped | Sort-Object) -join "`r`n") + "`r`n"))

# Portable form: the app as one exe (no notifier, so no background check). First a publish with all .NET code inside the
# exe: what is left next to it is what Windows loads from a folder. The second one carries those files as a ZIP.
Publish-Program 'Dydus.App' "$publish/portable-files" @('-p:AllInOneExe=true')
Remove-Item "$publish/portable-files/Dydus.exe"
$looseFolder = (Resolve-Path "$publish/portable-files").Path
$loose = @(Get-ChildItem -Recurse -File $looseFolder)
foreach ($binary in $loose | Where-Object Extension -in '.dll', '.exe') {
    # They run with administrator rights and are what a fresh Windows checks: nothing of ours may be among them.
    if ((Get-AuthenticodeSignature $binary.FullName).Status -ne 'Valid') { throw "$($binary.Name) goes into the portable app's ZIP without a valid signature" }
}
$portableZip = Join-Path $Out 'portable-files.zip'
Add-Type -AssemblyName System.IO.Compression.FileSystem
[IO.Compression.ZipFile]::CreateFromDirectory($looseFolder, $portableZip, [IO.Compression.CompressionLevel]::Optimal, $false)
Publish-Program 'Dydus.App' "$publish/portable" @('-p:AllInOneExe=true', "-p:PortableFiles=$portableZip")
$again = @(Get-ChildItem -Recurse -File "$publish/portable" | Where-Object Name -ne 'Dydus.exe')
if ($loose.Count -lt 30 -or ($loose.Name -join '|') -cne ($again.Name -join '|')) { throw "The portable app needs $($again.Count) files, its ZIP has $($loose.Count)" }
Set-EmbeddedExeName "$publish/portable/Dydus.exe"
Assert-FindsWinUI "$publish/portable/Dydus.exe"
Copy-Item "$publish/portable/Dydus.exe" (Join-Path $release "Dydus-$version-portable.exe")

# The command line on its own: one exe with .NET inside, so that it needs nothing next to it.
Publish-Program 'Dydus.Cli' "$publish/cli-alone" @('--self-contained', '-p:EnableCompressionInSingleFile=true')
$alone = @(Get-ChildItem -Recurse -File "$publish/cli-alone")
if ($alone.Count -ne 1 -or $alone[0].Name -ne 'dydus.exe') { throw "The CLI publish is not one dydus.exe: $($alone.Name)" }
Set-EmbeddedExeName $alone[0].FullName
Assert-IgnoresVariables $alone[0].FullName $version
Copy-Item $alone[0].FullName (Join-Path $release "Dydus-$version-cli.exe")

Invoke-Checked $Iscc @('/Q', "/DAppVersion=$version", "/DAppNumericVersion=$numeric", "/DSourceDir=$installed", "/O$release",
    (Join-Path $root 'installer/Dydus.iss'))

# sha256sum format (lowercase hash, two spaces, name; LF), so `sha256sum -c SHA256SUMS` checks the downloads.
$sums = foreach ($file in Get-ChildItem -File $release | Sort-Object Name) {
    "$((Get-FileHash -Algorithm SHA256 $file.FullName).Hash.ToLowerInvariant())  $($file.Name)"
}
[IO.File]::WriteAllText((Join-Path $release 'SHA256SUMS'), (($sums -join "`n") + "`n"))

foreach ($part in 'dotnet', 'cli', '.') {
    $files = @(Get-ChildItem -Recurse -File (Join-Path $installed $part))
    Write-Host ("Installed, {0}: {1} files, {2:n1} MB" -f $part, $files.Count, (($files | Measure-Object Length -Sum).Sum / 1MB))
}
Get-ChildItem -File $release | Format-Table Name, Length -AutoSize | Out-String | Write-Host
