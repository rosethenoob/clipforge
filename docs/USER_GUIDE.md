# ClipForge user guide

ClipForge keeps the last stretch of your gameplay in memory. When something good happens, press a key and it's
saved as a clip. You never have to start or stop a recording.

<!-- group: Get started -->

## Getting started

<!-- topic: E768 | Home | Save your first clip -->

1. Open **ClipForge** from the Start menu, or run **ClipForge.exe** if you have the folder version. Instant replay turns on by itself after a few seconds, and Home says **Instant replay is on**.
2. Play your game.
3. When something good happens, press **Alt+F10**. A small "Clip saved" message appears in the corner of the screen,
   and the clip shows up in the **Library**.

Clips are saved to `Videos\ClipForge\<Game>\<date>\` as ordinary MP4 files, so you can open, copy or share them
like any other video.

### First-time setup

The first time ClipForge starts, a short setup asks:

- what to record: just the game, or your whole monitor;
- how sharp clips should be: Lighter, Recommended or Sharper, with a suggestion based on your PC;
- whether to record your output device and your mic (live meters show what it hears);
- which key saves a clip.

It then records a 5-second test clip and tells you what it heard and whether any frames were dropped. The test clip
goes to your Library as "ClipForge test", where you can keep it or delete it. **Skip** keeps the defaults. To run
the setup again, go to **Settings > General > Run setup again**.

## Shortcuts

<!-- topic: E765 | Settings/Shortcuts | Every shortcut, and how to change them -->

| Shortcut | What it does |
|---|---|
| **Alt+F10** | Save a clip of the last few seconds |
| **Alt+F11** | Extend your last clip further back (this makes a longer copy and keeps the original) |
| **Alt+F12** | Take a screenshot (saved under `Screenshots` and copied to the clipboard) |
| **Ctrl+Alt+M** | Mute or unmute your mic |
| **Ctrl+Alt+F10** | Turn instant replay on or off |
| **Ctrl+Alt+F9** | Start or stop a session recording |
| **Alt+F9** | Bookmark the current moment while recording a session |
| **Ctrl+Alt+O** | Show or hide the status overlay |
| *(pick one)* | Copy your newest clip, ready to paste into a chat |

To change a shortcut, open **Settings > Shortcuts**, click its box and press the keys you want. If another app
already uses that combination, ClipForge tells you so you can pick a different one. Pressing save twice in quick
succession gives you one clip.

> **Careful:** You can use a key on its own, like **End**. While ClipForge is running, that key then only does its
> ClipForge job: games and other apps won't get it.

ClipForge's shortcuts are off while you're clicked into a shortcut box, so you can press one that's already in use.

To save clips from a controller, click the box next to **Save clip with a controller**, hold one button or up to
three together, then let go. It works while you hold other buttons, so you can save mid-fight. Xbox, PlayStation,
Switch and most other controllers work without Steam Input, and PlayStation buttons get their own names, like
**Share+R1**. **Clear** turns it off.

### A second save shortcut

You can have another key that saves a different length, for example 15 seconds on one key and 2 minutes on the other.

1. Under **Settings > Shortcuts > Advanced**, click the box next to **Save clip, second length** and press the keys.
2. Under **Settings > Instant replay > Advanced**, set the **Second clip length**.
3. Press **Save settings**.

If the second length is longer than what ClipForge already keeps in memory, it keeps more. The line under **Memory
limit** shows how much that takes.

## Something isn't working

<!-- topic: E90F | Diagnostics | Black clips, silent mics and other problems -->

**Diagnostics** shows what ClipForge is recording, dropped frames, free space and recent problems. **Copy report** there
copies a summary you can paste into a message.

### Clips are black

The game may be blocking Game capture. Under **Settings > What to capture**, open **Advanced** and set **Capture method**
to **Windows Graphics Capture**, or record **One window** or **Whole monitor** instead.

### Home says "Capture stopped"

Press **Restart capture**. If it keeps stopping, try another encoder or a lower resolution under **Settings > Quality**.

### Home says "Waiting for a game"

Game capture is waiting for a fullscreen game. Start the game, or record your whole monitor under **Settings > What to
capture**.

### A shortcut does nothing

Another app may be using it. Home then shows a warning, and you can pick another one under **Settings > Shortcuts**. A
game that runs as administrator also keeps shortcuts away from ClipForge. Start the game normally, or
[run ClipForge as administrator](#running-as-administrator) too.

### My mic isn't in the clips

Check under **Settings > Audio** that **Record my microphone** is on and the right device is picked, and watch the level
meter while you talk. In Windows, **Privacy & security > Microphone** has to let desktop apps use the mic.

### The game stutters or frames are dropped

Lower the resolution, frame rate or bitrate under **Settings > Quality**, or use a graphics card encoder if you picked the
processor.

### A clip won't play

The Library and Sessions play H.264, HEVC and AV1 clips as they are.

The Editor can't play AV1, so ClipForge makes a copy that it can. Clips under 5 minutes convert by themselves the first time
you open them. For longer ones, choose **Convert**. You can stop at any time, and choosing another clip stops it too. The Library
and Sessions do the same if a clip doesn't open there.

The copy is only for watching and editing here. Your original file isn't changed, and **Copy file**, dragging and exports still use
it. If a clip still doesn't play, use **Open with…** to open it in another player.

### An input overlay doesn't show or doesn't react

Select it on **Preview**. The panel says why it doesn't show. If it shows but nothing lights up, the game may be running
as administrator, which hides your keys from ClipForge. [Run ClipForge as administrator](#running-as-administrator) too.

If a controller doesn't react, or the wrong buttons light up, try another [input mode](#xinput-and-directinput).

### The drive is full

Free up space or pick another folder under **Settings > Storage**. Clips you already have aren't affected.

<!-- group: Recording -->

## Clip length and extending

<!-- topic: E916 | Settings/Instant replay | How far back a clip goes, and adding more afterward -->

Pick 15 s, 30 s, 1 min or 3 min on Home, or type your own length. ClipForge keeps a bit more than that in memory:
2 minutes by default, set under **Settings > Instant replay > Advanced > Extend window**. Right after a save,
**Extend last clip** uses that extra footage to make a longer version that starts earlier. This only works for a
few minutes after saving.

If you ask for more footage than ClipForge has (for example, right after instant replay starts), it saves what it
has and tells you.

## What gets recorded

<!-- topic: E7F4 | Settings/What to capture | A game, one window or your whole monitor -->

Choose the source under **Settings > What to capture**:

- **Game** (the default): only the game, so pop-ups, chats and other windows stay out of your clips. A few games
  with strict anti-cheat block this; use **One window** or **Whole monitor** for those. While no game is running,
  ClipForge records your monitor instead. You can turn that off with **Record my monitor while no game is found**.
- **One window**: a specific app window.
- **Whole monitor**: everything on the screen, including notifications.

Home always shows what's being recorded.

If a game has been fullscreen for 20 seconds and game capture still can't attach to it, ClipForge warns you. The
first time it records a game, it also takes a few frames to check that the picture isn't black or stuck. The frames
are deleted right away, and each game is only checked once. If something's wrong, Home offers **Record whole
monitor**, or **Don't warn me for this game** if the game is fine.

## Preview

<!-- topic: E7B3 | Preview | See exactly what goes into your clips -->

The **Preview** page shows exactly what goes into your clips. Pick how detailed it is in the top right corner:

| Choice | What you see |
|---|---|
| **Full** | The full resolution and frame rate of your clips |
| **Half** | Half the resolution and half the frame rate (the default) |
| **Quarter** | A quarter of both, the lightest choice while a game runs |

This only changes the preview. Your clips always keep the quality you set, and the preview stops when you leave the
page or minimize ClipForge. The line under the picture shows the size and frame rate you're getting. If your monitor
refreshes slower than your clips are recorded, Full can't show every frame.

## Audio

<!-- topic: E767 | Settings/Audio | Game sound, your mic and separate tracks -->

ClipForge records game sound and your microphone. Each clip has separate audio tracks:

1. everything mixed together (this is what video players play);
2. the game;
3. your microphone;
4. everything else, or up to three apps of your choice, such as Discord or Spotify, each on its own track. Add apps
   under **Settings > Audio > Advanced**, where each one also has its own volume slider. An app is recorded even when
   it's closed to the notification area, and so is every copy of it that's running.

**Game sound comes from** in **Settings > Audio** decides what goes where:

- **The game, and everything else on its own track** records all the sound on your PC, with the game on one track and
  the rest on another. You can turn voice chat or music down later without touching the game. If you pick apps, they
  take the place of "everything else", and any other app is only in the full mix.
- **Just the game** leaves other sound out, unless you picked apps. This is the default.
- **Everything playing on a device** records the device as you hear it, with the game and other sound on one track.

The first two work whichever device the game plays on. If your sound goes through a mixer like Wave Link or Voicemeeter,
use **Just the game**, because the mixer plays the game a second time. Until a game is found, ClipForge records the
output device you picked instead. If you leave the output device on **Default** and Windows switches to another device (for example when
you plug in headphones), ClipForge follows it.

Two choices clean up your mic. **Reduce background noise** takes fans, hum and keyboard clatter out of your voice.
**Only record the mic while I talk (noise gate)** keeps the mic silent between words, so breathing and room sound stay
out. If the gate cuts off the start of quiet words, turn it off. Both apply right away and don't restart instant replay.

The meters next to the volume sliders follow the sliders as you move them, before you save, so you can see how loud
the game and your mic will be. A volume saved at 0% has nothing to measure until you save a higher one.

In the **Editor**, each sound has [its own row](#editing-sound), so you can turn the mic down or mute it without
touching the game. ClipForge never changes
your Windows sound devices.

## Sessions and bookmarks

<!-- topic: E714 | Sessions | Record a whole session and mark the good parts -->

Instant replay only keeps the last few minutes. To record a whole session, press **Ctrl+Alt+F9**. While it
records, press **Alt+F9** to bookmark moments.

Afterward, open **Sessions**. The recording that just ended is already picked, unless you're watching another one, and
the list shows how many bookmarks each session has. **Watch recording** plays the whole session in the same player as the
Library. Small arrows above the time bar mark your bookmarks; click one to jump there. Next to each bookmark, **Preview** plays that moment right there and **Make a clip** saves it as a clip. Both cover
20 seconds before the bookmark to 10 seconds after it, and you can change that under **Settings > Session recording**.
Sessions are saved as MKV files, so a crash or power cut
won't ruin the recording.

Above the bookmarks, a line shows the whole session: clips you saved while it recorded in green, bookmarks in your
accent color, screenshots as light dots and, once you've looked for them, loud moments along the bottom. Point at a
mark to see what it is, and click it to watch that moment or play that clip.

**Make a highlight reel** puts every bookmark's moment one after the other in a single video and adds it to your
Library. Moments that overlap play once. A reel is encoded again, so it takes a little while; **Stop** cancels it.

**Delete session** moves the recording to the Recycle Bin and removes the session and its bookmarks. Clips you
already made from it stay. If you deleted or moved a recording yourself, its session shows **File missing**; use
**Remove from list** to clear it. Deleting a session recording from the Library removes its session too.

### Recording every session

Turn on **Record the whole session when a game starts** under **Settings > Session recording**. ClipForge starts
recording a few seconds after it detects your game and stops about 10 seconds after you close it.

- It only records games that **Game** capture picks up. It never records your desktop by itself.
- If you stop a recording yourself, ClipForge leaves that game alone until you close it.
- It doesn't start when your drive is below the free space set under **Settings > Storage > Advanced**.
- Sessions take a lot of space. The setting shows about how much an hour needs at your quality.

### Loud moments

If you forgot to bookmark, **Find loud moments** listens to a finished session and lists the parts that are much
louder than the rest, like shouting, explosions or a big fight. Each one has **Preview**, **Make a clip** and
**Keep as bookmark** buttons. Here's how it decides:

- It measures the loudness of the main sound track (game, mic and apps mixed) ten times a second.
- It takes the recording's usual level from its quieter parts: the quietest quarter of the seconds that have
  sound. Silent stretches, such as a muted mic with no game sound, are left out.
- A moment counts when it's louder than usual by the amount you pick next to the button: **A little louder**
  (6 dB), **Clearly louder** (10 dB, the default), **Much louder** (15 dB) or **Only the loudest parts** (20 dB).
  Changing it updates the list immediately, and ClipForge remembers your choice. Loud seconds close together count
  as one moment.
- You get up to 8 suggestions, at least 30 seconds apart. The loudest are picked first, and the list is shown in
  time order.

It runs on your PC and only reads the file. Nothing is saved or deleted until you choose to. Because it reads the
whole recording, a long session can take a minute or two; **Stop** cancels it. Results are kept until you close
ClipForge. A recording with less than 3 seconds of sound is too short to judge, and ClipForge tells you so.

<!-- group: Library and sharing -->

## Library

<!-- topic: E8F1 | Clips | Find, play, rename and tag your clips -->

- Search by game, name, tag, note or file name. Filter by type (clips, screenshots, sessions), game, date, tag or
  favorites. For your own range of days, choose **Pick dates**; you can leave either box empty. The tag filter shows
  up once you've tagged something. **Clear filters** shows everything again.
- Sort by date, game, length or size.
- Select a clip to play it, rename it, add tags or notes, or mark it as a favorite.
- The player next to the list plays clips inside ClipForge. Double-click a clip to start it.
  - **Space** plays or pauses, and the arrows next to the play button step one frame.
  - Click the **1×** button to speed up and right-click it to slow down (0.25× to 2×).
  - Full screen opens on the screen ClipForge is on. There, **Space** plays or pauses, **←/→** step a frame
    (hold Shift for 5 seconds), **M** mutes, and **F** or **Esc** leaves full screen.
- Drag the line beside the clip details to make the player bigger or smaller.
- **Quick Trim** keeps part of a clip without opening the Editor. Play or scrub to where it should start and press **Start
  here**, then do the same for **End here**, and press **Save trimmed copy**. The copy is saved next to the original,
  which stays as it was. Nothing is encoded again, so the quality is the same, but the copy can start up to a second
  before your Start.
- The **…** button has the rest: open with another app, copy the file path, or make a montage. Right-clicking a clip
  opens the same menu.
- **Protect** a clip so automatic cleanup never removes it.
- Renaming a clip keeps your saved edits, sessions and bookmarks pointing at it.
- Deleting a clip moves its file to the Recycle Bin and takes it out of the Library. If you restore it from the
  Recycle Bin, **Rescan folders** brings it back. **Delete permanently** (or Shift+Delete) skips the Recycle Bin, so
  the file can't be brought back.
- **Remove from Library** takes a clip out of the Library and leaves the file where it is. Rescans leave it out
  too. To list it again, move or rename the file inside your clips folder and press **Rescan folders**.
- If you delete or move a file yourself, the Library marks it **File missing** the next time it shows the list.
  Remove it from the Library, or move the file back and it goes back to normal. **Rescan folders** (the round
  arrow beside the filters) picks up clips you added by hand.

### Tagging several clips at once

Select them with Ctrl+click or Shift+click. The panel on the right then shows one **Tags** box for all of them, with the
tags they all have. Add a tag there to put it on every clip, or delete one to take it off every clip, then press **Save
tags**. Tags that only some of the clips have are listed below the box and stay as they are.

To change those too, right-click the selection and choose **Tags…**. A dash marks the tags only some of them have.

## Sharing clips

<!-- topic: E72D | Clips | Copy a clip, drag it out or make it smaller -->

- **Copy file** (or **Ctrl+C** in the list) copies the clip, ready to paste into a chat, an email or a folder.
- You can also drag clips out of the list into another app. Both work with several clips selected, and the originals
  always stay where they are.
- Discord and most sites play only one sound track. So what you paste or drag has the game, your mic and everything else
  mixed into one, with the picture untouched. Your original keeps its separate tracks.
- To send the separate tracks too, for example to someone who edits your videos, right-click the clip and choose
  **Copy with all sound tracks**.
- If a site limits how big a file can be, right-click the clip and choose **Make a smaller copy**: under 10, 25,
  50, 100, 250 or 500 MB, or **Other size…** to type your own. ClipForge lowers the picture size and frame rate only as far as it has to. Progress shows at the bottom of
  the Library, and when it's done you can copy the file from there. The copy is saved in the `Exports` folder and in
  your Library, and your original isn't changed.

A clip can be too long for the size you picked. ClipForge then tells you the longest length that fits, so you can trim
it in the Editor first or pick a bigger size. Nothing is uploaded. You decide where the file goes.

**Make a GIF** in the same menu makes an animated GIF, from 360p at 10 fps to 720p at 20 fps. GIFs have no sound,
and a clip longer than 20 seconds gives its last 20. It goes to the `Exports` folder and your Library.

To share without opening ClipForge, give **Copy last clip to share** a shortcut under **Settings > Shortcuts >
Advanced**. Pressing it puts your newest clip on the clipboard, ready to paste.

## Transcription (optional)

<!-- topic: E8D2 | Settings/Transcription | Turn speech into text you can search -->

ClipForge can turn what's said in a clip or session into text that you can read, search and save as captions.
It's **off until you turn it on**. It runs on your PC with Whisper (whisper.cpp), and your audio never leaves your
computer.

### Setting it up

Open **Settings** and go to **Transcription**.

1. Tick **Transcribe speech on this PC**.
2. Get a model. Each model is a single file that you only need to get once. For each one, you can choose:
   - **Download**: ClipForge downloads it from Hugging Face (huggingface.co/ggerganov/whisper.cpp). Before it
     starts, it shows the exact address, size and folder and asks you to confirm. If the download is
     interrupted, it continues where it stopped next time. ClipForge checks the file before using it.
   - **Open download page**: opens the file's page in your browser so you can download it yourself. ClipForge
     doesn't connect to anything.
   - **Add a file…**: pick a model file you already have. ClipForge checks that it's the right file and copies it in.
3. Choose the model to use with the round button next to it, then press **Save settings**.

| Model | Download | Memory | Good for |
|---|---|---|---|
| Tiny | 74 MB | ~400 MB | Fastest. Clear speech, more mistakes |
| Base | 141 MB | ~500 MB | A good place to start |
| Small | 465 MB | ~1 GB | Noticeably more accurate, still quick |
| Medium | 1.4 GB | ~2.6 GB | Accurate, slow on long recordings |
| Large | 2.9 GB | ~4.7 GB | Most accurate, slowest |
| Turbo | 1.5 GB | ~2.5 GB | Close to Large, several times faster |

**Language** can be detected automatically or set to one language. **Whose voice** decides what gets transcribed.
*Just my mic* uses the separate mic track in ClipForge recordings, so game sound doesn't get in the way; clips
without a mic track use everything. *Everything* uses the full mix.

### Using it

Select a clip or session recording in the Library and press **Transcribe** in the Transcript section. On the
Sessions page, **Transcript** takes you there.

- Click a line to jump to that moment.
- **Copy text** copies the transcript with timestamps.
- **Save as captions…** saves an .srt file, which the Editor can add as captions.
- **Delete transcript** removes the text and keeps the clip.

Only one clip is transcribed at a time. It runs at low priority, so your game keeps the CPU it needs.

Library search also looks in transcripts. When a clip matches only because of something that was said, its card
shows **Said: …** and the matching lines are highlighted.

To remove a model, delete it in Settings. Transcripts you've already made are kept.

## Storage

<!-- topic: EDA2 | Settings/Storage | Where clips go, and automatic cleanup -->

Under **Settings > Storage** you can choose where clips go and, under **Advanced**, set a minimum amount of free
space, a maximum library size and an age limit. Nothing is deleted unless you turn on **Let ClipForge delete old
clips to stay within these limits**. Even then:

- favorites and protected clips are never deleted;
- clips used in an edit you've changed, and session recordings with bookmarks, are kept;
- videos ClipForge may not have made are left alone and don't count toward the library size. To include one, select it in the
  Library and turn on **Let automatic cleanup remove this**;
- what cleanup deletes doesn't go to the Recycle Bin;
- the oldest clips go first;
- every deletion is listed in **Diagnostics**.

**Preview what cleanup would delete** shows the list before anything is removed. With automatic cleanup off,
ClipForge only warns you when you go over a limit.

To keep old clips instead, choose a folder under **Move old clips to**, for example on a second drive. Cleanup then
moves clips there instead of deleting them, in the same game and date folders. Moved clips stay in your Library with
their tags and notes, and they no longer count toward the limits. If that folder can't be reached, for example
because the drive is unplugged, cleanup waits and touches nothing. **Don't move** goes back to deleting.

Clips, screenshots and clips made from bookmarks each have their own name pattern, with a preview of the name you'll
get. `{game}`, `{date}` and `{time}` are filled in, `{length}` is how long the clip is ("30s"), and `{kind}` is
"bookmark", or "highlight" for a loud moment ClipForge found. Anything else stays as you type it. A pattern ClipForge
can't use is pointed out, and the usual names are used until you fix it.

<!-- group: Editing -->

## Editor

<!-- topic: E8C6 | Editor | Trim, split and join clips on the timeline -->

Select a clip in the Library and press **Edit**, or pick one on the Editor page. To join several clips, select
them in the Library (Ctrl+click) and press **Make a montage**. They're placed oldest first.

The preview is at the top, settings are on the right (Clip, Text, Transition, Media, Frame, Export) and the timeline
runs along the bottom. Drag the line between two of them to resize them; double-click the one above the timeline to
reset it. Your edit saves itself every few seconds and when you leave the page, so you can close
ClipForge and continue later from **Pick up where you left off**. Your original clips are never changed.

### Timeline

- Click the ruler (or drag along it) to move the playhead. Click a clip to select it. Ctrl or Shift adds to the
  selection, and dragging over empty space selects several.
- Drag a clip's left or right edge to trim it. Clips on the main track always sit end to end, so trimming or
  deleting closes the gap.
- Drag a clip to move it. Hold **Alt** while dropping to copy it instead.
- **Snap** pulls edges and the playhead onto cuts and markers. Hold Shift to place things freely.
- The mouse wheel scrolls through the tracks when they don't all fit. Shift+wheel scrolls along the timeline and
  Ctrl+wheel zooms. You can also drag the bar at the bottom to scroll, or drag its round ends to zoom.
- From top to bottom, the tracks are:
  - **V2**: pictures and video shown over the main picture;
  - **B1** and up: blurs, once you add one;
  - **V1**: your clips;
  - **A1** and up: your clips' sound, with a row each for the game, your mic and the rest;
  - any audio tracks you add with **+ Audio track** (music, sound effects or voiceover).
- The buttons in each track header lock the track against edits, hide a picture track (hidden tracks aren't
  exported) or mute a sound track (it exports silent). The S button (solo) plays only the soloed tracks while you edit;
  the export still includes every track that isn't muted. You can remove an empty audio track with its **×**.
  **Mix** sets the overall volume.
- Items on V2 and the audio tracks can sit anywhere in time. Drag them to move them (including between audio
  tracks), or drag their edges to trim them. Items on the same track never overlap.

### Media

The Media tab lists every file this edit uses. **Add files…** takes video, pictures (PNG, JPG, WebP, BMP), GIFs
and sound (MP3, WAV, M4A, AAC, OGG, FLAC) from anywhere on your PC, and **Add from Library** picks from your saved clips.
Files stay where they are and the edit remembers where to find them.

Drag a file onto a track, or use its buttons. **Add** puts pictures and video on the main track at the nearest
cut, and sound on a music track at the playhead. **Overlay** places it over the video at the playhead. You can
also drop files straight from File Explorer onto a track or onto the list.

### Editor shortcuts

You can also see these under the **Shortcuts** button.

| Key | What it does |
|---|---|
| Space | Play or pause |
| J / K / L | Play backward / stop / play forward (press J or L again to go faster) |
| ← / → | One frame back / forward (Shift: five frames) |
| ↑ / ↓ | Previous / next cut |
| S | Split at the playhead |
| Q / W | Trim the clip's start / end to the playhead |
| I / O, then X | Mark in and out, then remove that section |
| Delete | Delete the selected clips |
| Ctrl+D | Duplicate |
| Ctrl+Z / Ctrl+Y | Undo / redo |
| M | Add a marker |
| + / − / \ | Zoom in / out / fit |
| N | Turn snapping on or off |
| T | Add a transition on the cut nearest the playhead |
| Ctrl+T | Add text at the playhead |
| C | Add a caption at the playhead |
| B | Blur part of the picture |
| F | Freeze the frame under the playhead for 2 seconds |
| Shift+Space | Render a preview with every effect |
| R | Record a voiceover (press again, or Esc, to stop) |
| Esc | Leave a rendered preview |
| [ / ] | Previous / next keyframe of the selected item |

## Picture and effects

<!-- topic: E790 | Editor | Crop, speed, keyframes, transitions and color -->

Everything that changes how your clips look.

### Frame

Pick 16:9, 9:16, 1:1 or 4:5. Clips that don't match are cropped to fill the frame, fitted with black bars, or
fitted over a blurred copy of themselves. Nothing is stretched. Use **Zoom** and the two position sliders in the
Clip tab to keep the action in view. In 9:16 you can turn on a **safe zone guide** for TikTok, Reels or Shorts,
which shows where those apps put their buttons. The guide never appears in the export.

### Speed and effects

In the Clip tab you can set the speed from 0.25× to 4× (the sound keeps its pitch), play a clip backward, or
freeze a frame. To zoom or pan during a clip, use keyframes.

### Blur part of the picture

To hide a name, a chat or anything else you don't want in the video:

1. Press **B** (or the checkerboard button in the timeline toolbar) and drag over it in the preview. The blur covers the whole clip at
   first, so nothing shows by accident.
2. In the Clip tab, choose **Pixelate**, **Blur** or **Solid color**, a rectangle or an oval, and the strength. Solid
   color hides the most. Use it for anything nobody should be able to recognize.
3. If it only has to be hidden for a moment, put the playhead there and use **Start here** and **End here**, or drag the
   blur's ends in the timeline. **Whole clip** covers everything again.

If the thing moves, click ◆ beside **Left and right** and **Up and down**. Then go forward a little, drag the blur back
over it, and repeat. ClipForge doesn't follow it by itself.

A blur belongs to its clip. It stays on the same spot of the picture when you trim, split, move, zoom, slow down or crop
the clip to 9:16. You can add several to one clip.

The clip in your Library stays unblurred. Share the exported video, and watch it once first.

### Keyframes

Anything with a ◆ beside it can change over time: a clip's zoom, position and volume; an overlay's or title's
position, size, rotation and opacity; a blur's position and size; and a sound's volume.

1. Put the playhead where the change should start and click ◆ to add a keyframe.
2. Move the playhead and change the value. ClipForge adds a second keyframe there.

Once a value has keyframes, every change you make (with a slider or by dragging in the preview) sets the keyframe
at the playhead. A filled ◆ means there's a keyframe at the playhead; click it to remove that keyframe.

Keyframes show as diamonds on the item in the timeline. Click one to jump to it or drag it to move it, and use
**[** and **]** to step between them. **Easing** sets how the value travels to the next keyframe: **Smooth**
starts and stops gently, **Linear** moves at a steady speed, and **Hold** stays put, then jumps. **Remove all**
deletes an item's keyframes and keeps whatever it shows at the playhead.

Keyframes stay on their moment when you trim, split or speed up a clip. Edits saved with the old "move during the
clip" setting open with two keyframes in its place.

### Transitions

Press **T** (or **Transition** in the toolbar) to add a crossfade on the cut nearest the playhead. The Transition
tab changes its style (fades, wipes, slides, circle, zoom, pixelate, blur and more) and its length. You can also
drag the edges of the striped block in the timeline to resize it, or press **Use on every cut**.

Transitions don't change the length of your video, because each side borrows a little time from the other. The
live preview shows a plain cut, so render a preview to watch the transition.

### Overlays

Select something on V2 to move it in the preview: drag it, or drag its corner to resize it. You can also set its
size, position and rotation with the sliders.

For a green screen, turn on **Remove a color**, then type the color or press **Pick from preview** and click it in
the preview. Strength and edge softness fine-tune the result. The live preview shows the overlay unchanged, so
render a preview to see the color removed. Video overlays play without sound.

### Color

In the Clip tab, pick a look (Vivid, Warm, Cool, Black and white, Faded, Punchy, Night) or set brightness,
contrast, saturation and warmth yourself. The preview shows the look live, and the export uses the same formula.
**Use this look on every clip** copies it to every clip in the edit, and **Original** removes it.

### Opacity and animation

Overlays have an opacity slider and **Comes in** / **Goes out** choices: fade, or slide in from a side (slides
fade as well). Text has the same choices. The live preview shows both.

### Render preview

Transitions, backward clips, green screen and moving video overlays can't play live. A yellow strip under the
ruler marks where they are. **Render preview** (Shift+Space) makes a quick, small version of the section between
your in and out marks (or a few seconds around the playhead) and plays it. The strip turns green where a preview
is up to date. Press Esc to go back to editing. Previews are kept in the app's cache, which holds up to 500 MB.

## Text and captions

<!-- topic: E8D2 | Editor | Titles and subtitles -->

The Text tab (or Ctrl+T) adds a title at the playhead on a T track above the video. Type in the box, then pick a
font, size, color, outline and an optional dark box behind the text. Drag the text in the preview to place it; it
snaps to the center lines. When titles overlap, up to four text tracks stack on top of each other. Like overlays,
text stays where you put it when you cut or move clips.

### Captions

Captions (Text tab, or C) are timed lines for spoken words. They appear one at a time near the bottom of the
picture and sit on the CC track. Add one at the playhead and type, then drag or trim it in the timeline like any
other item. Click a line in the list to jump to it. Size, height on screen and the dark box apply to every caption.

**Import .srt…** loads a subtitle file. It replaces your current captions, and asks first. **Save as .srt…**
writes them to a file for sites that take captions separately.

## Editing sound

<!-- topic: E8D6 | Editor | Volume, music and voiceover -->

Each clip has a volume control and a mute.

### Game, mic and other sound

A clip with separate tracks gets a row for each sound: **Game**, **Mic**, and **Everything else** or the apps you
recorded. Sounds that are silent for the whole edit are left out. Each row has its own waveform, mute, solo and lock.
Select a clip to set the volume and the fades of each of its sounds in the Clip tab. The preview plays what you set.

**Join sound** above the rows puts them back into one, and **Split sound** separates them again.

Clips recorded with **Everything playing on a device** have the game and voice chat on one track, so they can't be taken
apart later. Pick **The game, and everything else on its own track** under **Settings > Audio** for your next clips.

### Audio tracks

Select a sound on an audio track to set its volume, fade in and fade out, plus the track's name and volume.
**Move sound to its own track** (Clip tab) puts a clip's sound on audio tracks of its own, one for each sound, where you
can move it. It still moves with the clip until you **Unlink** it, and **Put sound back** returns it to the clip.

### Voiceover

Press **R** or the mic button on a Voiceover track. After a 3-2-1 countdown, the edit plays from the playhead
while your microphone records. The preview stays silent so your speakers don't leak into the mic. Press R, Esc or
**Stop** to finish, and the recording lands on the Voiceover track where you started.

ClipForge records from your Windows default recording device. Recordings are kept in
`Videos\ClipForge\Voiceovers\<edit name>` and are never deleted automatically.

## Exporting

<!-- topic: E898 | Editor | Make a video for YouTube, TikTok or Discord -->

Choose what the video is for: YouTube 1080p or 4K, TikTok, Reels, Shorts, a square post, a small file for Discord,
or Custom with your own width, height and frame rate. Under **Advanced** you can choose H.264 or HEVC, render on
your graphics card or processor, set the resizing quality and even out loudness. Exports go to
`Videos\ClipForge\Exports`. When it's done, **Copy file** puts the video on the clipboard, ready to paste into a chat.

### Quality

- **Original** keeps the quality of your clip. A single clip that you only trimmed is copied without rendering, so it's
  done in a moment. Any other edit is rendered at the best setting.
- **High**, **Medium** and **Small** always render, and each makes a smaller file than the one before it.

The line under the choice says what will happen, and the message after the export shows the new size next to the
original's.

### Sound tracks

Exports have one mixed sound track, which plays everywhere. To keep working on the sound in another video editor, set
**Sound** to **Separate tracks**. The mix still comes first, followed by each sound you can hear in the edit. Exports for
Discord, YouTube and other sites always have one track.

## Marking up screenshots

<!-- topic: E70F | Markup | Draw on a screenshot, blur names, crop -->

Open **Mark up** in the sidebar and pick one of your recent screenshots, or select a screenshot in the Library and
press **Mark up**. Saving creates a new file next to the original, named "<name> (annotated)", and adds it to the
Library. The original screenshot is never changed.

You can switch to another page and come back: the screenshot stays open with your marks. **Close** takes you back
to the list of screenshots, and asks first if you have unsaved changes.

| Tool | Key | What it does |
|---|---|---|
| Select | V | Click a mark to select it and drag to move it. Arrow keys nudge it (Shift for 10 px), Delete removes it, and double-clicking text lets you change it. |
| Arrow, Line | A, L | Drag. Hold Shift for straight angles. |
| Box, Circle | R, O | Drag. Hold Shift for a square or a perfect circle. |
| Pen, Highlighter | P, H | Drag to draw. The highlighter is wide and see-through. |
| Text | T | Click, type, then press Enter. Click existing text to change it. |
| Blur | B | Drag over names, chat or anything else you want to hide behind big blocks. |
| Crop | C | Drag over the area to keep, then press Enter (Esc cancels). |

- Pick a color from the swatches, or type one like `FF8800` in the **#** box. **Size** sets the line width and
  text size. With the Select tool, changing the color or size changes the selected mark.
- The buttons under the tools turn the picture left or right, and your marks turn with it.
- **Undo** is Ctrl+Z and **Redo** is Ctrl+Y (or Ctrl+Shift+Z). Hover over either button to see what it will undo
  or redo.
- Zoom with Ctrl+mouse wheel or Ctrl+plus/minus. **Fit** is Ctrl+0 and **100 %** is Ctrl+1. To pan, hold Space
  and drag, or drag with the middle mouse button.
- **Save a copy** is Ctrl+S. **Save as…** lets you pick the folder and choose PNG or JPEG. Copies saved outside
  your library folder don't show up in ClipForge. **Copy image** (Ctrl+C) copies the result so you can paste it
  into a chat.

<!-- group: Games and overlays -->

## Game profiles

<!-- topic: E7FC | Profiles | Different settings for different games -->

A profile gives one game its own settings, such as longer clips, 1440p, no mic, a different save shortcut, its
own clip folder, its own input overlays, or a different look for the status overlay.

1. Open **Profiles** and press **New profile**. If ClipForge can see a game running, the profile starts from that
   game.
2. Add the game's .exe with **Pick .exe…** or **Add a running app**.
3. Every setting starts on **Default**, which follows your normal settings. Change only what this game needs.
4. Press **Save profile**. If you leave the page or pick another profile first, ClipForge asks whether to save.

When you play a game that has a profile, ClipForge switches to it by itself and the overlay tells you. When the
game closes, your default settings come back. If switching back restarts instant replay, ClipForge waits a minute
first (the overlay shows this), so you can still save the game's last moments. You can change the wait, from
right away up to 5 minutes, at the top of the Profiles page. On Home, **Game profile** lets you pick a profile by
hand or turn profiles off with **Default settings only**.

While a profile sets the clip length, changing the length on Home changes the profile. The Settings page always
shows your defaults.

A profile that changes the resolution, frame rate, quality, clip length or app tracks restarts instant replay when
it switches on, which clears what was in memory. ClipForge waits until any save or recording in progress has
finished first.

**Export…** saves a profile as a file you can back up or share, and **Import…** adds one. Profiles are stored in
the app's data folder under `profiles`.

## Showing your keys and controller

<!-- topic: E961 | Preview | Put your key presses in your clips -->

ClipForge can draw your keyboard, mouse or controller into your clips, with the buttons lighting up as you press
them. It uses presets from the Input Overlay plugin for OBS, and 64 of them are included.

1. Open **Preview** and press **Add an overlay** in the Plugins panel. If you don't see the panel, press **Plugins**.
2. Pick a preset. You can search, or show only keyboards, mice or controllers.
3. Drag it to where you want it, and drag a corner to resize it. The opposite corner stays where it is. You can also use
   the nine position buttons and the **Size** slider.

Changes are saved as you make them. You can use up to four overlays at once, for example a keyboard and a mouse.

### Selecting and changing overlays

Click an overlay in the picture or in the list to select it. Where two overlap, click again to get the one underneath.
Click an empty part of the picture, or the same list entry again, to select nothing.

- **Look** picks another color or design, if the preset has more than one.
- **Opacity** makes the overlay see-through.
- **Controller** picks which controller to show. By default it's the one you used last.
- **Input mode** picks how the controller is read. See [XInput and DirectInput](#xinput-and-directinput).
- **Mouse sensitivity** sets how strongly a mouse overlay reacts to movement.
- The check box turns an overlay off without removing it.

### When overlays show

**When to show it** has two choices:

- **Only in games** shows the overlay while you record a game, and it only reacts while you're in that game. Until a
  game starts, the Preview page shows how it will look.
- **Always** shows it on the desktop too. Everything you type on your PC is then visible in your clips, including
  passwords. If you record your whole monitor, this is the only choice that works.

> **Careful:** The overlay becomes part of the picture, so you can't remove it from a clip afterward. With a keyboard
> overlay, people can also see what you type in the game's own chat.

ClipForge never saves or logs the keys you press. They only appear in the picture.

### XInput and DirectInput

Windows has two ways to read a controller, and some controllers only work properly through one of them. Select the
overlay on **Preview** and change **Input mode**:

- **Automatic** works for most controllers.
- **XInput** is for Xbox controllers, and for controllers with a switch or button that puts them in X mode.
- **DirectInput** is for PlayStation and older controllers, and for controllers in D mode.

Each overlay has its own input mode, so two controllers can use different ones. The **Controller** list shows what the
mode you picked can see. XInput doesn't know any names, so there you pick by number.

> **Tip:** This only changes the overlay. Your game keeps reading the controller its own way.

### Locking overlays

The lock beside an overlay keeps it in place. You can still select a locked overlay, but you can't move, resize or
remove it until you unlock it. The lock above the list locks or unlocks all of them.

### Overlay shortcuts

These work on **Preview** while you aren't typing in a box. The keyboard button above the list shows them too.

| Key | What it does |
|---|---|
| ← / → / ↑ / ↓ | Move the selected overlay a little (hold Shift to move it further) |
| + / − | Make it bigger or smaller (Shift: bigger steps) |
| Delete | Remove it |
| Ctrl+C / Ctrl+X / Ctrl+V | Copy, cut and paste, also from one profile to another |
| Ctrl+D | Duplicate |
| Ctrl+Z / Ctrl+Y | Undo / redo |
| Ctrl+L | Lock or unlock |
| H | Show or hide |
| Esc | Select nothing |

### Different overlays for different games

Each game profile can have its own overlays, for example a controller for one game and a keyboard for another.

1. Make a [profile](#game-profiles) for the game.
2. On **Preview**, pick the profile under **Set up overlays for**. **Set up on Preview** on the Profiles page takes you
   there too.
3. Choose what this game gets:
   - **Default**: the same overlays as everywhere else.
   - **Its own**: starts with a copy of your default ones. Change them without touching the defaults.
   - **None**: no overlays in this game's clips. If the profile had its own, they come back when you choose **Its own**
     again.

The overlays switch together with the profile, and instant replay keeps running. **Set up overlays for** switches too when
the game opens or closes, unless you picked another profile there. While you set up overlays that aren't
in use right now, the preview hides the ones that are, so you never see both at once.

### Your own presets

**Add your own preset** takes a layout file (.json) and its image (.png) made for the Input Overlay plugin, and copies
them into ClipForge's data folder.

## The status overlay

<!-- topic: E78B | Settings/Overlay | The small pill that says replay is on -->

The overlay is a small status pill in a corner of the screen. It shows whether instant replay is on and whether
your mic is on or muted, and it confirms saves. It never appears in your clips. It shows over windowed and
borderless fullscreen games. Windows doesn't allow it over exclusive fullscreen, but the shortcuts still work
there. If you play in exclusive fullscreen, turn on **Play a sound when a clip saves or the mic is muted** in
**Settings > General**. **Test** next to the volume plays the save sound at that volume.

Under **Settings > Overlay** you can choose what it shows and how it looks. Pick a corner, or drag the overlay to
any spot on the small picture of your screen; **Position** then says **Custom**. The sliders set its size and how solid its background is. For its
background and text, click a color, type a hex code like `#1E1F24`, or open the color wheel next to the box.
**Theme** uses the colors of your theme. The real overlay moves and changes as you go, so you can see it over your
game before you press **Save settings**; **Undo changes** puts it back. With the status turned off, the overlay stays
hidden until there's a message or a problem. A game profile can give a game its own overlay position (a corner, or **Custom** with
sliders for across and down), size, background and colors. The real overlay shows those changes too, before you save
the profile.

