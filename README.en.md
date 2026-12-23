# TanaNook

**English** | [日本語](README.md)

TanaNook is a Windows app (WPF / .NET 10) that lists the **videos, images and music** in folders on your PC or NAS, with thumbnails.
Play counts, favorites and playback positions are tied to each file's *content*, so they survive moving or renaming files, and even a new drive letter or NAS address.

![TanaNook main window (video tab, thumbnail view)](docs/images/main_en.png)

## Features
- **Tabs**: each tab has its own media type (videos, images or music) and its own folders (NAS paths work too). Tens of thousands of files stay smooth.
- **Five views**: Thumbnails, Thumbnails only, Folders (six folder styles), Tags, and Details.
- **Videos**: a built-in player that resumes where you left off, a progress bar under each thumbnail, a ✓ for watched videos, and hover previews.
- **Images**: a viewer with slideshow, photo info (EXIF), grouping by date taken / camera / lens, a similar-photo finder, side-by-side comparison, and resizing.
- **Music**: a mini player, hover previews on covers, and grouping by artist / album / genre / year.
- **Organizing**: favorites, deletion candidates (files are never deleted by the app), duplicate detection, your own tags, writing file tags and song artwork, and moving files to a folder.
- **Look**: light / dark themes and a standard or glass (Liquid Glass style) design.
- **Safety**: an automatic backup on exit (the newest 7 days are kept) and one-click restore.
- **English / 日本語** UI.

| Folder view (stacked cards) | Settings (language) |
|---|---|
| ![Folder view](docs/images/folders_en.png) | ![Settings window](docs/images/settings_en.png) |

The screenshots use sample videos made for this document (colored patterns).

