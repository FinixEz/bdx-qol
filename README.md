# BDX QoL

A companion BepInEx 5 / Harmony plugin for BrownDustX (BDX) 2.40.16.4.
BDX already reloads mods live (new, renamed and deleted folders) behind its "Reloading mods" popup; a character
that is already on screen keeps its old mod until the game unloads it (browse a few other characters, or switch
cassette). This plugin does one thing on top: **characters already on screen switch to the new mod, or back to
the original, as soon as BDX's reload finishes.** No BDX file is modified.

## What it does

| Feature | Setting (on by default) |
|---|---|
| Characters and scenes already on screen switch to the new mod (or back to the original), keeping the current animation; inactive cutscene parts included | `Live Reload / Refresh on-screen characters` |
| Cutscene `AnimationReferenceAsset`s are cleared after a swap, so a live swap can't hide parts or close the game | part of the refresh |
| Debug: F9 dumps spine objects to the log, F11 dumps loaded UI fonts and sprites | `Debug / *` |

BDX's own "Reloading mods" popup stays: it is there on purpose so nothing is clicked mid-reload.

### Changes in 0.6.0

Slimmed down after feedback from the BDX author: the popup hiding, the folder-rename fix (BDX already handles
it) and the status card are removed. Fixed: removing a mod could make the on-screen character invisible (its
cutscene played with no character), because the original data being restored had already been unloaded by the
game. Originals are now kept while a mod is applied and checked before use; if they are gone, the character is
left to update the normal way.

 s wait (errors still show) | `Live Reload / Silent reload` |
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

- `plugin/LiveReload.cs`: on-screen refresh, animation-reference reset
- `plugin/Diag.cs`, `plugin/AssetDump.cs`: F9 / F11 debug dumps

## License

MIT, see [LICENSE](LICENSE). This covers the plugin's own code only. BrownDustX, BepInEx and the game are not part
of this repository and keep their own terms; the plugin needs a BDX install to run.