<!-- group: ClipForge itself -->

## Themes and layout

<!-- topic: E790 | Settings/Appearance | Pick colors, make your own, or go simpler -->

Pick a theme under **Settings > Appearance**. It changes right away, and instant replay keeps running.

There are plain ones (Dark Mode, Light Mode, High Contrast), ones with the colors of games such as Cyberpunk 2077, THE
FINALS and Minecraft, and some for a mood, like Emo, E-Kitten and Synthwave. ClipForge isn't connected to the makers of
those games.

### Your own theme

1. Pick the theme that's closest to what you want and press **Make your own theme**.
2. Give it a name and choose four colors. Type a hex code like `#FF7A33`, open the color wheel next to it, or select a
   color and use the sliders.
   - **Background** is behind everything. A light one makes the whole theme light.
   - **Primary** is for main buttons and whatever is selected.
   - **Secondary** is for sliders, progress bars and check boxes.
   - **Tertiary** marks the current page in the menu, and small notes.
3. Choose the corners: square, rounded or very round. The sample beside the colors shows how it will look.
4. Press **Save theme**.

If a color would make text hard to read, ClipForge uses a slightly lighter or darker shade of it and tells you which one.
You can have 20 themes of your own. **Edit this theme** shows up while one of them is in use, and **Delete theme** is in
there too.

