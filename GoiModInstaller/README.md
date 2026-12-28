# GoI Mod Installer

Cross-platform desktop mod installer for **Guns of Icarus Online / Alliance** (Windows, Linux / Steam Deck, and macOS), built with C#, Avalonia UI, and .NET NativeAOT.

Successor to `BuffKitModInstaller` with multi-mod support, batch installs/updates, Steam library auto-detection, Linux/Proton guidance, and a remotely updatable mod catalog (`mods.json`).

## Included Mods
- **BuffKit** — Main GoI mod (QoL enhancements, loadout tools, gun/ship tooltips, referee tools)
- **CustomKit** — Custom player models (`.glb` / `.obj` / AssetBundle) with multiplayer sync
- **DataKit** — Background world map, territory, and battle data collector

> New mods can be added to [`mods.json`](mods.json) on `master` and will automatically appear for all users on next launch without requiring a new installer release.

## Download & Run

Download the archive for your OS from the [Releases page](https://github.com/DrPitLazarus/goi-mods/releases) (look for tags starting with `GoiModInstaller@`):

### Windows (`GoiModInstaller-win-x64.zip`)
1. Extract the `.zip` archive to any folder.
2. Run `GoiModInstaller.exe`.

### Linux & Steam Deck (`GoiModInstaller-linux-x64.tar.gz`)
1. Extract the `.tar.gz` archive to any folder.
2. Run `GoiModInstaller` (double-click in your file manager, or `./GoiModInstaller` in a terminal; if your extractor didn't preserve permissions, run `chmod +x GoiModInstaller` first).
3. **Required Steam Proton setup** *(can also be applied automatically via the installer's **Set in Steam** button with Steam closed)*:
   - In Steam, right-click **Guns of Icarus Online** -> **Properties** -> **General** -> **Launch Options** and add:
     ```
     WINEDLLOVERRIDES="version=n,b" %command%
     ```
   - Under **Compatibility**, select **Proton Stable**.
   - *(The installer automatically detects whether both the launch option in `localconfig.vdf` and Proton compatibility in `config.vdf` are configured, hides the banner once both are set, and includes a one-click **Set in Steam** button when Steam is closed.)*

### macOS (`GoiModInstaller-osx-arm64.zip` / `GoiModInstaller-osx-x64.zip`)
1. Extract the `.zip` archive to get `GoiModInstaller.app`.
2. Because release builds are unsigned, on first launch either right-click `GoiModInstaller.app` -> **Open**, or run:
   ```bash
   xattr -cr GoiModInstaller.app
   ```

## Features
- **One-Click & Batch Mod Management**: Install, update, reinstall, or batch-install multiple mods at once.
- **Version Picker**: Choose any supported GitHub release version and open its release notes directly.
- **Safe Uninstall Options**:
  - **Uninstall (Keep Settings)**: Removes only the mod `.dll`, preserving all settings, `CustomKit/Models/`, and `CustomKit.cfg`.
  - **Clean Uninstall...**: Deletes the mod's plugin folder after confirmation. For mods with external config files like `CustomKit.cfg` (which holds `ClientAuthToken`), deletion of the config file is opt-in and unchecked by default.
  - **Uninstall BepInEx...**: Completely removes the BepInEx mod loader (`BepInEx/`, `version.dll`, `doorstop_config.ini`, `changelog.txt`).
- **Steam Auto-Detection**: Automatically discovers `Guns of Icarus Online` across Windows, Linux/Steam Deck (including Flatpak & SD card libraries), and macOS via `libraryfolders.vdf`, and remembers your selected folder.
- **Running Game Guard**: Prevents modifying files while `GunsOfIcarusOnline.exe` is running (including under Proton on Linux).
- **Installer Self-Update Check**: Notifies you when a newer `GoiModInstaller@` release is available.

## Adding Mods Without a New Release
Edit [`GoiModInstaller/mods.json`](mods.json) on the `master` branch and push. Each entry supports:
- `id`, `displayName`, `description`
- `repoOwner`, `repoName`, `tagPrefix` (e.g. `SCS`, `CustomKit@`, `DataKit@`)
- `pluginRelativePath`, `pluginDirectoryRelativePath`
- `externalConfigRelativePaths` (optional list of config files outside the plugin folder)
- `configWarningNote` (optional extra warning shown on Clean Uninstall)
- `minMajorVersion` (optional minimum major version filter)
- `readmeUrl` (optional URL opened by the mod's GitHub link, e.g. a mod subfolder's `README.md`; falls back to repo root)

## Building from Source

Requires [.NET 10 SDK](https://dotnet.microsoft.com/download) (and C++ build tools / `clang` + `zlib1g-dev` on Linux / Xcode CLI tools on macOS for NativeAOT publishing).

```bash
# Run unit tests
dotnet test GoiModInstaller/GoiModInstaller.sln

# Run in development mode
dotnet run --project GoiModInstaller/src/GoiModInstaller/GoiModInstaller.csproj

# Publish NativeAOT build for your current OS
dotnet publish GoiModInstaller/src/GoiModInstaller/GoiModInstaller.csproj -c Release -r win-x64
# or -r linux-x64 / -r osx-arm64 / -r osx-x64
```

## Creating a Release
Tag and push a version matching `GoiModInstaller@<semver>` (for example `GoiModInstaller@1.0.0`):
```bash
git tag GoiModInstaller@1.0.0
git push origin GoiModInstaller@1.0.0
```
GitHub Actions (`.github/workflows/release-installer.yml`) will automatically run all tests, build NativeAOT packages for Windows, Linux, and macOS (arm64 + x64), and attach them to the GitHub Release.
