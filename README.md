# Antigravity Chat Backup Manager

A lightweight, zero-dependency Windows GUI & System Tray utility that protects your Antigravity IDE chat history (`brain`, `conversations`, and `conversation_summaries.db`) with silent background backups—without flashing terminal or PowerShell windows.

> **Platform Support:** Windows 10 / Windows 11 (uses WinForms, NTFS hardlinks, and Windows Registry startup).

## Why This Exists

Running scheduled PowerShell/batch backup scripts every 1–5 minutes causes distracting terminal window flashes and excessive disk writes when copying gigabytes of chat artifacts repeatedly. **Antigravity Chat Backup Manager** solves this with:

- **Zero Terminal Popups:** Compiled as a native Windows GUI (`winexe`) application that runs quietly in the System Tray.
- **v1.1 Event-Driven `FileSystemWatcher` + In-Memory Index:** Watches Antigravity's folders in real time and caches snapshot/mirror file stamps in memory, so idle 1-minute checks complete in **< 1 ms** with near-zero CPU and disk I/O (with a 30-minute safety rescan).
- **Smart Cache Exclusion Toggle:** Optional checkbox to skip disposable heavy tool/temp caches (`steps`, `tasks`, `.tempmediaStorage`, `browser`) while preserving 100% of chat transcripts (`.system_generated\logs\`), `.md` artifacts, `scratch\`, `conversations\` (`.db`/`.pb`), and `conversation_summaries.db`.
- **Fast NTFS Hardlink Snapshots:** Only copies files that changed since the previous snapshot and creates instant NTFS hardlinks for unchanged files.
- **Safe Open-SQLite Reading:** Uses shared file read streams (`FileShare.ReadWrite | FileShare.Delete`) so active `.db` / `.db-wal` / `.db-shm` chat files are backed up cleanly while Antigravity is running.
- **Three-Tier Backup & Drive Picker:**
  1. **Primary Fast Snapshots** (e.g., `%USERPROFILE%\AI_Backups\snapshot_*`) on your chosen drive.
  2. **Secondary Off-SSD Drive Mirror** (`<Drive>:\Antigravity_Backups\Latest`) to protect against OS SSD failure or formatting.
  3. **Cloud Zip Archives** (`antigravity_backup_YYYYMMDD_HHmmss.zip`) for Google Drive / OneDrive / Dropbox sync folders without flooding cloud clients with tens of thousands of loose files.
- **Portable Setup & Disaster Recovery Wizard (`AntigravityBackupSetup.exe`):**
  - Automatically synced alongside your Secondary Drive and Cloud backups.
  - Launching it on a freshly formatted PC or new SSD opens a **Restore vs. Set Up as New** wizard that scans all drives and cloud folders, safely backs up any existing `.gemini\antigravity` files, restores your chats and settings, and installs silent boot auto-start.

## Download Prebuilt Binaries (GitHub Releases)

Prebuilt Windows executables (`AntigravityBackupManager.exe`, `AntigravityBackupSetup.exe`, and `SHA256SUMS.txt`) are published automatically via GitHub Actions on the **[Releases](../../releases)** page.

> **Windows SmartScreen Note:** Because these open-source binaries are not Authenticode-signed with a commercial EV certificate, Windows SmartScreen may show *"Windows protected your PC"* on first run. Click **More info → Run anyway** (or verify `SHA256SUMS.txt` / build directly from source below).

## What Gets Backed Up

From `%USERPROFILE%\.gemini\antigravity`:
- `brain\` — conversation artifacts, walkthroughs, scratch files, and transcripts (`logs\`)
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

1. Download from **Releases** or build `AntigravityBackupManager.exe`.
2. Run it once—the **Setup & Disaster Recovery Wizard** will let you **Restore Existing Backup** or **Set Up as New Installation** and pick your Primary, Off-SSD, and Cloud drives.
3. Closing the dashboard window minimizes it silently to the Windows System Tray. Double-click the tray icon (or launch from the Start Menu) anytime to reopen.

## Command-Line Flags

- `--minimized` / `--tray`: Start silently in the System Tray (used for Windows logon startup).
- `--setup`: Open the Setup & Disaster Recovery Wizard.
- `--restore`: Open the wizard pre-selected on **Restore Existing Backup**.

## License

[GNU General Public License v3.0 (GPL-3.0)](LICENSE)
