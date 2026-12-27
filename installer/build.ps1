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

# Follows the references from our code through every library a program is published from, and stops the build when one of them
# is not published, or when a library holds the name of one that src/Directory.Build.targets leaves out (.NET loads some by
# their name). WHY: the compiler doesn't know that list. Code or a newer package that needs such a library would build and
# pass the tests, and the program would fail on the user's PC.
$leftOut = @(([xml] (Get-Content -Raw (Join-Path $root 'src/Directory.Build.targets'))).SelectNodes('//LeftOutLibrary') |
        ForEach-Object { [IO.Path]::GetFileNameWithoutExtension($_.Include) })
$references = @{} # by path: the programs share most libraries
function Get-References([string] $Path) {
    if ($references.ContainsKey($Path)) { return $references[$Path] }
    $bytes = [IO.File]::ReadAllBytes($Path)
    $latin1 = [Text.Encoding]::GetEncoding(28591) # one char per byte
    $text = $latin1.GetString($bytes)
    foreach ($name in $leftOut) {
        # A text in code (UTF-16), or a type in an attribute ("type, library, Version=").
        if ($text.Contains($latin1.GetString([Text.Encoding]::Unicode.GetBytes($name))) -or $text.Contains(", $name,")) {
            throw "$Path names $name, which src/Directory.Build.targets leaves out"
        }
    }
    $reader = [Reflection.PortableExecutable.PEReader]::new([IO.MemoryStream]::new($bytes))
    $metadata = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($reader)
    $names = @(foreach ($handle in $metadata.AssemblyReferences) { $metadata.GetString($metadata.GetAssemblyReference($handle).Name) })
    $references[$Path] = $names
    return $names
}