## Requirements
- Windows 10 / 11 (64-bit)
- [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)
- Optional: [ffmpeg](https://ffmpeg.org/), used to play, preview and make thumbnails for formats Windows can't play (FLV, WebM, etc.). Everything else works without it. ffmpeg is not bundled.
  - To install: run `winget install --id Gyan.FFmpeg -e` in PowerShell, or get it from the [official site](https://ffmpeg.org/download.html).
  - Location: check or set it under **⋯ → Settings → General → ffmpeg**. When empty, TanaNook looks next to `TanaNook.exe`, on PATH and in common install locations (winget, Program Files, Scoop, Chocolatey). If you extracted a zip, choose `ffmpeg.exe` in its `bin` folder with **Browse...**. After installing, press **Search again**; no restart needed.
  - When you open a format that needs ffmpeg, the player's **ffmpeg settings...** button opens this page.

## Getting started
Run `publish\TanaNook.exe`, then click **Folders** to choose what the tab shows (videos / images / music) and add folders (NAS paths like `\\server\share\folder` work too).

Rendering uses software by default, because on some PCs GPU output never reaches the screen and the window stays white. Turn on "Render with the GPU" in Settings to use the GPU from the next start. If the window goes white after that, start `TanaNook.exe --software` and turn it off again (`--gpu` forces the GPU for one run).

To build from source:
```
cd VideoShelf
dotnet publish -c Release -o ..\publish
```

## Language (English / 日本語)
- Open **⋯ → Settings...** and choose **Automatic / 日本語 / English** under **言語 / Language** on the **General** page.
- **Automatic** (the default) uses Japanese when the Windows display language is Japanese, and English otherwise.
- After you change it, TanaNook offers to restart. The whole UI (menus, messages, tooltips) switches after the restart; your data and settings stay as they are.
- The English text lives in `VideoShelf\i18n\en.json` (Japanese source text → English). Anything without a translation is shown in Japanese.
- Data folder names (such as `Documents\TanaNook バックアップ`) don't change with the language.

## License
[MIT License](LICENSE). You may use, modify and redistribute it freely as long as the copyright notice and license text are kept. No warranty.
ffmpeg is not included; if you use it, follow its own license (LGPL / GPL).

---

# User guide

## Tabs
- Each tab has its own folders, view, thumbnail size, sort order and search.
- Tabs, their folders and views, the folder you had open and the active tab are remembered when you close the app.
- A new tab inherits the current tab's type, view, size and sort order.
- Play counts and thumbnails are shared by all tabs: the same video has the same count in every tab.
- Only the active tab is scanned at start; other tabs load the first time you open them.

| Action | Result |
|---|---|
| + / Ctrl+T | New tab (opens its folder settings) |
| × / middle-click / Ctrl+W | Close the tab (asks first; files and play counts are kept) |
| Double-click / F2 / right-click → Rename | Rename the tab (empty = back to the first folder's name) |
| Ctrl+Tab / Ctrl+Shift+Tab / Ctrl+1–9 | Switch tabs |
| Right-click → Folder settings / Rescan | Settings or rescan for that tab only |

### Excluded folders
- Folders under "Excluded folders" in the folder settings, and everything inside them, are left out of the list (nothing is deleted). Set per tab.
- A **full path** (e.g. `D:\Videos\WIP`) excludes just that folder. A **folder name only** (e.g. `@eaDir`, `#recycle`, `*_old`; `*` and `?` work) excludes folders with that name at any level, which is handy for NAS system folders.
- Excluded folders aren't scanned, so NAS scans get faster. In folder view you can also right-click a folder → **Exclude this folder...**.

### Adding a folder to another tab
In folder view, right-click a folder → **Add to another tab** → pick a tab (or "Create a new tab and add"). If that tab excluded the folder, the exclusion is removed.

## Tab types (videos, images, music)
Pick **Videos / Images / Music** under "This tab shows" at the top of the tab settings. Changing it rescans for that type and switches to a suitable view and sort order (data for the other type is kept).

| | Videos | Images | Music |
|---|---|---|---|
| Files | MP4, MKV, AVI, WMV, etc. | JPEG, PNG, GIF, BMP, TIFF, WebP, HEIC, AVIF, RAW (DNG, CR2/CR3, NEF, ARW, etc.) | MP3, AAC/M4A, FLAC, WAV, WMA, OGG/Opus, AIFF, etc. |
| Default view | Thumbnails | Thumbnails only (4:3 tiles, whole image shown) | Details (square covers) |
| Double-click / Enter | Play in the **built-in video player** (resumes; can be switched to your default player) | Open in the **built-in viewer** | Play in the **mini player** |
| Hover | Video preview | — | **Song preview** on the cover, ▶ button |
| Counted when | You play it by double-click | You view it in the viewer | A song starts playing |

### Image viewer
- **← → / PageUp PageDown / ↑ ↓**: previous / next. **Home / End**: first / last. **Esc**: close.
- **Wheel**: zoom around the cursor. **Drag**: pan. **Double-click / 0 / 1**: fit ⇔ 100%. **+ / -**: zoom.
- **Space**: full-screen **slideshow** with fades (time per image 2–20 s, fade off or 0.5–5 s; default 4 s + 2 s). Click, Esc, Space or Enter to stop.
- **R**: rotate the view (the file isn't changed). **C**: compare two side by side. **F**: favorite. **Delete**: mark for deletion. **Enter**: open in the default app.
- Large photos are loaded at screen size to save memory; zooming in switches to full resolution.
- **I** shows the **photo info (EXIF)** panel: file, shooting (date, camera, lens, focal length, aperture, shutter, ISO, ...), image, description and location. "Open map" opens Google Maps in your browser (coordinates are sent only when you click it).

### Tag view for images
The tag icon next to the view buttons (Ctrl+Shift+5) groups images by **date taken** (year → month → day), **camera**, **lens**, **similar photos** or **your own tags**.
- Images without a date taken use a date in the file name (`IMG_20240512_103000`, `Screenshot 2024-05-12`, ...), or else the older of the created/modified dates.
- **Similar photos** groups photos that look alike (bursts, the same framing, copies saved at another size). RAW+JPEG pairs of the same shot don't count as a group. Choose Strict / Normal / Loose under Settings → Videos and images → Similar-photo matching. Open a group and double-click a photo to compare side by side; right-click → **Keep this one and mark the others for deletion** (or **K** in the viewer).

### RAW and JPEG with the same name
The **RAW+JPEG** button shows both, JPEG only or RAW only. Moving a merged item moves its hidden partner too. RAW files Windows can't read yet (e.g. from a brand-new camera) are read directly: EXIF from the RAW, and the picture from its embedded JPEG preview.

### Resizing image files
Changes the pixel size of the files themselves (Resize button, right-click, or the viewer). Long side 640–3840 px (or type a number) or 75 / 50 / 33 / 25 %; keep the format or convert to JPEG (quality 50–100); save into a `resized` folder, a folder you choose, or replace the originals (asks first; can't be undone).

### Mini player (music)
- Appears at the bottom while a song plays. The queue is the list as it was when you started (including search and filters). It keeps playing when you switch tabs.
- Shuffle, previous (back to the start after 3 s), play/pause, next, repeat (all → one → off), seek bar, volume and mute. **Space** plays/pauses in music tabs, and the keyboard media keys work everywhere.
- **Tag view** (Ctrl+Shift+5) groups songs by artist (album artist first), album, genre or year, regardless of where the files are.

## Screen
- **Views**: Thumbnails, **Thumbnails only** (tiles packed without names; hover for details), Folders, Tags, Details. Only visible items are drawn, so even huge lists stay light.
- **Text in thumbnails** (Thumbnails only and Folders): none / file name (the title tag if any) / file name + date, size and folder.
- **Thumbnail size**: S / M / L / XL.
- **Theme**: the Light / Dark button at the right of the tab row, **⋯ → Theme**, or **Ctrl+Shift+D**. **Design**: Standard, **Glass** (Liquid Glass style, tinted by your Windows accent color) or **Glass with refraction** (the list flows under the ribbon, which bends it slightly like a lens; a little heavier).
- **Collapse the ribbon** with the ∧ button or **Ctrl+F1**.
- When the window is narrow, button labels collapse to icons and some controls move to the breadcrumb row, so search and filters never get cut off.
- **Opens as you left it**: window position and size, tabs, each tab's view, size, sort, filters, open folder, search text, selection and scroll position, ribbon state, theme and design.
- **Hover preview** (video tabs): rest the cursor on a thumbnail to play it in place (muted by default). Choose speed (0.5–4×) and start position (beginning, 10–70%) in Settings. Formats Windows can't play (FLV, WebM, etc.) are previewed with a short clip made by ffmpeg, which is cached (default limit 500 MB).
- **Song preview** (music tabs): rest the cursor on a cover to fade in the song from the start position (30% by default). While music is playing, previews pause the music and resume it afterwards (can be turned off).
- **File info pop-up**: rest the cursor on a thumbnail or row to see its name, play count and location.
- **Settings**: **⋯ → Settings...**. The menu on the left switches between **General / List and thumbnails / Hover preview / Videos and images / Backup / About**; the page scrolls when it doesn't fit, and the window can be resized. **About** shows the version, the license and a link to the GitHub page (to check for the latest version).

## Favorites
- Hover a thumbnail and press ☆ (or right-click → Add to favorites; works on multiple selections). The ☆ button next to search shows **favorites only**.
- In folder view, folders can be favorites too.
- Favorites follow the file's content, so they survive moving and renaming.

## Video player and saved positions
- Double-click (Enter) opens the **built-in player** and **resumes where you left off** (from 2 s earlier). Right-click → **Play from the start** is also available.
- **Select several videos and press Enter** (or right-click → Play) to play them **one after another in the order you selected them**. Page Down / Page Up or the player's buttons go to the next / previous video. If videos are set to open in your default app, they are passed to it as a playlist (.m3u8).
- Formats Windows can play (MP4, MKV, WMV, AVI, MOV, ...) use Windows; others (FLV, WebM, OGV, VOB, RM, ...) are **played through ffmpeg**. Without ffmpeg you get an "Open in default app" button.
- Keys: click to play/pause, double-click / F / Enter for full screen, Space / K play/pause, ← → 10 s back/forward (hold to keep moving; it stops where you let go), ↑ ↓ / wheel volume, M mute, Home start, 0–9 jump to 0–90%, Esc close.
- **Seek preview**: rest the cursor on the seek bar to see a small picture of that moment and its time, without clicking. While you drag the seek bar (the thumb, or press anywhere on the bar and drag), they follow the thumb, and playback jumps there when you let go. Pictures come silently from Windows for formats it plays (MP4, MKV, ...), and from ffmpeg for the rest, including TS / M2TS / MPG, where Windows tends to land on the wrong frame (one frame at a time, local files only, nothing saved to disk). If neither can, only the time is shown.
- The position is saved when you close (and every 15 s). Nearly finished (95% or more, or less than 30 s left) → **Watched**. Closed right after starting → not counted as partly watched.
- **The bar under the thumbnail** shows how far you got (left 0% → right 100%); watched videos get a ✓ badge.
- **Show partly watched videos only**: the stopwatch button next to search.
- Right-click → **Watched** toggles the mark; **Clear saved position**; **Show this file's folder** opens the file's folder in folder view with the file selected (clears filters and search), so you can pick the next episode.
- Positions and watched marks are stored in `library.json` and included in backups.

## Editing tags
Right-click → **Edit tags...** or **Ctrl+E** (select several to edit them together).
- **My tags** (inside the app only; files aren't changed): free words such as "travel" or "family". Searchable, and available as a grouping in tag view.
- **File tags** (written to the files, visible in Explorer and other apps): music (MP3, M4A, WMA, FLAC), images (JPEG), videos (MP4, M4V, MOV, WMV). Only fields you change are written; "Keep the files' modified date" is on by default. Play counts, favorites and other data carry over to the new file content.
- **Artwork** (cover image embedded in songs; MP3, M4A, FLAC): shown at the top of the dialog for songs. Use **Choose image...**, **Paste** (an image or a copied image file) or drop an image file; **Remove** deletes the embedded image and **Undo** cancels. Nothing changes until you press Save.
  - The image is decoded and **re-encoded as JPEG** (up to 1200 pixels on the long side, transparency becomes white), so EXIF data such as location and anything hidden after the image is never embedded. Images over 40 MB or with extreme dimensions are refused.
  - Existing embedded images are replaced; the audio data is left untouched.
  - For safety the new file is written to a temporary file in the same folder, read back and checked, and only then swapped in. If the file looks damaged or uses an unsupported layout (old ID3v2.2 tags, fragmented MP4, etc.) nothing is written and the reason is shown. Thumbnails of updated songs switch to the new image.

## Deletion candidates
- Mark files you want to delete with right-click → **Mark for deletion** or the **Delete** key. Nothing is deleted.
- The trash button next to search shows **deletion candidates only**; the next button shows **duplicates only**.
- **Move → Move deletion candidates...** moves them all to a folder so you can check them and delete them yourself in Explorer.

## Selecting several items
Ctrl+click, Shift+click / Shift+arrows, Ctrl+A, or drag from an empty area (with auto-scroll). Click an empty area to clear the selection.

## Moving to a folder
From **Move ▾** or the right-click menu: favorites, the most played (top N), deletion candidates, the selection, or tag-view groups (optionally one folder per group). You see the list first.
- Files already at the destination (same content) aren't moved; name clashes become `name (2).mp4`; subtitle files with the same name move too.
- Play counts, favorites, your tags and thumbnails carry over.

## Folder view
- Folders appear as tiles showing the files inside. Six styles: one large (move the mouse sideways to flip through), one main + 3 small, one main + film strip, stacked cards, grid of 4, and shelf (one row per folder).
- Double-click / Enter to open (levels that contain only one folder are skipped). Backspace / Alt+↑ / the mouse back button to go up. Click the breadcrumb to jump.

## Thumbnails
- Visible items first, then the rest in the background. Only files without a cached thumbnail are processed; moving or renaming files doesn't require new thumbnails.
- Memory for shown thumbnails is limited (default 256 MB, or unlimited). **⋯ → Delete unused thumbnails...** cleans up after closing tabs or removing folders.

## Keyboard and mouse
| Action | Result |
|---|---|
| Double-click | Play (videos resume) and add 1 to the play count |
| Right-click → Play (don't count) | Play without counting |
| Right-click → Reset play count | Set the count to 0 |
| Ctrl+F (Esc to clear) | Search names and folders (space-separated words must all match) |
| F5 | Rescan |
| Delete | Mark / unmark for deletion |
| Ctrl+E | Edit tags |
| Alt+Enter / right-click → Properties | Windows properties (without the Digital Signatures tab, which reads the whole file and can freeze the window for a long time on large files) |
| Ctrl+F1 | Collapse / expand the ribbon |
| Ctrl+Shift+1 / 2 / 3 / 4 / 5 | Thumbnails / Thumbnails only / Folders / Details / Tags |
| Ctrl+Shift+V | Cycle through the views |

## Backup and restore
- **Automatic backup on exit**: everything (settings, tabs, play counts, favorites, deletion marks, tags, saved positions) is saved to `Documents\TanaNook バックアップ\TanaNook-backup-YYYYMMDD.zip`, one file per day. **The newest 7 are always kept**: when an 8th day's backup is made, the oldest one is deleted. Thumbnails aren't included (they're rebuilt automatically). Turn it on or off under Settings → **Backup**.
- **Backup folder**: `Documents\TanaNook バックアップ` by default. Change it any time under Settings → **Backup** (even with the automatic backup off); **Reset to default** puts it back. "Back up now", the automatic backup and restore all use this folder. Existing backups stay where they are when you change it.
- **⋯ → Back up now** makes a time-stamped backup that is never deleted automatically.
- **⋯ → Restore from backup...**: pick a zip, check its contents, and TanaNook restarts in that state. The current state is first saved as `…-before-restore.zip`, so you can go back.
- If the settings or play-count file is damaged at start, the damaged file is kept as `.broken-<date>` and TanaNook offers to restore the latest backup.
- **⋯ → Import play counts (merge)...** also accepts backup zips (merges counts and marks without changing settings).

## How it works
- **Identifying files**: the content key is the file size plus SHA-256 of 64 KB at the start, middle and end. Identical files in different places are listed once (`×2` etc.).
- **Fast start**: the last list is shown immediately and a differential scan runs in the background. Files with the same path, size and modified time aren't read again.
- **Moved drives or NAS**: all data is tied to content keys, not paths. Point the tab at the new location and rescan; everything carries over.
- **Thumbnails**: Windows thumbnails first, then ffmpeg. Saved as 480 px wide JPEGs named by content key.
- **Offline NAS**: folders that can't be reached show the last known list.
- **Running external programs safely**: ffmpeg / ffprobe are only looked up at the location set in Settings, next to the exe, in absolute PATH folders and in common install locations (never in folders anyone can write to, such as the drive root); file names are passed as single arguments; every ffmpeg call uses `-protocol_whitelist file`, so files can't make it read from the network. "Open in default app" only opens video, image and music files.
- **Reading data safely**: out-of-range values in settings or backups are ignored, and unpacked backup entries are limited to 1 GB.

## Data location
`%LOCALAPPDATA%\TanaNook\` (`settings.json` = tabs and settings / `library.json` = play counts, favorites, deletion marks, your tags, saved positions / `titles.json`, `meta.json`, `similar.json`, `keys.json`, `index-<tab>.json` = caches / `thumbs480\`).

If a `TanaNookData` folder exists next to the exe, data is kept there instead (portable mode). To move to another PC, copy that folder or restore a backup zip.
