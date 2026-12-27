# Phone Filler

A Windows app that fills an Android phone with a **random selection** from a large PC music library, over a USB cable or
WiFi.

Point it at your music folders and choose how much to send (for example 50 GB). It picks tracks or whole albums at random,
following your genre and artist rules, and copies them to a folder on the phone. Songs you keep on the phone long-term are
never touched and never sent twice.

Built for big libraries: it is tested with more than 50,000 tracks in mixed formats (MP3, FLAC, M4A/AAC, OGG, Opus, WAV, WMA).

> **Status:** early version. Library scanning, selection, resume logic and the Windows side are tested. Transfers to a
> real phone have **not** been checked on hardware yet. See [Known limitations](#known-limitations).

## Features

- **Random fill up to a size cap.** Choose single tracks or whole albums. Each run is seeded and the seed is shown, so you
  can reproduce a selection or reroll it.
- **Transfer queue.** Pick tracks yourself in the Library, add a number of tracks from chosen artists, and let random tracks
  fill the rest. Rerolling only changes the random part.
- **Genre filters.** Mark genres as "include only" or "exclude" for transfers. The Library has its own, separate genre filter
  for browsing.
- **Artist quotas.** Include a set number of tracks from chosen artists in every fill.
- **Profiles.** Save a set of genres, quotas, mode and size, and load it later.
- **Protected folders.** Pick one or more folders on the phone for music you keep there permanently; they're marked with
  🔒. Phone Filler reads them but never writes, renames or deletes anything in them, and skips any library track already
  in one. A protected folder can sit inside the destination folder (for example destination `Music`, protected `Music/!Music`).
- **Destination folder.** The transfer queue is copied here. Each run asks whether to **Replace** what's there (after a confirmation) or
  **Add** to it, skipping duplicates.
- **Send hand-picked tracks.** In the Library, select one or more tracks, right-click and choose **Send to phone** (or
  **Send N songs to phone**). They're added to the destination folder of the connected phone; tracks already on it are
  skipped, and nothing is replaced or deleted. Progress shows under the library.
- **Progress and resume.** Each transfer is saved to disk before any file is sent. If the cable is pulled or the PC
  sleeps, it picks up where it stopped.
- **Fast library view.** Sort, search and group 50k+ tracks. Browse by artist and album, and see per-genre counts. Choose
  which columns to show from the **Columns** button or by right-clicking a column heading. The transfer
  queue has the same button, with its own choice.
- **Light and dark mode.** Follows Windows, or choose one under **Settings › Appearance**.
- **Works without a mouse.** See [Keyboard](#keyboard). Text and control colours are chosen to meet the WCAG 2.2 AA
  contrast levels in both modes.
- **Keeps itself up to date.** It watches your music folders, so added, changed and deleted files are picked up within
  seconds. It runs in the system tray and can start with Windows.
- **Right-click send.** In File Explorer, "Send to phone" on audio files and "Send album to phone" on folders copy them
  straight to the destination folder.
- **USB or WiFi.** Uses Android's own debugging connection (ADB). WiFi pairing is a QR-code scan (Android 11+), after
  which the phone reconnects by itself. A phone on USB can also be switched to WiFi with one click.

## Requirements

- Windows 10 or 11, 64-bit.
- An Android phone with **USB debugging** enabled. WiFi also needs **Wireless debugging** and Android 11+.
- Google's Android platform-tools (`adb.exe`). Phone Filler can download these for you from Settings.
- To build from source: the [.NET 10 SDK](https://dotnet.microsoft.com/download).

## Getting started

### 1. Build and run

```powershell
git clone https://github.com/johnchedsey/phone-filler.git
cd phone-filler
dotnet run --project src/PhoneFiller.App
```

To make a standalone exe (no .NET install needed on the PC that runs it):

```powershell
dotnet publish src/PhoneFiller.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish
```

This produces `publish\PhoneFiller.exe`, about 175 MB.

### 2. Point it at your music

Open **Settings**, click **Add folder…** and choose your music folder(s). The first scan reads the tags of every file. On
a large library this takes a while; later scans only re-read files whose size or date changed. While you're there:

- Click **Download from Google**, under **Phone connection tool (adb)**, if adb isn't found.
- Optionally click **Add to Explorer menu** for the right-click send entries.

### 3. Connect your phone

**USB (one-time setup on the phone)**
1. Go to Settings → About phone and tap **Build number** seven times to unlock Developer options.
2. In Settings → System → Developer options, turn on **USB debugging**.
3. Plug in the cable. When the phone asks "Allow USB debugging?", tap **Allow** (tick "Always allow from this computer").

**WiFi (Android 11+, PC and phone on the same network)**

The **Phone** page walks through it in three steps:
1. On the phone, turn on **Developer options → Wireless debugging**. The page's "How?" link explains where to find it.
2. Click **Show pairing QR code**. On the phone, open **Settings → System → Developer options → Wireless debugging**,
   tap **Pair device with QR code**, and scan it with the scanner that opens. That's the whole pairing; there's nothing
   to type. Don't scan it with the Camera app, Google Lens or the Quick Settings QR scanner: they read it as a WiFi
   network and report a wrong WiFi password. If the camera won't read the screen, use **Pair with a 6-digit code instead**. Phone Filler
   finds the phone's address itself, so you only type the code.
3. Phone Filler connects right after pairing. From then on it reconnects by itself whenever the phone is on the same WiFi
   with Wireless debugging on, even though the phone picks a new port each time.

Tip: in Developer options, **Quick settings developer tiles → Wireless debugging** adds a tile, so turning it back on is one
tap. Android switches Wireless debugging off when the phone leaves that WiFi network.

**USB → WiFi shortcut (any Android version)**

With the phone plugged in, click **Switch this phone to Wi-Fi** on the Phone page, then unplug the cable. No pairing is
needed. It lasts until the phone restarts.

### 4. Choose the phone folders

On the **Phone** page, browse the phone's storage:
- **🔒 Protect this folder** on each folder holding music you keep long-term (optional; add as many as you like).
  To stop protecting one, select it and click **Stop protecting**, or use the ✕ next to it under **Your folders**.
- **🔓 Unlock** on files or folders *inside* a protected one that you want to tidy up yourself (see below).
- **Set as destination** on the folder that should receive the random picks, for example `Music/Random`.

A protected folder may be inside the destination: **Replace** then empties the destination except for the protected folders. The
destination itself can't be a protected folder or inside one. System folders (`DCIM`, `Pictures`, `Download`, `Documents`,
`Movies`, `Podcasts` and the like, and anything in `Android/`) can't be the destination either, because Replace would wipe them;
a folder of your own inside one is fine. Folders are remembered per phone, whether it's connected by USB
or WiFi.

**Tidying up.** Inside the destination folder you can also rename, move and delete files and folders: select rows (Ctrl or Shift
for several) and use the buttons, the right-click menu, F2 or Delete. The rest of the phone can only be browsed, and
protected folders stay untouched. Deleting is **permanent**, so it always asks first, with the number of files and their
size. Nothing is overwritten, and changes wait while a transfer is running.

**Tidying up inside a protected folder.** Select what you want to change in it, such as an artist, an album or a single song, and click
**🔓 Unlock**. You can then rename, move and delete it (for a folder, also what is in it), while the rest of the protected folder
stays locked. This only allows what you do by hand: **Replace** still keeps what you unlocked, and nothing is sent there.
It stays unlocked until you click **🔒 Lock** or the ✕ under **Your folders**. If you move music out to a folder that
isn't protected, the app warns you, because the next Replace would delete it.

### 5. Fill it

1. On the **Library** page, select tracks you definitely want, right-click and choose **Add to transfer queue**. This works
   without a phone connected, and the queue is remembered when you close the app. (The genre list on this page only
   changes what you see.)
2. On the **Transfer** page:
   - Choose Replace or Add for the destination folder. The rest of the page unlocks once you do.
   - Set the **Size limit**, and choose whether to **Fill with** **Single songs** or **Whole albums**. Artist songs are
     always single songs.
   - Under **Songs from specific artists**, type a name to find an artist in your library, or click **🎲 Random
     artist**. Then set how many tracks you want from each. **Add artist songs to queue** puts them in the queue without
     any random tracks. The ✕ takes out just that artist, and **Clear all** takes out every one.
   - Click genres to cycle them between include only (✓), exclude (✕) and no filter.
   - Click **Fill queue** to fill the rest of the queue with random tracks, then **Start transfer**.

The queue is sent in this order: your **picked** tracks, then the **artist** tracks, then **random** tracks up to the size limit.

- **Reroll** replaces only the random tracks. **🎲 Reroll artist songs**, under the artist list, replaces only the
  artist tracks.
- Changing the size limit, the random fill or the genres doesn't touch the queue you have; it applies the next time you click
  **Fill queue** or **Reroll**.
- **Remove selected** takes any tracks out of the queue, and they aren't chosen again until the queue is cleared or sent.
  **Clear queue** empties it. **Undo** takes back the last change to the queue: the last batch added, or the last removal.
- Picked tracks ignore the genre filter, and count towards their artist's number.
- If your picked tracks reach the size limit you get a warning. They are all still sent, as long as the phone has room, but no
  artist or random tracks are added.
- Picked tracks leave the queue once a transfer has finished. Ones that failed stay for the next run.

A filled queue belongs to the phone and folders it was made for. If no phone was connected when you clicked Fill queue, or the
phone, its folders or Replace/Add changed since, click **Fill queue** again before starting.

If a transfer is interrupted, a banner offers to **resume** it the next time the phone is connected. Only one transfer
writes to a phone at a time: while a right-click send is running, the main window waits for it, and the other way round.

## How it avoids duplicates

A library track is skipped if a file with the **same name and size** is already in a protected folder or the destination folder on the
phone. If the names differ, it also compares a normalized "artist – title" taken from the phone's folder and file names.

## Explorer right-click menu

After **Settings → Add to Explorer menu**, right-click music files or folders and choose **Send to phone** or **Send album
to phone**. On Windows 11 these are under **Show more options** (or Shift+right-click). Selecting many files at once sends
them as a single transfer. Quick sends go to the destination folder, skip anything already on the phone, and never overwrite.

The menu points at the exe that registered it. If you move or rebuild the app elsewhere, click **Add** again.

## Keyboard

**Tab** and **Shift+Tab** move between controls, and the arrow keys move inside a list or grid. A coloured outline shows
where you are.

| Where | Keys |
|---|---|
| Library and queue grids | **F3** sorts by the current column; in the Library, **Shift+F3** adds it to the sort |
| Any list or grid with a right-click menu | **Shift+F10** or the menu key opens it |
| Transfer queue | **Delete** removes the selected tracks |
| Genre lists | **Space** or **Enter** switches a genre between show, hide and no filter |
| Artist search | **Enter** adds the first match, or the one you moved to |
| Folders on the phone | **Enter** opens, **Backspace** goes up, **F2** renames, **Delete** deletes (after asking) |

## Running in the background

Closing the window keeps Phone Filler running in the tray, watching your library folders. Right-click the tray icon for
**Open**, **Rescan library** or **Quit**. Both background options are in Settings:

- **Watch library folders for changes.** Turn it off for manual-only scanning.
- **Start with Windows.** Starts at sign-in in the tray, with no window.

A full check also runs at startup, after the PC wakes from sleep, and every 6 hours. If a library drive is disconnected,
its tracks are kept until it comes back.

## Where data is stored

Everything lives in `%LOCALAPPDATA%\PhoneFiller`:

| File | Contents |
| --- | --- |
| `library.db` | The SQLite library index and transfer journal |
| `settings.json` | Settings, phone folders and profiles |
| `settings.json.bak` | The previous save, used automatically if `settings.json` is ever damaged |
| `platform-tools\` | adb, if downloaded through the app (used in preference to an `adb.exe` on PATH) |
| `phonefiller.log` | The main app's log: transfers and background errors |
| `quicksend.log` | Log of right-click sends |

To experiment without touching your real data, set the `PHONEFILLER_DATA` environment variable to another folder before
launching.

## Project layout

```
src/PhoneFiller.Core/          All logic, no UI; unit tested
  Library/                     Tag reading, incremental scanner, folder watcher, SQLite index
  Device/                      ADB wire-protocol client, adb.exe helper, protected-folder safety guard
  Selection/                   Random selection engine, right-click send planning
  Transfer/                    Journaled, resumable transfer engine
  Settings/                    JSON settings and profiles
src/PhoneFiller.App/           WPF app (MVVM): pages, tray icon, Explorer integration
tests/PhoneFiller.Core.Tests/  xUnit tests, including an in-memory fake phone
tools/make-icon.ps1            Generates the app icon
```

Phone Filler talks to the adb server directly over its socket protocol, which gives exact byte-level progress. It uses
`adb.exe` only to start the server and to pair or connect over WiFi. Each file is copied as `name.partial`, its size is
checked, and it is then renamed into place, so an interrupted copy never looks like a finished song.

Run the tests with:

```powershell
dotnet test
```

## Known limitations

- **Not yet verified on a real phone:**
  - folder browsing
  - transfer speed
  - detecting a disconnect mid-copy
  - free-space reading
  - WiFi: QR and code pairing, automatic reconnect, and the USB → WiFi switch
  - whether new songs appear in the phone's music player right away

  Reports are welcome.
- Windows only.
- ADB only (no MTP). The phone needs USB debugging turned on.
- The Explorer entries use the classic context menu, so on Windows 11 they are under "Show more options".

## Versioning

Phone Filler uses [semantic versioning](https://semver.org/), `MAJOR.MINOR.PATCH`, kept in one place: `<Version>` in
`Directory.Build.props`. The app shows it in its title bar and on the Settings page, and it is in the exe's file properties.

- **PATCH** (0.1.0 → 0.1.1): bug fixes and small tweaks that add nothing new
- **MINOR** (0.1.1 → 0.2.0): new features or settings; PATCH goes back to 0
- **MAJOR** (0.x → 1.0.0): changes that break existing `settings.json` or library database files. It stays at 0 until the
  app is considered stable.

Every commit that changes app code (anything under `src/`) bumps the version, and each new version is tagged `vX.Y.Z`. Two
git hooks in `.githooks/` do the checking and tagging; turn them on once per clone:

```bash
git config core.hooksPath .githooks   # pre-commit: refuse code changes without a version bump
git config push.followTags true       # post-commit tags vX.Y.Z; this pushes the tags too
```

Docs-only and test-only commits don't need a bump.

## License

[MIT](LICENSE)
