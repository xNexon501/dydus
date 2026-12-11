# Builds the release files into <Out>\release: the installer, the portable exe and SHA256SUMS over both.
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
# replaced in place and nothing in the file moves (a single-file exe finds its bundled files by their offsets).
function Set-EmbeddedExeName([string] $Path) {
    $exeName = [IO.Path]::GetFileName($Path)
    $dllName = [IO.Path]::ChangeExtension($exeName, '.dll')
    $latin1 = [Text.Encoding]::GetEncoding(28591) # one char per byte, so string positions are file offsets
    $bytes = [IO.File]::ReadAllBytes($Path)
    $text = $latin1.GetString($bytes)
    $old = $latin1.GetString([Text.Encoding]::Unicode.GetBytes($dllName))
    $new = [Text.Encoding]::Unicode.GetBytes($exeName)
    $count = 0
    for ($at = $text.IndexOf($old, [StringComparison]::Ordinal); $at -ge 0; $at = $text.IndexOf($old, $at + $old.Length, [StringComparison]::Ordinal)) {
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

# Installed form: a folder publish of the app and the notifier (they share the self-contained runtime, so the same
# file names must have the same content), and the CLI as one file in cli\ (dydus.exe and Dydus.exe are the same name
# on Windows). A folder publish, not single-file: a single-file WinUI app unpacks itself into %TEMP% on start.
Invoke-Checked dotnet (@('publish', (Join-Path $root 'src/Dydus.App/Dydus.App.csproj'), '-o', "$publish/app") + $common)
Invoke-Checked dotnet (@('publish', (Join-Path $root 'src/Dydus.Notifier/Dydus.Notifier.csproj'), '-o', "$publish/notifier") + $common)
Invoke-Checked dotnet (@('publish', (Join-Path $root 'src/Dydus.Cli/Dydus.Cli.csproj'), '-o', "$publish/cli", '--self-contained',
        '-p:PublishSingleFile=true', '-p:EnableCompressionInSingleFile=true') + $common)

foreach ($exe in 'app/Dydus.exe', 'notifier/dydus-notifier.exe', 'cli/dydus.exe') { Set-EmbeddedExeName (Join-Path $publish $exe) }

Copy-Item -Recurse "$publish/app/*" $installed
$appFolder = (Resolve-Path "$publish/app").Path
$notifierFolder = (Resolve-Path "$publish/notifier").Path
foreach ($file in Get-ChildItem -Recurse -File $notifierFolder) {
    $relative = $file.FullName.Substring($notifierFolder.Length + 1)
    $target = Join-Path $installed $relative
    if (Test-Path $target) {
        if ((Get-FileHash $target).Hash -ne (Get-FileHash $file.FullName).Hash) {
            throw "App and notifier ship different files named $relative"
        }
    } else {
        New-Item -ItemType Directory -Force (Split-Path -Parent $target) | Out-Null
        Copy-Item $file.FullName $target
    }
}
$cliFiles = @(Get-ChildItem -File "$publish/cli")
if ($cliFiles.Count -ne 1 -or $cliFiles[0].Name -ne 'dydus.exe') { throw "The CLI publish is not one dydus.exe: $($cliFiles.Name)" }
New-Item -ItemType Directory -Force "$installed/cli" | Out-Null
Copy-Item $cliFiles[0].FullName "$installed/cli/"
foreach ($required in 'Dydus.exe', 'dydus-notifier.exe', 'cli/dydus.exe') {
    if (-not (Test-Path (Join-Path $installed $required))) { throw "$required is missing from the installed form" }
}
# Every file the installed form ships, relative to the app's folder: after an update the installer deletes the files
# of an earlier version that are not listed (Dydus.iss).
$shippedList = 'dydus-files.txt'
$installedFolder = (Resolve-Path $installed).Path
$shipped = @(Get-ChildItem -Recurse -File $installedFolder | ForEach-Object { $_.FullName.Substring($installedFolder.Length + 1) }) + $shippedList
[IO.File]::WriteAllText((Join-Path $installed $shippedList), ((($shipped | Sort-Object) -join "`r`n") + "`r`n"))

# Portable form: the app as one exe (no notifier, so no background check).
Invoke-Checked dotnet (@('publish', (Join-Path $root 'src/Dydus.App/Dydus.App.csproj'), '-o', "$publish/portable",
        '-p:PublishSingleFile=true', '-p:IncludeAllContentForSelfExtract=true', '-p:EnableCompressionInSingleFile=true') + $common)
$portableFiles = @(Get-ChildItem -File "$publish/portable")
if ($portableFiles.Count -ne 1 -or $portableFiles[0].Name -ne 'Dydus.exe') { throw "The portable publish is not one Dydus.exe: $($portableFiles.Name)" }
Set-EmbeddedExeName $portableFiles[0].FullName
Copy-Item $portableFiles[0].FullName (Join-Path $release "Dydus-$version-portable.exe")

Invoke-Checked $Iscc @('/Q', "/DAppVersion=$version", "/DAppNumericVersion=$numeric", "/DSourceDir=$installed", "/O$release",
    (Join-Path $root 'installer/Dydus.iss'))

# sha256sum format (lowercase hash, two spaces, name; LF), so `sha256sum -c SHA256SUMS` checks the downloads.
$sums = foreach ($file in Get-ChildItem -File $release | Sort-Object Name) {
    "$((Get-FileHash -Algorithm SHA256 $file.FullName).Hash.ToLowerInvariant())  $($file.Name)"
}
[IO.File]::WriteAllText((Join-Path $release 'SHA256SUMS'), (($sums -join "`n") + "`n"))

Get-ChildItem -File $release | Format-Table Name, Length -AutoSize | Out-String | Write-Host
