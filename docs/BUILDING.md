# Building and releasing

The project has two build outputs:

| Path | Output | Target |
|---|---|---|
| `src/Plugin` | `StageTourEnhanced.dll` (BepInEx plugin) | `net6.0`, compiled against the game's generated BepInEx interop assemblies |
| `src/Launcher` | `StageTourEnhancedLauncher.exe` (WinForms launcher) | `net48` |

## Prerequisites

- Windows x64 with **Stage Tour** installed (Steam app `4452700`).
- **.NET SDK 8 or newer** (`dotnet --version`).
- **PowerShell 7** (`pwsh`) for the scripts and workflows
  (`winget install Microsoft.PowerShell`).
- Git.
- For publishing: a self-hosted GitHub Actions runner on that Windows machine, labelled `stage-tour` (see below).

## One-time: generate the plugin reference assemblies

The plugin compiles against `BepInEx/interop/*.dll`, which BepInEx generates from the game on
first launch. Those files come from the game and cannot be redistributed, which is why the
builds run on a machine that has the game rather than on a GitHub-hosted runner.

1. Install BepInEx 6.0.0-be.793 (IL2CPP, win-x64) into the game. The easiest route is to run
   the current release's launcher and choose **Install / Repair**; its `mod/` payload is the
   same BepInEx build. To do it by hand, extract
   `BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.793+dbc82f0.zip` into the game folder next to
   `StageTour.exe`.
2. Launch Stage Tour once and let the first launch finish (a minute or two). BepInEx creates
   `BepInEx/interop`.
3. Keep `dotnet/`, `BepInEx/core/` and `BepInEx/interop/`. The launcher's **Uninstall** removes
   them; back up `BepInEx/interop` first if you plan to uninstall and keep building.

The build script checks all three folders and explains this if they are missing.

## Build

Build and package everything:

```powershell
pwsh scripts/build-release.ps1
```

Output goes to `dist/`:

```
dist/StageTourEnhanced-v<version>/
dist/StageTourEnhanced-v<version>.zip
dist/StageTourEnhanced-v<version>.zip.sha256
```

Useful switches:

```powershell
pwsh scripts/build-release.ps1 -GameDir "D:\Games\Steam\steamapps\common\STAGE TOUR"
pwsh scripts/build-release.ps1 -Version 0.7.3 -OutputDir dist
```

Without `-GameDir`, the script checks `STAGE_TOUR_DIR`, the Steam registry entries and every
Steam library in `libraryfolders.vdf`.

Individual builds:

```powershell
dotnet build src/Plugin -c Release -p:DeployToGame=false
dotnet build src/Launcher -c Release
```

The plugin project deploys into the game after a local build by default; pass
`-p:DeployToGame=false` to skip that (CI always does).

## Versioning

The version lives in **two** places and they must match:

- `Directory.Build.props`: `<Version>`, used by both projects
- `src/Plugin/Plugin.cs`: the `VERSION` constant passed to `[BepInPlugin]`

Bump both with:

```powershell
pwsh scripts/set-version.ps1 0.7.3
```

Then commit. The release workflow refuses to publish if the tag and those values disagree.

## Releases

Push a tag:

```powershell
git tag v0.7.3
git push origin main v0.7.3
```

`.github/workflows/release.yml` then:

1. checks out the tag on the `stage-tour` runner;
2. validates `v<version>` against `Directory.Build.props` and `Plugin.cs`;
3. builds the plugin and launcher and assembles the release zip;
4. creates the GitHub release for the tag with generated notes and uploads the `.zip` and
   `.sha256`.

Or run **Actions → release → Run workflow** with an existing tag.

`.github/workflows/build.yml` runs on every push to `main` and uploads the same package as a
workflow artifact without creating a release.

## CI runner

Register the runner from **Settings → Actions → Runners → New self-hosted runner** (Windows
x64) and give it the `stage-tour` label:

```powershell
.\config.cmd --url https://github.com/jacket430/stage-tour-enhanced-430 --token <TOKEN> --labels stage-tour --runasservice
```

`self-hosted`, `Windows` and `X64` are added automatically.

- Run the service as a user that can read the game folder and has the .NET SDK and `pwsh`
  on `PATH`. Services do not inherit a user's PATH; if `dotnet` or `pwsh` is not found,
  add `C:\Program Files\dotnet` and `C:\Program Files\PowerShell\7` to the machine PATH
  and restart the runner.
- If the game is not in a standard Steam library, set the repository variable
  `STAGE_TOUR_DIR` (Settings → Variables → Actions).
- The BepInEx payload is pinned to `6.0.0-be.793` and checked against its SHA256 in
  `scripts/build-release.ps1`. The download is cached outside the checkout at
  `%LOCALAPPDATA%\StageTourEnhancedBuildCache\bepinex`, so it survives between runs.

### Security

This repository is public. The workflows intentionally do **not** trigger on `pull_request`:
a self-hosted runner executing fork code would expose the machine that runs it. Keep PR
triggers off unless the runner is isolated.

## Release layout

`scripts/build-release.ps1` produces the same layout as earlier releases:

```
StageTourEnhanced-v<version>/
  StageTourEnhancedLauncher.exe
  README.txt
  licenses/
    LICENSE
    OFL-BebasNeue.txt
    OFL-Saira.txt
  mod/
    winhttp.dll
    doorstop_config.ini
    .doorstop_version
    changelog.txt
    dotnet/                                  (from BepInEx 6.0.0-be.793)
    BepInEx/
      core/                                  (from BepInEx 6.0.0-be.793)
      patchers/
      plugins/
        StageTourEnhanced/
          StageTourEnhanced.dll
```
