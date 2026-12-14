# Builds the plugin and launcher, then assembles the release zip in dist/.
#
# The plugin compiles against the game's BepInEx interop assemblies, which are generated
# locally on first launch and cannot be redistributed. Install the current release (or the
# BepInEx payload this script repacks) into Stage Tour and launch the game once before building.
#
# Usage:
#   pwsh scripts/build-release.ps1
#   pwsh scripts/build-release.ps1 -GameDir "D:\Games\Steam\steamapps\common\STAGE TOUR"
#   pwsh scripts/build-release.ps1 -Version 0.7.3 -OutputDir dist
param(
    [string]$Version,
    [string]$GameDir,
    [string]$OutputDir = "dist"
)

$ErrorActionPreference = "Stop"

Add-Type -AssemblyName System.IO.Compression
Add-Type -AssemblyName System.IO.Compression.FileSystem

$RepoRoot = Split-Path -Parent $PSScriptRoot
$BepInExVersion = "6.0.0-be.793"
$BepInExUrl = "https://builds.bepinex.dev/projects/bepinex_be/793/BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.793%2Bdbc82f0.zip"
$BepInExSha256 = "5b63d7d0e92a2448ccd13b738ff95ff1cc1026c6d718555d4df8e6c824953ac4"
$BepInExZipName = "BepInEx-Unity.IL2CPP-win-x64-$BepInExVersion.zip"

function Get-Sha256 {
    param([string]$Path)
    $sha = [System.Security.Cryptography.SHA256]::Create()
    try {
        $stream = [IO.File]::OpenRead($Path)
        try {
            return ([BitConverter]::ToString($sha.ComputeHash($stream))).Replace("-", "").ToLowerInvariant()
        } finally {
            $stream.Dispose()
        }
    } finally {
        $sha.Dispose()
    }
}

function Get-SourceVersion {
    $props = Get-Content (Join-Path $RepoRoot "Directory.Build.props") -Raw
    $m = [regex]::Match($props, "<Version>\s*([^<]+?)\s*</Version>")
    if (-not $m.Success) { throw "No <Version> in Directory.Build.props." }
    return $m.Groups[1].Value
}

function Get-PluginVersion {
    $src = Get-Content (Join-Path $RepoRoot "src\Plugin\Plugin.cs") -Raw
    $m = [regex]::Match($src, 'VERSION\s*=\s*"([^"]+)"')
    if (-not $m.Success) { throw "No VERSION constant in src/Plugin/Plugin.cs." }
    return $m.Groups[1].Value
}

