# Architecture

How OpenCfDrive turns an rclone remote into a cloud drive, and the rules the
code relies on. Many of them come from bugs, so read this before changing the
sync engine.

- [Overview](#overview)
- [The namespace model](#the-namespace-model)
- [Invariants](#invariants)
- [Detecting conflicts](#detecting-conflicts)
- [What tells a change](#what-tells-a-change)
- [Expected behaviour, not bugs](#expected-behaviour-not-bugs)
- [Why .NET and Explorer sometimes disagree on placeholder state](#why-net-and-explorer-sometimes-disagree-on-placeholder-state)

## Overview

OpenCfDrive is a sync client built on the Windows Cloud Files API (`cfapi`, the
API OneDrive uses, and the "Cf" in the name). It talks to the server only
through the [rclone Remote Control API](https://rclone.org/rc/), so it works
with any backend rclone supports.

```
Explorer, other programs
      │  list, open, save, rename, delete
      ▼
Cloud Files driver (built into Windows)
      │  callbacks and notifications
      ▼
OpenCfDrive.Service ──── HTTP ────► rclone rcd ────► your remote
      │        ▲
      │        └──── named pipe: status, stop, sync, watch ──── OpenCfDrive.exe (the app)
      ▼
SQLite state in %LOCALAPPDATA%\OpenCfDrive\state
```

- **`OpenCfDrive.Service`** registers the drive folder as a sync root, answers
  the Cloud Files callbacks (listing folders, downloading file data,
  acknowledging deletes and renames), watches the folder for local changes,
  and runs the background sync. It starts and supervises its own `rclone rcd`,
  unless the user runs one.
- **`OpenCfDrive.App`** is the notification area app. It edits the settings,
  starts and stops the service, shows its status and asks it to sync now
  over a named pipe, and updates itself. It starts the service again when it
  crashes, at most three times an hour. It tells a crash by the exit code
  (`ServiceRestarts`): a negative one, except -1 (what `Process.Kill` gives,
  as for the installer's `--stop`) and Ctrl+C's 0xC000013A. Its icon shows the drive's state,
  which the service sends over the same pipe as it changes (see
  [The notification area icon](#the-notification-area-icon)).
- **`OpenCfDrive.Core`** holds everything shared: the interop, the sync
  engine, the rclone clients, the store and the settings.

The provider behaviour is modelled on Microsoft's
[CloudMirror sample](https://github.com/microsoft/Windows-classic-samples/tree/main/Samples/CloudMirror),
the reference cfapi provider. Syncing behaves like Nextcloud's and OneDrive's
clients, and where a rule is copied from Nextcloud the text says so. Unlike
CloudMirror, which creates the whole namespace up front, OpenCfDrive fills each
folder on demand.

## The namespace model

- The remote is the source of truth, read one folder at a time, the first
  time each folder is opened. Nothing is crawled.
- A folder once listed stays fully populated until the poll interval passes.
  The background sync keeps it current: a folder that holds anything local is
  listed by its runs, every run while it changes and less and less often
  while it does not; an online-only folder (nothing downloaded or kept in it)
  is not re-listed - it is left for the next time it is opened, and once it is
  older than the poll interval it is marked for on-demand population again.
  Sync runs happen at start, right after the server is back, and on request.
- Local changes are recorded from the Cloud Files notifications and a file
  watcher, and sent to the server in one plan per sync run, which starts a
  second after the last change.
- When the server can't be reached, the drive is offline. It serves what is
  local and keeps local changes until the server answers.

The invariants below spell out how.

## Invariants

- **The remote is the source of truth, read one folder at a time.** Nothing is
  crawled. The first enumeration of a folder by another process (Explorer,
  `dir`, file dialogs) raises `FETCH_PLACEHOLDERS` (population policy `FULL`),
  and `SyncRootConnection` answers it from a live, non-recursive
  `operations/list` of that one directory. It hands out every server entry
  that has no placeholder on disk, including known items whose placeholder is
  gone (after unregistering and registering again, for instance). The
  exceptions are an item the user deleted, moved or renamed whose change has
  not reached the server yet, and a new local file not uploaded yet where the
  server has one of its own (its upload keeps both). A server folder found on
  disk as a plain folder (unregistering leaves them so) is converted back into
  a placeholder with on-demand population, so it is listed when opened. The
  callback must always be completed. An unanswered request blocks the shell
  until cfapi gives up after 60 s with `ERROR_CLOUD_FILE_REQUEST_TIMEOUT`.
  The new items' rows are written to the state database in one transaction
  before the answer, and the database is kept as Nextcloud keeps its journal:
  WAL, with `synchronous=NORMAL`. A commit per row, each flushed to disk, made
  a folder of 10,000 files take 37 s to open; it now takes about 3 s, most of
  it Windows taking the placeholders.
- **Listed folders stay listed; the background sync keeps them current.** The
  answer sets `CF_OPERATION_TRANSFER_PLACEHOLDERS_FLAG_DISABLE_ON_DEMAND_POPULATION`
  and the folder stays fully populated, as Nextcloud's and OneDrive's folders
  do. Windows lists it from disk from then on, and Explorer shows it as
  available: a folder not fully populated carries `OFFLINE` and
  `RECALL_ON_DATA_ACCESS`, which is the cloud icon. A fully populated folder is
  also what the platform needs before it lets a new name be created there; in
  a "partially populated" one it asks again and again until the create fails
  with `ERROR_CANT_RESOLVE_FILENAME`. Server changes in listed folders come from
  the background sync (`SyncScheduler`, copied from Nextcloud's sync runs): one
  run at start, one every 30 s (Nextcloud's `remotePollInterval`;
  `OPENCFDRIVE_REMOTE_POLL_SECONDS` overrides it), one right after the server
  is back, and one on the service's `sync` control request. A run first sends
  the deletes and renames kept from an offline spell, then lists the listed
  folders (the platform keeps that state on disk) one at a time, parents
  first, never recursively. Not all of them at every run. Nextcloud asks its
  server for one ETag and stops when that has not changed; a plain WebDAV
  server has no folder ETags (and no folder time that changes with what is
  below it), so nothing short of listing a folder says whether it changed.
  Listing every folder at every run is a request per folder every 30 s for
  good, which a drive with many downloaded folders turns into a constant
  stream. So each folder has its own wait (`FolderPollSchedule`): one whose
  listing comes back the same waits twice as long as before, from the poll
  interval up to 30 min (`OPENCFDRIVE_REMOTE_POLL_MAX_SECONDS`), each wait
  spread by a tenth either way; one whose listing changed, or that still has
  something to apply, or that is used here (a local change, a download),
  waits one interval again. "The same" is a fingerprint of the listing: each
  item's name, kind, size, time and hash, but not a folder's own time, which
  rclone reports as the time of the listing on remotes that keep none. The
  top folder is listed at every run. The `sync` request and coming back
  online list every folder; a restart does too (the waits are kept in
  memory). A folder the server answers "not found" for was deleted or renamed
  there, or a folder above it was, and those above may not be due for a
  while: they are listed at once, nearest first, until one is found, and its
  listing removes what is gone. A folder that holds nothing local is online-only:
  it is not listed every run; once it is older than the poll interval it is
  given on-demand population again, and Windows lists it from the server when
  it is next opened. Folders never opened are not listed until they are. The
  client never relies on server notifications.
- **A folder is listed again when an upload into it ends** (`FolderRelister`),
  not only once all the run's uploads have ended and the run lists its due
  folders: what the upload changed there shows at once. One such change is
  rclone's temporary file of an upload (`name.xxxxxxxx.partial`: on SFTP,
  FTP, SMB and other remotes where rclone uploads under another name and
  renames at the end), shown here if the folder was opened while the file
  was on its way, and gone from the server when the upload ends. A
  listing is cheap, but a folder is listed this way at most once a second:
  uploads that end close together share one listing, which starts after the
  last of them ended.
- **Fetch from the remote, fall back to the cache.** A listing that fails is
  answered with nothing new and no server comparison. The folder then shows
  what is already local, so nothing local is deleted; a folder never opened
  shows empty and stays unlisted, so it is listed once the server answers.
- **A slow server is not one that is gone** (`ServerConnection.RunAsync`;
  issue #33, a folder of 10,000 files that opened empty). A listing with no
  answer after 10 s has the server checked, as Nextcloud's
  ConnectionValidator checks it apart from the request that is slow: a
  request for one name in the drive's top folder (`operations/stat` with
  `filesOnly`, which never lists a folder: a PROPFIND of depth 0 on WebDAV, a
  HEAD on S3), so it stays small however big the folder is. No answer to it
  within 10 s (offline usually means rclone is up but keeps retrying an
  unreachable server): the listing is given up and the drive goes offline.
  An answer: the listing is waited for, up to 5 min from its start
  (Nextcloud's network timeout), in the background sync and for a folder
  Windows opens alike. Windows' request waits 50 s of that (Windows gives up
  at 60 s); past it the folder shows what is local for now, and the listing
  goes on: when it ends, what it found is handed out as placeholders and the
  folder is marked fully populated, so it opens with them. Explorer is then
  told the folder changed (`ShellNotify`, `SHCNE_UPDATEDIR`): placeholders
  made outside a request from Windows raise no change it sees, so a window
  open on the folder would keep showing it empty. The background sync tells
  it the same way of the files the server adds. A request for the
  folder meanwhile waits for the same listing, never a second one. Past
  5 min the listing is given up, a problem says so, and the folder is listed
  when it is next opened; the drive stays online.
- **Offline is a state, as in Nextcloud and OneDrive.** A request that cannot
  reach the server (no answer, nor to a check; no connection to rclone; or
  rclone's own network error) puts the drive offline (`ServerConnection`).
  Until the server answers again, a folder never opened shows what is local
  at once instead of waiting for the server, an online-only file fails to
  open at once, as in Nextcloud, and nothing made here is lost: the runs send
  nothing and every local change waits, deletes and renames in the store's
  journal (`PendingChanges`, so they survive a restart, like Nextcloud's
  journal), with the items they change left alone by listings meanwhile. The
  first run once the server answers sends them in one plan.
  The server is checked again (the same request for one name) when Windows
  reports a network change, when the drive is used, and on Nextcloud's
  schedule: 62 s after going offline, then one more 62 s per failed check, at
  most 8 × 62 s. The app shows "Offline".
- **Changes made while the service was not running are sent when it starts**,
  as Nextcloud's local discovery finds them: edited and new files are
  uploaded, new folders created. Deletes are not taken from it: unregistering
  the drive removes every online-only file, and that must never delete them on
  the server. What is missing comes back from the server instead; the deletes
  made before the service stopped are in the journal.
- **New folders, empty ones too, are created on the server**
  (`operations/mkdir`) by the run after they are made, so Explorer's "New
  folder" renamed right away reaches the server under the name that stays. A
  folder moved in from outside the drive is reported alone, so what it
  holds is uploaded with it. Remotes without empty folders (rclone's
  `CanHaveEmptyDirectories`, false for S3 and other bucket stores) cannot hold
  an empty one: it stays here, and its absence on the server is not taken for
  a delete.
- **Free up space never drops the only copy of a change.** A file with local
  changes the server does not have yet is uploaded first and freed after, as
  OneDrive does; the platform's own refusal covers only what in-sync tells.
- **A placeholder's size is the platform's record, not the file's.** A save
  in place leaves the platform's record at the old size. A file it made
  bigger, once freed, downloads back only that much and zeros after it. The
  size is given again when a file is marked in sync after an upload and when
  it is freed, as Nextcloud does (`EditedPlaceholderContractTest`; the E2E
  scenarios C25, C29 and S25 fail without it).
- **"Always keep on this device" downloads through a handle without data
  access.** A write handle is refused while a program has the file open
  sharing reads only, and refuses such a program for a moment after the file
  already shows as downloaded (`HydratePlaceholderContractTest`).
- **Local changes are sent in one plan per sync run, as Nextcloud's sync runs
  do.** Nothing is sent the moment it is reported. Cloud Files'
  `NOTIFY_DELETE` / `NOTIFY_RENAME` and the file watcher only record what
  changed (`LocalChanges`), and a run starts 1 s after the last change
  (`SyncScheduler`); the timer's full runs, "sync now" and back online send
  them too. The run plans every item once, read from the drive as it is then
  (`LocalChangePlanner`), and carries the plan out in order: moves in the order
  they were made, deletes, new folders (parents first), then uploads, three at
  a time. Changes the server made are applied after the plan, in the same run;
  one run at a time, so nothing of one runs beside anything else. Deletes and
  renames are written to the store's journal (`PendingChanges`) the moment
  they are reported and leave it once they reached the server, so one made
  just before the service stops, or while offline, still reaches the server.
- **Deletes and renames must be acknowledged.** `NOTIFY_DELETE` and
  `NOTIFY_RENAME` arrive *before* the operation, and the platform holds it until
  the provider answers `ACK_DELETE` / `ACK_RENAME`; without that the user's
  delete or rename hangs. Both are always allowed, recorded for the next run
  just before. For placeholders these notifications are the source of truth:
  the file watcher reports a move between folders as delete + create, and its
  own delete and rename events for placeholders are ignored.
- **A delete is read from the drive when the run plans it.** It is reported
  before it happens, and it may not end in a delete:
  - A move out of the drive (Recycle Bin) is announced before Windows downloads
    the file to take it along. Deleting the server copy at once made that
    download fail and the move with it.
  - Replacing a file (an editor saving through a temp file, or delete then
    rename into place) reports a delete of the original.

  So the run deletes the server copy only if the path is empty. If a different
  file (another NTFS file id) is there, it was replaced: its upload updates the
  server copy, with no delete. If the same file is still there, the delete
  waits for a later run (the next download that completes starts one), and
  30 s after it was reported the operation counts as failed and the server copy
  is kept.
- **A folder deleted with what is inside is one delete,** whatever was
  reported inside it and in whichever order. The run deletes the files this
  client knows in it, then removes the server folder only if it is empty
  (`operations/rmdirs`), so files added on the server that this client never
  listed survive. A file renamed and then deleted is deleted under its old
  name, the one the server has.
- **Mock mode has only the file watcher, which reports a move between folders
  as delete + create.** A file appearing elsewhere with the size and exact
  write time the deleted one last had in sync (or the same file id) is the
  same file moved, and becomes one server move instead of a delete and an
  upload. A renamed item the server never had is sent under its new name.
- **In-sync alone does not prove a file unchanged.** The platform clears
  in-sync on most writes, but not all: an append that starts on a page boundary
  (to a downloaded 4 KiB file, say) leaves it set. So, like other sync clients
  (Nextcloud compares size and modification time with its journal), the
  provider also compares the file's size and write time with what they were
  when it was last in sync, and only a file that is in sync and matches both
  counts as unchanged. That is the server's size and time for a placeholder
  made from a listing or updated from the server (downloading and freeing up
  space keep both), and the file's own after an upload, since servers usually
  stamp their own time; the store keeps them.
- **A rename clears in-sync; the provider sets it again.** The platform clears
  a placeholder's in-sync state on every rename. The provider reads the state
  in `NOTIFY_RENAME`, before acknowledging, and once the rename has reached the
  server it sets the new identity together with `MARK_IN_SYNC`, but only if the
  file was unchanged (see above) and has not been written since. Otherwise the
  renamed file would look edited and be downloaded and uploaded again.
- **Folders renamed** locally are moved on the server (`sync/move`), and every
  row and placeholder identity below it is re-keyed so files inside still open.
  A program can list such a folder for the first time before the move reaches
  the server (Explorer's navigation pane does, the moment it's renamed). The
  folder is then listed from the path the server still has, and its placeholder
  still names. Its entries go into the folder under its new name, and the move
  re-keys them with the rest. Such a listing and the move never overlap. A
  listing waits for a move that's under way, then lists the folder where it
  went. Answered with nothing, the folder would be marked fully populated and
  stay empty.
- **Downloads and moves don't overlap either.** A file renamed here, or in a
  folder renamed here, whose move hasn't reached the server yet, is read from
  the path its placeholder names, which the server still has. The move waits
  until that read has begun. A read that comes while the move is under way
  waits for it, then reads from where the move put the file. The move updates
  the placeholders only after it lets reads go. Marking a file in sync waits
  for a download of it that is still open, while a new identity doesn't
  (`RenamedFolderContractTest`).
- **A change to a file being downloaded waits for the download.** The drive
  connects with `CF_CONNECT_FLAG_REQUIRE_FULL_FILE_PATH`, without which
  downloads come with no path and couldn't be told by their file. While a
  download runs, a change to that file (or a delete of its folder) is kept
  for later. When the download ends, sent or failed, the next run is asked
  for. What a download writes is no edit either way: it leaves the file in
  sync, which is what tells an edit.
- **A change reported again while it's being sent isn't lost.** It keeps its
  place, and the run that is sending the earlier one leaves it for the next
  run. An edit saved while the previous version is uploading is sent once that
  upload ends.
- **Changes and deletes are applied after the reply.** `TRANSFER_PLACEHOLDERS`
  can only add entries, so the same listing is compared against the store (which
  holds the server's last known size and time, also after uploads). The next
  run, after its local changes, deletes locally the files deleted on the server, and
  changed files get `CfUpdatePlaceholder(MARK_IN_SYNC | DEHYDRATE)` with the
  new size and time. A local edit is first kept as a conflict copy (see
  [Detecting conflicts](#detecting-conflicts)), so this leaves out
  `VERIFY_IN_SYNC`, which would make the platform refuse a file edited
  locally. Instead the update refuses a file whose size or write time changed
  since the client looked at it (see
  [Putting the server's version in place](#putting-the-servers-version-in-place)).
  A plain local file is
  converted to a placeholder first. Only a file whose own upload or rename is
  still on its way is left for the next listing, because this listing may
  predate it. Deletes that come from the server are not sent back to it.
- **Placeholder updates need the Win32 handle.** `CfOpenFileWithOplock` returns a
  protected handle that `CfUpdatePlaceholder` and friends reject with `E_HANDLE`.
  `CloudPlaceholderService.WithWin32Handle` references it and passes
  `CfGetWin32HandleFromProtectedHandle` instead.
- **No Cloud Files handle asks for write access.** Placeholder updates don't
  need it, and Windows refuses it for a read-only file (git writes its objects
  so, and anyone can mark a file so). With it, a downloaded read-only file
  could neither take the server's version nor be freed up. Nextcloud opens
  its Cloud Files handles without it too (`CF_OPEN_FILE_FLAG_NONE`). The
  read-only attribute is the user's: it's kept, and a read-only file syncs
  like any other.
- **Metadata-only updates use a handle without data access.** A Cloud Files
  handle (`CfOpenFileWithOplock`) to a placeholder that is not fully on disk,
  exclusive or not, with write access or not, makes the platform download all
  of it first. So a new identity, `MARK_IN_SYNC`, and a server change to a file
  that is not fully local go through a `WRITE_DAC`-only handle
  (`WithMetadataHandle`), and nothing is downloaded.
- **A file is made a placeholder through a handle without data access.**
  Windows leaves such a handle out of the sharing check, so it keeps no
  program out; Nextcloud converts a file the same way. The Cloud Files handle
  it went through had write access then: it shares everything, but still
  refused, at once and without waiting, a program that opens the file without
  sharing writing (cmd's `echo >`, .NET's `File` methods), so an edit saved
  right after a file's first upload failed as "in use"
  (`ConvertToPlaceholder_KeepsNoProgramOut`). A folder is converted through
  the Cloud Files handle, as in Nextcloud.
- **A file not fully on disk is held too before a server change replaces it.**
  It holds nothing local: a program's write to it makes Windows download all
  of it first (see "A read returns once the whole file is downloaded" below).
  But a program that has it open
  can have a write waiting for that download, which could land between the
  check and the replace. The
  `WRITE_DAC`-only handle keeps no one out, so the file is first held by a plain
  handle that shares nothing and has `DELETE` access (`WithSoleHandle`), which
  is what makes Windows check sharing at all. It is refused while another
  program has the file open, as for a file fully on disk, and the next sync
  tries again. While it is held, another program's open is refused rather
  than made to wait (only the Cloud Files handle makes it wait). Nextcloud's
  handle for these updates has no access at all, so it keeps no one out.
- **Downloads are streamed in 4 MB chunks.** A `FETCH_DATA` range is handed
  over in several `TRANSFER_DATA` calls (each on a 4 KB boundary), so memory
  use stays at one chunk whatever the file size. A failed download is reported
  for the bytes that did not arrive. A zero-length failure is rejected, and the
  reading program would then wait for the platform's 60 s timeout.
- **Progress is reported as bytes arrive** (`CfReportProviderProgress2`, every
  256 KB or 250 ms, none after the last transfer, which Windows refuses). As
  Nextcloud reports it, the numbers are of the whole file: total is its size,
  completed is how far into it the download is. A program that reads a big
  file a piece at a time otherwise showed "0 of a small range" for each piece.
  The report is aimed at the requesting program's session, or this process's
  when the program runs in session 0 (Windows Installer reading a package).
  The callback log line names that session. Reporting also resets the
  callback's 60 s timeout.
- **A read returns once the whole file is downloaded** (hydration policy
  `FULL`, as Nextcloud and OneDrive register). With `PARTIAL`, which Microsoft
  documents as not supported and which Windows runs as `PROGRESSIVE`, a read
  was let through as soon as its bytes arrived and Windows finished the
  download a moment later. A program's write in between could lose the
  downloaded bytes: the file read back as zeros, then what was written. An
  on-access scanner (Defender's) that downloads a file when a program opens it
  hid this on a PC; CI runners have it off. Pinned by
  `UpdatePlaceholderContractTest.ARead_ReturnsOnlyOnceTheWholeFileIsHere`.
  The same goes for writes: a program's write to a file that is not fully on
  disk makes Windows download all of it first, so such a file holds nothing
  local (`AWrite_ToAFileNotFullyOnDisk_DownloadsAllOfItFirst`). With
  `PARTIAL` the write went in with nothing downloaded.
- **After an upload, one lookup.** The store keeps the server's own size and
  time, which most remotes stamp themselves, so the client reads them back with
  `operations/stat` on that one file, not a listing of its folder.
- **One remote listing per directory per second.** Enumerations by the provider
  process itself never raise the callback.
- **On-demand population is enabled on the root and every new directory**
  until it is first listed. The root is registered without
  `CF_REGISTER_FLAG_DISABLE_ON_DEMAND_POPULATION_ON_ROOT`, and directory
  placeholders are created without
  `CF_PLACEHOLDER_CREATE_FLAG_DISABLE_ON_DEMAND_POPULATION`. A folder made here
  is converted to a placeholder fully populated: all it holds is local.
- **Directories are placeholders too.** Folders are handed out as *directory*
  placeholders (`FILE_ATTRIBUTE_DIRECTORY`, size 0). Plain
  `Directory.CreateDirectory` folders are invisible to cfapi.
- **One directory per answer.** `RelativeFileName` is a single name: the API
  rejects names containing path separators, so each `TRANSFER_PLACEHOLDERS`
  answer holds the entries of the one directory that was opened.
- **One placeholder per call.** `CfCreatePlaceholders` and each
  `TRANSFER_PLACEHOLDERS` call get one entry, the last call of an answer
  carrying its flags. Given several, Windows reports every one created, yet
  writes some unreadable ("The cloud file metadata is corrupt and unreadable",
  363): once one has a long identity (133 bytes or more for a file, 148 for a
  folder; the identity is the remote path), every later one with a shorter
  identity. Seen on Windows 11 26300, and reported on Windows 10 19044
  ([Microsoft Q&A](https://learn.microsoft.com/en-us/answers/questions/6057324/cfapi-cfcreateplaceholders-returns-s-ok-but-create)).
  Nextcloud also makes one per call. It costs little: on a test PC, for
  10,000 items, a folder listing for Windows took about 1.5 s (Windows waits
  60 s), and `CfCreatePlaceholders` took 9.6 s one per call against 5.5 s in
  slices of 64.
  - Temporary: the items earlier versions left unreadable are removed at
    each start (`UnreadableItemsCleanup`), before the file watcher starts.
    It looks up each database row's path, so nothing is listed; the
    lookups run in parallel (10,000 rows: 0.2 s, 50,000: 5 s, against
    2 s and 17 s one at a time, on 12 cores). An
    unreadable item can be neither opened, renamed nor deleted the usual
    way; opened for delete with delete-on-close, it goes (undocumented, so
    best effort: what is left is a problem). One whose data is on this PC
    is left. The folder's next listing makes it again, readable. Remove it
    once users have moved past those versions.
- **Registered with Explorer, not only the driver.** `SyncRootRegistrar`
  registers through `StorageProviderSyncRootManager.Register`. That does the
  Cloud Files driver registration (what `CfRegisterSyncRoot` does) and also
  adds the root to Explorer: a navigation pane entry with a name and icon, plus
  the "Always keep on this device" / "Free up space" menu (`AllowPinning`).
  - The id is `OpenCfDrive!<user SID>!<hash of the folder path>`, so every sync
    root, including the E2E's temp root, has its own entry and none can replace
    another.
  - Registering an existing id updates it in place, which is how upgrades
    re-apply policies. Roots registered by earlier versions through
    `CfRegisterSyncRoot` alone are upgraded the same way.
  - A failed registration is tried twice more (it failed once on a fresh
    machine) before falling back to `CfRegisterSyncRoot` alone, with
    `CF_REGISTER_FLAG_UPDATE` retries: the drive then syncs, but has no
    Explorer entry until the next start. The log says which one happened.
  - Unregistering goes by that id: `GetSyncRootInformationForFolder` throws and
    `GetCurrentSyncRoots` does not list these roots. Registration state is read
    from `HKLM\...\Explorer\SyncRootManager\<id>`.
  - The shell's `Unregister` now and then returns, or throws "Element not
    found", while the entry stays: about one in fifty times with several roots
    registered and removed side by side. So the registrar checks the entry is
    gone and asks again, up to three times, and says so in its message if it
    stays.
  - Unregistering must leave an ordinary folder. Neither `CfUnregisterSyncRoot`
    nor the shell's `Unregister` reliably removes placeholders that only exist
    on the server, and orphaned ones can no longer be opened or even deleted
    ("The cloud file provider exited unexpectedly"). So the registrar
    re-registers the folder for a moment, connects a throwaway provider that
    only acknowledges deletes (not the sync engine, so nothing reaches a
    server), deletes those online-only placeholders, and unregisters again.
    Running `--unregister` on a folder left behind by an earlier version cleans
    it the same way.
  - Never unregister to "reset" policies: unregistering permanently deletes
    every dehydrated placeholder in the tree.
- **"Free up space" / "Always keep on this device" are the provider's job.**
  Explorer and Storage Sense only set the unpinned / pinned attribute (the same
  as `attrib +U` / `attrib +P`). The engine's watcher includes attribute changes
  and dehydrates or hydrates the file (`CfDehydratePlaceholder` /
  `CfHydratePlaceholder`). On a folder, it applies to the local files inside.
  Dehydrating is refused for a file with local edits that have not been
  uploaded, so freeing space never loses an edit.

Mock mode alone uses a recursive listing, to copy the server into its plain
folder at startup. That listing only reports files, so ancestor directories are
synthesised from file paths (`CloudSyncEngine.BuildNamespace`); directories the
remote does report are kept.

## Detecting conflicts

The rules are Nextcloud's, and OneDrive keeps both versions the same way. The
user-facing table is in the [user guide](user-guide.md#conflicts). A conflict
is a file that has local changes not yet sent to the server, while the
server's copy is no longer the one this client last saw.

The conflict copy's name is built the way Nextcloud's
`Utility::makeConflictFileName` builds it: the tag goes before the extension,
or at the end of a name without one (`.hidden`, `Makefile`). A name too long
to take the tag within Windows' 255-character limit is cut at its end to make
room (`ConflictCopies.Name`). Nextcloud doesn't do this, so its copy then
can't be made at all.

The client notices a conflict in two places:

- **When a folder is listed**, by the background sync or the first time it's
  opened. The listing is compared with what the client last saw for each file
  (see [What tells a change](#what-tells-a-change)).
- **Just before an upload or a delete.** It looks up that one file on the
  server (`operations/stat`), and sends the change only if the server still
  has the version the client last saw. This covers an edit saved while the
  server copy changed and no listing happened in between.

### Putting the server's version in place

What the local file holds goes only if it is still what the client decided
about: the server's content, or a version kept as a conflict copy. A save made
in between must not be thrown away, so the client notes the file's size and
write time when it looks at it, and the step that replaces the file checks
them again:

- **Cloud mode:** the check and `CfUpdatePlaceholder` run through one handle
  from `CfOpenFileWithOplock(EXCLUSIVE)`, which shares nothing. The platform
  gives none while another program has the file open (then the file is "in
  use" and a later run tries again). While it's held, another program's open
  waits for it, so nothing can write to the file between the check and the
  update (`TheExclusiveHandle_IsNotGivenWhileTheFileIsOpen_AndKeepsOthersOut`).
  The handle that is not exclusive shares everything and is given even while
  the file is open elsewhere. The update's own USN check (`UpdateUsn`) can't
  serve: the platform refuses even the USN read just before the call, and
  Explorer states written on the file change it too.
- **Mock mode:** the file is opened sharing nothing, checked, then written.
- A file that changed meanwhile is left as it is and recorded as a local
  change again. The check before its upload then finds the server's newer
  version and keeps this one as a conflict copy too.
- When the server's version can't be put in place after the copy was made
  (the file was in use), the next try uses that copy again: a copy with the
  file's current size and write time (`ConflictCopies.KeptCopyOf`).
- When both sides hold the same content, what is recorded as in sync is the
  size and write time from before the content was compared, so a save made
  meanwhile still counts as an edit.

Known limits:

- On a remote without content hashes, a server change is recognised by size
  and modification time (a difference of 1 s or more), so a change that keeps
  both isn't seen there.
- The check before an upload and the upload are two separate calls. A server
  change that lands between them is overwritten by the upload.
- A file the client is still uploading, or has just renamed, is skipped by a
  listing that may predate that change. The check before the upload covers it.
- A file renamed or deleted here while it's being uploaded isn't a failed
  upload. That change was recorded too, and the next run sends it.

## What tells a change

The client works with any rclone remote, and remotes differ in what they can
tell about a file. So it asks once at start (`operations/fsinfo`, logged in one
line) and uses the most each one offers, the way rclone itself decides
(`RemoteCapabilities`, `FileVersions`):

- **The size first**, then **the remote's own content hash** where both sides
  have one, else **the time**. A server that writes the same content again (a
  re-upload, a copy) has not changed the file; an edit that keeps size and time
  has. The hash is the remote's own type (S3, Azure, Google Cloud Storage and
  Swift keep MD5; B2 and Box SHA-1; OneDrive QuickXorHash; Dropbox its own;
  Google Drive several, of which SHA-1 is used), read with the listing at no
  extra cost, and kept in the store with its type (`md5:…`). Remotes that keep
  none (plain WebDAV, FTP, SMB, HTTP, Mega, encrypted remotes) are told by size
  and time; so are a local disk and SFTP, where rclone would read every file to
  hash it. A file the remote keeps no hash for (on S3, one uploaded in parts by
  another tool) is told by its time.
- **Times to within the remote's precision**, at least a second. A remote that
  can't set file times (plain WebDAV) lists its own upload times, so a local
  and a server time never say "the same file" there.
- **Listings ask for no MIME types**, and on a remote where each file's time
  costs a request of its own (S3: one HEAD per file, one after another,
  measured), **folders are listed without times**, the first time too. With
  times, a folder of 10,000 files would take minutes to open at 50 ms a
  request, and Windows gives up after 60 s. Unchanged files are told by their
  hash, and only changed files, or ones without a hash, are looked up (or,
  past eight, the folder is listed again with times). Anything else listed
  shows the time of the listing, the best that can be shown without asking
  (`ListingTimes`). That time is kept as the placeholder's own, so an edit
  here is still told, and never as the server's. A sync run of unchanged
  folders is then one request per folder.
- **A local file is hashed only in a conflict**, with rclone
  (`operations/hashsumfile`, which makes any type, a remote's own included),
  and only when it's fully on disk. Local edits are told by size and time, as
  in Nextcloud.

rclone has no folder ETags or change feed through its API, so every listed
folder is still listed each run. IDs that would show a server-side rename as a
move exist on only some remotes, so they aren't used either.

## Expected behaviour, not bugs

- Files that already existed locally before the root was registered (for
  example, downloaded files left behind by a previous uninstall) stay normal
  local files. cfapi placeholders can't be created over an existing file, and
  CloudMirror behaves the same way. Edits to them are still uploaded by the
  watcher.
- Files added, changed or deleted on the remote show up in folders already
  opened within 30 s (the next background sync run), as with Nextcloud - but
  only for folders that hold something local, and only while such a folder
  keeps changing or is used here. One that has been quiet is listed less and
  less often, so a change there can take up to 30 min to show (the price of a
  server that cannot say cheaply that nothing changed).
  A purely online-only folder picks up server changes when it is next opened
  after the relist age (the poll interval; `OPENCFDRIVE_RELIST_SECONDS`
  overrides it): a sync run then marks it, and its next opening, F5 included,
  lists it. Before that, F5 doesn't ask the server sooner. Requests from
  Windows Search for a folder listed before are answered from disk, so the
  indexer never brings the per-folder listings back. Folders never opened are
  listed when they are, and are empty while the server can't be reached.
- The background sync lists every folder that was ever opened, one at a time,
  every 30 s at most - but only while the folder holds something local (a
  downloaded, kept or edited file, a pinned folder, or the root), and less
  and less often while its listing does not change. A folder holding only
  online-only placeholders is not re-listed; it is marked for on-demand
  population once the relist age passes, and listed from the server when
  opened. Which folders hold something local is worked out once per run, in
  one pass over the store with one attribute lookup per file (no handle
  opened). On remotes that count requests (cloud APIs with quotas), many
  opened folders no longer mean many listings every 30 s.
- Offline, a file that was never downloaded can't be opened; only downloaded
  files (and ones kept with "Always keep on this device") are readable. Edits,
  new folders, deletes and renames made offline are sent once the server
  answers again.
- A conflict leaves a conflict copy next to the file ("name (conflicted copy
  date time).ext"), on the server too. A file open in another program is
  updated on a later run, which uses the copy already kept of that version
  (same size and write time) instead of making another.
- On S3 and other bucket stores, an empty folder exists only here until a file
  is put in it, because those stores have no folders of their own.
- A program that opens a file in the few milliseconds while the client works
  on it (makes it a placeholder, frees up its space) can get "being used by
  another process". Opening it again works. While a server change is put in
  place, an open waits for those milliseconds instead (mock mode: it is
  refused).
- **Only a remote's root is opened as an fs.** rclone opens a path given as
  the root of an fs by asking for it as a file first (WebDAV: a PROPFIND
  without a trailing slash). A server behind a TLS proxy can answer that with
  a redirect to `http://`, and rclone refuses it ("would send credentials in
  cleartext"). On such a server nothing at that path worked: a drive whose
  remote has a path (`remote:folder`) at all, and every folder rename
  elsewhere. So every request sends the remote's root (`remote:`) as the fs
  and the path on its own: listings, lookups, uploads, deletes and moves, and
  downloads (`/[remote:]/folder/file`). Where a folder must be the root (a
  folder move, `sync/move`; a remote's free space, `operations/about`), it is
  named with a trailing slash (`RcloneRcClient.AsFolderRoot`), which tells
  rclone it is a folder. A local path is left as it is.
- **A file is uploaded with rclone's copy of one file** (`operations/copyfile`),
  which reads the file itself. Sent as a stream (`operations/uploadfile`,
  rclone's `rcat`) rclone does not know its size: on a server that cannot take
  a stream (plain WebDAV, Nextcloud) it first makes a temporary copy of the
  whole file, and the file gets the time of its upload. `copyfile` does none of
  that, and rclone's own progress (`core/stats`) says what was really sent.
  - The file is sent whatever its size and time, without asking for the
    server's again (the engine has just compared them), and straight to its
    name. Until it is sent it is held open for reading, so a file that a
    program is writing is refused and none can change it meanwhile.
  - The folder is given as a local remote with names as they are on disk
    (`encoding=Raw`). rclone's own encoding for Windows takes a full-width `？`
    or `：` for the `?` and `:` that Windows does not allow, and does not find
    the file.
  - What arrived is compared with what was sent: the size, and the hash where
    the server keeps one. The engine does that, not rclone (`IgnoreSize`,
    `IgnoreChecksum`), whose own check deletes the file from the server if it
    differs, even if another PC has put its version there since the upload. If
    it differs the upload has failed and is sent again later (below); nothing
    is deleted. What is there is written over only where it surely is from
    that upload: it has the file's own time where the server keeps times, or
    else is the beginning of the file (its first and last megabyte are
    compared), or the file is a conflict copy. Then the server's version goes
    into the store as the one known, so the retry is no conflict, not after a
    restart either. Anything else may be another PC's, and is a conflict as
    any other: it keeps the name, and this PC's is kept and sent as a conflict
    copy. So on a server that changes the files it takes and keeps no times,
    each edit becomes a conflict copy. A size or hash the server does not say
    is not compared, nor anything if it cannot be asked just then.
  - An upload has no time limit. The rclone that the service starts has none
    for its answers either (`--rc-server-write-timeout 0s`; its default is an
    hour, and one you run yourself keeps that). But rclone must be there:
    during an upload it is asked once a minute (`rc/noop`), and after five
    answers missed in a row the upload is given up and the drive is offline.
    The connection is kept alive, so one whose other end is gone fails.
  - rclone tries once (`LowLevelRetries` 1). What was lost on its way (an error
    that quotes no answer of the server's) is sent again at once, twice at
    most, by the engine: from the start, so the check of the server's version
    comes first each time. rclone's own tries would go over whatever another
    PC has put there meanwhile.
  - What fails for any reason but an unreachable server is sent again
    (`UploadRetries`), as Nextcloud does it: after 25 s, then five times as
    long each time, up to a day; 403 an hour at most, 413 and 415 a day. A
    change of the file, or "sync now", sends it at once. It goes with a run as
    any other change, so the check of the server's version comes first. The
    user is told once for each reason. What is deleted here, or needs no
    upload after all, is no longer listed. A file renamed meanwhile is sent
    under its new name; one in a folder renamed meanwhile is not tried again
    before the next start, and stays listed as failed. A rename or a delete
    that fails is told and not tried again: the file is then there under both
    names, or comes back. A file another program holds open is asked of the
    disk at each run, and sent once it opens. In memory only: the service
    looks for everything not sent when it starts.
  - rclone's WebDAV deletes the file on the server after an upload that failed,
    the version that was there before it included (rclone/rclone#3274). A
    test expects it, and fails with an rclone that does it no more.
  - An rclone that does not read this PC's files (it runs on another PC or in a
    container) is sent the bytes with `operations/uploadfile`. It is asked,
    until it says, for a file just made in the temp folder: the address does
    not tell, since a remote control elsewhere can be reached over `127.0.0.1`
    too.
- On a plain WebDAV server each file is uploaded in one request (rclone
  uploads in chunks only to Nextcloud and ownCloud), so a proxy's request
  limit caps the file size: Cloudflare's free plan refuses more than 100 MB
  with 413. The upload fails and the user is told.
- Every failed step (an upload, rename, delete, download, listing, or a server
  change that could not be put in place) is raised as
  `CloudSyncEngine.ProblemReported`. The service logs it as a warning and
  counts it in its status (`ProblemsReported`, `RecentProblems`). The app
  shows a Windows notification for each new one (`ProblemNotifier`): several
  at once in one, the same problem again after 30 minutes. It also notifies
  when the drive goes offline or its state turns into a problem.

## The notification area icon

A click on it opens a window of the drive's files (`TrayFlyout`), as
OneDrive's and Nextcloud's do; a right click its menu (`TrayMenu`).

The engine keeps each upload and download as it goes (`TransferLog`): those on
their way and the last 50 that ended, which it also keeps in the state database
(`Transfers`) for the next run. A file that only waits (offline, or the service
stopped) is not a line; its upload is one when it is sent. A line that cannot
be kept never fails the upload it is about.

- How far a download is, the engine knows itself (what it reports to Windows).
- How far an upload is, rclone says (`core/stats`): each `operations/copyfile`
  has a group of its own, which names it there. An upload sent as a stream has
  no number: rclone counts what it was given, not what it sent.

The app asks for the list with the pipe's `transfers` request, and only then
does the service ask rclone; once a second while the window is open, which asks
the server nothing. rclone has no request that waits for progress.

The icon shows the drive's state the way OneDrive's and Nextcloud's do: the
plain icon when everything is synced, otherwise a badge in its corner
(`TrayIcons`, drawn at the size Windows asks for). `DriveIndicators.Of`
decides which one:

| State | When | Badge |
|---|---|---|
| Up to date | connected, nothing being sent or downloaded | none |
| Syncing | starting, sending local changes, or downloading | blue arrow |
| Warning | files whose last sync failed are still there | amber "!" |
| Problem | a settings, rclone or service problem: nothing syncs | red cross |
| Offline | the server can't be reached | grey icon, line through |
| Paused | the service isn't running | grey icon, pause sign |
| Not set up | no remote chosen | grey icon |

The engine counts what it is doing (`CloudSyncEngine.Activity`, a
`SyncActivity`):

- the steps of the current plan of local changes not yet done;
- the downloads under way (`SyncRootConnection.ActiveDownloads`);
- the changes the last plan kept while offline;
- the files marked as not synced, which `ItemStates` keeps with Explorer's
  state. A file stops counting once it syncs, changes again, or is gone.

It raises `ActivityChanged` at each change.

A change lasting a second would be missed by the app's 15 s status refresh, so
the app doesn't wait for one:

- It opens a `watch` request on the pipe while the service runs. The service
  answers with a `ServicePulse` at once and another at each change: its state,
  this activity and its problem count.
- Pulses are numbered, and so are full statuses (`Revision`). The app keeps
  whichever of the two is newer (`ServiceStatus.With`).
- A pulse with a new state or a new problem makes the app read the full
  status, which notifies the user.
- When the service ends, the watch ends with it. The app then looks at once,
  and watches the next service.

## Why .NET and Explorer sometimes disagree on placeholder state

Windows has a per-process filter (`RtlSetProcessPlaceholderCompatibilityMode`)
that hides placeholder bits (`ReparsePoint`, `Offline`, `Sparse`) from
applications that aren't in the Windows system directories. The three values
are `PHCM_APPLICATION_DEFAULT` (0), `PHCM_DISGUISE_PLACEHOLDER` (1), and
`PHCM_EXPOSE_PLACEHOLDERS` (2). A .NET process outside `C:\Windows` often gets
disguised attributes (`0x20` Archive), while PowerShell 5.1
(`C:\Windows\System32`) or `fsutil` see the real `0x420` (Archive +
ReparsePoint) with tag `0x9000601A`.

This does *not* mean the placeholder is broken. `QueryState` uses the native
`GetFileAttributesExW` and `GetFileInformationByHandleEx` APIs (the same path
the service uses), and Explorer reads the identity independently through
`cfapi.dll`.

Overlay icons, such as OneDrive's `FileSyncShell64.dll` and Google's
`drivefsext.dll`, come from a separate mechanism (`ShellIconOverlayIdentifiers`)
and work whatever the attribute mask. OpenCfDrive has no overlay DLL
registered, so Explorer shows its files with default icons and no cloud badge.
Their state shows in Explorer's Status column.
