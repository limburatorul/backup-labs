# Backup Labs

Backups for Windows that you set up once and stop thinking about. Pick any folders (or whole drives),
pick where the backups go, and Backup Labs keeps them, on a schedule, when files change, or when you
plug in the backup drive.

**[Download the installer](https://github.com/limburatorul/backup-labs/releases/latest)** — Windows 10/11, x64. Installs for every user in `C:\Program Files\ProtagonistLabs\Backup Labs` (installing and updating ask for admin rights once). The app updates itself.
Screenshots, a comparison with other backup tools and the full guide: **[protagonistlabs.app/backuplabs](https://protagonistlabs.app/backuplabs/?utm_source=github&utm_medium=readme&utm_campaign=backuplabs)**.

## What it does

- **Incremental backups you can browse.** Every backup is a normal folder named by its date. Files that
  didn't change are NTFS hard links to the previous backup, so they take no extra space, and any backup can
  be deleted without breaking the others.
- **Or archives:** one `.bkl` file per backup with four compression levels, or **encrypted**
  (AES-256-GCM, key from your password with PBKDF2-SHA256, 600,000 iterations). A plain `.bkl` is an
  ordinary zip inside: 7-Zip and other archivers open it as it is, and renamed to `.zip` it opens in
  Explorer, so your files stay reachable without Backup Labs. Encrypted archives open only in Backup Labs,
  and only with the password. Backups made before 1.3.0 as `.zip` are still listed, restored and pruned.
- **Double-click a `.bkl`** and it opens in Backup Labs, on the Restore panel for that file, wherever it
  is: restore it whole into a folder, or look through its folders, or find one file in it. An encrypted one asks for its password. A
  backup in one of your jobs' destinations can also go back to its original places.
- **Several jobs**, each with its own folders, destination, format, schedule and retention, listed by newest
  backup, next backup, name or the order they were added.
- **When:** manually, hourly, every 6 hours, daily at a time you choose or weekly on a day and time you
  choose; a minute after files change; and when the backup drive is plugged in (found again even if it comes
  back under another letter). If the PC is off or asleep at that time, the backup runs once when it is next
  on. A new job never starts by itself while you set it up: it waits for its first time, or for "Back up now".
- **Back up our apps' data:** one click makes a job for the settings and data of the Protagonist Labs apps
  on this PC (`%APPDATA%\ProtagonistLabs`, where every studio app keeps its data), leaving out covers,
  trailers and caches the apps download again. It asks only where the backups go; a second click opens it.
- **Smart retention:** everything from the last day, one a day for a month, one a week for a year. Or simply the last N.
- **Exclusions:** `node_modules; *.tmp; C:\Users\me\AppData`.
- **Databases: MySQL, MariaDB, SQL Server and PostgreSQL.** "Databases…" connects to a server and lists its databases; the ones you
  tick are backed up with the job, in its format and schedule. In a Zip or Encrypted job, MySQL, MariaDB and PostgreSQL
  dumps go straight into the archive as the server sends them, so a database larger than the PC's free space can be
  backed up. There a dump is compressed with zstd on up to eight threads and kept as `name.sql.zst`: the job chooses
  Fastest (3), Fast (6), Balanced (9), Small (12) or Smallest (15), the number being zstd's level, or None for a plain
  `name.sql`. A job with only databases shows that choice as its Compression; one with files too has both rows. A
  restore writes the dump back as the `.sql`, and by hand it opens in any tool that reads
  `.zst`, a recent 7-Zip among them. zstd comes from [ZstdSharp](https://github.com/oleg-st/ZstdSharp) (MIT). In a Folders job, in a job that backs up open files, and for SQL Server, they are saved as files before each backup. MySQL and MariaDB:
  one `.sql` a database through `mysqldump` (from MySQL, MariaDB or MySQL Workbench, which must be on the PC), unchanged
  databases stay unchanged files. SQL Server: one `.bak` a database, `BACKUP DATABASE … WITH COPY_ONLY`, so your own
  chain of backups is left alone; a server on this PC writes straight into Backup Labs' folder, one on another computer
  into a shared folder you name. PostgreSQL: one `.sql` a database through `pg_dump` (from PostgreSQL or pgAdmin, which
  must be on the PC). Restored to the original places, the databases go back on their server, after asking:
  each one there is replaced.
- **Open files** (Outlook `.pst`, databases) through a Volume Shadow Copy. Windows asks for administrator
  permission at each such backup.
- **Restore** a whole backup to the original places or to another folder, **open one** and take a file or a folder
  from it, or **find one file** and bring back any of its versions. A message says how the restore ended.
- **Overview of each job:** whether its files are backed up, the drives they are on and the drive the backups go to, with
  the room left there and about how much the next backup may take. A warning comes when that no longer fits.
- **Drive health:** for every drive the jobs read from or save to, what the drive says about itself (SMART, or NVMe's health
  log), read without administrator rights when the app starts, once a day and after each backup. Unstable sectors, read errors
  or the drive's own alarm count as "may be failing", and so does a growing number of replaced sectors; a few replaced ones
  that don't grow are only "worth watching". You are told when a problem starts and when it gets worse. Many USB enclosures
  and all network folders don't pass this on: for those the app says that the health isn't available. It is an early warning,
  not a full diagnostic.
- **Eject** a USB backup drive from the job's page, external hard disks and SSDs included, whenever
  no backup or restore is running. It says when the drive is still in use.
- **History:** every run of a job, with when it started, how long it took, how much the files held, how much room the
  backup takes on the drive (the archive, or in a Folders job the new and changed files) and how it ended. The last
  300 runs of each job are kept. **Open backup** on a run shows the backup it made, folder by folder or by a file's
  name, and restores a file, a folder or all of it from there.
- **Clone a drive:** an SD card, a USB stick, a hard disk or SSD, sector by sector, to a raw `.img` (Etcher,
  Win32 Disk Imager and `dd` read it) or straight onto another disk, and an image back onto a disk. Every
  sector, or only the space NTFS uses. The disk Windows runs from can be copied (through a shadow copy),
  never written to. Onto a bigger disk, the GPT backup table moves to the new end, a recovery partition at
  the end moves along, and the partition before it grows, file system included; onto a smaller one, as long
  as the partitions fit. Verified by reading everything back. Needs administrator permission.
- Lives in the tray, starts with Windows if you want, progress bar and cancel for everything.
- **Homeport's apps:** "Net Labs, Homeport…", "Homeport's apps…" connects to a [Homeport](https://protagonistlabs.app/homeport/) server
  (1.0.13 or newer) with its address and admin password. Homeport makes the backups of its Docker apps, every day at the time set
  there; each run here fetches the newest one of every app and backs it up with the job. Backup Labs keeps a key that only reads
  backups, not the password. Tick the apps this PC takes; the choice can be changed later without the password.
  To put an app back: in Homeport, Backups…, Restore from a file….
- **Works with [SpaceScan](https://protagonistlabs.app/spacescan/?utm_source=github&utm_medium=readme&utm_campaign=backuplabs):**
  it names your backup folders and the folders you back up, backs a folder up from its row menu, and opens
  on a backup drive that's full.
- **Works with [Stash](https://protagonistlabs.app/stash/?utm_source=github&utm_medium=readme&utm_campaign=backuplabs):**
  its Thunderbird and Firefox backups get versions here, on another disk or NAS. Stash hands over its backup
  folder as the job "Thunderbird backups (Stash)"; before each run that job is pointed at the folder Stash
  names in `%APPDATA%\ProtagonistLabs\data\stash.items.json`, so moving the folder in Stash needs nothing here.
- **For AI agents (MCP):** `BackupLabs.exe --mcp` is a Model Context Protocol server on standard input and output.
  Tools: `list_jobs`, `list_backups`, `find_file`, `run_backup` (in the running app, as `--run`), `verify_backup`.
  Nothing restores or deletes, and nothing listens on the network. "Connect to Claude" under the version adds it to
  Claude Desktop and puts the Claude Code command on the clipboard:
  `claude mcp add --scope user backup-labs -- "C:\Program Files\ProtagonistLabs\Backup Labs\BackupLabs.exe" --mcp`

Nothing leaves your computer: no account, no cloud, no telemetry. The only network call is the update check
against this repository's releases; untick "Automatic update checks" and it is made only when you click Check for updates.

**Install updates automatically** (off by default) installs new versions without asking, when no backup runs and the window is
closed or minimized; while it is open, you are told about a new version instead. Windows asks for permission once, when you turn it on: it makes a scheduled task that runs as SYSTEM, takes
no input, and installs only a newer Backup Labs whose installer is signed by the signer of the installed one (`AutoInstall.cs`).
Its log is `updates\updates.log` in the program's folder. Turning it off, or uninstalling, deletes the task.

## Build

Needs the .NET 10 SDK and [Inno Setup 6](https://jrsoftware.org/isinfo.php).

```powershell
.\build.ps1            # engine tests, self-contained publish, dist\BackupLabs-<version>-setup.exe
dotnet run --project tests   # engine tests alone
```

The version lives only in `<Version>` in `Backup.csproj`. A release is
`gh release create v<version> dist\BackupLabs-<version>-setup.exe`; the updater picks up the latest release
whose asset ends in `setup.exe` and checks it against the SHA-256 GitHub publishes.

## Layout

| File | What |
|---|---|
| `Engine.cs` | backup, retention, restore, file versions, shadow copies |
| `Crypto.cs` | the encrypted archive stream, the saved password (DPAPI) |
| `Program.cs` | entry point, USB drive tracking, the elevated run for open files |
| `Databases.cs`, `DbDialog.xaml` | MySQL/MariaDB, SQL Server and PostgreSQL databases dumped before a run, or straight into its archive, and put back after a restore |
| `Health.cs`, `MainWindow.Drives.cs` | drive health and free space; a job's Overview and the Drives page |
| `Jobs.cs` | jobs, settings (and reading older settings files), when a job runs (`Schedule`), each job's history of runs |
| `Ecosystem.cs` | the shared `%APPDATA%\ProtagonistLabs` folder: card, jobs file, sister apps, the apps' data job |
| `MainWindow.xaml(.cs)` | the window, tray, scheduling, real-time watching |
| `Updater.cs`, `UpdateDialog.xaml` | self-update from GitHub releases |
| `AutoInstall.cs` | updates that install by themselves: the scheduled task, and what it accepts |
| `installer/` | Inno Setup script and the icon generator |
| `Mcp.cs` | the MCP server for AI agents (`--mcp`) |
| `tests/` | engine checks (`--vss <file>` runs the shadow-copy check, needs admin); `mcp_check.py <exe>` checks `--mcp` end to end |

Settings and the log are in `%APPDATA%\ProtagonistLabs\Backup Labs` (moved there from `%APPDATA%\BackupLabs` in 1.6.0, by the installer or at the first start).

Archives are `<date>.bkl`. Plain or encrypted is told by the first 8 bytes (`BKLENC1\0` = encrypted, see
`Crypto.cs`), never by the extension. The installer registers `.bkl` for every user
(`HKLM\Software\Classes\.bkl` → `BackupLabs.Backup`, "Backup Labs backup", the app's icon) and removes it on
uninstall; opening one runs `BackupLabs.exe --open "<file>"`, which a running copy takes over.

For UI checks only: `BACKUPLABS_TEST_ROOT=<folder>` runs a separate copy whose settings, log and
ProtagonistLabs folder live in that folder, with its own single-instance names and no autostart writes, so it
never touches or hands its arguments to your own Backup Labs.

## More from Protagonist Labs

- [SpaceScan](https://protagonistlabs.app/spacescan/?utm_source=github&utm_medium=readme&utm_campaign=backuplabs): see what is filling up a drive, free.
- [File Labs](https://protagonistlabs.app/filelabs/?utm_source=github&utm_medium=readme&utm_campaign=backuplabs): a free dual-pane file manager.
- [All apps](https://protagonistlabs.app/?utm_source=github&utm_medium=readme&utm_campaign=backuplabs): Windows apps that each do one job properly.