### Simple layout

If you'd rather have something plainer, go to **Settings > Appearance**, tick **Use the simple layout** and save.
The menu becomes text only, Home loses its recent clips, and the look is flatter with tighter spacing. Every page,
feature and shortcut stays, and your clips and settings don't change. Untick it to switch back. You don't need to
restart, and instant replay keeps running.

The simple layout also has no animations. To keep the full layout without them, turn off **Animation effects** in
Windows (Settings > Accessibility > Visual effects) and restart ClipForge.

In the full layout, the button at the top of the menu shrinks it to icons. It also shrinks by itself in a narrow
window.

Themes only work in the full layout. The simple layout has its own colors.

## Starting with Windows

<!-- topic: E7E8 | Settings/General | Have ClipForge ready when you sign in -->

Turn on **Start ClipForge when I sign in to Windows** under **Settings > General** and save. ClipForge then starts in
the notification area without opening its window, and instant replay turns on if you have that set. If you turned
ClipForge off in Task Manager under Startup apps, Settings tells you, and you have to turn it back on there.

Opening ClipForge while it's already running brings up its window.

## Running as administrator

<!-- topic: E7EF | Settings/General | For games that run as administrator -->

Some games, launchers and anti-cheat programs run as administrator. Windows then hides your keys from normal apps, so
your ClipForge shortcuts and key overlays don't work in that game. Running ClipForge as administrator fixes that. If your
shortcuts work, leave it off.

