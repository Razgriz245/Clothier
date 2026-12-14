# Clothier

A Dalamud plugin for FINAL FANTASY XIV that turns your [Glamourer](https://github.com/Ottermandias/Glamourer)
designs into a picture browser.

- **Folders:** sort your designs into your own folders, Windows Explorer style. Glamourer's own folders are never
  changed, and **Import Folders** can copy them.
- **Thumbnails:** take one-click pictures of your character wearing a design, either regular or without
  equipment. You can also make them for a whole folder at once. Clothier sets the camera, time of day, weather and
  lighting for the shot, then puts everything back.
- **Designs:** apply a design to yourself, open it in Glamourer to edit it, or cut, copy, paste and delete
  designs.
- **Automation:** Clothier's own automation sets apply designs on login, job change and zone change. One button
  reverts you to your automation state.

A short guide opens the first time you use Clothier. Open it again any time with **Help** or `/clothier help`.

## Requirements

- XIVLauncher with Dalamud
- **Glamourer**, installed and enabled. Clothier works with your Glamourer designs and does nothing without it.

## Installing

Clothier isn't in the official Dalamud plugin list, so you add its repository to Dalamud once:

1. In game, type `/xlsettings` to open the Dalamud Settings.
2. Open the **Experimental** tab.
3. Under **Custom Plugin Repositories**, paste this link into the empty box:

   ```
   https://raw.githubusercontent.com/Razgriz245/Clothier/master/repo.json
   ```

4. Click the **+** button next to it. Make sure the **Enabled** checkbox for the new line is ticked.
5. Click **Save and Close** (the floppy-disk icon at the bottom right).
6. Type `/xlplugins` to open the Plugin Installer, go to **All Plugins**, search for **Clothier** and click
   **Install**.
7. Type `/clothier` to open it.

Updates arrive through the Plugin Installer like any other plugin.

> Plugins from custom repositories aren't reviewed by the Dalamud team. Only add repositories you trust.

## Commands

| Command | What it does |
|---|---|
| `/clothier` | Open or close the design browser |
| `/clothier automation` | Open or close the automation sets |
| `/clothier help` | Open the guide |

## Building from source

1. Clone with submodules: `git clone --recursive https://github.com/Razgriz245/Clothier.git`
   - Luna's nested submodules use SSH URLs. Without an SSH key for GitHub, run
     `git config --global url."https://github.com/".insteadOf "git@github.com:"` first.
2. You need the .NET 10 SDK, and the game run with Dalamud at least once (the build uses Dalamud from
   `%AppData%\XIVLauncher\addon\Hooks\dev`).
3. Run `dotnet build Clothier.slnx` from the repository root. The plugin is
   `Clothier\bin\x64\Debug\Clothier.dll`.
4. To try a local build, add that DLL under **Dev Plugin Locations** in `/xlsettings` → **Experimental**.

## Releasing a new version

1. Push a tag with the version, for example:

   ```
   git tag v1.0.1
   git push origin v1.0.1
   ```

2. The **Release Clothier** GitHub Action builds the plugin, publishes `latest.zip` as a GitHub release, and updates
   `repo.json` on `master`. Players then get the update in the Plugin Installer.

## License

[AGPL-3.0](LICENSE.md). Made by Razgriz.
