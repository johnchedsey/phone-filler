# Phone Filler

Windows desktop app that indexes a large PC music library (50k+ tracks, mixed formats) and fills an Android phone with a
**random selection** of it, over USB or WiFi. Options include:
- include or exclude genres
- guarantee N tracks from chosen artists ("quotas")
- whole-album mode
- a data cap (e.g. 50 GB)
- a progress bar
- resume after a broken transfer
- sortable and searchable library views

## Decisions made with the user (don't change without asking)
- **Transport: ADB only** (no MTP). The phone needs USB debugging enabled once. WiFi uses Android 11+ Wireless debugging
  (`adb pair` / `adb connect`).
- **Stack:** C# / .NET 10 (LTS), WPF, MVVM via CommunityToolkit.Mvvm.
- **Protected folders** (one or more per phone, `DeviceSettings.ProtectedFolders`) hold long-term music. The app scans
  them, **never modifies them**, and skips any library track already in one. They show a 🔒 in the UI.
  - Their files were copied from this PC library, so a duplicate is matched on **filename + file size**.
    A numbered copy the app made for a clashing name ("Song (2).mp3") also matches as "Song.mp3" with its own size.
  - Fallback match: a normalized `artist|title` guessed from the phone path.
  - **Unlocked files and folders** (`DeviceSettings.UnlockedFolders`): the user can unlock these *inside* a protected folder to rename,
    move, delete and add folders there by hand on the Phone page (the unlocked folder itself included; single files since v0.13.1). Decided 2026-12-26:
    an unlock is **only for changes by hand**. Replace still keeps them, their songs still count as on the phone, and
    nothing is sent there. It lasts until the user locks it again. The list holds plain
    paths and doesn't say which are files.
  - Settings from before v0.4 had one `ProtectedFolder`; it is still read (`LegacyProtectedFolder`) but not written.
