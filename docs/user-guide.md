# User guide

This guide covers setting up OpenCfDrive, using it every day, and what it does
when something goes wrong. The [README](../README.md) has the short version.

- [Requirements](#requirements)
- [Installing](#installing)
- [Connecting your remote](#connecting-your-remote)
- [The app](#the-app)
- [Settings](#settings)
- [How syncing works](#how-syncing-works)
- [Offline](#offline)
- [Conflicts](#conflicts)
- [Updates](#updates)
- [Uninstalling](#uninstalling)
- [Where things are kept](#where-things-are-kept)
- [Good to know](#good-to-know)

## Requirements

- 64-bit Windows 10 version 2004 (build 19041) or later, or Windows 11.
- [rclone](https://rclone.org), plus a remote configured in it. OpenCfDrive
  runs rclone but doesn't include it. You can install rclone yourself, or have
  OpenCfDrive download it for you.

## Installing

Each [release](https://github.com/dkgs2000/OpenCfDrive/releases/latest) comes
with two installers, for each kind of processor: `x64` for most PCs (Intel and
AMD), and `arm64` for PCs with an ARM processor (Windows on ARM). **Settings →
System → About** shows which you have, under **System type**.

- `OpenCfDrive-<version>-x64-setup.exe` (or `-arm64-setup.exe`), the
  recommended one, which updates itself later.
- `OpenCfDrive-<version>-x64.msi` (or `-arm64.msi`), a plain Windows Installer
  package. The `.exe` installs this same MSI.

Both install for your user only, into `%LOCALAPPDATA%\Programs\OpenCfDrive`.
They need no administrator rights, add an **OpenCfDrive** entry to the Start
Menu, and include .NET.

To update by hand, run a newer installer over the one you have. You don't need
to close OpenCfDrive first. The installer closes it, and afterwards starts it
again, so the drive goes on syncing.

The installers aren't code-signed yet, so Windows SmartScreen may warn before
running them. Choose **More info → Run anyway**.

## Connecting your remote

### 1. Get rclone

OpenCfDrive looks for rclone in this order and uses the first one it finds:

1. the `rclone.exe` chosen in Settings;
2. the one on `PATH`, for example after `winget install Rclone.Rclone`;
3. a copy it downloaded from rclone.org when you pressed **Download rclone
   from rclone.org** in Settings. The download is checked against the
   release's published SHA-256 checksums and saved in
   `%LOCALAPPDATA%\OpenCfDrive\rclone`.

### 2. Create a remote

Set up the remote with rclone's own wizard. It asks for the server's details
and, for services like Google Drive or OneDrive, opens the browser so you can
sign in. rclone's documentation has a page for each provider.

```powershell
rclone config
```

If you're using the copy OpenCfDrive downloaded, run that one instead:

```powershell
& "$env:LOCALAPPDATA\OpenCfDrive\rclone\rclone.exe" config
```

### 3. Choose it in OpenCfDrive

OpenCfDrive opens after it's installed. On the **Settings** page, choose the
remote from the list, which comes from rclone's config. A path inside the
remote works too, as in `myremote:backup`. If you added a remote after opening
the app, press **Refresh list**.

Press **Save**. The sync service starts rclone, then the drive. The drive
appears in Explorer's navigation pane, at `%USERPROFILE%\OpenCfDrive` unless you
chose another folder.

### Using an rclone you run yourself

By default OpenCfDrive runs rclone itself. To use an `rclone rcd` you run
yourself, choose **I run rclone rcd myself**, and enter its address and the
login you start it with. Start it with `--rc-serve` and a login. rclone reads
the login from `RCLONE_RC_USER` and `RCLONE_RC_PASS` too, which keeps the
password out of the process list:

```powershell
$env:RCLONE_RC_USER = "opencfdrive"
$env:RCLONE_RC_PASS = "<a password of your own>"
rclone rcd --rc-serve --rc-addr 127.0.0.1:5572
```

Don't start it with `--rc-no-auth`. It lets any program on your PC use every
remote in your rclone config, and read the config's secrets. OpenCfDrive saves
the password encrypted for your Windows user.

## The app

The app lives in the notification area, behind the arrow next to the clock.
Drag its icon onto the taskbar to keep it in view.

The icon shows how the drive is doing, as OneDrive's does. Point at it to see
the state and what it's doing, for example "Sending 3 changes and downloading
1 file."

| Icon | Means |
|---|---|
| The plain icon | Up to date: connected, with nothing to send or download. |
| A blue arrow | Syncing: starting, sending your changes, or downloading. |
| An amber "!" | Some files couldn't be synced. Explorer marks them **Couldn't sync**, and Recent activity says why. |
| A red cross | Nothing syncs: a problem with the settings, rclone or the sync service. |
| Grey, with a line through | Offline: the server can't be reached. Your changes wait for it. |
| Grey, with a pause sign | The sync service isn't running. |
| Grey | Not set up yet: choose your remote in Settings. |

- **Click the icon** to see the drive's files: those being uploaded or
  downloaded now, with how far they are, and the last 50, newest first, with
  the reason for one that failed and when it's tried again: after about 25
  seconds, then 2 minutes, 10 minutes, 1 hour, 5 hours and a day. One the
  server finds too large is tried again after a day. Changing the file, or
  **Sync now**, tries it right away. Click a file to show it in Explorer. The
  buttons below open the drive folder, check the server (**Sync now**) and open
  the app (**Status**); the gear opens its settings. Click anywhere else, or
  press Esc, to close it.
- **The icon's menu** (right-click) says how the drive is doing, opens the
  drive folder, checks the server at once
  (**Sync now**, described under Status below), starts, stops or restarts
  syncing, and shows the log.
- **Closing the window** only hides it. **Exit** in the icon's menu closes the
  app, and syncing carries on in the background.
- The installed app **starts when you sign in** to Windows. You can turn that
  off in Settings.
- **If the sync service crashes,** the app starts it again at once and tells
  you. After three such restarts within an hour it leaves the service stopped
  and tells you; start it again from the menu. A service you stop, or that
  the installer stops, stays stopped. The app's error log (see
  [Where things are kept](#where-things-are-kept)) notes each crash with
  Windows' code for it. While the app is closed, nothing restarts the service.
- **A notification tells you about every problem:** a file or folder that
  couldn't be synced (with the server's answer, for example "413 Payload Too
  Large" from a server that refuses big uploads), a download that failed, and
  the drive going offline or stopping. Several at once come as one. A file
  that keeps failing is tried again by itself, less and less often, and
  announced again only when it fails for another reason. Click the
  notification to open the app, whose Recent activity has the details.

The window has four pages, listed on its left. The drive's state icon and
remote sit at the top of the list. The window opens as big as its pages need
on the screen where you clicked the icon. You can make it smaller: text wraps
and pages scroll. The window, the icon's menu and its flyout are light or dark as
Windows' app mode is (**Settings → Personalization → Colors**, on Windows 11),
and switch as soon as you change it. To keep them always light or always dark,
choose **Theme** in Settings. Windows 10 has no dark mode for them.

**Status** shows:

- **How the drive is doing,** with the icon's picture, a sentence on what
  it's doing, and buttons to open the drive folder, to check the server at
  once (**Sync now**, described below), and to start, stop or
  restart syncing. Before a remote is chosen, or when rclone can't be found,
  a button takes you to Settings; when something is wrong, another takes you
  to Troubleshooting. An update ready to install shows above it.
- **Drive:** the folder, the remote, what kind of storage it is and where it
  points (for example `s3 (AWS), region eu-west-1` or
  `crypt over gdrive:secret`), the space used and free, if the server
  reports it, how many items the drive tracks and how much it has downloaded,
  and how many folders it asks the server about in the background (those
  holding something on this computer), with how many of them are due in the
  next minute.
  It never shows passwords, keys or tokens.
- **Recent activity:** uploads, downloads, deletes and warnings, newest first.
  Point at a line to read all of it.

**Sync now**, on the Status page and in the icon's menu, makes the drive send
your changes and ask the server about every folder it keeps up to date, right
away instead of at their next turn. Use it when you know something changed on
the server and don't want to wait. You can press it while the sync service
runs and the drive is connected. While it works, the button and the menu say
**Checking the server...**, and so does the icon when you point at it; you can
still stop syncing meanwhile. When it's done, what changed on the server shows
in the folders and under Recent activity. If the server can't be reached, the
drive goes offline and a notification says why, also when it was offline
already: pressing **Sync now** then tries the server again at once. If the
check itself couldn't finish, a message says so.

**Settings** holds the settings below. Changes take effect when you press
**Save**; **Discard changes** puts back what's saved.

**Troubleshooting** shows:

- **Sync service:** whether it's running and since when, its version, and
  whether the drive is registered with Explorer and connected.
- **rclone:** who runs it, which `rclone.exe` and version, where it listens,
  whether it's running (or being restarted, and why), and whether the chosen
  remote is in rclone's config.
- **Logs and settings:** where the service's log, rclone's log and the
  settings file are, with buttons to open them.
- **Report a problem,** which opens a new issue on GitHub.

**About** shows:

- **The version,** with links to the project on GitHub, its release notes and
  this guide.
- **Updates:** whether the version is up to date, and the buttons to check for
  updates and install one.
- **Credits:** rclone (and the version this PC runs), .NET, SQLite and
  C#/WinRT, with their licenses and the full third-party notices.
- **The license:** OpenCfDrive's MIT License.

## Settings

| Setting | What it does |
| --- | --- |
| Drive folder | Where the drive lives. Default: `%USERPROFILE%\OpenCfDrive`. |
| Name | The drive's name in Explorer's navigation pane. Leave it empty for the default: **OpenCfDrive**, or **OpenCfDrive - *folder name*** for a folder with another name. Changing it restarts the sync service, which renames the drive in place. A name can't start with `@`, because Windows refuses it. |
| rclone remote | The remote to show, such as `myremote:` or `myremote:backup`. |
| rclone | **OpenCfDrive runs it** (the default), or **I run rclone rcd myself** at the address you give. |
| rclone program | A specific `rclone.exe`. Leave it empty to use the one on `PATH`, or else the downloaded copy. |
| rclone config file | A specific `rclone.conf`. Leave it empty for rclone's own default (`rclone config file` tells you where that is). |
| Start OpenCfDrive when I sign in | On by default for the installed app. |
| Check for new versions | Checks GitHub every 10 hours and downloads new versions. On by default. |
| Theme | **System** (the default) is light or dark as Windows' app mode is. **Light** or **Dark** keeps the app so. Dark needs Windows 11, and a high contrast theme keeps its own colors. |

Settings are saved in `%LOCALAPPDATA%\OpenCfDrive\settings.json`. Developers
and scripts can override some of them with environment variables (see
[Development](development.md#configuration)). The app tells you when one is
set.

**Changing the drive folder or the remote.** A drive folder belongs to one
remote, because its placeholders describe that remote's files. So the app only
moves the drive to a folder that is new or empty, or that was this remote's
drive before. To switch to another remote you also need such a folder. The old
folder is unregistered and stays as a normal folder with the files you'd
already downloaded.

## How syncing works

- **The server is the source of truth.** The first time you open a folder,
  OpenCfDrive lists it from the server. A folder that holds something local
  (a downloaded, kept or edited file, or a pinned folder) is then kept up to
  date in the background, and right after the server comes back from being
  offline. It is checked every 30 seconds while it keeps changing or you work
  in it. Each time a check finds nothing new, the next one comes twice as
  late, up to every 30 minutes, so a drive with many downloaded folders does
  not question the server all day; a change there, or your own change or
  download in it, brings it back to every 30 seconds. So a change someone
  else makes in a folder that has been quiet can take up to 30 minutes to
  show here, unless you press **Sync now** (above), which asks about all of
  them right away. An online-only folder - one whose files have not
  been downloaded - is not re-listed every 30 seconds. Once 30 seconds have
  passed since it was last listed, the next time you open it OpenCfDrive
  lists it from the server, so it shows what changed there meanwhile.
- **Folders you have never opened are not read** until you open them. The drive
  is never crawled.
- **Your changes go to the server.** That includes new files, edits, deletes,
  renames, moves and new folders, empty ones too.
- **Changes made while OpenCfDrive wasn't running** are found and sent when it
  starts. Edited and new files are uploaded, and new folders are created.
  Deletes made while it was off are not sent: the missing files come back from
  the server instead.
- **Files are downloaded when opened.** **Free up space** removes the local copy
  and keeps the file online. **Always keep on this device** downloads it and
  keeps it local. On a folder, both apply to everything inside. Freeing up
  space on a file with an edit that hasn't been uploaded yet uploads the edit
  first, so it isn't lost.

## Offline

When the server can't be reached, the drive goes offline and the app shows
**Offline**. While it's offline:

- folders show what is already on this computer;
- files you downloaded open as usual, and files that were never downloaded
  can't be opened;
- edits, new files, new folders, deletes and renames are kept, even across a
  restart. They're sent once the server answers again.

OpenCfDrive checks for the server again when Windows reports a network change,
when you use the drive, and on a schedule: about a minute after going offline,
then less often the longer it stays offline, up to about every 8 minutes.

## Conflicts

**OpenCfDrive never throws away a local change.** A conflict happens when a
file has changes here that haven't reached the server yet, and the server's
copy changed in the meantime. In that case:

| On the server | Here | What happens |
| --- | --- | --- |
| changed | edited, not sent yet | Both are kept. The server's version keeps the name. Your version is saved as `name (conflicted copy 2026-11-03 175504).ext`, using the time of your edit, and that copy is uploaded too. A name too long for Windows to take the tag is shortened at its end to make room. If the remote keeps content hashes and both sides now hold the same content, it's not a conflict: the file is simply in sync. |
| deleted | edited, not sent yet | Your file is kept and uploaded again. |
| folder deleted | files inside edited, not sent yet | Those files and their folders are kept and uploaded again. Everything else in the folder is removed. |
| changed | deleted | Your delete isn't sent, and the server's version comes back. |
| a new file | a different new file at the same path | Both are kept, yours as a conflict copy. Files with the same content hash, or the same size and time, count as the same file. (On a remote that can't set file times, such as plain WebDAV, the times never match.) |
| unchanged | edited | Not a conflict: your edit is uploaded. |

To resolve a conflict, delete whichever version you don't want. The copy is on
the server too, so other devices see it.

Where the remote keeps content hashes (S3, Google Drive, OneDrive, Dropbox, B2
and others), OpenCfDrive uses them to tell whether a file really changed. On
remotes without them (plain WebDAV, FTP, SMB, SFTP and others) it goes by size
and modification time, so a server change that keeps both the same isn't
noticed there. And if the server copy changes in the split second between
OpenCfDrive's last check and its upload, the upload overwrites it.

## Updates

The installed app updates itself from this project's GitHub releases:

1. It checks for a new release 3 seconds after it starts, then every 10 hours,
   unless **Check for new versions** is off. Time asleep counts: if a check
   falls due while the computer sleeps, it runs within a minute of waking.
   **Check for updates** on the About page checks right away.
2. A new version downloads in the background into
   `%LOCALAPPDATA%\OpenCfDrive\updates`, and is checked against the size and
   SHA-256 that GitHub lists for it.
3. Once it's ready, the app tells you with a notification, at the top of the
   Status page, on the About page and in the icon's menu. It tells you again each time it starts until you
   install it.
4. **Restart and update** stops syncing, installs the update with a progress
   bar, and reopens the app, which starts syncing again.

If a new version is out but can't be downloaded, a notification says so once
for that version. Click it to open the release page and install it from there.

If an update fails to install, the app offers it again with the installer's log
(`updates\install.log`).

Only the installed copy updates itself. A copy you built yourself shows why it
doesn't. Version 0.1.0 has no updater, so install the next version by hand
once.

## Uninstalling

Uninstall from **Settings → Apps**. That:

- closes the app and stops the sync service and rclone;
- removes the sign-in start and the rclone that OpenCfDrive downloaded;
- unregisters the drive, which removes it from Explorer.

The drive folder stays as a normal folder with everything you'd downloaded.
Your settings and the sync state in `%LOCALAPPDATA%\OpenCfDrive` stay too.
Sign out or restart Explorer if the drive's entry stays in the navigation pane.

Upgrading keeps the drive's registration and your settings.

## Where things are kept

| What | Where |
| --- | --- |
| The drive | `%USERPROFILE%\OpenCfDrive`, or the folder you chose |
| The app | `%LOCALAPPDATA%\Programs\OpenCfDrive` |
| Settings | `%LOCALAPPDATA%\OpenCfDrive\settings.json` |
| Sync state (one database per drive) | `%LOCALAPPDATA%\OpenCfDrive\state\opencfdrive-<hash>.db` |
| Sync service log | `%LOCALAPPDATA%\OpenCfDrive\logs\OpenCfDrive.log` |
| rclone's log | `%LOCALAPPDATA%\OpenCfDrive\logs\rclone.log` |
| App error log | `%LOCALAPPDATA%\OpenCfDrive\logs\OpenCfDrive.App.log` |
| Downloaded rclone | `%LOCALAPPDATA%\OpenCfDrive\rclone` |
| Downloaded updates | `%LOCALAPPDATA%\OpenCfDrive\updates` |

OpenCfDrive never writes its own state inside the drive folder, and never puts
it on the server.

The rclone that OpenCfDrive runs listens only on `127.0.0.1`, on a free port,
and needs a login that is made up for each run. Windows ends it whenever the
sync service ends, and OpenCfDrive restarts it if it stops on its own.

## Good to know

- **Files that were already in the folder** before the drive was set up stay
  normal local files. Their edits are still uploaded. Windows can't turn an
  existing file into an online-only one.
- **Pressing F5 in Explorer.** In a folder with something local in it, it
  doesn't ask the server sooner: changes from the server arrive on their own,
  within 30 seconds in a folder that is in use and within 30 minutes in one
  that has been quiet. In an online-only folder, F5 lists the folder from the
  server once 30 seconds have passed since it was last listed; before that, it
  shows the same listing.
- **Many opened folders do not mean many listings.** Only folders that hold
  something local (a downloaded, kept or edited file, or a pinned folder) are
  listed in the background, and those that do not change less and less often
  (see above). Online-only folders are listed when you open them, so opening
  many folders does not drive up per-folder polling.
- **On S3 and other bucket stores**, an empty folder exists only on this
  computer until you put a file in it, because those stores have no real
  folders.
- **"Being used by another process."** A program that opens a file at the
  exact moment OpenCfDrive applies a server change to it can see this error.
  Opening the file again works.
- **Big files on a plain WebDAV server** are uploaded in one request each
  (rclone uploads in parts only to Nextcloud and ownCloud). A proxy in front
  of the server may refuse large requests: Cloudflare's free plan refuses
  anything over 100 MB with "413 Payload Too Large". OpenCfDrive tells you
  which file it couldn't upload. Raise the proxy's limit, or let uploads to
  the server bypass it.
- **Sync states in Explorer's Status column.** OpenCfDrive shows a per-file
  sync state in Explorer's Status column:
  - **Waiting to upload** - the file has a local edit that has not reached the
    server yet; cleared once the upload succeeds.
  - **Conflict copy** - the file is a conflict copy kept beside a server
    version that changed at the same time. It stays marked, also after it is
    uploaded, until you rename or delete it.
  - **Open in another program** - the file can't be read while that program has
    it open; it's uploaded once it's closed
  - **Couldn't sync** - the last sync attempt for the file failed; the reason
    is shown, and the state clears on the next success for that file.
- **No cloud badge on file icons.** OpenCfDrive shows the online/offline state
  and the sync state in Explorer's Status column, not as an overlay on each
  icon. The Status column is what tells you whether a file is online-only,
  downloaded, or waiting on the server.

Something not working? Open an
[issue](https://github.com/dkgs2000/OpenCfDrive/issues) and attach the sync
service log and rclone's log.
