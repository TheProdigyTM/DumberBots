# Dumber Bots

**Makes the bots dumber.**

A BepInEx plugin for SPT (Single Player Tarkov) 4.1.x. Bots remember who killed their friends, hold a grudge, and sometimes sneak back to a door and booby-trap it. Some bots are just dickheads and do it unprovoked.

> **Design document, in full:** If Prod doesn't say "Jesus Christ, what an asshole," it's not done.

## Status

Work in progress, not released. Built and tested on SPT 4.1.6 with Fika. The full (unedited, comedic) dev diary is in [CHANGELOG.md](CHANGELOG.md). All entries are true. Unfortunately.

## What you need

- SPT 4.1.x
- [BigBrain](https://github.com/DrakiaXYZ/SPT-BigBrain) (required, the mod adds a BigBrain layer)
- SAIN (optional; the mod talks to it if it's there)

## Building

`BUILD.bat` builds the plugin and installs it into `D:\SPT\BepInEx\plugins\DumberBots`. The paths are hard-coded to the author's setup, so edit the two `D:\SPT` lines if yours is elsewhere. Close Tarkov before running it.

## Credits

Made by TheProdigalGoob with Claude (an AI). Prod has the ideas, the game sense, runs every build and gets shot. Claude writes most of the code, reads the logs, and is wrong in writing.