- **Target folder** receives the random picks. **Every run asks**: Replace (clear the target, then refill) or Add (top up and
  skip duplicates). The choice resets after each successful run.
  - A protected folder **may sit inside the target** (the user's setup: target `Music`, protected `Music/!Music`). Replace
    then deletes everything in the target except the protected folders (`TransferEngine.ClearTargetAsync` walks down only
    the folders that lead to one). The target itself may not be, or be inside, a protected folder.
- **The transfer queue has three parts, in this order** (also the sending order; `TrackSource`):
  1. **Picked**: added by hand from the Library ("Add to transfer queue"). They ignore the genre filter. They may exceed
     Max data (with a warning, and then nothing is added after them) but never the phone's free space.
  2. **Artist**: "Songs from specific artists", always single tracks (whole-album mode is only for the random
     part), one "[5] songs from <artist>" line each. Picked tracks count
     towards the number. The list is emptied when a transfer completes (also a resumed one), so the next run starts
     fresh; not after an interruption or a "Send to phone". Profiles keep their own list. Artists are found by typing (`Library/ArtistCatalog`) or added with "🎲 Random artist", which
     obeys the Transfer genre filter.
  3. **Random**: fills the rest. Reroll changes only this part; the artist tracks have their own seed and a
     "Reroll artist songs" button.
     - **Song length** (`LengthFilter`, min and max as `hh.mm.ss`, saved in profiles) limits only this part, and
       only single tracks. Tracks of unknown length are left out while a limit is set. **It doesn't apply to whole
       albums** (the user's decision): they are sent complete, and the boxes are greyed out.
- **The random part is purely random** (no "recently sent" weighting). Both seeds are shown so a run can be reproduced.
- **Two separate genre filters.** The Library's only changes what is shown there (`AppSettings.LibraryIncludeGenres` /
  `LibraryExcludeGenres`). The Transfer page's decides the artist and random tracks (`Current`, saved in profiles).
- **Explorer right-click menu: classic menu only.** The user chose this over the Windows 11 top-level menu, which needs a
  signed sparse package plus an in-proc COM DLL.
  - "Send to phone" appears on audio files and "Send album to phone" on folders (folders are searched recursively).
  - Because classic verbs can't change their label by selection count, there is one wording for one file or many.
  - Quick sends go to the **target folder**. They skip tracks already in the protected or target folder and never overwrite.

- **Managing files on the phone (Phone page) works only inside the target folder**; everywhere else is browse-only (except
  "New folder here", needed to create a target). Deletes are permanent, after a prompt with counts and size (default No).
  No trash folder: the user chose this on 2026-12-24.

- **The Library's Artists list, the Transfer page's artist search and "🎲 Random artist" go by the Artist tag**, not Album Artist (`Track.ListArtist`; the album artist only when
  Artist is empty). Clicking a name in the Library shows exactly the tracks it counts. An artist line on the Transfer page
  still draws from tracks where either tag matches (`Track.MatchesArtist`).

- **The library keeps itself up to date.** The app runs in the tray and starts with Windows (with a toggle in Settings).
  Changes are reported only by a quiet status line on the Library page ("Updated 2 min ago: 14 added, 3 removed"),
  with no pop-ups.

## Versioning
`<Version>` in `Directory.Build.props` is the single source of truth (semver, `MAJOR.MINOR.PATCH`). Every project inherits
it. `Core/AppVersion.Current` reads it at runtime for the title bar and the Settings page, and it becomes the exe's
file/product version.
- **Every commit that changes anything under `src/` must bump it in the same commit.**
  - PATCH: fixes and tweaks.
  - MINOR: new features or settings (resets PATCH).
  - MAJOR: only for breaking `settings.json` or database format changes; it stays 0 until 1.0.
  - Docs-only and tests-only commits don't bump.
- `.githooks/pre-commit` enforces this and `.githooks/post-commit` tags the commit `vX.Y.Z`. This needs
  `git config core.hooksPath .githooks`; `push.followTags` pushes the tags.
- Commit subjects end with the version, e.g. `Add tray icon (v0.2.0)`, as in the user's other projects.

## Commands
```
dotnet build                                   # whole solution
dotnet test                                    # Core unit tests (xUnit)
dotnet run --project src/PhoneFiller.App       # run the app
dotnet publish src/PhoneFiller.App -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o publish
```
- PowerShell sessions opened before the SDK was installed need PATH refreshed:
  `$env:Path = [Environment]::GetEnvironmentVariable('Path','Machine') + ';' + [Environment]::GetEnvironmentVariable('Path','User')`.
- If a WPF build fails with "MainWindow.g.cs could not be found", delete `src/PhoneFiller.App/obj` and rebuild.
- To test against a throwaway library, set `PHONEFILLER_DATA=<folder>` before launching. The app then uses that folder
  instead of `%LOCALAPPDATA%\PhoneFiller`, and it does not touch the start-with-Windows Run key on startup. It also gets its
  own single-instance mutex and pipe, so a test copy can run next to the user's real one (in the tray).
- Only one main instance runs per user. Before republishing, check that `publish\PhoneFiller.exe` isn't running (it may
  be in the tray), because a running exe can't be overwritten.

