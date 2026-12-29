# DataKit

My mod for Guns of Icarus Online. Gets and uploads game data.

## Download
Visit the [release page](https://github.com/DrPitLazarus/goi-mods/releases/tag/DataKit@0.4.0). Current version is 0.4.0.

## Features
This mod currently does not have any UI. It runs in the background and uploads when data is changed and with backup timers.

- **TerritoryStatesTask**: Uploads faction/alliance ownership of territories (backup every 2 minutes).
- **TerritoryConflictsTask**: Uploads battle progress on territories (backup every 2 minutes).
- **WorldMapDataTask**: Uploads 5 recent battle logs for each faction, mission data, and war goals (backup every 5 minutes).
- **FactionLeadersTask**: Uploads faction leader data (backup every 30 minutes).
- **CachedRepositoryTask**: Uploads server configuration data.

Pages that display collected data:
- https://goi-world-map.drpitlazar.us/
- https://goi-library.drpitlazar.us/world-map-battles
- https://goi-library.drpitlazar.us/world-map-missions
- https://goi-library.drpitlazar.us/faction-leaders
- https://goi-library.drpitlazar.us/server-config

Commands:
- `/datakit github` - Opens the GitHub page for this mod in your web browser.
- `/datakit update` - Opens the latest release page for this mod in your web browser.

Logs mod version and update available messages to the chat on startup.

## Install Instructions
Try the cross-platform [GoiModInstaller](/GoiModInstaller/README.md)! Or follow the manual steps below:
1. Open downloaded .zip file.
2. Open your `Guns of Icarus Online` folder.
3. Drag and drop .zip contents to your game folder, overwrite if prompted.
4. **Additional steps for Linux**:
    1. In Steam, right-click the game and go to Properties.
    2. Under General, add the following to your launch options:  
    ```
    WINEDLLOVERRIDES="version=n,b" %command%
    ```
    3. Under Compatibility, make sure "Proton Stable" is selected. If you have issues, try other Proton options.

## Uninstall Instructions
Try the cross-platform [GoiModInstaller](/GoiModInstaller/README.md)! Or follow the manual steps below:
1. Delete file: `Guns of Icarus Online\BepInEx\plugins\DataKit\DataKit.dll`
