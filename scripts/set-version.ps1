# Sets the release version in the two places the build and plugin read it from.
#   pwsh scripts/set-version.ps1 0.7.3
param(
    [Parameter(Mandatory = $true)]
    [string]$Version
)

$ErrorActionPreference = "Stop"
$Version = $Version.TrimStart("v")
if ($Version -notmatch '^\d+\.\d+\.\d+(-[0-9A-Za-z.-]+)?$') {
    throw "Version '$Version' is not X.Y.Z or X.Y.Z-suffix."
}

$RepoRoot = Split-Path -Parent $PSScriptRoot
$Utf8NoBom = New-Object System.Text.UTF8Encoding($false)

$PropsPath = Join-Path $RepoRoot "Directory.Build.props"
$Props = Get-Content $PropsPath -Raw
if ($Props -notmatch "<Version>[^<]*</Version>") { throw "No <Version> in Directory.Build.props." }
$Props = [regex]::Replace($Props, "<Version>[^<]*</Version>", "<Version>$Version</Version>")
[IO.File]::WriteAllText($PropsPath, $Props, $Utf8NoBom)

$PluginPath = Join-Path $RepoRoot "src\Plugin\Plugin.cs"
$Plugin = Get-Content $PluginPath -Raw
if ($Plugin -notmatch 'VERSION\s*=\s*"([^"]+)"') { throw "No VERSION constant in src/Plugin/Plugin.cs." }
$Plugin = [regex]::Replace($Plugin, '(VERSION\s*=\s*")[^"]+(")', "`${1}$Version`${2}")
[IO.File]::WriteAllText($PluginPath, $Plugin, $Utf8NoBom)

Write-Host "Set version to $Version in Directory.Build.props and src/Plugin/Plugin.cs."
Write-Host "Next: commit, then push a v$Version tag."