Choose it in **Settings > General** under **Run as administrator**:

- **On, and Windows asks each time**: Windows asks for permission every time ClipForge starts. If you say no, it starts normally.
- **On, without asking**: Windows asks once, when you save. ClipForge then puts a copy of itself in `Program Files`, which
  takes about 600 MB, and starts that copy from then on. Your clips and settings stay where they are.

Both work together with **Start ClipForge when I sign in to Windows**. Turning this off again removes the copy in
`Program Files`.

After you update ClipForge, open the new version once. It offers to update the copy too.

> **Careful:** Windows doesn't let you drag files between ClipForge and normal apps while it runs as administrator. Use
> **Copy file** and paste instead. Drives you connected from a network may also be missing.

Your Windows account has to be an administrator. **On, without asking** doesn't work in portable mode.

## Backing up your settings

<!-- topic: E74E | Settings/Backup | Move to another PC, or go back -->

**Settings > Backup** saves all your settings and game profiles in one file. **Restore settings…** replaces your
current ones with the ones in a file. ClipForge asks first, and it saves your current setup in the `backups` folder of
its data folder, so you can go back.

The file doesn't include your clips, your own sound files, overlay presets you added or transcription models. If you
restore on a different PC, check the monitor, microphone and other audio devices afterward.

## Installing, updating and uninstalling

