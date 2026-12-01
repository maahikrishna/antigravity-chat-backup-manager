# Antigravity Chat Backup Manager

A lightweight, zero-dependency Windows GUI & System Tray utility that protects your Antigravity IDE chat history (`brain`, `conversations`, and `conversation_summaries.db`) with silent background backups—without flashing terminal or PowerShell windows.

## Why This Exists

Running scheduled PowerShell/batch backup scripts every 1–5 minutes causes distracting terminal window flashes and excessive disk writes when copying gigabytes of chat artifacts repeatedly. **Antigravity Chat Backup Manager** solves this with:

- **Zero Terminal Popups:** Compiled as a native Windows GUI (`winexe`) application that runs quietly in the System Tray.
- **Fast NTFS Hardlink Snapshots:** Only copies files that changed since the previous snapshot and creates instant NTFS hardlinks for unchanged files (skips creating snapshots when nothing changed).
- **Safe Open-SQLite Reading:** Uses shared file read streams (`FileShare.ReadWrite | FileShare.Delete`) so active `.db` / `.db-wal` / `.db-shm` chat files are backed up cleanly while Antigravity is running.
- **Three-Tier Backup & Drive Picker:**
  1. **Primary Fast Snapshots** (e.g., `%USERPROFILE%\AI_Backups\snapshot_*`) on your chosen drive.
  2. **Secondary Off-SSD Drive Mirror** (`<Drive>:\Antigravity_Backups\Latest`) to protect against OS SSD failure or formatting.
  3. **Cloud Zip Archives** (`antigravity_backup_YYYYMMDD_HHmmss.zip`) for Google Drive / OneDrive / Dropbox sync folders without flooding cloud clients with tens of thousands of loose files.
- **Portable Setup & Disaster Recovery Wizard (`AntigravityBackupSetup.exe`):**
  - Automatically synced alongside your Secondary Drive and Cloud backups.
  - Launching it on a freshly formatted PC or new SSD opens a **Restore vs. Set Up as New** wizard that scans all drives and cloud folders, safely backs up any existing `.gemini\antigravity` files, restores your chats and settings, and installs silent boot auto-start.

## What Gets Backed Up

From `%USERPROFILE%\.gemini\antigravity`:
- `brain\` — conversation artifacts, walkthroughs, scratch files, and transcripts
- `conversations\` — `.db` and `.pb` chat thread stores
- `conversation_summaries.db*`, `agyhub_summaries_proto.pb`, `antigravity_state.pbtxt` — conversation index and state

## Building From Source (Windows)

Requires only Windows and the built-in .NET Framework 4.x compiler (`csc.exe`)—no Visual Studio or external SDK needed:

```powershell
.\build.ps1
```

Or double-click `build.bat`. This generates:
- `dist\AntigravityBackupManager.exe`
- `dist\AntigravityBackupSetup.exe`

## Quick Start

1. Build or download `AntigravityBackupManager.exe`.
2. Run it once—the **Setup & Disaster Recovery Wizard** will let you **Restore Existing Backup** or **Set Up as New Installation** and pick your Primary, Off-SSD, and Cloud drives.
3. Closing the dashboard window minimizes it silently to the Windows System Tray. Double-click the tray icon (or launch from the Start Menu) anytime to reopen.

## Command-Line Flags

- `--minimized` / `--tray`: Start silently in the System Tray (used for Windows logon startup).
- `--setup`: Open the Setup & Disaster Recovery Wizard.
- `--restore`: Open the wizard pre-selected on **Restore Existing Backup**.

## License

[GNU General Public License v3.0 (GPL-3.0)](LICENSE)