function Resolve-StageTourDir {
    param([string]$Explicit)

    $candidates = New-Object System.Collections.Generic.List[string]
    if ($Explicit) { $candidates.Add($Explicit) }
    if ($env:STAGE_TOUR_DIR) { $candidates.Add($env:STAGE_TOUR_DIR) }

    $steamRoots = New-Object System.Collections.Generic.List[string]
    foreach ($key in @("HKCU:\Software\Valve\Steam", "HKLM:\SOFTWARE\WOW6432Node\Valve\Steam", "HKLM:\SOFTWARE\Valve\Steam")) {
        try {
            $p = (Get-ItemProperty -Path $key -ErrorAction Stop).SteamPath
            if ($p) { $steamRoots.Add(($p -replace "/", "\")) }
        } catch { }
        try {
            $p = (Get-ItemProperty -Path $key -ErrorAction Stop).InstallPath
            if ($p) { $steamRoots.Add(($p -replace "/", "\")) }
        } catch { }
    }
    $pf86 = [Environment]::GetEnvironmentVariable("ProgramFiles(x86)")
    $pf = [Environment]::GetFolderPath("ProgramFiles")
    if ($pf86) { $steamRoots.Add((Join-Path $pf86 "Steam")) }
    if ($pf) { $steamRoots.Add((Join-Path $pf "Steam")) }

    foreach ($root in $steamRoots) {
        if (-not $root) { continue }
        $vdf = Join-Path $root "steamapps\libraryfolders.vdf"
        if (Test-Path $vdf) {
            foreach ($m in [regex]::Matches((Get-Content $vdf -Raw), '"path"\s+"([^"]+)"')) {
                $lib = $m.Groups[1].Value.Replace("\\", "\")
                $candidates.Add((Join-Path $lib "steamapps\common\STAGE TOUR"))
            }
        }
        $candidates.Add((Join-Path $root "steamapps\common\STAGE TOUR"))
    }

    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path (Join-Path $candidate "StageTour.exe"))) {
            return (Resolve-Path $candidate).Path
        }
    }
    throw "Could not find Stage Tour. Pass -GameDir or set STAGE_TOUR_DIR to the folder containing StageTour.exe."
}

function Test-BuildReferences {
    param([string]$Dir)
    $missing = New-Object System.Collections.Generic.List[string]
    foreach ($rel in @("dotnet", "BepInEx\core", "BepInEx\interop")) {
        $path = Join-Path $Dir $rel
        $dlls = @(Get-ChildItem $path -Filter "*.dll" -ErrorAction SilentlyContinue)
        if ($dlls.Count -eq 0) { $missing.Add($rel) }
    }
    if ($missing.Count -gt 0) {
        throw @"
Stage Tour was found at:
  $Dir
but these build references are missing or empty: $($missing -join ", ")

To generate them:
  1. Install the current Stage Tour Enhanced release (or the BepInEx $BepInExVersion payload) into the game.
  2. Launch Stage Tour once and wait for the first launch to finish; BepInEx generates BepInEx\interop.
  3. Run this script again.
"@
    }
}

# Toolchain and version checks

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    throw ".NET SDK not found. Install .NET SDK 8 or newer: https://dotnet.microsoft.com/download"
}
$sdk = (& dotnet --version) 2>&1
if ($LASTEXITCODE -ne 0 -or -not $sdk) { throw "Could not run 'dotnet --version'." }
$sdkMajor = [int]($sdk.Trim().Split(".")[0])
if ($sdkMajor -lt 8) { throw "Need .NET SDK 8 or newer (found $sdk)." }

$SourceVersion = Get-SourceVersion
$PluginVersion = Get-PluginVersion
if ($SourceVersion -ne $PluginVersion) {
    throw "Version mismatch: Directory.Build.props says $SourceVersion, Plugin.cs says $PluginVersion. Run scripts/set-version.ps1 <version>."
}
if (-not $Version) { $Version = $SourceVersion }
$Version = $Version.TrimStart("v")
if ($Version -ne $SourceVersion) {
    throw "Requested version $Version does not match the sources ($SourceVersion). Run scripts/set-version.ps1 $Version and commit before releasing."
}
if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') {
    throw "Version '$Version' is not X.Y.Z or X.Y.Z-suffix."
}
Write-Host "Building Stage Tour Enhanced v$Version"

$GameDir = Resolve-StageTourDir -Explicit $GameDir
Write-Host "Stage Tour: $GameDir"
Test-BuildReferences -Dir $GameDir

# Builds

& dotnet build (Join-Path $RepoRoot "src\Plugin\StageTourEnhanced.csproj") -c Release --nologo "-p:GameDir=$GameDir" -p:DeployToGame=false "-p:Version=$Version"
if ($LASTEXITCODE -ne 0) { throw "The plugin did not build." }

& dotnet build (Join-Path $RepoRoot "src\Launcher\StageTourEnhancedLauncher.csproj") -c Release --nologo "-p:Version=$Version"
if ($LASTEXITCODE -ne 0) { throw "The launcher did not build." }

$PluginDll = Join-Path $RepoRoot "src\Plugin\bin\Release\net6.0\StageTourEnhanced.dll"
$LauncherExe = Join-Path $RepoRoot "src\Launcher\bin\Release\net48\StageTourEnhancedLauncher.exe"
if (-not (Test-Path $PluginDll)) { throw "Plugin output missing: $PluginDll" }
if (-not (Test-Path $LauncherExe)) { throw "Launcher output missing: $LauncherExe" }

$NumericVersion = $Version.Split("-")[0]
$PluginAssemblyVersion = [Reflection.AssemblyName]::GetAssemblyName($PluginDll).Version.ToString(3)
if ($PluginAssemblyVersion -ne $NumericVersion) {
    throw "Plugin assembly is $PluginAssemblyVersion, expected $NumericVersion."
}
$LauncherAssemblyVersion = [Reflection.AssemblyName]::GetAssemblyName($LauncherExe).Version.ToString(3)
if ($LauncherAssemblyVersion -ne $NumericVersion) {
    throw "Launcher assembly is $LauncherAssemblyVersion, expected $NumericVersion."
}

# BepInEx payload

# Outside the checkout so it survives actions/checkout's clean step between runs.
$cacheDir = Join-Path ([Environment]::GetFolderPath("LocalApplicationData")) "StageTourEnhancedBuildCache\bepinex"
$BepInExZip = Join-Path $cacheDir $BepInExZipName
New-Item -ItemType Directory -Force $cacheDir | Out-Null

$needDownload = $true
if (Test-Path $BepInExZip) {
    $cachedHash = Get-Sha256 $BepInExZip
    $needDownload = ($cachedHash -ne $BepInExSha256)
}
if ($needDownload) {
    Write-Host "Downloading BepInEx $BepInExVersion"
    Invoke-WebRequest -Uri $BepInExUrl -OutFile $BepInExZip -UseBasicParsing
    $actualHash = Get-Sha256 $BepInExZip
    if ($actualHash -ne $BepInExSha256) {
        Remove-Item $BepInExZip -Force -ErrorAction SilentlyContinue
        throw "BepInEx download failed its SHA256 check. Expected $BepInExSha256, got $actualHash."
    }
}

# Stage the release

if ([IO.Path]::IsPathRooted($OutputDir)) { $DistDir = $OutputDir } else { $DistDir = Join-Path $RepoRoot $OutputDir }
$StageRoot = Join-Path $DistDir "StageTourEnhanced-v$Version"
$ModDir = Join-Path $StageRoot "mod"
if (Test-Path $StageRoot) { Remove-Item $StageRoot -Recurse -Force }
New-Item -ItemType Directory -Force $ModDir | Out-Null

[System.IO.Compression.ZipFile]::ExtractToDirectory($BepInExZip, $ModDir)

$PluginTarget = Join-Path $ModDir "BepInEx\plugins\StageTourEnhanced"
New-Item -ItemType Directory -Force $PluginTarget | Out-Null
Copy-Item $PluginDll (Join-Path $PluginTarget "StageTourEnhanced.dll") -Force
Copy-Item $LauncherExe (Join-Path $StageRoot "StageTourEnhancedLauncher.exe") -Force

$LicensesDir = Join-Path $StageRoot "licenses"
New-Item -ItemType Directory -Force $LicensesDir | Out-Null
Copy-Item (Join-Path $RepoRoot "LICENSE") (Join-Path $LicensesDir "LICENSE") -Force
Copy-Item (Join-Path $RepoRoot "src\Launcher\fonts\OFL-BebasNeue.txt") (Join-Path $LicensesDir "OFL-BebasNeue.txt") -Force
Copy-Item (Join-Path $RepoRoot "src\Launcher\fonts\OFL-Saira.txt") (Join-Path $LicensesDir "OFL-Saira.txt") -Force

$ReadmeTemplate = Get-Content (Join-Path $RepoRoot "packaging\README.txt") -Raw
$Readme = $ReadmeTemplate.Replace("{{VERSION}}", $Version)
[IO.File]::WriteAllText((Join-Path $StageRoot "README.txt"), $Readme, (New-Object System.Text.UTF8Encoding($false)))

# Zip

$ZipPath = Join-Path $DistDir "StageTourEnhanced-v$Version.zip"
if (Test-Path $ZipPath) { Remove-Item $ZipPath -Force }

$StageParent = Split-Path $StageRoot -Parent
$StageName = Split-Path $StageRoot -Leaf
$Archive = [System.IO.Compression.ZipFile]::Open($ZipPath, [System.IO.Compression.ZipArchiveMode]::Create)
try {
    # Keep the same shape as earlier releases, including the empty BepInEx/patchers directory.
    [void]$Archive.CreateEntry("$StageName/")
    foreach ($item in Get-ChildItem $StageRoot -Recurse -Force) {
        $relative = $item.FullName.Substring($StageParent.Length + 1).Replace("\", "/")
        if ($item.PSIsContainer) {
            [void]$Archive.CreateEntry("$relative/")
        } else {
            [void][System.IO.Compression.ZipFileExtensions]::CreateEntryFromFile(
                $Archive, $item.FullName, $relative, [System.IO.Compression.CompressionLevel]::Optimal)
        }
    }
} finally {
    $Archive.Dispose()
}

$RequiredEntries = @(
    "$StageName/StageTourEnhancedLauncher.exe",
    "$StageName/README.txt",
    "$StageName/mod/winhttp.dll",
    "$StageName/mod/doorstop_config.ini",
    "$StageName/mod/dotnet/coreclr.dll",
    "$StageName/mod/BepInEx/core/BepInEx.Core.dll",
    "$StageName/mod/BepInEx/plugins/StageTourEnhanced/StageTourEnhanced.dll"
)
$Check = [System.IO.Compression.ZipFile]::OpenRead($ZipPath)
try {
    $EntryNames = @($Check.Entries | ForEach-Object { $_.FullName })
    foreach ($entry in $RequiredEntries) {
        if ($EntryNames -notcontains $entry) { throw "Release zip is missing $entry." }
    }
} finally {
    $Check.Dispose()
}

$ZipHash = Get-Sha256 $ZipPath
$ZipName = Split-Path $ZipPath -Leaf
[IO.File]::WriteAllText("$ZipPath.sha256", "$ZipHash  $ZipName`n", (New-Object System.Text.UTF8Encoding($false)))

Write-Host ""
Write-Host "Built:"
Get-ChildItem $DistDir -File | ForEach-Object { Write-Host ("  {0}  {1:N0} bytes" -f $_.Name, $_.Length) }