## Layout
- `src/PhoneFiller.Core/`: all logic, no WPF references, unit-testable.
  - `Library/`
    - `Track`, `GenreUtil`/`GenreFilter`, `PathTags` (track-number stripping, fuzzy keys).
    - `TagReader`: TagLibSharp, with a fallback that takes `Artist/Album/NN - Title` from the folder layout.
    - `LibraryScanner`: incremental; rereads a file only when its size or mtime changed; parallel tag reads; batched writes.
      - `ScanAsync` (full) never removes tracks under a root that is offline right now; it does remove tracks under a root
        that was dropped from settings.
      - `ScanPathsAsync` is the targeted rescan for watcher events. It handles files, whole folders (copied in, renamed or
        deleted) and vanished paths. A file still being written (it can't be opened with `FileShare.Read`) is returned as
        deferred.
    - `LibraryWatcher`: one `FileSystemWatcher` per root. It debounces events (5 s quiet, 60 s at most) and asks for a full
      scan on buffer overflow or when a missing root appears again (checked every 30 s).
    - `LibraryService`: owns the watcher and serializes every scan (manual, watcher, catch-up at start, every 6 h, after
      wake) through one gate. Deferred files are retried for up to 10 minutes. With watching off, only startup and manual
      scans run. Scan errors are logged (`AppLog`); a change batch that fails triggers a full scan so it isn't lost.
    - `LibraryDb`. `LoadStampsUnder` uses a range query (`path >= 'X\' AND path < 'X]'`) rather than `LIKE`, because paths
      can contain `_` and `%`.
  - `Storage/Database`: the single SQLite file (WAL, private cache). Tables `tracks`, `jobs`, `job_items`.
    `PRAGMA user_version` = `Database.SchemaVersion` (1); add schema changes as steps in `Migrate`.
    `tracks` has no index besides its path: filtering and sorting happen in memory.
  - `AppLog`: the main app's `<DataDir>\phonefiller.log` (about 2 MB, one `.1`). Off until `AppLog.Start`.
  - `Device/`
    - `IDeviceClient`: everything that touches the phone.
    - `AdbClient`: **our own** client for the adb server's wire protocol (tcp 5037). It speaks host services, `shell:`,
      and the sync protocol (SEND/DATA/DONE with byte progress, STAT). No third-party adb library is used.
      - Listings end with a marker (`ShellOutput`): `__RC=<exit code>`, or `__NODIR` for a missing folder (→ empty). A
        missing marker (cut off) or a non-zero code throws, so a failed listing never looks like an empty folder.
      - `MoveAsync` never overwrites (`[ -e dst ]` → `DestinationExistsException`).
      - `GetHardwareIdAsync` caches only `ro.serialno` (retried 3×); fallbacks are per call, and a WiFi serial is never
        used as an id.
    - `AdbCli` (behind `IAdbCli`, so tests can fake it): runs `adb.exe` for start-server; `AdbCommands` adds pair,
      connect, disconnect and `mdns services`. `RunAsync` returns `(-1, "timed out")` on its own timeout instead of throwing.
    - `WifiSetup`: the WiFi steps, UI-free and tested with `FakeAdbCli`.
      - **QR pairing**: `PairingQr` builds `WIFI:T:ADB;S:<name>;P:<password>;;`. After the phone scans it, the phone
        advertises `_adb-tls-pairing._tcp` under that name; then `adb pair <addr> <password>`.
      - **Code pairing**: looks up the address from mDNS when it is left empty.
      - `ConnectAfterPairingAsync` waits for adb's own mDNS auto-connect, or connects to `_adb-tls-connect._tcp` itself.
      - `ReconnectAsync` / `ReconnectTargets`: phones in `AppSettings.PairedPhones`, at their advertised port, else their
        last address.
      - `SwitchUsbToWifiAsync`: reads the IP via `ip -f inet addr show wlan0`, then `adb -s <usb> tcpip 5555` + connect.
      - Phones' mDNS names are `adb-<ro.serialno>-<random>`, and ro.serialno is our hardware id (`WifiNames`).
      - `AdbOutput` turns adb output into plain-English messages.
    - `AdbLocator`: finds adb (setting → `%LOCALAPPDATA%\PhoneFiller\platform-tools` → PATH → Android SDK), or downloads
      Google's platform-tools zip. Our copy beats PATH because an old adb there may lack `pair`/`mdns`. `IAdbCli.RunAsync`
      takes an argument list (`ProcessStartInfo.ArgumentList`).
    - `SafeDeviceClient`: decorator that refuses any write inside a protected folder, any delete or move-away of, inside
      or above one, any delete of a storage root (`RemotePath.IsStorageRoot`, including `/storage/emulated/10` and SD card
      roots), and any path with a `.` or `..` segment (the phone's shell would resolve it; `Normalize` doesn't).
      Its optional `unlockedFolders` is only for the Phone page (`MainViewModel.ManualDeviceFor`); `DeviceFor`, the transfers'
      client, leaves it out, so a transfer can't write to an unlocked folder.
    - `ProtectedPaths`: `Covering`, `Inside`, `ContainsProtected` for a set of protected folders. `Locking` is `Covering` minus
      the unlocked folders: use it only for changes by hand. Unlocked folders match by exact name (protected ones ignore
      spaces around names), and a protected folder nested in an unlocked one stays locked.
    - `PhoneFileManager`: rename, move and delete for the Phone page. `BlockedReason` is the single rule (strictly inside the
      target; not in, equal to or containing a protected folder, except in an unlocked one); a batch with a refused item is refused whole. Holds the
      `DeviceLease`, has timeouts, never overwrites, and stops the batch if the phone is gone (`NotTried`). A rename that only
      changes case or accents goes through a temporary name, because Android sees both names as the same file.
      Renaming an unlocked folder allows its new name for that one call (`SafeDeviceClient.AlsoUnlocking`). `RunManageAsync`
      then updates the unlocked list: it follows a rename, and forgets a folder that was deleted or moved.
    - `DeviceIndex`: dedup keys for one or more phone folders. `LoadAsync` indexes the target and the protected folders,
      leaving nested protected files out of the target index (so Replace doesn't count them as freed space).
    - `RemotePath`: normalizes `/sdcard` and other aliases, does case-insensitive containment checks, sanitizes names.
      - A space at the end of a name is kept ("Live " and "Live" are two folders). Only `ProtectedPaths` ignores it, so
        both count as protected.
      - Comparisons ignore how accents are encoded (`Compose`, NFC), as Android does. Paths sent to the phone keep their
        own spelling. Use `IsSame`/`IsSameOrInside` rather than comparing strings.
      - `SanitizeSegment` shortens names to 120 characters and 240 UTF-8 bytes (Android allows 255 bytes).
      - `VolumeOf` gives the volume to read free space from: the target may be on an SD card.
  - `Selection/SelectionEngine`: a pure function (request → plan). It takes `Picked` tracks first (limited by `SpaceBytes`,
    not `CapBytes`), then filters, builds units (track or album, with album genre = majority genre), fills artist quotas
    (`ArtistSeed`), then shuffles with the seed and fills up to the cap. Phone paths are
    `<target>/<AlbumArtist>/<Album>/<file>`, made unique. Candidates are taken in path order, so a seed reproduces a run
    for the same library and phone contents whatever order the database returns.
  - `Selection/TransferQueue`: the picked tracks' PC paths, saved to `<DataDir>\queue.json` on every change. Sent picks are
    removed only when a job **completes** (`TransferViewModel.RunJobAsync`, also for resumed jobs): after an interrupted
    Replace, a new Replace run would delete what was sent and needs those picks again.
  - `Selection/PlanStamp`: what a preview was built from (hardware id, target, protected set, mode, whether the phone was
    read). Start runs a plan only if `CannotStartReason(now)` is null; a preview made without a phone never runs.
  - `Transfer/`
    - `TransferJournal`: the job and its file list are persisted **before** any byte is sent.
    - `TransferEngine`:
      - Refuses (`TransferOutcome.Refused`, journal untouched) a job whose `DeviceId` isn't the connected phone's hardware
        id, or whose phone's lease is held.
      - `DeviceLease`: one writer per phone across processes (main app and quick-send), an exclusive lock file
        `<DataDir>\locks\phone-<hash>.lock`. The resume banner hides while a phone's lease is held.
      - Pushes each file to `name.partial`, checks its size, then `mv`s it to the final name (never over an existing file).
      - A watchdog abandons a push with no bytes for `StallTimeout` (30 s); shell/sync requests have timeouts too.
      - Resume skips finished items and treats a final file of the right size as done.
      - Detects a disconnect by re-listing devices.
      - `ConnectionPicker`: when the phone is connected over both USB and WiFi, times them (`MeasureSpeedAsync`, 2 MB into
        the phone's `/dev/null`) and uses the faster one. It never assumes USB wins: the user's bad cable ran at 0.28 MB/s.
        Checked between files: at the start, when another connection appears (looks every 10 s), and every 5 minutes.
        If the connection in use is lost, the job carries on over the other one. Only connections with the job's hardware id
        count. Jobs with under 20 MB left skip the test. `TransferEngine.Serial` is the connection in use; the header's
        Phone list doesn't follow it.
      - A full phone stops the job as `Interrupted` (`PhoneFullException`), so the rest can be resumed after freeing space.
      - Retries a failed file up to 3 times; a file that fails for good has its `.partial` removed.
      - Sends each file at its current size, so one re-tagged after the preview still goes through.
      - `RequestMediaScanAsync` and `DiscardAsync` (finds leftover partials with one listing).
  - `Settings/AppSettings`: JSON. Phone folders are stored per **hardware id** (`ro.serialno`), so they survive switching
    between USB and WiFi. Also holds filter profiles.
    - `SettingsStore.Save` writes `.tmp` with write-through and swaps it in with `File.Replace`, keeping the previous file
      as `settings.json.bak` (unless that file is damaged: then the good backup is kept).
    - `LoadDetailed` reports `Ok`/`Missing`/`RestoredFromBackup`/`Unreadable`. A damaged file is copied to `.bad` and the
      `.bak` is used. On `Unreadable` the App asks (defaults or quit) **before** anything saves, because defaults forget
      the protected folders.
    - `ValidateFolders` also refuses `Android/…` and the top-level system folders (`AppSettings.SystemFolders`: DCIM,
      Pictures, Download, …; not Music) as targets.
- `src/PhoneFiller.App/`: WPF shell. `MainViewModel` owns the services, the artist quotas, device polling
  (every 3 s), and the resume banner. Pages: `Views/LibraryView`, `TransferView`, `DeviceView`, `SettingsView`, each with a
  matching `ViewModels/*ViewModel`.
  - WiFi auto-reconnect (`MainViewModel.TryReconnectWifiAsync`) runs from device polling when no phone is ready, at most
    every 20 s and only while the window is open. A manual Disconnect pauses it until a phone connects. Right-click sends
    (`QuickSendViewModel`) also try a reconnect before reporting "no phone". Any phone that connects over WiFi is added
    to `PairedPhones`.
  - The Phone page's WiFi card is three steps (`DeviceView.xaml`): the QR code (QRCoder, MIT), plus expanders for code
    pairing and manual connect, and a separate "Switch from USB to Wi-Fi" card.
  - `DeviceViewModel.Manage.cs` drives those actions. It captures phone, target and rows before any prompt, and drops the
    Transfer preview afterwards (`OnPhoneFilesChanged`).
  - The Phone page's right-hand panel can be hidden (`ToggleInfoPanel`); the choice is saved in `AppSettings.ShowPhoneInfoPanel`.
  - `MainViewModel` also owns the `LibraryService`. While the window is hidden, device polling stops and library changes only
    mark the view dirty; it reloads when the window is shown again.
  - Device selection (`OnDeviceSelectedAsync`) clears the previous phone's folders at once and drops stale results with a
    generation counter. Transfers don't use the selection's guard: `TransferViewModel.CreateEngine(job.DeviceId)` builds
    an engine guarded by **that phone's** protected folders from settings (`MainViewModel.DeviceFor`/`ProtectedFor`).
  - A change of `HardwareId`, `TargetFolder` or `ProtectedFolders`, or of Add/Replace, invalidates the Transfer page's preview.
  - `GenreFilterList` + `Views/GenreFilterView` are one genre list; the Library and Transfer view models each own one.
  - `TransferViewModel.QueueRows` is what the queue grid shows: always the picks, plus the preview's artist and random
    tracks. During a run it keeps showing the queue being sent. A change made while a preview is being built
    (`_inputsVersion`) discards that preview.
  - The Transfer page is disabled until Add or Replace is chosen (`TargetModeChosen`, `CanEditQueue`), so it locks again
    after each successful run. Pause/Stop must stay enabled: a resumed job runs without a choice.
  - "Remove selected" and "Clear queue" act on every row, not just picks. Removed tracks (`_removed`) aren't drawn again
    until the queue is cleared or sent.
  - Undo (`_undo`) takes back one queue change at a time: call `PushUndo` before every change the user makes to the queue.
    `InvalidatePlan` (settings changed) strips the remembered plans, because they no longer hold; `DropPlan` doesn't.
    The history is cleared when a job runs.
  - Edits to the queue never empty it. Adding or removing a track, or removing an artist, changes the plan in place
    (`EditPlan`, `DrawParts.None`: nothing new is drawn). "Add artist songs to queue" uses `DrawParts.Artists` (keeps the
    random tracks, adds none). Other artist-list changes only show a reminder. Each artist's draw is seeded separately
    (`SelectionEngine.SeedFor`), so the other artists keep their tracks. Changing Max data, the random fill type,
    the song length or the genre filter leaves the queue as it is too (`OnFillSettingsChanged`): they only affect the next fill. Only phone,
    folder and Add/Replace changes invalidate the plan.
  - `LibraryViewModel.Refresh` filters and sorts on the thread pool; only the newest result is shown.
- **Tray and lifetime** (`App.xaml.cs`, `Tray/TrayIcon.cs`, `SingleInstance.cs`, `StartupRegistration.cs`):
  - `ShutdownMode=OnExplicitShutdown`. Closing the main window hides it to the tray (a one-time balloon, `TrayHintShown`).
    Only tray **Quit** exits, after confirming if a transfer is running.
  - The tray icon is a WinForms `NotifyIcon`. The csproj sets `UseWindowsForms` but removes the `System.Windows.Forms` and
    `System.Drawing` global usings, because they clash with WPF names.
  - Single instance: mutex `Local\PhoneFiller.Main` and pipe `PhoneFiller.Main.<user>` (current-user-only pipes). A second launch (or the quick-send
    window's "Open Phone Filler") sends `show`. A second `--background` launch just exits.
  - `--background` starts with only the tray icon. "Start with Windows" writes HKCU `...\CurrentVersion\Run\PhoneFiller =
    "<exe>" --background`. On first run it is registered (the default the user chose); after that, the entry is kept
    pointing at whichever exe ran. **This is skipped when `PHONEFILLER_DATA` is set**, so test runs don't take over the
    login entry. The Settings checkbox still writes it explicitly.
- `src/PhoneFiller.App/QuickSend/`: the Explorer context menu.
  - `ExplorerIntegration` writes the HKCU registry entries (`SystemFileAssociations\.<ext>\shell\PhoneFiller.SendToPhone`,
    `Directory\shell\PhoneFiller.SendAlbumToPhone`, `MultiSelectModel=Player`). Command: `PhoneFiller.exe --send "%1"`.
  - Explorer starts **one process per selected item**. `QuickSendIpc` resolves this: the first process takes the mutex
    `Local\PhoneFiller.QuickSend` and serves the pipe `PhoneFiller.QuickSend.<user>`; the others forward their path and
    exit. The collector waits 800 ms after the last path arrives, then sends everything as one journaled job. It keeps
    collecting while its window is open, also after an error or a finished send. With
    `PHONEFILLER_DATA` set, these names get the same test suffix as `SingleInstance`.
  - `QuickSendWindow`/`QuickSendViewModel` show a small progress window. Diagnostics are appended to
    `<DataDir>\quicksend.log`.
  - Planning lives in Core: `Selection/QuickSend` (`ExpandPaths`, `Plan`).
  - CLI switches: `--register-explorer` / `--unregister-explorer`. The Settings page also has Add/Remove buttons. The
    registered exe path is whatever exe ran the registration, so re-register after moving or republishing elsewhere.
  - To test without right-clicking:
    `(New-Object -ComObject Shell.Application).Namespace($dir).Items().InvokeVerbEx('PhoneFiller.SendToPhone')`
    exercises the real multi-select path.
- `src/PhoneFiller.App/Assets/app.ico` is generated by `tools/make-icon.ps1` (drawn per size, ICO with PNG entries).
- `tests/PhoneFiller.Core.Tests/`: `FakeDeviceClient` (an in-memory phone that can simulate a pulled cable) plus tests for
  selection, transfer/resume, path rules, settings, and the scanner.

## Safety rules (must hold)
- Never write to, delete from or rename anything inside a protected folder. The one exception is what the user does by hand on
  the Phone page with a file or folder they unlocked; Replace and transfers never get it. All phone access goes through
  `SafeDeviceClient`; don't bypass it with raw `ShellAsync` mutations.
- Refuse a target that is, or is inside, a protected folder (`AppSettings.ValidateFolders`), and refuse storage roots as
  targets. Protected folders inside the target are allowed.
- Replace mode deletes only inside the target folder, keeps every protected folder in it, and runs only after a
  confirmation dialog that names the kept folders. Resuming a Replace whose clear hadn't finished asks again. Planned paths never land inside a protected folder
  (`SelectionEngine.BuildRemotePath` renames a clashing artist or album folder with " (2)").
- A plan runs only on the phone, folders and mode it was previewed for, and only if the preview read the phone
  (`PlanStamp`). The final rename never overwrites.
- A damaged `settings.json` is never silently replaced by defaults (that would forget the protected folders).

## Conventions
- **On-screen wording** (agreed with the user 2026-12-27). Some names in the code differ from the words on screen:

  | On screen | In the code and this file |
  |---|---|
  | destination folder | target folder (`TargetFolder`) |
  | size limit | Max data, cap (`CapGb`) |
  | Fill queue | Preview (`PreviewCommand`) |
  | songs | tracks |
  | Wi-Fi | WiFi |

  - Say what the user can do or what happened, in full sentences. Don't explain how the app works, and don't use capitals
    for emphasis, "(s)", or internal words such as "eligible", "quota" or "cap".
  - Use `Wording.Count(n, "song")` for counts, so one item reads "1 song".
  - `TransferOutcome.Message` says why a transfer stopped, not that it can be resumed; the caller adds that.
- Use async I/O and never block the UI thread. Heavy work (tag scan, planning) runs via `Task.Run`.
  - **Transfers too:** both view models run `TransferEngine.RunAsync` inside `Task.Run`, and `AdbClient.PushFileAsync`
    uses `ConfigureAwait(false)`. When the per-64 KB awaits resumed on the WPF thread, WiFi pushes ran at about 0.55 MB/s
    instead of 3.6 MB/s.
- Library right-click **Send to phone** (`TransferViewModel.SendTracksAsync`): **Add only**, never Replace. It plans with
  `QuickSend.Plan` (skips tracks in a protected folder or the target, never overwrites), journals the job and runs it through
  `RunJobAsync(resetTargetChoice: false)`, so the Transfer page's Replace/Add choice is left alone. The menu label shows
  the selection count and, when greyed out, why (`SendBlockedReason`); it's set in `LibraryView.Grid_ContextMenuOpening`.
  Progress and the result show in a strip under the grid. More than 100 tracks asks for confirmation first.
- **Colours** live only in `Themes/Light.xaml` and `Themes/Dark.xaml` (same keys in both). Use them with `DynamicResource`, never a
  literal colour or `StaticResource`, or the control won't follow a theme change. `Themes/Controls.xaml` replaces the WPF
  templates that have fixed light colours; a new kind of control needs a look in dark mode. `ThemeManager` swaps the
  dictionaries and the title bars, and follows Windows for `AppTheme.System` (the default). The pairing QR code keeps a white
  background, or phones can't scan it. Message boxes and the tray menu are drawn by Windows and stay light.
- **Accessibility (WCAG 2.2 AA)**: text needs 4.5:1; control borders, icons and the focus ring need 3:1. `ThemeContrastTests`
  checks the colour pairs in both themes, so add a new pair there. Every action needs a keyboard way.
  - `KeyboardSupport`: Tab leaves a `DataGrid` instead of walking its cells; a button that greys out while it works gets the
    focus back; `KeepPlace` (call it before replacing a grid's rows) and `FocusRow` stop focus being lost after a refresh.
  - The focus rings are in `Themes/Controls.xaml`. A local style for a list row or list must be `BasedOn` the implicit one,
    or it loses them.
  - `DockPanel` puts right- and bottom-docked controls first in the markup, so Tab would visit them first: set
    `KeyboardNavigation.TabNavigation="Local"` and `TabIndex`.
  - Boxes without a linked label, symbol-only buttons and rows bound to objects need `AutomationProperties.Name`.
- Library grid with 50k+ rows:
  - Sorting is done in the VM with LINQ (`LibraryView.Grid_Sorting` sets `e.Handled`); WPF's own sorting is too slow.
  - Row virtualization stays on.
  - Columns can be hidden from the **Columns ▾** button or by right-clicking a column heading (`Views/ColumnChooser`,
    shared with the Transfer page's queue grid, which saves to `HiddenQueueColumns`).
    Hidden columns are saved in `AppSettings.HiddenLibraryColumns`, keyed by each column's `SortMemberPath`, so a new
    column needs a unique one. At least one column always stays visible.
  - Double-clicking the line between two headings, or "Fit … column" in the right-click menu, fits a column to its longest
    entry (`Views/ColumnFitter`, both grids). It looks at every row, not just those on screen, and sets a fixed width.
  - A grid's `MouseDoubleClick` also fires for its headings and scroll bars: check for a `DataGridRow` (`VisualTree.Ancestor`).
  - **Column virtualization is off and columns have fixed widths.** With a star column, or with column virtualization on,
    the grid rendered squashed or blank.
- Never scroll or lay out a list inside its collection's `CollectionChanged`; post it at `Background` priority
  (`TransferView.ScrollLogToEnd`). In v0.9.1 this crashed the app at the start of a Replace, when several log lines came at
  once. `App.OnUnhandled` shows one error box at a time for the same reason (nested boxes overflowed the stack).
- WPF projects lack `System.IO` in implicit usings; see `src/PhoneFiller.App/GlobalUsings.cs`.
- Phone paths always use `/`. Sanitize every segment with `RemotePath.SanitizeSegment`, because Android shared storage
  rejects `: * ? " < > | \`.

## Status / not yet verified on a real phone
v1 was built 2026-12-19. All unit tests pass. The UI has been exercised on a synthetic library of 57k tracks. The adb
download and server start have been tested, along with device listing over the wire protocol (no phone attached). **Still to
verify on hardware:**
- disconnect detection while a push is in flight
- the WiFi flow: code pairing with the address found automatically, auto-connect after pairing, and USB → WiFi
- whether `MEDIA_SCANNER_SCAN_FILE` on a directory makes new files appear in the phone's player

Known limit: sync STAT v1 reports sizes as 32-bit, which is fine for audio files.

Library watching, tray, single instance, `--background` and the Run-key toggle were tested by hand on 2026-12-19 with a
temp library. The user confirmed that tray-menu **Quit** works.

QR pairing worked on the user's phone on 2026-12-19, so the `phonefiller-…` service name is accepted. Scanning with the
Camera app instead fails with "incorrect Wi-Fi password" (it reads the code as a WiFi network); the Phone page warns about this.

Verified on the user's Pixel 7 Pro over WiFi (2026-12-19): folder browsing (toybox `find`/`stat`), `stat -f` free space,
auto-reconnect on app start, and a real push (Library **Send to phone**, v0.5.0: sync SEND to `.partial`, size check, `mv`).
WiFi push speed (v0.5.1, 5 GHz): about 3.6 MB/s through the app; Google's `adb push` gets about 4.8 MB/s on the same link.
