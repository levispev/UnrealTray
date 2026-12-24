# UnrealTray

A Windows tray app that gives each of your Unreal Engine projects its own tray icon for quick access to various project-related actions.

<img src="docs/demo.gif" alt="Clicking a project's tray icon opens it in Unreal, with a yellow dot while it loads and a green one once it's open. Clicking again brings the editor to the front." width="800">

## Features

- Finds your projects from the editor's own recent-projects lists
- Picks the right engine for each project, including source builds
- Shows whether a project's editor is loading, open or not responding
- Brings an editor that's already open to the front instead of starting a second one
- Opens a project's code in the IDE you've chosen in Unreal
- Generates Visual Studio project files, opens project folders and ends stuck editors from the right-click menu
- Pulls the latest changes for projects in a git repository
- Uses the project's thumbnail, its initials or your own image as the icon
- Light and dark themes

<p>
  <img src="docs/menu-running.png" alt="The menu while the editor is open" height="346">
  <img src="docs/menu.png" alt="The menu while the editor is closed" height="346">
</p>

<img src="docs/settings.png" alt="The Settings window" width="468">

## Download

Get `UnrealTray.zip` from the [latest release](https://github.com/levispev/UnrealTray/releases/latest), unzip it somewhere permanent and run `UnrealTray.exe`. It needs 64-bit Windows 10 or 11, and there's nothing else to install.

The exe isn't code-signed, so SmartScreen may warn you the first time. Choose **More info**, then **Run anyway**.

From 1.1.0 on, releases are built from the tagged source by [GitHub Actions](.github/workflows/build.yml). To check that a download is one of them, use the [GitHub CLI](https://cli.github.com): `gh attestation verify UnrealTray.zip --repo levispev/UnrealTray`.

Windows 11 hides new tray icons by default. Turn yours on under **Settings > Personalization > Taskbar > Other system tray icons**.

## Usage

Click the UnrealTray icon to open Settings, then move projects from **Available** to **In tray**. If a project isn't listed, use **Add project file** or drop its `.uproject` onto the window. If you delete or move a project, it's marked as missing. To clear it, right-click it in Settings and choose **Remove from list**.

Left-click a project's icon to launch it, or right-click for more options. While its editor is running, the icon has a colored dot:

| Dot | Meaning |
|---|---|
| Yellow | Loading or closing |
| Green | Open |
| Red | Not responding |

**End editor process** asks first, then closes that project's editor and the Unreal helper processes it started. An IDE you opened from Unreal keeps running.

**Pull latest** appears for projects in a git repository with a remote, and needs [git](https://git-scm.com) installed. It updates the current branch, shown in parentheses. It never merges or overwrites your changes: if it can't update cleanly, it leaves your files alone and tells you why. It's unavailable while the editor is open, because the editor locks files. Submodules have to be updated separately.

`UnrealTray.exe --exit` closes the running copy, which is useful in scripts.

## Building

Requires the .NET 10 SDK.

```
dotnet publish -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish
```

This produces a single exe with the .NET runtime included. For a much smaller one that needs the [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) installed, use `--self-contained false`.

To run the tests, which need git and [Git LFS](https://git-lfs.com) installed:

```
dotnet run --project tests/UnrealTray.Tests
```

[How it works](docs/how-it-works.md) covers project discovery, engine lookup, editor detection and where files are stored.

## License

[MIT](LICENSE)

UnrealTray is an unofficial community tool and is not affiliated with or endorsed by Epic Games. Unreal and Unreal Engine are trademarks or registered trademarks of Epic Games, Inc. in the United States of America and elsewhere.
