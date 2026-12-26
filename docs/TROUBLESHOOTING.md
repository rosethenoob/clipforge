# Troubleshooting

Start with the **Diagnostics** page in ClipForge. It shows the capture engine's state, the encoder, dropped
frames, what's being captured, free space, and recent recoveries and cleanups. **Open log folder** opens the
engine and app logs, and **Copy report** copies a summary you can paste into a message or bug report.

| Problem | What to try |
|---|---|
| **"Windows protected your PC" when you run the installer** | The installer isn't signed. If you got it from someone you trust, click **More info**, then **Run anyway**. |
| **Setup says ClipForge is still running** | Right-click its icon in the notification area and choose **Quit ClipForge**, then click **OK** in Setup. |
| **"Instant replay keeps stopping"** | Check that the drive with `%LOCALAPPDATA%` has free space, then turn instant replay on again. If it goes on, look at the newest `engine-*.log`. |
| **"Your graphics driver reset"** | Windows restarted the graphics driver, often after a monitor was unplugged, a driver update, or a game crash. ClipForge restarts capture by itself within a few seconds. The footage from before the reset is gone. If it happens often, update your graphics driver. |
| **Home says "Capture stopped"** | Press **Restart capture**. If it keeps stopping, try another encoder or a lower resolution in **Settings > Quality**, then look at the newest `engine-*.log`. |
| **Clips are black** | In **Settings > What to capture > Advanced**, set **Capture method** to **Windows Graphics Capture**. With Game capture, the game may be blocking it; switch to **One window** or **Whole monitor**. |
| **Home says "Waiting for a game" or "Waiting for a picture"** | Game capture is waiting for a fullscreen game. Start the game, or switch to **Whole monitor**. |
| **A shortcut does nothing** | If a shortcut couldn't be registered because another app already uses it, Home shows a warning. Pick a different one in **Settings > Shortcuts**. A game that runs as administrator also keeps your keys from ClipForge. Choose **Run as administrator** in **Settings > General**, or start the game normally. |
| **"Clip not saved: the drive is full"** | Free up space, or choose another folder in **Settings > Storage**. Your earlier clips aren't affected. |
| **A clip won't play in the Library** | If a clip doesn't open, ClipForge tries Windows' own player and then a converted copy. Clips of 5 minutes or longer wait until you choose **Convert**. If it still doesn't play, check that the drive has free space, or use **Open with…**. The app log in Diagnostics says why. Your original file isn't changed. |
| **An AV1 clip has to convert again in the Editor** | The copy was removed. ClipForge keeps up to 3 GB of them and deletes the ones you haven't played for 3 days. A clip that changed on disk also gets a new copy. |
| **Dropped frames or the game stutters** | Use a hardware encoder, or lower the resolution, frame rate or bitrate. Diagnostics lists render lag and encoder skips separately, which tells you whether the GPU or the encoder is falling behind. |
| **No microphone in clips** | In **Settings > Audio**, check that **Record my microphone** is on, the right device is picked, and the mic isn't muted. In Windows, make sure **Privacy & security > Microphone** lets desktop apps use the mic. |
| **Discord isn't on its own track** | This needs Windows 10 version 2004 or newer. With Discord running, add it under **Settings > Audio > Advanced > Add an app track**. |
| **A clip shows "File missing"** | It was moved or deleted outside ClipForge. Move it back and press **Rescan folders**, or right-click it and choose **Remove from Library**. |
| **ClipForge crashed during a save** | On the next start, finished saves are kept (marked "Recovered") and half-written temporary files are removed. Check **Diagnostics > Activity** for details. |
| **The Library looks empty after a crash** | If the database was damaged, ClipForge goes back to its daily copy and looks through your clip folders for newer clips. You may have to redo favorites, tags and notes from the last day. Press **Rescan folders** to be sure. Your videos are never stored inside the database. |
| **My input overlay doesn't show up in clips** | Open **Preview** and select the overlay. The panel says why: no game is running, or you record your whole monitor and need **Always**. Also check that the box next to its name is ticked. |
| **The input overlay shows up, but nothing lights up** | If the game runs as administrator, Windows hides your keys from ClipForge. Choose **Run as administrator** in **Settings > General**, or start the game normally. For a controller, check that the right one is picked under **Controller**. |
| **A controller overlay doesn't react, or lights up the wrong buttons** | Select the overlay on **Preview** and try another **Input mode**. Use XInput for Xbox controllers and controllers in X mode, DirectInput for PlayStation and older ones and for D mode. |
| **ClipForge always runs as administrator, even with the setting off** | Windows does this when **Run this program as an administrator** is ticked in the Compatibility tab of `ClipForge.exe`'s properties. Programs set up that way may be blocked from starting when you sign in. Untick it and use the setting in ClipForge instead. |
| **ClipForge doesn't start as administrator anymore** | Set **Run as administrator** to Off, save, choose it again and save. That makes the copy in `Program Files` and its scheduled tasks again. |
| **An update didn't install** | Press **Try again** in **Settings > Updates**, or **Open download page** and run the new **ClipForge-Setup** yourself. Your clips and settings stay. The `app-` logs in the `logs` folder of ClipForge's data folder say what went wrong. A file that another program has open, such as a virus scanner, is the usual reason. |
| **ClipForge doesn't say there's a new version** | Press **Check now** in **Settings > Updates**. Check that **Don't check** isn't picked there, and that the box for the bar is ticked. |
| **An overlay says "Missing preset"** | Its files were removed from ClipForge's folder. Press **Change** to pick another one, or remove the overlay. |
| **Settings went back to the defaults** | The settings file and the copy ClipForge keeps of it couldn't be read. If the file was damaged, it's still in the data folder as `settings.corrupt-<date>.json`. |

## My mic is silent with "Default" selected

"Default" uses the device Windows lists as the default input under **Settings > System > Sound > Input**. It
doesn't use the "Default Communication Device", which some apps (Discord, Wave Link, VB-Cable, Voicemod) change
without asking. If your mic is still silent, pick it by name in **Settings > Audio > Microphone** and watch the
level meter while you talk. If you change the Windows input device while ClipForge is running, ClipForge follows
it within about a second.

## Where things are

| What | Location |
|---|---|
| Clips | `Videos\ClipForge\<Game>\<date>\` (or the folder you chose) |
| Screenshots | `…\ClipForge\Screenshots\<Game>\` |
| Sessions | `…\ClipForge\Sessions\<Game>\` |
| Exports | `…\ClipForge\Exports\` |
| Settings, library index, logs, thumbnails, replay cache | `%LOCALAPPDATA%\ClipForge\` (or `data\` next to the exe in portable mode) |

## Starting fresh

Quit ClipForge, then rename `%LOCALAPPDATA%\ClipForge\settings.json`. Your clips aren't affected. To rebuild the
library index as well, also rename `library.db`. ClipForge rebuilds it from your clip folders on the next start.
