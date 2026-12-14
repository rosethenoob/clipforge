# ClipForge

ClipForge is an instant replay app for Windows. It keeps the last stretch of your gameplay in memory, and when something
good happens, you press **Alt+F10** and it's saved as a clip. You don't have to start or stop a recording.

![ClipForge's Home page with instant replay on. The recent clips are test patterns.](docs/images/home.png)

It records with OBS Studio's capture engine, but you don't need OBS. Everything stays on your PC: there's no account, no
telemetry and no uploading.

## Download

Get the latest version from the [Releases page](https://github.com/rosethenoob/clipforge/releases/latest).

| File | For |
|---|---|
| `ClipForge-Setup-<version>.exe` | Most people. Installs for your Windows account, without administrator rights. |
| `ClipForge-<version>-portable.zip` | Using it without installing. Unzip it anywhere and run `ClipForge.exe`. |
| `ClipForge-<version>-source.zip` | The source code, including the exact OBS source it was built from. |

You need 64-bit Windows 11, or Windows 10 version 2004 or newer.

Windows may say **Windows protected your PC**, because the installer isn't signed. If you trust it, click **More info**,
then **Run anyway**.

## What it does

- Saves the last 15 seconds to 3 minutes, or your own length. Right after a save you can extend the clip further back.
- Records with your graphics card's encoder if it can, and with the processor if not.
- Puts the game, your mic and other apps on separate sound tracks.
- Records whole sessions, with bookmarks for the good parts.
- Keeps clips in a library you can search, as ordinary MP4 files in your Videos folder.
- Has an editor for trimming, montages, vertical video, text, captions, blurs and transitions.
- Takes screenshots and lets you mark them up.
- Switches settings by game, and can show your keys or controller in your clips.
- Turns speech into searchable text, if you download a model for it. That's the only time ClipForge goes online.

## Main shortcuts

| Shortcut | What it does |
|---|---|
| **Alt+F10** | Save a clip |
| **Alt+F11** | Extend your last clip |
| **Alt+F12** | Take a screenshot |
| **Ctrl+Alt+F9** | Start or stop a session recording |
| **Alt+F9** | Bookmark the moment while a session records |
| **Ctrl+Alt+M** | Mute or unmute your mic |

You can change them in **Settings > Shortcuts**. The [user guide](docs/USER_GUIDE.md) covers the rest, and it's also in
the app under **Help**.

## What hasn't been tested yet

This is an early version, tested on one PC with an AMD graphics card. These haven't been tested:

- Game capture with real games, including ones with anti-cheat. If a game blocks it, record **One window** or **Whole
  monitor** instead.
- Recording with NVIDIA cards. Intel's encoder isn't included for recording.
- Windows 10.
- 4K or 120 FPS while a demanding game runs.

If something goes wrong, start with [Troubleshooting](docs/TROUBLESHOOTING.md).

## Building it yourself

Clone this repository and OBS Studio so they sit like this:

```
C:\ClipForge\ClippingApp          this repository
C:\ClipForge\OBS Studio\obs-studio
```

```powershell
git clone https://github.com/rosethenoob/clipforge "C:\ClipForge\ClippingApp"
git clone https://github.com/obsproject/obs-studio "C:\ClipForge\OBS Studio\obs-studio"
git -C "C:\ClipForge\OBS Studio\obs-studio" checkout d6101e1a8a38447f10eddc434c30f347ea827452
```

Then follow [docs/BUILD.md](docs/BUILD.md). Skip `sync-input-overlay.ps1`, because its files are already here.

## License

ClipForge is licensed under the [GNU GPL](LICENSE), version 2 or later. The capture engine contains code from Input Overlay,
which is GPL version 2 only, so `clipforge-engine.exe` is too. [docs/LICENSES.md](docs/LICENSES.md) lists every component
and its license.

ClipForge isn't made by or connected to the OBS Project.

App icon: [Stop button icons created by sonnycandra - Flaticon](https://www.flaticon.com/free-icons/stop-button)