function Assert-NothingMissing([string] $PublishedFiles) {
    if ($PSVersionTable.PSEdition -ne 'Core') {
        # Windows PowerShell can't read a library's references. The release workflow runs in PowerShell 7.
        Write-Warning "Not checked for missing libraries: $PublishedFiles"
        return
    }
    Add-Type -AssemblyName System.Reflection.Metadata
    $published = @{}
    foreach ($path in Get-Content $PublishedFiles | Where-Object { $_ -like '*.dll' }) { $published[[IO.Path]::GetFileNameWithoutExtension($path)] = $path }
    $ours = @($published.Keys | Where-Object { $_ -like 'dydus*' })
    if ($ours.Count -lt 5) { throw "$PublishedFiles names only $($ours.Count) libraries of ours" }
    foreach ($name in $leftOut) { if ($published.ContainsKey($name)) { throw "$PublishedFiles still has $name, which src/Directory.Build.targets should leave out" } }
    # .NET's core library loads StackTrace by its name, for the lines in a crash log.
    $neededBy = @{ 'System.Diagnostics.StackTrace' = 'System.Private.CoreLib' }
    foreach ($name in $ours) { $neededBy[$name] = 'the program' }
    $open = [Collections.Generic.Queue[string]]::new([string[]] @($neededBy.Keys))
    while ($open.Count -gt 0) {
        $name = $open.Dequeue()
        if (-not $published.ContainsKey($name)) { throw "$($neededBy[$name]) needs $name, which is not published (left out in src/Directory.Build.targets?)" }
        foreach ($reference in Get-References $published[$name]) {
            if (-not $neededBy.ContainsKey($reference)) {
                $neededBy[$reference] = $name
                $open.Enqueue($reference)
            }
        }
    }
    Write-Host "$([IO.Path]::GetFileNameWithoutExtension($PublishedFiles)): $($neededBy.Count) of $($published.Count) libraries are needed, all are published"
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

# Installed form: the app and the notifier, each as one exe with our code, next to the signed files of .NET and the
# Windows App SDK that both share (src/OneExe.targets; the same file names must have the same content), and the CLI as
# one file in cli\ (dydus.exe and Dydus.exe are the same name on Windows).
Invoke-Checked dotnet (@('publish', (Join-Path $root 'src/Dydus.App/Dydus.App.csproj'), '-o', "$publish/app", '-p:PublishSingleFile=true', "-p:PublishedFilesList=$publish/app.txt") + $common)
Invoke-Checked dotnet (@('publish', (Join-Path $root 'src/Dydus.Notifier/Dydus.Notifier.csproj'), '-o', "$publish/notifier", '-p:PublishSingleFile=true', "-p:PublishedFilesList=$publish/notifier.txt") + $common)
Invoke-Checked dotnet (@('publish', (Join-Path $root 'src/Dydus.Cli/Dydus.Cli.csproj'), '-o', "$publish/cli", '--self-contained',
        '-p:PublishSingleFile=true', '-p:EnableCompressionInSingleFile=true', "-p:PublishedFilesList=$publish/cli.txt") + $common)
foreach ($program in 'app', 'notifier', 'cli') { Assert-NothingMissing "$publish/$program.txt" }

# For the SBOM: the package lists that a single-file publish puts inside the exe files, where no scanner finds them.
$packages = Join-Path $Out 'packages'
New-Item -ItemType Directory -Force $packages | Out-Null
foreach ($project in 'Dydus.App', 'Dydus.Notifier', 'Dydus.Cli') {
    $lists = @(Get-ChildItem (Join-Path $root "src/$project/obj/Release") -Recurse -Filter '*.deps.json' | Where-Object { $_.Directory.Name -eq 'win-x64' })
    if ($lists.Count -ne 1) { throw "$project has $($lists.Count) package lists, expected 1" }
    New-Item -ItemType Directory -Force "$packages/$project" | Out-Null
    Copy-Item $lists[0].FullName "$packages/$project/"
}

foreach ($exe in 'app/Dydus.exe', 'notifier/dydus-notifier.exe', 'cli/dydus.exe') { Set-EmbeddedExeName (Join-Path $publish $exe) }

Assert-FindsWinUI "$publish/app/Dydus.exe"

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

# Portable form: the app as one exe (no notifier, so no background check). First a publish with all .NET code inside the
# exe: what is left next to it is what Windows loads from a folder. The second one carries those files as a ZIP.
$portable = @('publish', (Join-Path $root 'src/Dydus.App/Dydus.App.csproj'), '-p:PublishSingleFile=true', '-p:AllInOneExe=true') + $common
Invoke-Checked dotnet ($portable + @('-o', "$publish/portable-files"))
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
Invoke-Checked dotnet ($portable + @('-o', "$publish/portable", "-p:PortableFiles=$portableZip"))
$again = @(Get-ChildItem -Recurse -File "$publish/portable" | Where-Object Name -ne 'Dydus.exe')
if ($loose.Count -lt 30 -or ($loose.Name -join '|') -cne ($again.Name -join '|')) { throw "The portable app needs $($again.Count) files, its ZIP has $($loose.Count)" }
Set-EmbeddedExeName "$publish/portable/Dydus.exe"
Assert-FindsWinUI "$publish/portable/Dydus.exe"
Copy-Item "$publish/portable/Dydus.exe" (Join-Path $release "Dydus-$version-portable.exe")

# The command line on its own, the same file as in the installed form: it is one exe that needs nothing next to it.
Copy-Item $cliFiles[0].FullName (Join-Path $release "Dydus-$version-cli.exe")

Invoke-Checked $Iscc @('/Q', "/DAppVersion=$version", "/DAppNumericVersion=$numeric", "/DSourceDir=$installed", "/O$release",
    (Join-Path $root 'installer/Dydus.iss'))

# sha256sum format (lowercase hash, two spaces, name; LF), so `sha256sum -c SHA256SUMS` checks the downloads.
$sums = foreach ($file in Get-ChildItem -File $release | Sort-Object Name) {
    "$((Get-FileHash -Algorithm SHA256 $file.FullName).Hash.ToLowerInvariant())  $($file.Name)"
}
[IO.File]::WriteAllText((Join-Path $release 'SHA256SUMS'), (($sums -join "`n") + "`n"))

Get-ChildItem -File $release | Format-Table Name, Length -AutoSize | Out-String | Write-Host
