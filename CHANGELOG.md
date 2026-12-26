# Changelog

What changed in each version of ClipForge. The same text is on the **What's new** page in the app and on the
[Releases page](https://github.com/rosethenoob/clipforge/releases).

## 0.4.0 (2026-12-26)

AV1 clips play in ClipForge, and the Library and Sessions have a new video player.

### New

- The Library and Sessions play AV1 and HEVC clips as they are. You don't need anything from the Microsoft Store for it.
- Recordings with several sound tracks open right away there. ClipForge no longer has to make a copy first.
- The Editor makes a copy of AV1 clips that it can play, and your file stays as it is. Clips under 5 minutes convert by
  themselves. For longer ones, ClipForge asks first. You can stop it at any time.

### Changed

- The code that draws input overlays is new. Your layouts look the same as before.
- The ClipForge you download is now under version 3 of the GNU GPL. ClipForge's own source code stays under version 2 or later.

### Fixed

- AV1 clips didn't play in the Library, Sessions or the Editor.
- The player could show an old copy of a clip that had changed since.

## 0.3.1 (2026-12-18)

Fixes for the overlay settings, and color wheels.

### New

- Type a hex code for the overlay's background and text, or pick one from a color wheel. The wheel is also next to the
  custom theme colors and the Editor's text and blur colors.
- **Position** says **Custom** once you drag the overlay. Game profiles can set the overlay's position (with a Custom
  spot), size, background and colors, and the overlay shows the changes while you make them.
- **Test** next to the sound volume in **Settings > General** plays the save sound at that volume.
- The Library's trim button is now called **Quick Trim**.

### Fixed

- The sound meters in Settings now follow the volume sliders before you save.
- The real overlay now moves and changes while you edit it in Settings. **Undo changes** puts it back.
- **Theme** colors on the overlay now match your theme instead of staying black.
- The overlay preview now matches where the overlay really appears, close to the screen edge.
- The overlay color lists were cut off.

## 0.3.0 (2026-12-18)

Quick Trim, highlight reels, a look you can change for the overlay, and saving clips from a controller.

### New

- **Save clip with a controller**: one button or up to three together, under **Settings > Shortcuts**. Xbox,
  PlayStation and most other controllers work without Steam Input.
- **Trim** in the Library keeps part of a clip without opening the Editor. The copy goes next to the original, at the
  same quality.
- **Make a highlight reel** on the Sessions page puts every bookmark of a session into one video.
- Each session shows a line with the clips you saved while it recorded, its bookmarks, screenshots and loud moments.
  Click a mark to watch it.
- Drag the overlay anywhere on the screen, and change its size, colors and how see-through it is.
- Cleanup can move old clips to another folder, like a second drive, instead of deleting them.
- **Make a GIF** from any clip in the Library.
- A shortcut to copy your last clip, ready to paste into a chat.
- **Other size** for smaller copies: type the size in MB that you need.
- Separate name patterns for clips, screenshots and clips made from bookmarks, each with a preview of the name.
- Noise suppression and a noise gate for your mic, under **Settings > Audio**.
- App tracks find an app by its .exe, even when it has no window, and record every copy of it.
- ClipForge warns you when a game's picture can't be captured, and checks a new game's first seconds for a black or
  frozen picture. One click switches to recording the whole monitor.
- **Remove from Library** takes an entry out without touching the file, and **Delete permanently** (Shift+Delete) skips
  the Recycle Bin.
- Sound meters that go from green through yellow to red.
- Testers in the Credits.

### Fixed

- When the graphics driver reset, or a monitor was unplugged, replay stopped for good. ClipForge now starts its capture
  again by itself and tells you.
- "Default" sound devices now follow Windows when you change the default device.
- Controller overlays in Automatic mode didn't react to some controllers.

## 0.2.0 (2026-12-14)

ClipForge can update itself now.

### New

- A bar at the top of the window tells you when there's a newer version. Close it until the next start, or turn it off for
  good.
- **Update now** gets the new version. It installs the next time ClipForge starts, or right away if you press
  **Restart and update**. Only the files that changed are downloaded, usually a few MB.
- Updates can also download and install by themselves. Choose that in **Settings > Updates**, or turn the check off there.
- A **What's new** page in the menu, with the changes in every version. You can also read there what a newer version brings
  before you get it.
- The version you have, at the bottom of the menu.

### Good to know

- ClipForge looks on GitHub for a new version once a day. It sends nothing about you or your clips.
- Version 0.1.0 can't update itself, so install this version by hand once. Your clips and settings stay.

## 0.1.0 (2026-12-13)

The first version of ClipForge.

### New

- Instant replay: press **Alt+F10** to save the last 30 seconds of your game. You can set another length, and extend a clip
  further back right after you save it.
- Separate sound tracks for the game, your mic and other apps.
- Session recordings with bookmarks for the good parts.
- A Library you can search, with your clips as ordinary MP4 files in your Videos folder.
- An editor for trimming, montages, vertical video, text, captions, blurs and transitions.
- Screenshots you can mark up, game profiles, and an overlay for your keys or controller.
- Speech turned into searchable text on your PC, if you download a model for it.