<!-- topic: E896 | Settings/Updates, Changelog | Get ClipForge, get a newer one, or remove it -->

Run **ClipForge-Setup**. It installs ClipForge for your Windows account and doesn't need administrator rights. You need
64-bit Windows 11, or Windows 10 version 2004 or newer.

Windows may say **Windows protected your PC**, because the installer isn't signed. If you got it from someone you trust,
click **More info**, then **Run anyway**.

### Update

ClipForge checks GitHub once a day. When there's a newer version, a bar at the top of the window says so:

- **Update now** downloads the files that changed, usually a few MB, in the background. The update installs the next time
  ClipForge starts, or press **Restart and update** to do it right away.
- **What's new** shows what changed in the new version, before you get it.
- **Don't show again** turns the bar off for good. The **✕** only hides it until the next start.

**Settings > Updates** has the same buttons, **Check now**, and the choice of what happens when there's a new version:

- **Tell me**: the bar shows, and nothing is downloaded until you ask.
- **Download it and install it the next time ClipForge starts**: you don't have to press anything. Downloads wait while
  you're playing or recording.
- **Don't check**: ClipForge only looks when you press **Check now**.

Your clips, settings and library stay as they are. ClipForge only installs a version that its developer signed. If an
update doesn't work, every file goes back to how it was, and the old version opens and tells you. **Try again** then
downloads the whole package, about 250 MB.

