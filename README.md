# BDX QoL

A companion BepInEx 5 / Harmony plugin for BrownDustX (BDX) 2.40.16.4.
It makes live mod reloads apply fully while Brown Dust 2 runs, without modifying any BDX file.

## What it does

| Feature | Setting (on by default) |
|---|---|
| Mod folders that appear by rename or copy (how mod managers sync) are picked up on the next reload | `Live Reload / Detect renamed/new mod folders` |
| Characters and scenes already on screen switch to the new mod (or back to the original), keeping the current animation; inactive cutscene parts included | `Live Reload / Refresh on-screen characters` |
| Cutscene `AnimationReferenceAsset`s are cleared after a swap, so a live swap can't hide parts or close the game | part of the refresh |
| Watcher reloads no longer show the blocking "Reloading mods. Please wait…" modal or its 1 s wait (errors still show) | `Live Reload / Silent reload` |
| A frosted-glass status card in a corner shows detected → reloading → applying → done, scaled to the window | `Live Reload HUD / *` (F10 plays a demo) |
| Debug: F9 dumps spine objects to the log, F11 dumps loaded UI fonts and sprites | `Debug / *` |

## Install

Copy `finix.bd2.bdxqol.dll` to `BepInEx\plugins\FinixBdxQol\` in the game folder and start the game.
`BepInEx\LogOutput.log` shows `BDX QoL <version> loaded`. Settings: `BepInEx\config\finix.bd2.bdxqol.cfg`.

## Build

References come from a game install with BepInEx and BDX (nothing game-related is in this repo):

    dotnet build plugin -c Release                     # build only
    dotnet build plugin -c Release -p:Deploy=true      # build + copy into BepInEx\plugins
    dotnet build plugin -c Release -p:GameDir=...      # other install location

Default `GameDir` = `D:\Neowiz\Browndust2\BrownDust2_10000002`. Close the game before deploying.
`-p:BdxDll=<path>` compiles against a BDX build that isn't installed yet.

## Layout

- `plugin/LiveReload.cs`: folder-event fix, silent reload, on-screen refresh, animation-reference reset
- `plugin/ReloadHud.cs`: the status card (shapes drawn at runtime; blur through the game's LeTai TranslucentImage)
- `plugin/Diag.cs`, `plugin/AssetDump.cs`: F9 / F11 debug dumps

## License

MIT, see [LICENSE](LICENSE). This covers the plugin's own code only. BrownDustX, BepInEx and the game are not part
of this repository and keep their own terms; the plugin needs a BDX install to run.
