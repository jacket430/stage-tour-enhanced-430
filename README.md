# Stage Tour Enhanced

Play Clone Hero and Rock Band custom songs in **Stage Tour**, play Tour as a band, or battle your friends.

## Custom songs
- Loads `.sng` files, Clone Hero song folders (`notes.mid` / `notes.chart`) and Rock Band CON packages (unencrypted customs) into Quickplay and Tour, with album art
- Guitar, groove (rhythm/bass), drums and lead vocals with lyrics
- Arcade mode (4-lane and 5-lane track) on every custom song, made from its guitar chart
- Only the instruments a song has a chart for can be picked
- Full stage show for every song: camera cuts, lighting, band moods, crowd sing-alongs
- The drummer plays the actual drum chart and the singer lip-syncs to the lyrics

## Local co-op Tour (2–4 players)
- Before the Tour starts, each player picks their instrument and difficulty with their own controller
- Every player gets their own crowd goals that suit their instrument; goals anyone completes count toward rewards
- The band plays on if one player fails out
- Tour won't offer a custom song that's missing a part someone in the band plays

## Battle mode (local co-op)
Pick **BATTLE** on the Play menu. Star Power phrases give you attacks (Lefty Flip, Amp Overload, Broken String, Whammy, Steal, Death Drain) and Star Power fires them at your opponent. Last one standing wins.

## Mod settings tab
A **Mod** tab in the game's Settings menu:
- Rebind guitar, drum, arcade and menu controls (keyboard, mouse buttons, controllers and MIDI kits)
- Audio mix sliders, plus toggles for muting the track on a miss and whammy pitch bend
- Window mode and size, frame rate limit, pause when the game loses focus
- Per-controller calibration, Tour HUD icon size and opacity, pause if a controller disconnects

## Launcher
- One-click install, a mod on/off switch and an update check
- The game stays online; custom songs never post to the official leaderboards

## Install

1. Download the [latest release](https://github.com/tonka4rly/stage-tour-enhanced/releases/latest) and unzip it anywhere.
2. Run `StageTourEnhancedLauncher.exe` and choose **Install / Repair** (also how you update).
3. Add songs under **Songs**, then **Play**.

Requires a copy of Stage Tour owned on Steam. The first modded launch takes a minute or two.

**Linux / Steam Deck:** run the launcher with Wine, and in Steam set Stage Tour's Launch Options to `WINEDLLOVERRIDES="winhttp=n,b" %command%` so Proton loads the mod.

Not yet supported: harmonies on custom songs, encrypted (official) Rock Band DLC. Online co-op Tour (with modded party members) is experimental.

## Building

- Everything, packaged as a release: `pwsh scripts/build-release.ps1` (needs the .NET SDK 8+, Stage Tour installed, and BepInEx interop generated once).
- Mod only: `dotnet build src/Plugin -c Release`
- Launcher only: `dotnet build src/Launcher -c Release`
- Releases: push a `vX.Y.Z` tag; GitHub Actions builds and publishes it from a self-hosted runner.

See [docs/BUILDING.md](docs/BUILDING.md) for the reference setup, versioning and runner registration.

## Notes

Fan-made, not affiliated with RedOctane Games. Only use songs you have the right to use.
Thanks to [sezimarjr](https://github.com/sezimarjr) for fixes and pull requests.
Built on [BepInEx](https://github.com/BepInEx/BepInEx). The launcher uses the Bebas Neue and Saira fonts (SIL OFL 1.1).
