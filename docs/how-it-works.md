# How it works

## Finding projects

UnrealTray looks for projects each time Settings opens, and when you click **Rescan**. It reads `EditorSettings.ini` for every engine version under `%LOCALAPPDATA%\UnrealEngine`:

- `RecentlyOpenedProjectFiles` lists recent projects and when each was last opened.
- `CreatedProjectPaths` lists folders you've created projects in. These are searched two levels deep, as is `Documents\Unreal Projects`.

## Finding the engine

The `EngineAssociation` value in the `.uproject` decides where to look:

| EngineAssociation | Looked up in |
|---|---|
| A version, such as `5.4` | The Epic Games Launcher's `LauncherInstalled.dat`, then `HKLM\SOFTWARE\EpicGames\Unreal Engine` |
| A GUID or custom name | `HKCU\Software\Epic Games\Unreal Engine\Builds` |
| Empty | The project's parent folders, for projects inside an engine source tree |

If no editor is found, the `.uproject` is opened through Windows instead, which hands it to UnrealVersionSelector. Extra launch arguments aren't passed in that case.

## Editor status

Every 3 seconds, or every second while an editor is loading or closing, UnrealTray reads the command lines of running editors to see which project each one has open. This works however the editor was started, including `DebugGame` editors started from an IDE. Standalone games, servers and commandlets run from the same exe, so they're recognized by `-game`, `-server` and `-run=` and ignored. When the editor restarts itself it passes a relative project path, which is resolved against the engine's `Binaries\Win64` folder.

- **Loading** means the process is running but there's no window titled `<Project> - Unreal Editor` yet, only the splash screen.
- **Closing** means that window has gone but the process hasn't exited.
- **Not responding** starts from Windows' own hung-window check. That check can wrongly flag an editor that's in the background, so UnrealTray also sends the window an empty message and waits up to half a second for a reply. It has to fail twice in a row before the dot turns red.

## Opening code

The menu opens the project's `.sln` or `.slnx` in the IDE chosen in Unreal under **Editor Preferences > Source Code**. That's `PreferredAccessor` in the engine version's `EditorSettings.ini`. Rider and specific versions of Visual Studio are looked up in Windows' list of installed programs. With Visual Studio Code, the menu opens the `.code-workspace` file Unreal generates.

If Rider is set to open the `.uproject` itself, the menu does the same.

If nothing is chosen there, or the IDE isn't installed, the solution opens in whatever Windows uses for that file type. The menu shows the icon of the program that will open.

## Pulling from git

A project counts as being in git if its folder, or any folder above it, contains `.git`. If the repository has a remote, the menu shows **Pull latest** with the current branch's name. It updates the whole repository, not just the project's folder:

1. It fetches the current branch's remote.
2. It stops if the branch has commits on both sides, because that needs a merge or rebase.
3. It downloads the update's LFS files, and stops if any are missing.
4. It stops if an editor has a project in the repository open, or if another program is using a file that would change. Git doesn't check this itself, and would update only some of the files.
5. It fast-forwards with `git merge --ff-only`. Git refuses if that would overwrite local changes, including untracked and ignored files.
6. If git still fails partway, for example because the disk is full, it puts back the files git had already changed. If it can't, it says so.

The pull can be cancelled until step 5. Submodules aren't updated, but the result says if any changed.

It uses your installed git with its own sign-in, hooks and LFS setup. Prompts that need a console fail instead of waiting forever, so an SSH key with a passphrase has to be in an agent.

## Project icons

**Project image** uses `<Project>.png` next to the `.uproject`, then `Saved\AutoScreenshot.png`. Solid-color screenshots are skipped, because Unreal often saves a black one. If neither can be used, the icon shows the project's initials.

## Tray icon IDs

Windows remembers whether to show or hide each tray icon by exe path and icon ID. Each project gets a permanent ID the first time it goes in the tray, so that choice survives restarts and reordering. If you move the exe, Windows treats every icon as new.

## Files and registry keys

| Location | Contents |
|---|---|
| `%APPDATA%\UnrealTray\config.json` | Settings and projects |
| `%APPDATA%\UnrealTray\UnrealTray.log` | Log |
| `%APPDATA%\UnrealTray\logs` | Output from generating project files and pulling from git |
| `%LOCALAPPDATA%\UnrealTray\notification-icon.png` | Icon shown in notifications |
| `HKCU\Software\Classes\AppUserModelId\UnrealTray` | Name and icon shown in notifications |
| `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` | The `UnrealTray` value, if **Start with Windows** is on |

To uninstall, turn off **Start with Windows** and exit the app. Then delete the exe, the two `UnrealTray` folders and the `AppUserModelId\UnrealTray` key.

## Publishing

The self-contained build leaves out runtime assemblies the app never uses, listed in `build/unused-assemblies.txt`. After changing the target framework, regenerate the list:

```
dotnet build -c Release -r win-x64 --self-contained
dotnet run --file tools/find-unused-assemblies.cs -- bin/Release/net10.0-windows/win-x64 build/unused-assemblies.txt
```

`tools/make-icon.ps1` draws the app icon, `Assets/app.ico`.