The version you have is at the bottom of the menu. Click it, or open **What's new**, to see what changed in every version.
**Release page** opens one on GitHub.

You can also update by hand: quit ClipForge from its icon in the notification area, then run the newer
**ClipForge-Setup**. If you have version 0.1.0, you need to do this once, because it can't update itself.

### Uninstall

Quit ClipForge, then open **Windows Settings > Apps > Installed apps**, find ClipForge and choose **Uninstall**. Your
clips stay in your clips folder. Your settings and the library index stay in `%LOCALAPPDATA%\ClipForge`, so ClipForge
picks up where you left off if you install it again. Delete that folder yourself if you don't want them anymore.

If ClipForge runs as administrator without asking, Windows asks for permission, to remove the copy in `Program Files`.

### Use it without installing

ClipForge also comes as a portable zip. Unzip it anywhere you can save files and run **ClipForge.exe**. Its settings and
library index stay in the `data` folder in there, because the zip has a file named `portable.txt`. Delete that file if you
want to use the settings of an installed ClipForge instead.

Updates work the same way. To update it by hand, quit ClipForge and unzip the new version over the old folder.

## Closing ClipForge

<!-- topic: E8BB | Settings/General | Why it keeps running, and how to quit -->

Closing the window keeps ClipForge running in the notification area (system tray), so instant replay keeps going.
To quit, right-click the tray icon and choose **Quit ClipForge**. If an export is running, ClipForge asks first, because
quitting cancels it. To make the close button quit instead, turn off
**Keep running in the notification area when I close the window** under **Settings > General > Advanced**.

## Privacy

<!-- topic: E72E |  | What stays on your PC -->

ClipForge works offline. It has no account and no telemetry, and it never uploads anything. Your clips,
screenshots, voice and logs stay on your PC. It goes online for two things:

- Once a day it looks on GitHub for a new version, and downloads it if you want it. GitHub sees your IP address, as with
  any website, but ClipForge doesn't send anything about you, your PC or your version. Turn it off under
  **Settings > Updates**.
- It downloads a transcription model when you choose one.
