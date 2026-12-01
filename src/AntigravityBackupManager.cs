using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;

namespace AntigravityBackupManager
{
    internal static class NativeMethods
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool CreateHardLinkW(string lpFileName, string lpExistingFileName, IntPtr lpSecurityAttributes);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        internal static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    }

    [DataContract]
    public class BackupSettings
    {
        [DataMember] public int IntervalMinutes { get; set; }
        [DataMember] public int MaxSnapshots { get; set; }
        [DataMember] public string DestinationDir { get; set; }
        [DataMember] public bool IncludeBrain { get; set; }
        [DataMember] public bool IncludeConversations { get; set; }
        [DataMember] public bool IncludeStateFiles { get; set; }
        [DataMember] public bool ExcludeHeavyCaches { get; set; }
        [DataMember] public bool Paused { get; set; }

        // Secondary off-SSD / external drive mirror
        [DataMember] public bool EnableSecondaryMirror { get; set; }
        [DataMember] public string SecondaryMirrorDir { get; set; }
        [DataMember] public int SecondaryIntervalMinutes { get; set; }

        // Cloud compressed archive backup (Google Drive / OneDrive / etc.)
        [DataMember] public bool EnableCloudBackup { get; set; }
        [DataMember] public string CloudBackupDir { get; set; }
        [DataMember] public int CloudIntervalMinutes { get; set; }
        [DataMember] public int CloudMaxZips { get; set; }

        [OnDeserializing]
        private void OnDeserializing(StreamingContext context)
        {
            ExcludeHeavyCaches = true;
        }

        public BackupSettings()
        {
            IntervalMinutes = 1;
            MaxSnapshots = 60;
            DestinationDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "AI_Backups"
            );
            IncludeBrain = true;
            IncludeConversations = true;
            IncludeStateFiles = true;
            ExcludeHeavyCaches = true;
            Paused = false;

            EnableSecondaryMirror = false;
            SecondaryMirrorDir = "";
            SecondaryIntervalMinutes = 5;

            EnableCloudBackup = false;
            CloudBackupDir = "";
            CloudIntervalMinutes = 30;
            CloudMaxZips = 5;
        }
    }

    [DataContract]
    public class SnapshotMeta
    {
        [DataMember] public string Name { get; set; }
        [DataMember] public string CreatedUtc { get; set; }
        [DataMember] public int TotalFiles { get; set; }
        [DataMember] public int CopiedFiles { get; set; }
        [DataMember] public int LinkedFiles { get; set; }
        [DataMember] public int ErrorFiles { get; set; }
        [DataMember] public long CopiedBytes { get; set; }
        [DataMember] public double DurationSeconds { get; set; }
    }

    public class BackupRunResult
    {
        public bool SkippedNoChanges;
        public bool FastWatcherSkip;
        public string SnapshotName;
        public int TotalFiles;
        public int CopiedFiles;
        public int LinkedFiles;
        public int ErrorFiles;
        public long CopiedBytes;
        public double DurationSeconds;

        public bool SecondarySynced;
        public int SecondaryCopied;
        public int SecondaryRemoved;
        public string SecondaryError;

        public bool CloudSynced;
        public string CloudZipName;
        public long CloudZipBytes;
        public string CloudError;

        public List<string> Warnings = new List<string>();
    }

    public struct FileStamp
    {
        public long Length;
        public DateTime LastWriteTimeUtc;
    }

    public class SourceFileEntry
    {
        public string RelPath;
        public string FullName;
        public long Length;
        public DateTime LastWriteTimeUtc;
        public DateTime LastWriteTime;
    }

    public class DriveOption
    {
        public string RootPath;
        public string DefaultBackupFolder;
        public string DisplayLabel;
        public bool IsSystemDrive;
        public bool IsCloudLikely;

        public override string ToString()
        {
            return DisplayLabel;
        }
    }

    public class DiscoveredBackup
    {
        public string FullPath;
        public bool IsZip;
        public string SourceLabel;
        public string TimestampText;
        public string SettingsFilePath;

        public override string ToString()
        {
            return string.Format("[{0}] {1} ({2})", SourceLabel, Path.GetFileName(FullPath), TimestampText);
        }
    }

    internal static class BackupCore
    {
        internal const string AppTitle = "Antigravity Chat Backup Manager v1.1";
        internal const string RegistryRunName = "AntigravityBackupManager";
        internal const string MetaFileName = ".snapshot_meta.json";
        internal const string SettingsFileName = "backup_settings.json";
        internal const string SetupExeName = "AntigravityBackupSetup.exe";
        internal const string ManagerExeName = "AntigravityBackupManager.exe";

        internal static bool IsExcludedCacheSubdir(string dirFullPath)
        {
            if (string.IsNullOrEmpty(dirFullPath)) return false;
            string norm = dirFullPath.Replace('/', '\\').TrimEnd('\\').ToLowerInvariant();
            if (norm.EndsWith("\\.system_generated\\steps")) return true;
            if (norm.EndsWith("\\.system_generated\\tasks")) return true;
            if (norm.EndsWith("\\.tempmediastorage")) return true;
            if (norm.EndsWith("\\browser")) return true;
            return false;
        }

        internal static bool IsExcludedCachePath(string fullPath)
        {
            if (string.IsNullOrEmpty(fullPath)) return false;
            string norm = fullPath.Replace('/', '\\').ToLowerInvariant();
            if (norm.Contains("\\.system_generated\\steps\\") || norm.EndsWith("\\.system_generated\\steps")) return true;
            if (norm.Contains("\\.system_generated\\tasks\\") || norm.EndsWith("\\.system_generated\\tasks")) return true;
            if (norm.Contains("\\.tempmediastorage\\") || norm.EndsWith("\\.tempmediastorage")) return true;
            if (norm.Contains("\\browser\\") || norm.EndsWith("\\browser")) return true;
            return false;
        }

        internal static string DefaultInstallDir
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    "AI_Backups"
                );
            }
        }

        internal static string DefaultInstalledExePath
        {
            get { return Path.Combine(DefaultInstallDir, ManagerExeName); }
        }

        internal static string DefaultSettingsPath
        {
            get { return Path.Combine(DefaultInstallDir, SettingsFileName); }
        }

        internal static string AntigravityRoot
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                    ".gemini", "antigravity"
                );
            }
        }

        internal static string ShortcutPath
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Programs),
                    "Antigravity Backup Manager.lnk"
                );
            }
        }

        internal static List<DriveOption> GetAvailableDrives()
        {
            List<DriveOption> list = new List<DriveOption>();
            string sysRoot = Path.GetPathRoot(Environment.SystemDirectory);

            foreach (DriveInfo d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady) continue;
                    string root = d.Name;
                    string label = string.IsNullOrEmpty(d.VolumeLabel) ? d.DriveType.ToString() : d.VolumeLabel;
                    double freeGb = d.AvailableFreeSpace / (1024.0 * 1024.0 * 1024.0);
                    bool isSys = string.Equals(root, sysRoot, StringComparison.OrdinalIgnoreCase);
                    string myDrive = Path.Combine(root, "My Drive");
                    bool isCloud = Directory.Exists(myDrive) || label.IndexOf("Google Drive", StringComparison.OrdinalIgnoreCase) >= 0;

                    string defaultFolder;
                    if (isSys)
                    {
                        defaultFolder = DefaultInstallDir;
                    }
                    else if (isCloud && Directory.Exists(myDrive))
                    {
                        defaultFolder = Path.Combine(myDrive, "Antigravity_Backups");
                    }
                    else
                    {
                        defaultFolder = Path.Combine(root, "Antigravity_Backups");
                    }

                    DriveOption opt = new DriveOption();
                    opt.RootPath = root;
                    opt.DefaultBackupFolder = defaultFolder;
                    opt.IsSystemDrive = isSys;
                    opt.IsCloudLikely = isCloud;
                    opt.DisplayLabel = string.Format(
                        "{0} [{1}] - {2:0.0} GB free{3}",
                        root.TrimEnd('\\'),
                        label,
                        freeGb,
                        isSys ? " (OS Drive)" : (isCloud ? " (Cloud)" : "")
                    );
                    list.Add(opt);
                }
                catch { }
            }

            // Also include local OneDrive / Dropbox / TeraBox sync folders if present
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            string[] cloudFolders = new string[]
            {
                Path.Combine(userProfile, "OneDrive"),
                Path.Combine(userProfile, "Dropbox"),
                Path.Combine(userProfile, "Google Drive")
            };
            foreach (string cf in cloudFolders)
            {
                try
                {
                    if (Directory.Exists(cf))
                    {
                        DriveOption opt = new DriveOption();
                        opt.RootPath = cf;
                        opt.DefaultBackupFolder = Path.Combine(cf, "Antigravity_Backups");
                        opt.IsSystemDrive = false;
                        opt.IsCloudLikely = true;
                        opt.DisplayLabel = Path.GetFileName(cf) + " Folder (" + cf + ")";
                        list.Add(opt);
                    }
                }
                catch { }
            }

            return list;
        }

        internal static string SuggestOffSsdDir()
        {
            string sysRoot = Path.GetPathRoot(Environment.SystemDirectory);
            foreach (DriveInfo d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady) continue;
                    if (string.Equals(d.Name, sysRoot, StringComparison.OrdinalIgnoreCase)) continue;
                    if (Directory.Exists(Path.Combine(d.Name, "My Drive"))) continue;
                    if (d.DriveType == DriveType.Fixed || d.DriveType == DriveType.Removable)
                    {
                        if (d.AvailableFreeSpace > 5L * 1024L * 1024L * 1024L)
                        {
                            return Path.Combine(d.Name, "Antigravity_Backups");
                        }
                    }
                }
                catch { }
            }
            return "";
        }

        internal static string SuggestCloudDir()
        {
            foreach (DriveInfo d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady) continue;
                    string myDrive = Path.Combine(d.Name, "My Drive");
                    if (Directory.Exists(myDrive))
                    {
                        return Path.Combine(myDrive, "Antigravity_Backups");
                    }
                }
                catch { }
            }
            return "";
        }

        internal static BackupSettings LoadSettings(string path)
        {
            BackupSettings loaded = LoadJson<BackupSettings>(path);
            if (loaded == null)
            {
                loaded = new BackupSettings();
                string sec = SuggestOffSsdDir();
                if (!string.IsNullOrEmpty(sec))
                {
                    loaded.EnableSecondaryMirror = true;
                    loaded.SecondaryMirrorDir = sec;
                }
                string cld = SuggestCloudDir();
                if (!string.IsNullOrEmpty(cld))
                {
                    loaded.EnableCloudBackup = true;
                    loaded.CloudBackupDir = cld;
                }
            }
            if (loaded.IntervalMinutes < 1) loaded.IntervalMinutes = 1;
            if (loaded.MaxSnapshots < 1) loaded.MaxSnapshots = 20;
            if (loaded.SecondaryIntervalMinutes < 1) loaded.SecondaryIntervalMinutes = 5;
            if (loaded.CloudIntervalMinutes < 5) loaded.CloudIntervalMinutes = 30;
            if (loaded.CloudMaxZips < 1) loaded.CloudMaxZips = 5;
            return loaded;
        }

        internal static void SaveSettings(string path, BackupSettings settings)
        {
            string dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            SaveJson(path, settings);
        }

        internal static T LoadJson<T>(string path) where T : class
        {
            if (!File.Exists(path)) return null;
            try
            {
                DataContractJsonSerializer ser = new DataContractJsonSerializer(typeof(T));
                using (FileStream fs = File.OpenRead(path))
                {
                    return ser.ReadObject(fs) as T;
                }
            }
            catch { return null; }
        }

        internal static void SaveJson<T>(string path, T obj)
        {
            try
            {
                DataContractJsonSerializer ser = new DataContractJsonSerializer(typeof(T));
                using (FileStream fs = File.Create(path))
                {
                    ser.WriteObject(fs, obj);
                }
            }
            catch { }
        }

        internal static bool IsAutoStartEnabled()
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", false))
                {
                    if (key == null) return false;
                    object val = key.GetValue(RegistryRunName);
                    return val != null && !string.IsNullOrEmpty(val.ToString());
                }
            }
            catch { return false; }
        }

        internal static void SetAutoStart(bool enable, string exePath)
        {
            try
            {
                using (RegistryKey key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run", true))
                {
                    if (key == null) return;
                    if (enable)
                    {
                        key.SetValue(RegistryRunName, "\"" + exePath + "\" --minimized");
                    }
                    else
                    {
                        key.DeleteValue(RegistryRunName, false);
                    }
                }
            }
            catch { }
        }

        internal static void CreateStartMenuShortcut(string exePath)
        {
            try
            {
                string lnkPath = ShortcutPath;
                string ps = string.Format(
                    "$w = New-Object -ComObject WScript.Shell; $s = $w.CreateShortcut('{0}'); $s.TargetPath = '{1}'; $s.WorkingDirectory = '{2}'; $s.IconLocation = '{1},0'; $s.Description = 'Antigravity Chat Backup Manager'; $s.Save()",
                    lnkPath.Replace("'", "''"),
                    exePath.Replace("'", "''"),
                    Path.GetDirectoryName(exePath).Replace("'", "''")
                );
                ProcessStartInfo psi = new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"" + ps.Replace("\"", "\\\"") + "\"");
                psi.CreateNoWindow = true;
                psi.UseShellExecute = false;
                psi.WindowStyle = ProcessWindowStyle.Hidden;
                using (Process p = Process.Start(psi))
                {
                    if (p != null) p.WaitForExit(5000);
                }
            }
            catch { }
        }

        internal static void SyncPortableSetupToFolder(string targetDir)
        {
            if (string.IsNullOrEmpty(targetDir)) return;
            try
            {
                Directory.CreateDirectory(targetDir);
                string selfExe = Application.ExecutablePath;
                string dstSetup = Path.Combine(targetDir, SetupExeName);
                bool needCopy = !File.Exists(dstSetup);
                if (!needCopy)
                {
                    FileInfo sInfo = new FileInfo(selfExe);
                    FileInfo dInfo = new FileInfo(dstSetup);
                    if (sInfo.Length != dInfo.Length || Math.Abs((sInfo.LastWriteTimeUtc - dInfo.LastWriteTimeUtc).TotalSeconds) > 2.0)
                    {
                        needCopy = true;
                    }
                }
                if (needCopy)
                {
                    File.Copy(selfExe, dstSetup, true);
                }

                if (File.Exists(DefaultSettingsPath))
                {
                    string dstSettings = Path.Combine(targetDir, SettingsFileName);
                    File.Copy(DefaultSettingsPath, dstSettings, true);
                }
            }
            catch { }
        }

        internal static Bitmap CreateLogoBitmap(int size, Color gradStart, Color gradEnd, Color arrowColor)
        {
            Bitmap bmp = new Bitmap(size, size);
            using (Graphics g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.Clear(Color.Transparent);

                float s = (float)size;
                float pad = s * 0.06f;
                float w = s - 2f * pad;
                float r = s * 0.22f;

                using (GraphicsPath path = new GraphicsPath())
                {
                    path.AddArc(pad, pad, r * 2f, r * 2f, 180f, 90f);
                    path.AddArc(pad + w - r * 2f, pad, r * 2f, r * 2f, 270f, 90f);
                    path.AddArc(pad + w - r * 2f, pad + w - r * 2f, r * 2f, r * 2f, 0f, 90f);
                    path.AddArc(pad, pad + w - r * 2f, r * 2f, r * 2f, 90f, 90f);
                    path.CloseFigure();

                    RectangleF rect = new RectangleF(pad, pad, w, w);
                    using (LinearGradientBrush brush = new LinearGradientBrush(rect, gradStart, gradEnd, 45f))
                    {
                        g.FillPath(brush, path);
                    }
                    using (Pen border = new Pen(Color.FromArgb(160, 255, 255, 255), Math.Max(1f, s * 0.04f)))
                    {
                        g.DrawPath(border, path);
                    }
                }

                float bx = s * 0.23f;
                float by = s * 0.23f;
                float bw = s * 0.54f;
                float bh = s * 0.42f;
                float br = s * 0.12f;
                using (GraphicsPath bPath = new GraphicsPath())
                {
                    bPath.AddArc(bx, by, br * 2f, br * 2f, 180f, 90f);
                    bPath.AddArc(bx + bw - br * 2f, by, br * 2f, br * 2f, 270f, 90f);
                    bPath.AddArc(bx + bw - br * 2f, by + bh - br * 2f, br * 2f, br * 2f, 0f, 90f);
                    bPath.AddLine(bx + bw * 0.45f, by + bh, bx + bw * 0.24f, by + bh + s * 0.12f);
                    bPath.AddLine(bx + bw * 0.24f, by + bh + s * 0.12f, bx + bw * 0.26f, by + bh);
                    bPath.AddArc(bx, by + bh - br * 2f, br * 2f, br * 2f, 90f, 90f);
                    bPath.CloseFigure();

                    using (SolidBrush bubbleBrush = new SolidBrush(Color.FromArgb(40, 255, 255, 255)))
                    {
                        g.FillPath(bubbleBrush, bPath);
                    }
                    using (Pen bubblePen = new Pen(Color.White, Math.Max(1.2f, s * 0.055f)))
                    {
                        bubblePen.LineJoin = LineJoin.Round;
                        g.DrawPath(bubblePen, bPath);
                    }
                }

                using (Pen arrowPen = new Pen(arrowColor, Math.Max(1.3f, s * 0.07f)))
                {
                    arrowPen.StartCap = LineCap.Round;
                    arrowPen.EndCap = LineCap.Round;
                    float cx = s * 0.50f;
                    g.DrawLine(arrowPen, cx, s * 0.31f, cx, s * 0.55f);
                    g.DrawLine(arrowPen, cx - s * 0.11f, s * 0.45f, cx, s * 0.55f);
                    g.DrawLine(arrowPen, cx + s * 0.11f, s * 0.45f, cx, s * 0.55f);
                }
            }
            return bmp;
        }

        internal static Icon LoadAppIconOrFallback(Icon fallback)
        {
            try
            {
                Icon ico = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (ico != null) return ico;
            }
            catch { }
            return fallback;
        }

        internal static bool TryCopyShared(string srcPath, string dstPath, DateTime lastWriteUtc, out string error)
        {
            error = null;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    string parent = Path.GetDirectoryName(dstPath);
                    if (!string.IsNullOrEmpty(parent) && !Directory.Exists(parent))
                    {
                        Directory.CreateDirectory(parent);
                    }
                    using (FileStream src = new FileStream(srcPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                    using (FileStream dst = new FileStream(dstPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        src.CopyTo(dst, 65536);
                    }
                    File.SetLastWriteTimeUtc(dstPath, lastWriteUtc);
                    return true;
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    if (attempt == 0) Thread.Sleep(100);
                }
            }
            return false;
        }

        internal static List<DiscoveredBackup> ScanForBackups(string extraDir)
        {
            List<DiscoveredBackup> results = new List<DiscoveredBackup>();
            HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            List<string> candidateDirs = new List<string>();
            if (!string.IsNullOrEmpty(extraDir)) candidateDirs.Add(extraDir);
            candidateDirs.Add(DefaultInstallDir);

            string userProf = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            candidateDirs.Add(Path.Combine(userProf, "OneDrive", "Antigravity_Backups"));

            foreach (DriveInfo d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady) continue;
                    candidateDirs.Add(Path.Combine(d.Name, "Antigravity_Backups"));
                    candidateDirs.Add(Path.Combine(d.Name, "AI_Backups"));
                    string myDrive = Path.Combine(d.Name, "My Drive");
                    if (Directory.Exists(myDrive))
                    {
                        candidateDirs.Add(Path.Combine(myDrive, "Antigravity_Backups"));
                        candidateDirs.Add(Path.Combine(myDrive, "AI_Backups"));
                    }
                }
                catch { }
            }

            foreach (string dir in candidateDirs)
            {
                try
                {
                    if (!Directory.Exists(dir)) continue;
                    string settingsCand = Path.Combine(dir, SettingsFileName);
                    string hasSettings = File.Exists(settingsCand) ? settingsCand : null;

                    string latestDir = Path.Combine(dir, "Latest");
                    if (Directory.Exists(latestDir) && seen.Add(latestDir))
                    {
                        results.Add(new DiscoveredBackup
                        {
                            FullPath = latestDir,
                            IsZip = false,
                            SourceLabel = "Mirror",
                            TimestampText = Directory.GetLastWriteTime(latestDir).ToString("yyyy-MM-dd HH:mm"),
                            SettingsFilePath = hasSettings
                        });
                    }

                    string[] zips = Directory.GetFiles(dir, "antigravity_backup_*.zip");
                    Array.Sort(zips, StringComparer.OrdinalIgnoreCase);
                    for (int i = zips.Length - 1; i >= 0 && i >= zips.Length - 5; i--)
                    {
                        if (seen.Add(zips[i]))
                        {
                            results.Add(new DiscoveredBackup
                            {
                                FullPath = zips[i],
                                IsZip = true,
                                SourceLabel = "Cloud Zip",
                                TimestampText = File.GetLastWriteTime(zips[i]).ToString("yyyy-MM-dd HH:mm"),
                                SettingsFilePath = hasSettings
                            });
                        }
                    }

                    string[] snaps = Directory.GetDirectories(dir, "snapshot_*");
                    Array.Sort(snaps, StringComparer.OrdinalIgnoreCase);
                    for (int i = snaps.Length - 1; i >= 0 && i >= snaps.Length - 5; i--)
                    {
                        if (File.Exists(Path.Combine(snaps[i], MetaFileName)) && seen.Add(snaps[i]))
                        {
                            results.Add(new DiscoveredBackup
                            {
                                FullPath = snaps[i],
                                IsZip = false,
                                SourceLabel = "Snapshot",
                                TimestampText = Directory.GetCreationTime(snaps[i]).ToString("yyyy-MM-dd HH:mm"),
                                SettingsFilePath = hasSettings
                            });
                        }
                    }

                    string[] legacy = Directory.GetDirectories(dir, "brain_backup_*");
                    Array.Sort(legacy, StringComparer.OrdinalIgnoreCase);
                    for (int i = legacy.Length - 1; i >= 0 && i >= legacy.Length - 2; i--)
                    {
                        if (seen.Add(legacy[i]))
                        {
                            results.Add(new DiscoveredBackup
                            {
                                FullPath = legacy[i],
                                IsZip = false,
                                SourceLabel = "Legacy Brain",
                                TimestampText = Directory.GetCreationTime(legacy[i]).ToString("yyyy-MM-dd HH:mm"),
                                SettingsFilePath = hasSettings
                            });
                        }
                    }
                }
                catch { }
            }

            return results;
        }

        internal static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            double kb = bytes / 1024.0;
            if (kb < 1024) return kb.ToString("0.0") + " KB";
            double mb = kb / 1024.0;
            if (mb < 1024) return mb.ToString("0.0") + " MB";
            return (mb / 1024.0).ToString("0.00") + " GB";
        }
    }

    public class SetupWizardForm : Form
    {
        private RadioButton _radRestore;
        private RadioButton _radNew;

        // Restore panel controls
        private Panel _pnlRestore;
        private ComboBox _cmbDiscovered;
        private Button _btnScanBackups;
        private TextBox _txtRestoreSource;
        private Button _btnBrowseFolder;
        private Button _btnBrowseZip;
        private CheckBox _chkRestoreChats;
        private CheckBox _chkRestoreSettings;
        private CheckBox _chkInstallAfterRestore;
        private Label _lblRestoreInfo;

        // New setup panel controls
        private Panel _pnlNew;
        private ComboBox _cmbPrimaryDrive;
        private TextBox _txtNewPrimaryDir;
        private CheckBox _chkNewEnableSecondary;
        private ComboBox _cmbSecondaryDrive;
        private TextBox _txtNewSecondaryDir;
        private CheckBox _chkNewEnableCloud;
        private ComboBox _cmbCloudDrive;
        private TextBox _txtNewCloudDir;
        private NumericUpDown _numNewInterval;
        private CheckBox _chkNewExcludeCaches;
        private CheckBox _chkNewAutoStart;
        private CheckBox _chkNewShortcut;

        private Button _btnExecute;
        private Button _btnCancel;
        private ProgressBar _progress;
        private Label _lblWizardStatus;

        private bool _updatingCombos = false;
        private List<DriveOption> _drives = new List<DriveOption>();

        public string InstalledExePath { get; private set; }
        public bool CompletedSuccessfully { get; private set; }

        public SetupWizardForm(bool preferRestoreMode)
        {
            Text = "Antigravity Backup — Setup & Disaster Recovery Wizard";
            Icon = BackupCore.LoadAppIconOrFallback(SystemIcons.Shield);
            Font = new Font("Segoe UI", 9.5f);
            BackColor = Color.FromArgb(245, 247, 250);
            Size = new Size(760, 640);
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;

            BuildUi();
            PopulateDriveCombos();
            ScanAndFillBackups();

            if (preferRestoreMode || _cmbDiscovered.Items.Count > 0)
            {
                _radRestore.Checked = true;
            }
            else
            {
                _radNew.Checked = true;
            }
            UpdateModePanels();
        }

        private void BuildUi()
        {
            Panel banner = new Panel();
            banner.Dock = DockStyle.Top;
            banner.Height = 76;
            banner.BackColor = Color.FromArgb(22, 33, 52);

            PictureBox pic = new PictureBox();
            pic.Location = new Point(16, 13);
            pic.Size = new Size(48, 48);
            pic.SizeMode = PictureBoxSizeMode.Zoom;
            pic.Image = BackupCore.CreateLogoBitmap(64, Color.FromArgb(15, 39, 68), Color.FromArgb(16, 163, 127), Color.FromArgb(167, 243, 208));

            Label lblHead = new Label();
            lblHead.Text = "Antigravity Backup Setup & Recovery";
            lblHead.ForeColor = Color.White;
            lblHead.Font = new Font("Segoe UI Semibold", 13f);
            lblHead.Location = new Point(76, 12);
            lblHead.AutoSize = true;

            Label lblSub = new Label();
            lblSub.Text = "Restore your chat threads after an SSD replacement/format, or configure a new multi-drive backup.";
            lblSub.ForeColor = Color.FromArgb(186, 210, 235);
            lblSub.Location = new Point(78, 40);
            lblSub.AutoSize = true;

            banner.Controls.Add(pic);
            banner.Controls.Add(lblHead);
            banner.Controls.Add(lblSub);

            GroupBox grpChoice = new GroupBox();
            grpChoice.Text = "Choose Setup Mode";
            grpChoice.Location = new Point(16, 88);
            grpChoice.Size = new Size(712, 74);

            _radRestore = new RadioButton();
            _radRestore.Text = "Restore Existing Backup & Settings (After Windows Format / New SSD)";
            _radRestore.Font = new Font("Segoe UI Semibold", 9.5f);
            _radRestore.Location = new Point(16, 22);
            _radRestore.AutoSize = true;
            _radRestore.CheckedChanged += delegate { UpdateModePanels(); };

            _radNew = new RadioButton();
            _radNew.Text = "Set Up as New Installation (Choose Backup Drives & Schedule)";
            _radNew.Font = new Font("Segoe UI Semibold", 9.5f);
            _radNew.Location = new Point(16, 46);
            _radNew.AutoSize = true;
            _radNew.CheckedChanged += delegate { UpdateModePanels(); };

            grpChoice.Controls.Add(_radRestore);
            grpChoice.Controls.Add(_radNew);

            // Restore Panel
            _pnlRestore = new Panel();
            _pnlRestore.Location = new Point(16, 170);
            _pnlRestore.Size = new Size(712, 345);
            _pnlRestore.BackColor = Color.White;
            _pnlRestore.BorderStyle = BorderStyle.FixedSingle;

            Label lblDisc = new Label();
            lblDisc.Text = "Detected backups on your drives & cloud:";
            lblDisc.Location = new Point(16, 16);
            lblDisc.AutoSize = true;

            _cmbDiscovered = new ComboBox();
            _cmbDiscovered.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbDiscovered.Location = new Point(16, 40);
            _cmbDiscovered.Width = 550;
            _cmbDiscovered.SelectedIndexChanged += delegate
            {
                DiscoveredBackup sel = _cmbDiscovered.SelectedItem as DiscoveredBackup;
                if (sel != null)
                {
                    _txtRestoreSource.Text = sel.FullPath;
                    UpdateRestoreSummary();
                }
            };

            _btnScanBackups = new Button();
            _btnScanBackups.Text = "Scan All Drives";
            _btnScanBackups.Location = new Point(576, 38);
            _btnScanBackups.Size = new Size(118, 28);
            _btnScanBackups.Click += delegate { ScanAndFillBackups(); };

            Label lblSrc = new Label();
            lblSrc.Text = "Or select backup folder / .zip archive manually:";
            lblSrc.Location = new Point(16, 78);
            lblSrc.AutoSize = true;

            _txtRestoreSource = new TextBox();
            _txtRestoreSource.Location = new Point(16, 102);
            _txtRestoreSource.Width = 490;
            _txtRestoreSource.TextChanged += delegate { UpdateRestoreSummary(); };

            _btnBrowseFolder = new Button();
            _btnBrowseFolder.Text = "Folder...";
            _btnBrowseFolder.Location = new Point(514, 100);
            _btnBrowseFolder.Size = new Size(86, 27);
            _btnBrowseFolder.Click += delegate
            {
                using (FolderBrowserDialog dlg = new FolderBrowserDialog())
                {
                    if (dlg.ShowDialog(this) == DialogResult.OK) _txtRestoreSource.Text = dlg.SelectedPath;
                }
            };

            _btnBrowseZip = new Button();
            _btnBrowseZip.Text = "Zip File...";
            _btnBrowseZip.Location = new Point(608, 100);
            _btnBrowseZip.Size = new Size(86, 27);
            _btnBrowseZip.Click += delegate
            {
                using (OpenFileDialog dlg = new OpenFileDialog())
                {
                    dlg.Filter = "Backup Zip (*.zip)|*.zip|All Files (*.*)|*.*";
                    if (dlg.ShowDialog(this) == DialogResult.OK) _txtRestoreSource.Text = dlg.FileName;
                }
            };

            _lblRestoreInfo = new Label();
            _lblRestoreInfo.Location = new Point(16, 138);
            _lblRestoreInfo.Size = new Size(678, 50);
            _lblRestoreInfo.BackColor = Color.FromArgb(241, 245, 249);
            _lblRestoreInfo.Padding = new Padding(8);
            _lblRestoreInfo.Text = "Select a backup folder or .zip archive above to inspect its contents.";

            _chkRestoreChats = new CheckBox();
            _chkRestoreChats.Text = "Restore Antigravity chat threads & summaries to " + BackupCore.AntigravityRoot;
            _chkRestoreChats.Checked = true;
            _chkRestoreChats.Location = new Point(16, 202);
            _chkRestoreChats.AutoSize = true;

            _chkRestoreSettings = new CheckBox();
            _chkRestoreSettings.Text = "Restore previous backup schedule & drive settings (if backup_settings.json exists)";
            _chkRestoreSettings.Checked = true;
            _chkRestoreSettings.Location = new Point(16, 230);
            _chkRestoreSettings.AutoSize = true;

            _chkInstallAfterRestore = new CheckBox();
            _chkInstallAfterRestore.Text = "Install Backup Manager to " + BackupCore.DefaultInstallDir + ", create Start Menu icon & auto-start on boot";
            _chkInstallAfterRestore.Checked = true;
            _chkInstallAfterRestore.Location = new Point(16, 258);
            _chkInstallAfterRestore.AutoSize = true;

            Label lblWarn = new Label();
            lblWarn.Text = "Safety: Existing files in .gemini\\antigravity (if any) are automatically backed up to antigravity_pre_restore_* first.";
            lblWarn.ForeColor = Color.FromArgb(100, 116, 139);
            lblWarn.Location = new Point(16, 294);
            lblWarn.Size = new Size(678, 36);

            _pnlRestore.Controls.Add(lblDisc);
            _pnlRestore.Controls.Add(_cmbDiscovered);
            _pnlRestore.Controls.Add(_btnScanBackups);
            _pnlRestore.Controls.Add(lblSrc);
            _pnlRestore.Controls.Add(_txtRestoreSource);
            _pnlRestore.Controls.Add(_btnBrowseFolder);
            _pnlRestore.Controls.Add(_btnBrowseZip);
            _pnlRestore.Controls.Add(_lblRestoreInfo);
            _pnlRestore.Controls.Add(_chkRestoreChats);
            _pnlRestore.Controls.Add(_chkRestoreSettings);
            _pnlRestore.Controls.Add(_chkInstallAfterRestore);
            _pnlRestore.Controls.Add(lblWarn);

            // New Installation Panel
            _pnlNew = new Panel();
            _pnlNew.Location = new Point(16, 170);
            _pnlNew.Size = new Size(712, 345);
            _pnlNew.BackColor = Color.White;
            _pnlNew.BorderStyle = BorderStyle.FixedSingle;

            Label lblP1 = new Label();
            lblP1.Text = "1. Primary Local Backup Drive (Fast 1-min incremental snapshots):";
            lblP1.Font = new Font("Segoe UI Semibold", 9.2f);
            lblP1.Location = new Point(16, 14);
            lblP1.AutoSize = true;

            _cmbPrimaryDrive = new ComboBox();
            _cmbPrimaryDrive.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbPrimaryDrive.Location = new Point(16, 38);
            _cmbPrimaryDrive.Width = 280;
            _cmbPrimaryDrive.SelectedIndexChanged += delegate
            {
                if (_updatingCombos) return;
                DriveOption opt = _cmbPrimaryDrive.SelectedItem as DriveOption;
                if (opt != null) _txtNewPrimaryDir.Text = opt.DefaultBackupFolder;
            };

            _txtNewPrimaryDir = new TextBox();
            _txtNewPrimaryDir.Location = new Point(304, 38);
            _txtNewPrimaryDir.Width = 300;
            _txtNewPrimaryDir.Text = BackupCore.DefaultInstallDir;

            Button btnBrowseP = new Button();
            btnBrowseP.Text = "Browse...";
            btnBrowseP.Location = new Point(612, 36);
            btnBrowseP.Size = new Size(82, 27);
            btnBrowseP.Click += delegate { BrowseInto(_txtNewPrimaryDir); };

            _chkNewEnableSecondary = new CheckBox();
            _chkNewEnableSecondary.Text = "2. Secondary Off-SSD Drive Mirror (Protects if C: SSD fails or is formatted):";
            _chkNewEnableSecondary.Font = new Font("Segoe UI Semibold", 9.2f);
            _chkNewEnableSecondary.Location = new Point(16, 82);
            _chkNewEnableSecondary.AutoSize = true;

            _cmbSecondaryDrive = new ComboBox();
            _cmbSecondaryDrive.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbSecondaryDrive.Location = new Point(16, 108);
            _cmbSecondaryDrive.Width = 280;
            _cmbSecondaryDrive.SelectedIndexChanged += delegate
            {
                if (_updatingCombos) return;
                DriveOption opt = _cmbSecondaryDrive.SelectedItem as DriveOption;
                if (opt != null) _txtNewSecondaryDir.Text = opt.DefaultBackupFolder;
            };

            _txtNewSecondaryDir = new TextBox();
            _txtNewSecondaryDir.Location = new Point(304, 108);
            _txtNewSecondaryDir.Width = 300;

            Button btnBrowseS = new Button();
            btnBrowseS.Text = "Browse...";
            btnBrowseS.Location = new Point(612, 106);
            btnBrowseS.Size = new Size(82, 27);
            btnBrowseS.Click += delegate { BrowseInto(_txtNewSecondaryDir); };

            _chkNewEnableCloud = new CheckBox();
            _chkNewEnableCloud.Text = "3. Cloud Sync Folder (.zip archive for Google Drive / OneDrive):";
            _chkNewEnableCloud.Font = new Font("Segoe UI Semibold", 9.2f);
            _chkNewEnableCloud.Location = new Point(16, 152);
            _chkNewEnableCloud.AutoSize = true;

            _cmbCloudDrive = new ComboBox();
            _cmbCloudDrive.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbCloudDrive.Location = new Point(16, 178);
            _cmbCloudDrive.Width = 280;
            _cmbCloudDrive.SelectedIndexChanged += delegate
            {
                if (_updatingCombos) return;
                DriveOption opt = _cmbCloudDrive.SelectedItem as DriveOption;
                if (opt != null) _txtNewCloudDir.Text = opt.DefaultBackupFolder;
            };

            _txtNewCloudDir = new TextBox();
            _txtNewCloudDir.Location = new Point(304, 178);
            _txtNewCloudDir.Width = 300;

            Button btnBrowseC = new Button();
            btnBrowseC.Text = "Browse...";
            btnBrowseC.Location = new Point(612, 176);
            btnBrowseC.Size = new Size(82, 27);
            btnBrowseC.Click += delegate { BrowseInto(_txtNewCloudDir); };

            Label lblInt = new Label();
            lblInt.Text = "Backup interval (minutes):";
            lblInt.Location = new Point(16, 226);
            lblInt.AutoSize = true;

            _numNewInterval = new NumericUpDown();
            _numNewInterval.Minimum = 1;
            _numNewInterval.Maximum = 1440;
            _numNewInterval.Value = 1;
            _numNewInterval.Location = new Point(178, 223);
            _numNewInterval.Width = 70;

            _chkNewExcludeCaches = new CheckBox();
            _chkNewExcludeCaches.Text = "Skip heavy temp/tool caches (steps, tasks, tempmedia, browser)";
            _chkNewExcludeCaches.Checked = true;
            _chkNewExcludeCaches.Location = new Point(265, 225);
            _chkNewExcludeCaches.AutoSize = true;

            _chkNewAutoStart = new CheckBox();
            _chkNewAutoStart.Text = "Start silently in System Tray when Windows boots (no terminal popup)";
            _chkNewAutoStart.Checked = true;
            _chkNewAutoStart.Location = new Point(16, 260);
            _chkNewAutoStart.AutoSize = true;

            _chkNewShortcut = new CheckBox();
            _chkNewShortcut.Text = "Create Start Menu shortcut & sync AntigravityBackupSetup.exe to backup drives";
            _chkNewShortcut.Checked = true;
            _chkNewShortcut.Location = new Point(16, 288);
            _chkNewShortcut.AutoSize = true;

            _pnlNew.Controls.Add(lblP1);
            _pnlNew.Controls.Add(_cmbPrimaryDrive);
            _pnlNew.Controls.Add(_txtNewPrimaryDir);
            _pnlNew.Controls.Add(btnBrowseP);
            _pnlNew.Controls.Add(_chkNewEnableSecondary);
            _pnlNew.Controls.Add(_cmbSecondaryDrive);
            _pnlNew.Controls.Add(_txtNewSecondaryDir);
            _pnlNew.Controls.Add(btnBrowseS);
            _pnlNew.Controls.Add(_chkNewEnableCloud);
            _pnlNew.Controls.Add(_cmbCloudDrive);
            _pnlNew.Controls.Add(_txtNewCloudDir);
            _pnlNew.Controls.Add(btnBrowseC);
            _pnlNew.Controls.Add(lblInt);
            _pnlNew.Controls.Add(_numNewInterval);
            _pnlNew.Controls.Add(_chkNewExcludeCaches);
            _pnlNew.Controls.Add(_chkNewAutoStart);
            _pnlNew.Controls.Add(_chkNewShortcut);

            _progress = new ProgressBar();
            _progress.Location = new Point(16, 526);
            _progress.Size = new Size(440, 22);
            _progress.Style = ProgressBarStyle.Marquee;
            _progress.Visible = false;

            _lblWizardStatus = new Label();
            _lblWizardStatus.Location = new Point(16, 554);
            _lblWizardStatus.Size = new Size(440, 32);
            _lblWizardStatus.ForeColor = Color.FromArgb(71, 85, 105);
            _lblWizardStatus.Text = "Ready.";

            _btnExecute = new Button();
            _btnExecute.Text = "Apply & Continue";
            _btnExecute.BackColor = Color.FromArgb(16, 163, 127);
            _btnExecute.ForeColor = Color.White;
            _btnExecute.FlatStyle = FlatStyle.Flat;
            _btnExecute.FlatAppearance.BorderSize = 0;
            _btnExecute.Font = new Font("Segoe UI Semibold", 9.5f);
            _btnExecute.Location = new Point(474, 530);
            _btnExecute.Size = new Size(155, 36);
            _btnExecute.Click += BtnExecute_Click;

            _btnCancel = new Button();
            _btnCancel.Text = "Cancel";
            _btnCancel.Location = new Point(638, 530);
            _btnCancel.Size = new Size(90, 36);
            _btnCancel.Click += delegate { DialogResult = DialogResult.Cancel; Close(); };

            Controls.Add(banner);
            Controls.Add(grpChoice);
            Controls.Add(_pnlRestore);
            Controls.Add(_pnlNew);
            Controls.Add(_progress);
            Controls.Add(_lblWizardStatus);
            Controls.Add(_btnExecute);
            Controls.Add(_btnCancel);
        }

        private void BrowseInto(TextBox target)
        {
            using (FolderBrowserDialog dlg = new FolderBrowserDialog())
            {
                if (Directory.Exists(target.Text)) dlg.SelectedPath = target.Text;
                if (dlg.ShowDialog(this) == DialogResult.OK) target.Text = dlg.SelectedPath;
            }
        }

        private void PopulateDriveCombos()
        {
            _updatingCombos = true;
            _drives = BackupCore.GetAvailableDrives();
            _cmbPrimaryDrive.Items.Clear();
            _cmbSecondaryDrive.Items.Clear();
            _cmbCloudDrive.Items.Clear();

            foreach (DriveOption opt in _drives)
            {
                _cmbPrimaryDrive.Items.Add(opt);
                _cmbSecondaryDrive.Items.Add(opt);
                _cmbCloudDrive.Items.Add(opt);
            }

            // Select defaults
            if (_cmbPrimaryDrive.Items.Count > 0) _cmbPrimaryDrive.SelectedIndex = 0;

            string suggestedSec = BackupCore.SuggestOffSsdDir();
            if (!string.IsNullOrEmpty(suggestedSec))
            {
                _chkNewEnableSecondary.Checked = true;
                _txtNewSecondaryDir.Text = suggestedSec;
                SelectDriveMatchingPath(_cmbSecondaryDrive, suggestedSec);
            }

            string suggestedCloud = BackupCore.SuggestCloudDir();
            if (!string.IsNullOrEmpty(suggestedCloud))
            {
                _chkNewEnableCloud.Checked = true;
                _txtNewCloudDir.Text = suggestedCloud;
                SelectDriveMatchingPath(_cmbCloudDrive, suggestedCloud);
            }
            _updatingCombos = false;
        }

        private static void SelectDriveMatchingPath(ComboBox cmb, string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            for (int i = 0; i < cmb.Items.Count; i++)
            {
                DriveOption opt = cmb.Items[i] as DriveOption;
                if (opt != null && path.StartsWith(opt.RootPath, StringComparison.OrdinalIgnoreCase))
                {
                    cmb.SelectedIndex = i;
                    return;
                }
            }
        }

        private void ScanAndFillBackups()
        {
            _cmbDiscovered.Items.Clear();
            string launchDir = Path.GetDirectoryName(Application.ExecutablePath);
            List<DiscoveredBackup> found = BackupCore.ScanForBackups(launchDir);
            foreach (DiscoveredBackup b in found)
            {
                _cmbDiscovered.Items.Add(b);
            }
            if (_cmbDiscovered.Items.Count > 0)
            {
                _cmbDiscovered.SelectedIndex = 0;
            }
            else
            {
                _lblRestoreInfo.Text = "No backups auto-detected. Use Folder... or Zip File... to browse manually, or choose 'Set Up as New'.";
            }
        }

        private void UpdateRestoreSummary()
        {
            string src = (_txtRestoreSource.Text ?? "").Trim();
            if (string.IsNullOrEmpty(src))
            {
                _lblRestoreInfo.Text = "Select a backup folder or .zip archive above.";
                return;
            }
            if (File.Exists(src) && src.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                FileInfo fi = new FileInfo(src);
                _lblRestoreInfo.Text = string.Format("Zip Archive: {0} ({1}, modified {2:yyyy-MM-dd HH:mm})",
                    Path.GetFileName(src), BackupCore.FormatBytes(fi.Length), fi.LastWriteTime);
                return;
            }
            if (Directory.Exists(src))
            {
                bool hasBrain = Directory.Exists(Path.Combine(src, "brain"));
                bool hasConv = Directory.Exists(Path.Combine(src, "conversations"));
                bool hasDb = File.Exists(Path.Combine(src, "conversation_summaries.db"));
                string parentSettings = Path.Combine(Path.GetDirectoryName(src) ?? src, BackupCore.SettingsFileName);
                bool hasSettings = File.Exists(Path.Combine(src, BackupCore.SettingsFileName)) || File.Exists(parentSettings);

                if (!hasBrain && !hasConv && Path.GetFileName(src).StartsWith("brain_backup_", StringComparison.OrdinalIgnoreCase))
                {
                    _lblRestoreInfo.Text = "Legacy brain-only backup folder detected. Will restore into .gemini\\antigravity\\brain.";
                }
                else
                {
                    _lblRestoreInfo.Text = string.Format("Detected: Brain={0}, Conversations={1}, Summary DB={2}, Saved Settings={3}",
                        hasBrain ? "Yes" : "No", hasConv ? "Yes" : "No", hasDb ? "Yes" : "No", hasSettings ? "Yes" : "No");
                }
                return;
            }
            _lblRestoreInfo.Text = "Path does not exist yet.";
        }

        private void UpdateModePanels()
        {
            bool restore = _radRestore.Checked;
            _pnlRestore.Visible = restore;
            _pnlNew.Visible = !restore;
            _btnExecute.Text = restore ? "Restore & Install" : "Install & Start Backup";
        }

        private void BtnExecute_Click(object sender, EventArgs e)
        {
            if (_radRestore.Checked)
            {
                RunRestoreFlow();
            }
            else
            {
                RunNewInstallFlow();
            }
        }

        private void RunRestoreFlow()
        {
            string src = (_txtRestoreSource.Text ?? "").Trim();
            bool doChats = _chkRestoreChats.Checked;
            bool doSettings = _chkRestoreSettings.Checked;
            bool doInstall = _chkInstallAfterRestore.Checked;

            if (doChats && !Directory.Exists(src) && !File.Exists(src))
            {
                MessageBox.Show(this, "Please select a valid backup folder or .zip file to restore.", BackupCore.AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (doChats)
            {
                Process[] agyProcs = Process.GetProcessesByName("Antigravity");
                if (agyProcs.Length > 0)
                {
                    DialogResult dr = MessageBox.Show(this,
                        "Antigravity appears to be running right now. Closing Antigravity before restoring prevents SQLite database lock issues.\n\nContinue anyway?",
                        BackupCore.AppTitle, MessageBoxButtons.YesNo, MessageBoxIcon.Warning);
                    if (dr != DialogResult.Yes) return;
                }
            }

            SetBusy(true, "Restoring backups and configuring installation...");

            ThreadPool.QueueUserWorkItem(delegate
            {
                string err = null;
                int restoredFiles = 0;
                try
                {
                    if (doChats)
                    {
                        string targetRoot = BackupCore.AntigravityRoot;
                        if (Directory.Exists(targetRoot))
                        {
                            string preDir = targetRoot + "_pre_restore_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
                            // Move existing brain/conversations/db safely aside so user loses nothing
                            BackupExistingBeforeRestore(targetRoot, preDir);
                        }
                        Directory.CreateDirectory(targetRoot);

                        if (File.Exists(src) && src.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                        {
                            using (ZipArchive zip = ZipFile.OpenRead(src))
                            {
                                foreach (ZipArchiveEntry entry in zip.Entries)
                                {
                                    if (string.IsNullOrEmpty(entry.Name)) continue;
                                    string rel = entry.FullName.Replace('/', '\\').TrimStart('\\');
                                    string dst = Path.GetFullPath(Path.Combine(targetRoot, rel));
                                    if (!dst.StartsWith(Path.GetFullPath(targetRoot), StringComparison.OrdinalIgnoreCase)) continue;
                                    Directory.CreateDirectory(Path.GetDirectoryName(dst));
                                    entry.ExtractToFile(dst, true);
                                    restoredFiles++;
                                }
                            }
                        }
                        else if (Directory.Exists(src))
                        {
                            bool isLegacyBrainOnly = !Directory.Exists(Path.Combine(src, "brain")) &&
                                                     !Directory.Exists(Path.Combine(src, "conversations")) &&
                                                     Path.GetFileName(src).StartsWith("brain_backup_", StringComparison.OrdinalIgnoreCase);

                            string dstBase = isLegacyBrainOnly ? Path.Combine(targetRoot, "brain") : targetRoot;
                            restoredFiles = CopyDirectoryTree(src, dstBase);
                        }
                    }

                    string installDir = BackupCore.DefaultInstallDir;
                    Directory.CreateDirectory(installDir);

                    BackupSettings settingsToSave = null;
                    if (doSettings)
                    {
                        string srcDir = Directory.Exists(src) ? src : Path.GetDirectoryName(src);
                        string[] settingCandidates = new string[]
                        {
                            Path.Combine(srcDir ?? "", BackupCore.SettingsFileName),
                            Path.Combine(Path.GetDirectoryName(srcDir ?? "") ?? "", BackupCore.SettingsFileName),
                            Path.Combine(Path.GetDirectoryName(Application.ExecutablePath) ?? "", BackupCore.SettingsFileName)
                        };
                        foreach (string cand in settingCandidates)
                        {
                            if (!string.IsNullOrEmpty(cand) && File.Exists(cand))
                            {
                                BackupSettings loaded = BackupCore.LoadJson<BackupSettings>(cand);
                                if (loaded != null)
                                {
                                    settingsToSave = loaded;
                                    break;
                                }
                            }
                        }
                    }

                    if (settingsToSave == null)
                    {
                        settingsToSave = BackupCore.LoadSettings(BackupCore.DefaultSettingsPath);
                    }
                    BackupCore.SaveSettings(BackupCore.DefaultSettingsPath, settingsToSave);

                    if (doInstall)
                    {
                        InstallSelfAndShortcuts(installDir, true, true);
                        InstalledExePath = Path.Combine(installDir, BackupCore.ManagerExeName);
                    }
                    else
                    {
                        InstalledExePath = Application.ExecutablePath;
                    }
                }
                catch (Exception ex)
                {
                    err = ex.Message;
                }

                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        SetBusy(false, err == null ? "Restore complete!" : "Error: " + err);
                        if (err != null)
                        {
                            MessageBox.Show(this, "Restore failed: " + err, BackupCore.AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Error);
                        }
                        else
                        {
                            CompletedSuccessfully = true;
                            MessageBox.Show(this,
                                string.Format("Restore completed successfully!\nRestored files: {0}\nBackup Manager installed at: {1}",
                                    restoredFiles, InstalledExePath),
                                BackupCore.AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Information);
                            DialogResult = DialogResult.OK;
                            Close();
                        }
                    });
                }
                catch { }
            });
        }

        private void RunNewInstallFlow()
        {
            string primary = (_txtNewPrimaryDir.Text ?? "").Trim();
            if (string.IsNullOrEmpty(primary))
            {
                MessageBox.Show(this, "Please select a primary backup folder.", BackupCore.AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            BackupSettings s = new BackupSettings();
            s.IntervalMinutes = (int)_numNewInterval.Value;
            s.DestinationDir = primary;
            s.ExcludeHeavyCaches = _chkNewExcludeCaches.Checked;
            s.EnableSecondaryMirror = _chkNewEnableSecondary.Checked && !string.IsNullOrEmpty((_txtNewSecondaryDir.Text ?? "").Trim());
            s.SecondaryMirrorDir = (_txtNewSecondaryDir.Text ?? "").Trim();
            s.EnableCloudBackup = _chkNewEnableCloud.Checked && !string.IsNullOrEmpty((_txtNewCloudDir.Text ?? "").Trim());
            s.CloudBackupDir = (_txtNewCloudDir.Text ?? "").Trim();

            SetBusy(true, "Installing Backup Manager...");

            ThreadPool.QueueUserWorkItem(delegate
            {
                string err = null;
                try
                {
                    string installDir = BackupCore.DefaultInstallDir;
                    Directory.CreateDirectory(installDir);
                    Directory.CreateDirectory(primary);
                    BackupCore.SaveSettings(BackupCore.DefaultSettingsPath, s);

                    InstallSelfAndShortcuts(installDir, _chkNewAutoStart.Checked, _chkNewShortcut.Checked);

                    if (s.EnableSecondaryMirror) BackupCore.SyncPortableSetupToFolder(s.SecondaryMirrorDir);
                    if (s.EnableCloudBackup) BackupCore.SyncPortableSetupToFolder(s.CloudBackupDir);

                    InstalledExePath = Path.Combine(installDir, BackupCore.ManagerExeName);
                }
                catch (Exception ex)
                {
                    err = ex.Message;
                }

                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        SetBusy(false, err == null ? "Installation complete!" : "Error: " + err);
                        if (err != null)
                        {
                            MessageBox.Show(this, "Setup failed: " + err, BackupCore.AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Error);
                        }
                        else
                        {
                            CompletedSuccessfully = true;
                            DialogResult = DialogResult.OK;
                            Close();
                        }
                    });
                }
                catch { }
            });
        }

        private static void InstallSelfAndShortcuts(string installDir, bool autoStart, bool shortcut)
        {
            Directory.CreateDirectory(installDir);
            string dstExe = Path.Combine(installDir, BackupCore.ManagerExeName);
            string selfExe = Application.ExecutablePath;
            if (!string.Equals(Path.GetFullPath(selfExe), Path.GetFullPath(dstExe), StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(selfExe, dstExe, true);
            }
            string dstSetup = Path.Combine(installDir, BackupCore.SetupExeName);
            if (!string.Equals(Path.GetFullPath(selfExe), Path.GetFullPath(dstSetup), StringComparison.OrdinalIgnoreCase))
            {
                File.Copy(selfExe, dstSetup, true);
            }

            BackupCore.SetAutoStart(autoStart, dstExe);
            if (shortcut)
            {
                BackupCore.CreateStartMenuShortcut(dstExe);
            }
        }

        private static void BackupExistingBeforeRestore(string targetRoot, string preDir)
        {
            string[] items = new string[]
            {
                "brain", "conversations", "conversation_summaries.db",
                "conversation_summaries.db-wal", "conversation_summaries.db-shm",
                "agyhub_summaries_proto.pb", "antigravity_state.pbtxt"
            };
            bool createdPre = false;
            foreach (string name in items)
            {
                string src = Path.Combine(targetRoot, name);
                if (Directory.Exists(src))
                {
                    if (!createdPre) { Directory.CreateDirectory(preDir); createdPre = true; }
                    CopyDirectoryTree(src, Path.Combine(preDir, name));
                }
                else if (File.Exists(src))
                {
                    if (!createdPre) { Directory.CreateDirectory(preDir); createdPre = true; }
                    string err;
                    BackupCore.TryCopyShared(src, Path.Combine(preDir, name), File.GetLastWriteTimeUtc(src), out err);
                }
            }
        }

        private static int CopyDirectoryTree(string srcDir, string dstDir)
        {
            int count = 0;
            Directory.CreateDirectory(dstDir);
            foreach (string file in Directory.GetFiles(srcDir))
            {
                string fileName = Path.GetFileName(file);
                if (string.Equals(fileName, BackupCore.MetaFileName, StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(fileName, BackupCore.SettingsFileName, StringComparison.OrdinalIgnoreCase)) continue;
                if (string.Equals(fileName, BackupCore.SetupExeName, StringComparison.OrdinalIgnoreCase)) continue;
                string err;
                if (BackupCore.TryCopyShared(file, Path.Combine(dstDir, fileName), File.GetLastWriteTimeUtc(file), out err))
                {
                    count++;
                }
            }
            foreach (string sub in Directory.GetDirectories(srcDir))
            {
                count += CopyDirectoryTree(sub, Path.Combine(dstDir, Path.GetFileName(sub)));
            }
            return count;
        }

        private void SetBusy(bool busy, string statusText)
        {
            _progress.Visible = busy;
            _btnExecute.Enabled = !busy;
            _btnCancel.Enabled = !busy;
            _lblWizardStatus.Text = statusText;
        }
    }

    public class MainForm : Form
    {
        private BackupSettings _settings;
        private readonly object _backupLock = new object();
        private volatile bool _isRunningBackup = false;
        private DateTime _nextBackupTime = DateTime.Now;
        private DateTime _nextSecondarySync = DateTime.Now;
        private DateTime _nextCloudSync = DateTime.Now;
        private DateTime? _lastCheckTime = null;
        private DateTime? _lastBackupTime = null;
        private DateTime? _lastCloudTime = null;
        private bool _trayHintShown = false;
        private bool _allowExit = false;
        private bool _updatingDriveCombos = false;

        private NotifyIcon _trayIcon;
        private ContextMenuStrip _trayMenu;
        private ToolStripMenuItem _trayTogglePauseItem;
        private Icon _iconIdle;
        private Icon _iconWorking;
        private Icon _iconPaused;

        private System.Windows.Forms.Timer _uiTimer;
        private EventWaitHandle _showEvent;
        private Thread _showListenerThread;
        private volatile bool _disposing = false;

        // v1.1 FileSystemWatcher & in-memory snapshot index
        private readonly List<FileSystemWatcher> _watchers = new List<FileSystemWatcher>();
        private volatile bool _hasPendingFsChanges = true;
        private DateTime _lastSafetyScanUtc = DateTime.MinValue;
        private Dictionary<string, FileStamp> _prevSnapIndex = null;
        private string _prevSnapIndexDir = null;
        private Dictionary<string, FileStamp> _secondaryMirrorIndex = null;
        private string _secondaryMirrorIndexDir = null;
        private int _consecutiveIdleSkips = 0;

        // UI Controls
        private Panel _statusBanner;
        private Label _lblStatusTitle;
        private Label _lblStatusDetail;
        private Label _lblLastBackup;
        private Label _lblDiskInfo;

        private Button _btnBackupNow;
        private Button _btnSyncCloudNow;
        private Button _btnPauseResume;
        private Button _btnOpenFolder;
        private Button _btnRestoreWizard;
        private Button _btnMinimizeTray;
        private Button _btnExitApp;

        private NumericUpDown _numInterval;
        private NumericUpDown _numMaxSnapshots;
        private ComboBox _cmbPrimaryDrive;
        private TextBox _txtDest;
        private Button _btnBrowse;

        private CheckBox _chkEnableSecondary;
        private ComboBox _cmbSecondaryDrive;
        private TextBox _txtSecondaryDir;
        private Button _btnBrowseSecondary;
        private NumericUpDown _numSecondaryInterval;

        private CheckBox _chkEnableCloud;
        private ComboBox _cmbCloudDrive;
        private TextBox _txtCloudDir;
        private Button _btnBrowseCloud;
        private NumericUpDown _numCloudInterval;
        private NumericUpDown _numCloudMaxZips;

        private CheckBox _chkBrain;
        private CheckBox _chkConversations;
        private CheckBox _chkStateFiles;
        private CheckBox _chkExcludeCaches;
        private CheckBox _chkAutoStart;
        private Button _btnRefreshDrives;
        private Button _btnSaveSettings;

        private ListView _listSnapshots;
        private TextBox _txtLog;
        private Button _btnOpenSelected;

        public MainForm(bool startMinimized, EventWaitHandle showEvent)
        {
            _showEvent = showEvent;
            _settings = BackupCore.LoadSettings(BackupCore.DefaultSettingsPath);
            if (!File.Exists(BackupCore.DefaultSettingsPath))
            {
                BackupCore.SaveSettings(BackupCore.DefaultSettingsPath, _settings);
            }

            InitializeIcons();
            InitializeUi();
            PopulateDriveDropdowns();
            ApplySettingsToUi();
            RefreshSnapshotsList();
            UpdateDiskInfo();

            _nextBackupTime = DateTime.Now.AddSeconds(5);
            _nextSecondarySync = DateTime.Now;
            _nextCloudSync = DateTime.Now;

            _uiTimer = new System.Windows.Forms.Timer();
            _uiTimer.Interval = 1000;
            _uiTimer.Tick += UiTimer_Tick;
            _uiTimer.Start();

            StartShowListener();
            StartFileWatchers();

            AppendLog("Started v1.1 in " + (startMinimized ? "silent background tray mode" : "GUI mode") + " (FileSystemWatcher active).");
            AppendLog("Primary snapshots: " + _settings.DestinationDir);
            if (_settings.EnableSecondaryMirror) AppendLog("Secondary off-SSD mirror: " + _settings.SecondaryMirrorDir);
            if (_settings.EnableCloudBackup) AppendLog("Cloud .zip backup: " + _settings.CloudBackupDir);

            if (startMinimized)
            {
                WindowState = FormWindowState.Minimized;
                ShowInTaskbar = false;
                Opacity = 0;
            }
        }

        protected override void OnShown(EventArgs e)
        {
            base.OnShown(e);
            if (!ShowInTaskbar && WindowState == FormWindowState.Minimized)
            {
                Hide();
                Opacity = 1;
            }
        }

        private void StartShowListener()
        {
            _showListenerThread = new Thread(delegate()
            {
                while (!_disposing)
                {
                    try
                    {
                        if (_showEvent.WaitOne(500))
                        {
                            if (_disposing) break;
                            if (IsHandleCreated)
                            {
                                BeginInvoke((MethodInvoker)delegate()
                                {
                                    RestoreFromTray();
                                });
                            }
                        }
                    }
                    catch
                    {
                        if (_disposing) break;
                    }
                }
            });
            _showListenerThread.IsBackground = true;
            _showListenerThread.Start();
        }

        private void StartFileWatchers()
        {
            DisposeFileWatchers();
            _hasPendingFsChanges = true;

            try
            {
                if (_settings.IncludeBrain)
                {
                    AddWatcher(Path.Combine(BackupCore.AntigravityRoot, "brain"), true);
                }
                if (_settings.IncludeConversations)
                {
                    AddWatcher(Path.Combine(BackupCore.AntigravityRoot, "conversations"), true);
                }
                if (_settings.IncludeStateFiles)
                {
                    AddWatcher(BackupCore.AntigravityRoot, false);
                }
            }
            catch { }
        }

        private void AddWatcher(string dirPath, bool includeSubdirs)
        {
            if (!Directory.Exists(dirPath)) return;
            FileSystemWatcher fsw = new FileSystemWatcher(dirPath);
            fsw.IncludeSubdirectories = includeSubdirs;
            fsw.InternalBufferSize = 65536;
            fsw.NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size;
            fsw.Changed += OnWatcherEvent;
            fsw.Created += OnWatcherEvent;
            fsw.Deleted += OnWatcherEvent;
            fsw.Renamed += OnWatcherRenamed;
            fsw.Error += OnWatcherError;
            fsw.EnableRaisingEvents = true;
            _watchers.Add(fsw);
        }

        private void OnWatcherEvent(object sender, FileSystemEventArgs e)
        {
            if (_settings.ExcludeHeavyCaches && BackupCore.IsExcludedCachePath(e.FullPath)) return;
            _hasPendingFsChanges = true;
        }

        private void OnWatcherRenamed(object sender, RenamedEventArgs e)
        {
            if (_settings.ExcludeHeavyCaches &&
                BackupCore.IsExcludedCachePath(e.FullPath) &&
                BackupCore.IsExcludedCachePath(e.OldFullPath)) return;
            _hasPendingFsChanges = true;
        }

        private void OnWatcherError(object sender, ErrorEventArgs e)
        {
            _hasPendingFsChanges = true;
            _lastSafetyScanUtc = DateTime.MinValue;
        }

        private void DisposeFileWatchers()
        {
            foreach (FileSystemWatcher fsw in _watchers)
            {
                try
                {
                    fsw.EnableRaisingEvents = false;
                    fsw.Dispose();
                }
                catch { }
            }
            _watchers.Clear();
        }

        private void InitializeIcons()
        {
            _iconIdle = CreateTrayIcon(Color.FromArgb(16, 163, 127));
            _iconWorking = CreateTrayIcon(Color.FromArgb(245, 158, 11));
            _iconPaused = CreateTrayIcon(Color.FromArgb(107, 114, 128));
        }

        private static Icon CreateTrayIcon(Color accent)
        {
            using (Bitmap bmp = BackupCore.CreateLogoBitmap(32, Color.FromArgb(15, 39, 68), accent, Color.FromArgb(167, 243, 208)))
            {
                IntPtr hIcon = bmp.GetHicon();
                return Icon.FromHandle(hIcon);
            }
        }

        private void InitializeUi()
        {
            Text = BackupCore.AppTitle;
            Icon = BackupCore.LoadAppIconOrFallback(_iconIdle);
            Font = new Font("Segoe UI", 9.2f);
            BackColor = Color.FromArgb(245, 247, 250);
            Size = new Size(920, 720);
            MinimumSize = new Size(860, 660);
            StartPosition = FormStartPosition.CenterScreen;

            // Tray Menu
            _trayMenu = new ContextMenuStrip();
            ToolStripMenuItem openItem = new ToolStripMenuItem("Open Dashboard");
            openItem.Font = new Font(openItem.Font, FontStyle.Bold);
            openItem.Click += delegate { RestoreFromTray(); };

            ToolStripMenuItem backupNowItem = new ToolStripMenuItem("Backup Now (All Targets)");
            backupNowItem.Click += delegate { TriggerBackupAsync(true, true); };

            _trayTogglePauseItem = new ToolStripMenuItem("Pause Auto-Backup");
            _trayTogglePauseItem.Click += delegate { TogglePause(); };

            ToolStripMenuItem openDirItem = new ToolStripMenuItem("Open Primary Backups Folder");
            openDirItem.Click += delegate { OpenFolder(_settings.DestinationDir); };

            ToolStripMenuItem wizardItem = new ToolStripMenuItem("Restore / Setup Wizard...");
            wizardItem.Click += delegate { OpenSetupWizard(); };

            ToolStripMenuItem exitItem = new ToolStripMenuItem("Exit Completely");
            exitItem.Click += delegate { ExitCompletely(); };

            _trayMenu.Items.Add(openItem);
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add(backupNowItem);
            _trayMenu.Items.Add(_trayTogglePauseItem);
            _trayMenu.Items.Add(openDirItem);
            _trayMenu.Items.Add(wizardItem);
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add(exitItem);

            _trayIcon = new NotifyIcon();
            _trayIcon.Icon = _settings.Paused ? _iconPaused : _iconIdle;
            _trayIcon.Text = BackupCore.AppTitle;
            _trayIcon.ContextMenuStrip = _trayMenu;
            _trayIcon.Visible = true;
            _trayIcon.DoubleClick += delegate { RestoreFromTray(); };

            // Top Status Banner
            _statusBanner = new Panel();
            _statusBanner.Dock = DockStyle.Top;
            _statusBanner.Height = 88;
            _statusBanner.BackColor = Color.FromArgb(22, 33, 52);

            PictureBox picLogo = new PictureBox();
            picLogo.Location = new Point(16, 18);
            picLogo.Size = new Size(52, 52);
            picLogo.SizeMode = PictureBoxSizeMode.Zoom;
            picLogo.Image = BackupCore.CreateLogoBitmap(64, Color.FromArgb(15, 39, 68), Color.FromArgb(16, 163, 127), Color.FromArgb(167, 243, 208));

            _lblStatusTitle = new Label();
            _lblStatusTitle.ForeColor = Color.White;
            _lblStatusTitle.Font = new Font("Segoe UI Semibold", 13f);
            _lblStatusTitle.Location = new Point(78, 10);
            _lblStatusTitle.AutoSize = true;
            _lblStatusTitle.Text = "Status: Initializing...";

            _lblStatusDetail = new Label();
            _lblStatusDetail.ForeColor = Color.FromArgb(186, 210, 235);
            _lblStatusDetail.Location = new Point(80, 38);
            _lblStatusDetail.AutoSize = true;
            _lblStatusDetail.Text = "Background service ready.";

            _lblLastBackup = new Label();
            _lblLastBackup.ForeColor = Color.FromArgb(152, 224, 198);
            _lblLastBackup.Location = new Point(80, 60);
            _lblLastBackup.AutoSize = true;
            _lblLastBackup.Text = "Last backup: checking...";

            _lblDiskInfo = new Label();
            _lblDiskInfo.ForeColor = Color.FromArgb(186, 210, 235);
            _lblDiskInfo.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _lblDiskInfo.TextAlign = ContentAlignment.TopRight;
            _lblDiskInfo.Location = new Point(590, 14);
            _lblDiskInfo.Size = new Size(300, 64);

            _statusBanner.Controls.Add(picLogo);
            _statusBanner.Controls.Add(_lblStatusTitle);
            _statusBanner.Controls.Add(_lblStatusDetail);
            _statusBanner.Controls.Add(_lblLastBackup);
            _statusBanner.Controls.Add(_lblDiskInfo);

            // Action Bar
            Panel actionPanel = new Panel();
            actionPanel.Dock = DockStyle.Top;
            actionPanel.Height = 52;
            actionPanel.BackColor = Color.White;

            _btnBackupNow = CreateActionButton("Backup Now", Color.FromArgb(16, 124, 195), Color.White, 14, 9, 112);
            _btnBackupNow.Click += delegate { TriggerBackupAsync(true, false); };

            _btnSyncCloudNow = CreateActionButton("Sync Drive & Cloud", Color.FromArgb(15, 118, 110), Color.White, 132, 9, 142);
            _btnSyncCloudNow.Click += delegate { TriggerBackupAsync(true, true); };

            _btnPauseResume = CreateActionButton("Pause Auto", Color.FromArgb(240, 242, 245), Color.FromArgb(30, 41, 59), 280, 9, 102);
            _btnPauseResume.Click += delegate { TogglePause(); };

            _btnOpenFolder = CreateActionButton("Open Folder", Color.FromArgb(240, 242, 245), Color.FromArgb(30, 41, 59), 388, 9, 104);
            _btnOpenFolder.Click += delegate { OpenFolder(_settings.DestinationDir); };

            _btnRestoreWizard = CreateActionButton("Restore / Setup Wizard", Color.FromArgb(238, 242, 255), Color.FromArgb(49, 46, 129), 498, 9, 158);
            _btnRestoreWizard.Click += delegate { OpenSetupWizard(); };

            _btnMinimizeTray = CreateActionButton("Hide to Tray", Color.FromArgb(240, 242, 245), Color.FromArgb(30, 41, 59), 662, 9, 102);
            _btnMinimizeTray.Click += delegate { MinimizeToTray(); };

            _btnExitApp = CreateActionButton("Exit App", Color.FromArgb(254, 226, 226), Color.FromArgb(153, 27, 27), 794, 9, 96);
            _btnExitApp.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnExitApp.Click += delegate { ExitCompletely(); };

            actionPanel.Controls.Add(_btnBackupNow);
            actionPanel.Controls.Add(_btnSyncCloudNow);
            actionPanel.Controls.Add(_btnPauseResume);
            actionPanel.Controls.Add(_btnOpenFolder);
            actionPanel.Controls.Add(_btnRestoreWizard);
            actionPanel.Controls.Add(_btnMinimizeTray);
            actionPanel.Controls.Add(_btnExitApp);

            // Settings Group (Drive Selection + Multi-Tier Targets)
            GroupBox grpSettings = new GroupBox();
            grpSettings.Text = "Backup Drives, Cloud Sync & Schedule (Choose Any Drive)";
            grpSettings.Dock = DockStyle.Top;
            grpSettings.Height = 250;

            // Row 1: Primary Drive & Folder
            Label lblPrim = new Label();
            lblPrim.Text = "Primary Drive:";
            lblPrim.Location = new Point(14, 28);
            lblPrim.AutoSize = true;

            _cmbPrimaryDrive = new ComboBox();
            _cmbPrimaryDrive.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbPrimaryDrive.Location = new Point(120, 24);
            _cmbPrimaryDrive.Width = 230;
            _cmbPrimaryDrive.SelectedIndexChanged += delegate
            {
                if (_updatingDriveCombos) return;
                DriveOption opt = _cmbPrimaryDrive.SelectedItem as DriveOption;
                if (opt != null) _txtDest.Text = opt.DefaultBackupFolder;
            };

            _txtDest = new TextBox();
            _txtDest.Location = new Point(358, 25);
            _txtDest.Width = 270;
            _txtDest.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            _btnBrowse = new Button();
            _btnBrowse.Text = "Browse...";
            _btnBrowse.Location = new Point(636, 23);
            _btnBrowse.Size = new Size(76, 26);
            _btnBrowse.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnBrowse.Click += delegate { BrowseFolderInto(_txtDest); };

            Label lblInt = new Label();
            lblInt.Text = "Every(m):";
            lblInt.Location = new Point(720, 28);
            lblInt.AutoSize = true;
            lblInt.Anchor = AnchorStyles.Top | AnchorStyles.Right;

            _numInterval = new NumericUpDown();
            _numInterval.Minimum = 1;
            _numInterval.Maximum = 1440;
            _numInterval.Location = new Point(782, 25);
            _numInterval.Width = 48;
            _numInterval.Anchor = AnchorStyles.Top | AnchorStyles.Right;

            Label lblMax = new Label();
            lblMax.Text = "Keep:";
            lblMax.Location = new Point(834, 28);
            lblMax.AutoSize = true;
            lblMax.Anchor = AnchorStyles.Top | AnchorStyles.Right;

            _numMaxSnapshots = new NumericUpDown();
            _numMaxSnapshots.Minimum = 1;
            _numMaxSnapshots.Maximum = 500;
            _numMaxSnapshots.Location = new Point(872, 25);
            _numMaxSnapshots.Width = 48;
            _numMaxSnapshots.Anchor = AnchorStyles.Top | AnchorStyles.Right;

            // Row 2: Secondary Off-SSD Drive Mirror
            _chkEnableSecondary = new CheckBox();
            _chkEnableSecondary.Text = "Off-SSD Mirror:";
            _chkEnableSecondary.Location = new Point(14, 64);
            _chkEnableSecondary.AutoSize = true;

            _cmbSecondaryDrive = new ComboBox();
            _cmbSecondaryDrive.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbSecondaryDrive.Location = new Point(130, 61);
            _cmbSecondaryDrive.Width = 220;
            _cmbSecondaryDrive.SelectedIndexChanged += delegate
            {
                if (_updatingDriveCombos) return;
                DriveOption opt = _cmbSecondaryDrive.SelectedItem as DriveOption;
                if (opt != null) _txtSecondaryDir.Text = opt.DefaultBackupFolder;
            };

            _txtSecondaryDir = new TextBox();
            _txtSecondaryDir.Location = new Point(358, 62);
            _txtSecondaryDir.Width = 270;
            _txtSecondaryDir.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            _btnBrowseSecondary = new Button();
            _btnBrowseSecondary.Text = "Browse...";
            _btnBrowseSecondary.Location = new Point(636, 60);
            _btnBrowseSecondary.Size = new Size(76, 26);
            _btnBrowseSecondary.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnBrowseSecondary.Click += delegate { BrowseFolderInto(_txtSecondaryDir); };

            Label lblSecInt = new Label();
            lblSecInt.Text = "Sync(m):";
            lblSecInt.Location = new Point(720, 65);
            lblSecInt.AutoSize = true;
            lblSecInt.Anchor = AnchorStyles.Top | AnchorStyles.Right;

            _numSecondaryInterval = new NumericUpDown();
            _numSecondaryInterval.Minimum = 1;
            _numSecondaryInterval.Maximum = 1440;
            _numSecondaryInterval.Location = new Point(782, 62);
            _numSecondaryInterval.Width = 48;
            _numSecondaryInterval.Anchor = AnchorStyles.Top | AnchorStyles.Right;

            // Row 3: Cloud Backup (.zip)
            _chkEnableCloud = new CheckBox();
            _chkEnableCloud.Text = "Cloud Zip:";
            _chkEnableCloud.Location = new Point(14, 100);
            _chkEnableCloud.AutoSize = true;

            _cmbCloudDrive = new ComboBox();
            _cmbCloudDrive.DropDownStyle = ComboBoxStyle.DropDownList;
            _cmbCloudDrive.Location = new Point(130, 97);
            _cmbCloudDrive.Width = 220;
            _cmbCloudDrive.SelectedIndexChanged += delegate
            {
                if (_updatingDriveCombos) return;
                DriveOption opt = _cmbCloudDrive.SelectedItem as DriveOption;
                if (opt != null) _txtCloudDir.Text = opt.DefaultBackupFolder;
            };

            _txtCloudDir = new TextBox();
            _txtCloudDir.Location = new Point(358, 98);
            _txtCloudDir.Width = 270;
            _txtCloudDir.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            _btnBrowseCloud = new Button();
            _btnBrowseCloud.Text = "Browse...";
            _btnBrowseCloud.Location = new Point(636, 96);
            _btnBrowseCloud.Size = new Size(76, 26);
            _btnBrowseCloud.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnBrowseCloud.Click += delegate { BrowseFolderInto(_txtCloudDir); };

            Label lblCldInt = new Label();
            lblCldInt.Text = "Every(m):";
            lblCldInt.Location = new Point(720, 101);
            lblCldInt.AutoSize = true;
            lblCldInt.Anchor = AnchorStyles.Top | AnchorStyles.Right;

            _numCloudInterval = new NumericUpDown();
            _numCloudInterval.Minimum = 5;
            _numCloudInterval.Maximum = 1440;
            _numCloudInterval.Location = new Point(782, 98);
            _numCloudInterval.Width = 48;
            _numCloudInterval.Anchor = AnchorStyles.Top | AnchorStyles.Right;

            Label lblCldMax = new Label();
            lblCldMax.Text = "Zips:";
            lblCldMax.Location = new Point(836, 101);
            lblCldMax.AutoSize = true;
            lblCldMax.Anchor = AnchorStyles.Top | AnchorStyles.Right;

            _numCloudMaxZips = new NumericUpDown();
            _numCloudMaxZips.Minimum = 1;
            _numCloudMaxZips.Maximum = 50;
            _numCloudMaxZips.Location = new Point(872, 98);
            _numCloudMaxZips.Width = 48;
            _numCloudMaxZips.Anchor = AnchorStyles.Top | AnchorStyles.Right;

            // Row 4: Data sources
            _chkBrain = new CheckBox();
            _chkBrain.Text = "Brain (Artifacts & Transcripts)";
            _chkBrain.Location = new Point(14, 138);
            _chkBrain.AutoSize = true;

            _chkConversations = new CheckBox();
            _chkConversations.Text = "Conversations (.db / .pb Threads)";
            _chkConversations.Location = new Point(228, 138);
            _chkConversations.AutoSize = true;

            _chkStateFiles = new CheckBox();
            _chkStateFiles.Text = "Summaries & State DB";
            _chkStateFiles.Location = new Point(455, 138);
            _chkStateFiles.AutoSize = true;

            _chkExcludeCaches = new CheckBox();
            _chkExcludeCaches.Text = "Skip heavy temp caches (steps/tasks/browser)";
            _chkExcludeCaches.Location = new Point(620, 138);
            _chkExcludeCaches.AutoSize = true;

            // Row 5: AutoStart + Refresh Drives + Save
            _chkAutoStart = new CheckBox();
            _chkAutoStart.Text = "Start silently at Windows logon (System Tray, zero terminal popups)";
            _chkAutoStart.Location = new Point(14, 168);
            _chkAutoStart.AutoSize = true;

            Label lblPortableHint = new Label();
            lblPortableHint.Text = "Note: Portable AntigravityBackupSetup.exe + settings are automatically synced to your Off-SSD & Cloud folders for recovery.";
            lblPortableHint.ForeColor = Color.FromArgb(71, 85, 105);
            lblPortableHint.Location = new Point(14, 200);
            lblPortableHint.AutoSize = true;

            _btnRefreshDrives = CreateActionButton("Refresh Drives", Color.FromArgb(240, 242, 245), Color.FromArgb(30, 41, 59), 648, 198, 122);
            _btnRefreshDrives.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnRefreshDrives.Click += delegate { PopulateDriveDropdowns(); ApplyDriveSelectionsFromTextboxes(); };

            _btnSaveSettings = CreateActionButton("Save Settings", Color.FromArgb(16, 163, 127), Color.White, 778, 198, 130);
            _btnSaveSettings.Anchor = AnchorStyles.Top | AnchorStyles.Right;
            _btnSaveSettings.Click += BtnSaveSettings_Click;

            // Adjust positions relative to 920 width
            _txtDest.Width = 230;
            _txtSecondaryDir.Width = 230;
            _txtCloudDir.Width = 230;
            _btnBrowse.Location = new Point(596, 23);
            _btnBrowseSecondary.Location = new Point(596, 60);
            _btnBrowseCloud.Location = new Point(596, 96);
            lblInt.Location = new Point(682, 28);
            _numInterval.Location = new Point(744, 25);
            lblMax.Location = new Point(798, 28);
            _numMaxSnapshots.Location = new Point(838, 25);
            lblSecInt.Location = new Point(682, 65);
            _numSecondaryInterval.Location = new Point(744, 62);
            lblCldInt.Location = new Point(682, 101);
            _numCloudInterval.Location = new Point(744, 98);
            lblCldMax.Location = new Point(798, 101);
            _numCloudMaxZips.Location = new Point(838, 98);
            _btnRefreshDrives.Location = new Point(626, 206);
            _btnSaveSettings.Location = new Point(756, 206);

            grpSettings.Controls.Add(lblPrim);
            grpSettings.Controls.Add(_cmbPrimaryDrive);
            grpSettings.Controls.Add(_txtDest);
            grpSettings.Controls.Add(_btnBrowse);
            grpSettings.Controls.Add(lblInt);
            grpSettings.Controls.Add(_numInterval);
            grpSettings.Controls.Add(lblMax);
            grpSettings.Controls.Add(_numMaxSnapshots);

            grpSettings.Controls.Add(_chkEnableSecondary);
            grpSettings.Controls.Add(_cmbSecondaryDrive);
            grpSettings.Controls.Add(_txtSecondaryDir);
            grpSettings.Controls.Add(_btnBrowseSecondary);
            grpSettings.Controls.Add(lblSecInt);
            grpSettings.Controls.Add(_numSecondaryInterval);

            grpSettings.Controls.Add(_chkEnableCloud);
            grpSettings.Controls.Add(_cmbCloudDrive);
            grpSettings.Controls.Add(_txtCloudDir);
            grpSettings.Controls.Add(_btnBrowseCloud);
            grpSettings.Controls.Add(lblCldInt);
            grpSettings.Controls.Add(_numCloudInterval);
            grpSettings.Controls.Add(lblCldMax);
            grpSettings.Controls.Add(_numCloudMaxZips);

            grpSettings.Controls.Add(_chkBrain);
            grpSettings.Controls.Add(_chkConversations);
            grpSettings.Controls.Add(_chkStateFiles);
            grpSettings.Controls.Add(_chkExcludeCaches);
            grpSettings.Controls.Add(_chkAutoStart);
            grpSettings.Controls.Add(lblPortableHint);
            grpSettings.Controls.Add(_btnRefreshDrives);
            grpSettings.Controls.Add(_btnSaveSettings);

            // Lower Tabs
            TabControl tabs = new TabControl();
            tabs.Dock = DockStyle.Fill;

            TabPage tabSnapshots = new TabPage("Recent Snapshots & Cloud Archives");
            tabSnapshots.Padding = new Padding(8);

            _listSnapshots = new ListView();
            _listSnapshots.Dock = DockStyle.Fill;
            _listSnapshots.View = View.Details;
            _listSnapshots.FullRowSelect = true;
            _listSnapshots.GridLines = true;
            _listSnapshots.Columns.Add("Backup / Archive Name", 240);
            _listSnapshots.Columns.Add("Location", 90);
            _listSnapshots.Columns.Add("Created", 145);
            _listSnapshots.Columns.Add("Files", 70);
            _listSnapshots.Columns.Add("Copied / Size", 115);
            _listSnapshots.Columns.Add("Linked", 70);
            _listSnapshots.Columns.Add("Status", 120);
            _listSnapshots.DoubleClick += delegate { OpenSelectedSnapshot(); };

            Panel snapFooter = new Panel();
            snapFooter.Dock = DockStyle.Bottom;
            snapFooter.Height = 36;
            _btnOpenSelected = new Button();
            _btnOpenSelected.Text = "Open Selected";
            _btnOpenSelected.Location = new Point(0, 6);
            _btnOpenSelected.Size = new Size(140, 27);
            _btnOpenSelected.Click += delegate { OpenSelectedSnapshot(); };

            Button btnRefreshSnap = new Button();
            btnRefreshSnap.Text = "Refresh List";
            btnRefreshSnap.Location = new Point(148, 6);
            btnRefreshSnap.Size = new Size(110, 27);
            btnRefreshSnap.Click += delegate { RefreshSnapshotsList(); UpdateDiskInfo(); };

            snapFooter.Controls.Add(_btnOpenSelected);
            snapFooter.Controls.Add(btnRefreshSnap);

            tabSnapshots.Controls.Add(_listSnapshots);
            tabSnapshots.Controls.Add(snapFooter);

            TabPage tabLog = new TabPage("Activity Log");
            tabLog.Padding = new Padding(8);
            _txtLog = new TextBox();
            _txtLog.Dock = DockStyle.Fill;
            _txtLog.Multiline = true;
            _txtLog.ReadOnly = true;
            _txtLog.ScrollBars = ScrollBars.Vertical;
            _txtLog.BackColor = Color.FromArgb(17, 24, 39);
            _txtLog.ForeColor = Color.FromArgb(229, 231, 235);
            _txtLog.Font = new Font("Consolas", 9f);
            tabLog.Controls.Add(_txtLog);

            tabs.Controls.Add(tabSnapshots);
            tabs.Controls.Add(tabLog);

            Panel bodyWrapper = new Panel();
            bodyWrapper.Dock = DockStyle.Fill;
            bodyWrapper.Padding = new Padding(12, 8, 12, 12);
            bodyWrapper.Controls.Add(tabs);
            bodyWrapper.Controls.Add(grpSettings);

            Controls.Add(bodyWrapper);
            Controls.Add(actionPanel);
            Controls.Add(_statusBanner);
        }

        private static Button CreateActionButton(string text, Color back, Color fore, int x, int y, int width)
        {
            Button btn = new Button();
            btn.Text = text;
            btn.BackColor = back;
            btn.ForeColor = fore;
            btn.FlatStyle = FlatStyle.Flat;
            btn.FlatAppearance.BorderSize = 0;
            btn.Font = new Font("Segoe UI Semibold", 9.0f);
            btn.Location = new Point(x, y);
            btn.Size = new Size(width, 33);
            btn.Cursor = Cursors.Hand;
            return btn;
        }

        private void PopulateDriveDropdowns()
        {
            _updatingDriveCombos = true;
            List<DriveOption> drives = BackupCore.GetAvailableDrives();
            _cmbPrimaryDrive.Items.Clear();
            _cmbSecondaryDrive.Items.Clear();
            _cmbCloudDrive.Items.Clear();
            foreach (DriveOption d in drives)
            {
                _cmbPrimaryDrive.Items.Add(d);
                _cmbSecondaryDrive.Items.Add(d);
                _cmbCloudDrive.Items.Add(d);
            }
            _updatingDriveCombos = false;
        }

        private void ApplyDriveSelectionsFromTextboxes()
        {
            _updatingDriveCombos = true;
            SelectDriveByPath(_cmbPrimaryDrive, _txtDest.Text);
            SelectDriveByPath(_cmbSecondaryDrive, _txtSecondaryDir.Text);
            SelectDriveByPath(_cmbCloudDrive, _txtCloudDir.Text);
            _updatingDriveCombos = false;
        }

        private static void SelectDriveByPath(ComboBox cmb, string path)
        {
            if (string.IsNullOrEmpty(path)) return;
            for (int i = 0; i < cmb.Items.Count; i++)
            {
                DriveOption opt = cmb.Items[i] as DriveOption;
                if (opt != null && path.StartsWith(opt.RootPath, StringComparison.OrdinalIgnoreCase))
                {
                    cmb.SelectedIndex = i;
                    return;
                }
            }
        }

        private void ApplySettingsToUi()
        {
            _numInterval.Value = Math.Max(1, Math.Min(1440, _settings.IntervalMinutes));
            _numMaxSnapshots.Value = Math.Max(1, Math.Min(500, _settings.MaxSnapshots));
            _txtDest.Text = _settings.DestinationDir;

            _chkEnableSecondary.Checked = _settings.EnableSecondaryMirror;
            _txtSecondaryDir.Text = _settings.SecondaryMirrorDir ?? "";
            _numSecondaryInterval.Value = Math.Max(1, Math.Min(1440, _settings.SecondaryIntervalMinutes));

            _chkEnableCloud.Checked = _settings.EnableCloudBackup;
            _txtCloudDir.Text = _settings.CloudBackupDir ?? "";
            _numCloudInterval.Value = Math.Max(5, Math.Min(1440, _settings.CloudIntervalMinutes));
            _numCloudMaxZips.Value = Math.Max(1, Math.Min(50, _settings.CloudMaxZips));

            _chkBrain.Checked = _settings.IncludeBrain;
            _chkConversations.Checked = _settings.IncludeConversations;
            _chkStateFiles.Checked = _settings.IncludeStateFiles;
            _chkExcludeCaches.Checked = _settings.ExcludeHeavyCaches;
            _chkAutoStart.Checked = BackupCore.IsAutoStartEnabled();

            ApplyDriveSelectionsFromTextboxes();
            UpdatePauseButtons();
        }

        private void UpdatePauseButtons()
        {
            _btnPauseResume.Text = _settings.Paused ? "Resume Auto" : "Pause Auto";
            _trayTogglePauseItem.Text = _settings.Paused ? "Resume Auto-Backup" : "Pause Auto-Backup";
            UpdateTrayIconState();
        }

        private void UpdateTrayIconState()
        {
            if (_isRunningBackup)
            {
                _trayIcon.Icon = _iconWorking;
                _trayIcon.Text = "Antigravity Backup: Backing up...";
            }
            else if (_settings.Paused)
            {
                _trayIcon.Icon = _iconPaused;
                _trayIcon.Text = "Antigravity Backup: Paused";
            }
            else
            {
                _trayIcon.Icon = _iconIdle;
                _trayIcon.Text = "Antigravity Backup: Active (every " + _settings.IntervalMinutes + " min)";
            }
        }

        private void UiTimer_Tick(object sender, EventArgs e)
        {
            if (!_settings.Paused && !_isRunningBackup && DateTime.Now >= _nextBackupTime)
            {
                _nextBackupTime = DateTime.Now.AddMinutes(_settings.IntervalMinutes);
                TriggerBackupAsync(false, false);
            }
            UpdateStatusLabels();
        }

        private void UpdateStatusLabels()
        {
            if (_isRunningBackup)
            {
                _lblStatusTitle.Text = "Status: Backing up in background...";
                _lblStatusDetail.Text = "Syncing Antigravity data across selected drives silently.";
            }
            else if (_settings.Paused)
            {
                _lblStatusTitle.Text = "Status: Paused";
                _lblStatusDetail.Text = "Auto-backup is paused. Click 'Resume Auto' or 'Backup Now' anytime.";
            }
            else
            {
                TimeSpan rem = _nextBackupTime - DateTime.Now;
                if (rem.TotalSeconds < 0) rem = TimeSpan.Zero;
                _lblStatusTitle.Text = "Status: Active (Silent Background Mode)";
                _lblStatusDetail.Text = string.Format(
                    "Interval: {0}m | Off-SSD: {1} | Cloud: {2} | Next check {3:00}:{4:00}",
                    _settings.IntervalMinutes,
                    _settings.EnableSecondaryMirror ? "ON" : "OFF",
                    _settings.EnableCloudBackup ? "ON" : "OFF",
                    (int)rem.TotalMinutes, rem.Seconds
                );
            }

            string lastRunStr = _lastBackupTime.HasValue
                ? _lastBackupTime.Value.ToString("yyyy-MM-dd HH:mm:ss")
                : (_lastCheckTime.HasValue ? "Checked " + _lastCheckTime.Value.ToString("HH:mm:ss") + " (up to date)" : "Pending initial check...");
            if (_lastCloudTime.HasValue)
            {
                lastRunStr += " | Cloud zip: " + _lastCloudTime.Value.ToString("HH:mm:ss");
            }
            _lblLastBackup.Text = "Last backup: " + lastRunStr;
        }

        private void BrowseFolderInto(TextBox target)
        {
            using (FolderBrowserDialog dlg = new FolderBrowserDialog())
            {
                dlg.Description = "Select backup folder";
                dlg.SelectedPath = Directory.Exists(target.Text) ? target.Text : _settings.DestinationDir;
                if (dlg.ShowDialog(this) == DialogResult.OK)
                {
                    target.Text = dlg.SelectedPath;
                    ApplyDriveSelectionsFromTextboxes();
                }
            }
        }

        private void BtnSaveSettings_Click(object sender, EventArgs e)
        {
            string dest = (_txtDest.Text ?? "").Trim();
            if (string.IsNullOrEmpty(dest))
            {
                MessageBox.Show(this, "Please specify a primary backup folder.", BackupCore.AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            string fullDest = Path.GetFullPath(dest).TrimEnd('\\');
            string fullSrc = Path.GetFullPath(BackupCore.AntigravityRoot).TrimEnd('\\');
            if (fullDest.StartsWith(fullSrc, StringComparison.OrdinalIgnoreCase))
            {
                MessageBox.Show(this, "Backup destination cannot be inside the Antigravity source folder.", BackupCore.AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (_chkEnableSecondary.Checked && string.IsNullOrEmpty((_txtSecondaryDir.Text ?? "").Trim()))
            {
                MessageBox.Show(this, "Select a folder/drive for Off-SSD Mirror or uncheck it.", BackupCore.AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            if (_chkEnableCloud.Checked && string.IsNullOrEmpty((_txtCloudDir.Text ?? "").Trim()))
            {
                MessageBox.Show(this, "Select a folder/drive for Cloud Zip or uncheck it.", BackupCore.AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            if (!_chkBrain.Checked && !_chkConversations.Checked && !_chkStateFiles.Checked)
            {
                MessageBox.Show(this, "Select at least one Antigravity data source to back up.", BackupCore.AppTitle, MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }

            _settings.IntervalMinutes = (int)_numInterval.Value;
            _settings.MaxSnapshots = (int)_numMaxSnapshots.Value;
            _settings.DestinationDir = dest;
            _settings.EnableSecondaryMirror = _chkEnableSecondary.Checked;
            _settings.SecondaryMirrorDir = (_txtSecondaryDir.Text ?? "").Trim();
            _settings.SecondaryIntervalMinutes = (int)_numSecondaryInterval.Value;
            _settings.EnableCloudBackup = _chkEnableCloud.Checked;
            _settings.CloudBackupDir = (_txtCloudDir.Text ?? "").Trim();
            _settings.CloudIntervalMinutes = (int)_numCloudInterval.Value;
            _settings.CloudMaxZips = (int)_numCloudMaxZips.Value;

            _settings.IncludeBrain = _chkBrain.Checked;
            _settings.IncludeConversations = _chkConversations.Checked;
            _settings.IncludeStateFiles = _chkStateFiles.Checked;
            _settings.ExcludeHeavyCaches = _chkExcludeCaches.Checked;

            BackupCore.SaveSettings(BackupCore.DefaultSettingsPath, _settings);
            BackupCore.SetAutoStart(_chkAutoStart.Checked, Application.ExecutablePath);

            if (_settings.EnableSecondaryMirror) BackupCore.SyncPortableSetupToFolder(_settings.SecondaryMirrorDir);
            if (_settings.EnableCloudBackup) BackupCore.SyncPortableSetupToFolder(_settings.CloudBackupDir);

            _prevSnapIndex = null;
            _secondaryMirrorIndex = null;
            _lastSafetyScanUtc = DateTime.MinValue;
            StartFileWatchers();

            _nextBackupTime = DateTime.Now.AddMinutes(_settings.IntervalMinutes);
            _nextSecondarySync = DateTime.Now.AddSeconds(5);
            _nextCloudSync = DateTime.Now.AddSeconds(10);

            AppendLog("Settings saved. Primary: " + _settings.DestinationDir +
                (_settings.EnableSecondaryMirror ? " | Off-SSD: " + _settings.SecondaryMirrorDir : "") +
                (_settings.EnableCloudBackup ? " | Cloud: " + _settings.CloudBackupDir : ""));
            RefreshSnapshotsList();
            UpdateDiskInfo();
            UpdateTrayIconState();
            UpdateStatusLabels();
        }

        private void OpenSetupWizard()
        {
            using (SetupWizardForm wiz = new SetupWizardForm(false))
            {
                if (wiz.ShowDialog(this) == DialogResult.OK && wiz.CompletedSuccessfully)
                {
                    _settings = BackupCore.LoadSettings(BackupCore.DefaultSettingsPath);
                    PopulateDriveDropdowns();
                    ApplySettingsToUi();
                    RefreshSnapshotsList();
                    UpdateDiskInfo();
                    AppendLog("Wizard changes applied and settings reloaded.");
                }
            }
        }

        private void TogglePause()
        {
            _settings.Paused = !_settings.Paused;
            BackupCore.SaveSettings(BackupCore.DefaultSettingsPath, _settings);
            if (!_settings.Paused) _nextBackupTime = DateTime.Now.AddMinutes(_settings.IntervalMinutes);
            UpdatePauseButtons();
            UpdateStatusLabels();
            AppendLog(_settings.Paused ? "Auto-backup paused." : "Auto-backup resumed.");
        }

        private void TriggerBackupAsync(bool forceSnapshot, bool forceRemoteTargets)
        {
            if (_isRunningBackup)
            {
                if (forceSnapshot) AppendLog("A backup is already in progress...");
                return;
            }

            _isRunningBackup = true;
            UpdateTrayIconState();
            UpdateStatusLabels();

            ThreadPool.QueueUserWorkItem(delegate
            {
                BackupRunResult res = null;
                string fatalError = null;
                lock (_backupLock)
                {
                    try
                    {
                        res = ExecuteBackup(forceSnapshot, forceRemoteTargets);
                    }
                    catch (Exception ex)
                    {
                        fatalError = ex.Message;
                    }
                }

                if (_disposing) return;
                try
                {
                    BeginInvoke((MethodInvoker)delegate
                    {
                        _isRunningBackup = false;
                        _lastCheckTime = DateTime.Now;
                        if (fatalError != null)
                        {
                            AppendLog("ERROR: " + fatalError);
                        }
                        else if (res != null)
                        {
                            if (res.SkippedNoChanges)
                            {
                                if (res.FastWatcherSkip)
                                {
                                    _consecutiveIdleSkips++;
                                    if (_consecutiveIdleSkips == 1 || _consecutiveIdleSkips % 10 == 0)
                                    {
                                        AppendLog(string.Format("Idle check ({0:0.000}s via watcher): 0 changes.", res.DurationSeconds));
                                    }
                                }
                                else
                                {
                                    _consecutiveIdleSkips = 0;
                                    AppendLog(string.Format("Checked ({0:0.00}s): No changes since last snapshot.", res.DurationSeconds));
                                }
                            }
                            else
                            {
                                _consecutiveIdleSkips = 0;
                                _lastBackupTime = DateTime.Now;
                                AppendLog(string.Format(
                                    "Snapshot {0} ({1:0.00}s) | Files: {2} (Copied: {3} [{4}], Linked: {5}, Skipped: {6})",
                                    res.SnapshotName, res.DurationSeconds, res.TotalFiles,
                                    res.CopiedFiles, BackupCore.FormatBytes(res.CopiedBytes), res.LinkedFiles, res.ErrorFiles
                                ));
                            }

                            if (res.SecondarySynced)
                            {
                                AppendLog(string.Format("  Off-SSD Mirror synced: {0} copied, {1} removed.", res.SecondaryCopied, res.SecondaryRemoved));
                            }
                            else if (!string.IsNullOrEmpty(res.SecondaryError))
                            {
                                AppendLog("  Off-SSD Mirror WARN: " + res.SecondaryError);
                            }

                            if (res.CloudSynced)
                            {
                                _lastCloudTime = DateTime.Now;
                                AppendLog(string.Format("  Cloud Zip created: {0} ({1})", res.CloudZipName, BackupCore.FormatBytes(res.CloudZipBytes)));
                            }
                            else if (!string.IsNullOrEmpty(res.CloudError))
                            {
                                AppendLog("  Cloud Zip WARN: " + res.CloudError);
                            }

                            foreach (string w in res.Warnings) AppendLog("  WARN: " + w);

                            if (!res.SkippedNoChanges || res.SecondarySynced || res.CloudSynced)
                            {
                                RefreshSnapshotsList();
                                UpdateDiskInfo();
                            }
                        }
                        UpdateTrayIconState();
                        UpdateStatusLabels();
                    });
                }
                catch { }
            });
        }

        private BackupRunResult ExecuteBackup(bool forceSnapshot, bool forceRemoteTargets)
        {
            Stopwatch sw = Stopwatch.StartNew();
            BackupRunResult result = new BackupRunResult();

            string destRoot = _settings.DestinationDir;
            Directory.CreateDirectory(destRoot);

            CleanupIncompleteSnapshots(destRoot);
            string prevSnapDir = FindLatestSnapshotDir(destRoot);

            bool needSecondaryFirstSync = _settings.EnableSecondaryMirror && !string.IsNullOrEmpty(_settings.SecondaryMirrorDir) && _secondaryMirrorIndex == null;
            bool needCloudFirstSync = _settings.EnableCloudBackup && !string.IsNullOrEmpty(_settings.CloudBackupDir) && !HasAnyCloudZip(_settings.CloudBackupDir);
            bool safetyRescanDue = (DateTime.UtcNow - _lastSafetyScanUtc).TotalMinutes >= 30.0;

            // Fast watcher path: 0 disk crawls when no changes occurred and indexes are warm
            if (!forceSnapshot && !forceRemoteTargets &&
                !needSecondaryFirstSync && !needCloudFirstSync &&
                !safetyRescanDue && !_hasPendingFsChanges &&
                prevSnapDir != null && _prevSnapIndex != null &&
                string.Equals(_prevSnapIndexDir, prevSnapDir, StringComparison.OrdinalIgnoreCase))
            {
                sw.Stop();
                result.SkippedNoChanges = true;
                result.FastWatcherSkip = true;
                result.DurationSeconds = sw.Elapsed.TotalSeconds;
                return result;
            }

            // Reset change flag BEFORE scanning so concurrent edits during backup trigger the next cycle
            _hasPendingFsChanges = false;
            _lastSafetyScanUtc = DateTime.UtcNow;

            string legacyBrainSeed = (prevSnapDir == null) ? FindLatestLegacyBrainBackupDir(destRoot) : null;
            List<SourceFileEntry> sourceFiles = CollectSourceFiles();

            if (prevSnapDir != null &&
                (_prevSnapIndex == null || !string.Equals(_prevSnapIndexDir, prevSnapDir, StringComparison.OrdinalIgnoreCase)))
            {
                _prevSnapIndex = BuildDirectoryIndex(prevSnapDir);
                _prevSnapIndexDir = prevSnapDir;
            }

            bool primaryNeedsBackup = forceSnapshot || prevSnapDir == null || HasChangesComparedToIndex(sourceFiles, _prevSnapIndex);
            if (!primaryNeedsBackup)
            {
                result.SkippedNoChanges = true;
            }
            else
            {
                string snapName = "snapshot_" + DateTime.Now.ToString("yyyyMMdd_HHmmss");
                string snapDir = Path.Combine(destRoot, snapName);
                int suffix = 1;
                while (Directory.Exists(snapDir))
                {
                    snapDir = Path.Combine(destRoot, snapName + "_" + suffix);
                    suffix++;
                }
                Directory.CreateDirectory(snapDir);

                bool sameVolumeAsPrev = prevSnapDir != null &&
                    string.Equals(Path.GetPathRoot(snapDir), Path.GetPathRoot(prevSnapDir), StringComparison.OrdinalIgnoreCase);
                bool sameVolumeAsLegacy = legacyBrainSeed != null &&
                    string.Equals(Path.GetPathRoot(snapDir), Path.GetPathRoot(legacyBrainSeed), StringComparison.OrdinalIgnoreCase);

                Dictionary<string, FileStamp> newIndex = new Dictionary<string, FileStamp>(sourceFiles.Count, StringComparer.OrdinalIgnoreCase);
                HashSet<string> createdDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (SourceFileEntry srcInfo in sourceFiles)
                {
                    result.TotalFiles++;
                    try
                    {
                        string relPath = srcInfo.RelPath;
                        string dstPath = Path.Combine(snapDir, relPath);
                        string dstParent = Path.GetDirectoryName(dstPath);
                        if (!string.IsNullOrEmpty(dstParent) && createdDirs.Add(dstParent))
                        {
                            if (!Directory.Exists(dstParent)) Directory.CreateDirectory(dstParent);
                        }

                        bool linked = false;
                        if (sameVolumeAsPrev && _prevSnapIndex != null)
                        {
                            FileStamp prevStamp;
                            if (_prevSnapIndex.TryGetValue(relPath, out prevStamp) &&
                                prevStamp.Length == srcInfo.Length &&
                                Math.Abs((srcInfo.LastWriteTimeUtc - prevStamp.LastWriteTimeUtc).TotalSeconds) <= 2.0)
                            {
                                string seedFile = Path.Combine(prevSnapDir, relPath);
                                if (NativeMethods.CreateHardLinkW(dstPath, seedFile, IntPtr.Zero))
                                {
                                    linked = true;
                                    result.LinkedFiles++;
                                    newIndex[relPath] = prevStamp;
                                }
                            }
                        }
                        else if (sameVolumeAsLegacy && relPath.StartsWith("brain\\", StringComparison.OrdinalIgnoreCase))
                        {
                            string seedFile = Path.Combine(legacyBrainSeed, relPath.Substring("brain\\".Length));
                            if (File.Exists(seedFile))
                            {
                                FileInfo prevInfo = new FileInfo(seedFile);
                                if (prevInfo.Length == srcInfo.Length &&
                                    Math.Abs((srcInfo.LastWriteTimeUtc - prevInfo.LastWriteTimeUtc).TotalSeconds) <= 2.0)
                                {
                                    if (NativeMethods.CreateHardLinkW(dstPath, seedFile, IntPtr.Zero))
                                    {
                                        linked = true;
                                        result.LinkedFiles++;
                                        newIndex[relPath] = new FileStamp { Length = srcInfo.Length, LastWriteTimeUtc = srcInfo.LastWriteTimeUtc };
                                    }
                                }
                            }
                        }

                        if (!linked)
                        {
                            string copyErr;
                            if (BackupCore.TryCopyShared(srcInfo.FullName, dstPath, srcInfo.LastWriteTimeUtc, out copyErr))
                            {
                                result.CopiedFiles++;
                                result.CopiedBytes += srcInfo.Length;
                                newIndex[relPath] = new FileStamp { Length = srcInfo.Length, LastWriteTimeUtc = srcInfo.LastWriteTimeUtc };
                            }
                            else
                            {
                                result.ErrorFiles++;
                                if (result.Warnings.Count < 10) result.Warnings.Add(relPath + " -> " + copyErr);
                            }
                        }
                    }
                    catch (Exception ex)
                    {
                        result.ErrorFiles++;
                        if (result.Warnings.Count < 10) result.Warnings.Add(srcInfo.RelPath + " -> " + ex.Message);
                    }
                }

                result.SnapshotName = Path.GetFileName(snapDir);
                SnapshotMeta meta = new SnapshotMeta();
                meta.Name = result.SnapshotName;
                meta.CreatedUtc = DateTime.UtcNow.ToString("o");
                meta.TotalFiles = result.TotalFiles;
                meta.CopiedFiles = result.CopiedFiles;
                meta.LinkedFiles = result.LinkedFiles;
                meta.ErrorFiles = result.ErrorFiles;
                meta.CopiedBytes = result.CopiedBytes;
                meta.DurationSeconds = Math.Round(sw.Elapsed.TotalSeconds, 2);
                BackupCore.SaveJson(Path.Combine(snapDir, BackupCore.MetaFileName), meta);

                _prevSnapIndex = newIndex;
                _prevSnapIndexDir = snapDir;

                PruneOldSnapshots(destRoot, _settings.MaxSnapshots);
            }

            // Secondary Off-SSD Mirror sync
            if (_settings.EnableSecondaryMirror && !string.IsNullOrEmpty(_settings.SecondaryMirrorDir))
            {
                if (forceRemoteTargets || _secondaryMirrorIndex == null || DateTime.Now >= _nextSecondarySync)
                {
                    _nextSecondarySync = DateTime.Now.AddMinutes(_settings.SecondaryIntervalMinutes);
                    try
                    {
                        SyncSecondaryMirror(sourceFiles, _settings.SecondaryMirrorDir, result);
                        BackupCore.SyncPortableSetupToFolder(_settings.SecondaryMirrorDir);
                    }
                    catch (Exception ex)
                    {
                        result.SecondaryError = ex.Message;
                    }
                }
            }

            // Cloud Zip sync
            if (_settings.EnableCloudBackup && !string.IsNullOrEmpty(_settings.CloudBackupDir))
            {
                bool cloudDue = forceRemoteTargets || DateTime.Now >= _nextCloudSync || !HasAnyCloudZip(_settings.CloudBackupDir);
                if (cloudDue)
                {
                    _nextCloudSync = DateTime.Now.AddMinutes(_settings.CloudIntervalMinutes);
                    bool shouldZip = forceRemoteTargets || !HasAnyCloudZip(_settings.CloudBackupDir) || !result.SkippedNoChanges;
                    if (shouldZip)
                    {
                        try
                        {
                            CreateCloudZipBackup(sourceFiles, _settings.CloudBackupDir, _settings.CloudMaxZips, result);
                            BackupCore.SyncPortableSetupToFolder(_settings.CloudBackupDir);
                        }
                        catch (Exception ex)
                        {
                            result.CloudError = ex.Message;
                        }
                    }
                }
            }

            sw.Stop();
            result.DurationSeconds = sw.Elapsed.TotalSeconds;
            return result;
        }

        private void SyncSecondaryMirror(List<SourceFileEntry> sourceFiles, string secondaryRoot, BackupRunResult result)
        {
            string mirrorDir = Path.Combine(secondaryRoot, "Latest");
            Directory.CreateDirectory(mirrorDir);

            if (_secondaryMirrorIndex == null || !string.Equals(_secondaryMirrorIndexDir, mirrorDir, StringComparison.OrdinalIgnoreCase))
            {
                _secondaryMirrorIndex = BuildDirectoryIndex(mirrorDir);
                _secondaryMirrorIndexDir = mirrorDir;
            }

            HashSet<string> expectedRel = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            HashSet<string> createdDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (SourceFileEntry item in sourceFiles)
            {
                try
                {
                    expectedRel.Add(item.RelPath);
                    FileStamp existingStamp;
                    bool needCopy = !_secondaryMirrorIndex.TryGetValue(item.RelPath, out existingStamp) ||
                                    existingStamp.Length != item.Length ||
                                    Math.Abs((item.LastWriteTimeUtc - existingStamp.LastWriteTimeUtc).TotalSeconds) > 2.0;

                    if (needCopy)
                    {
                        string dstPath = Path.Combine(mirrorDir, item.RelPath);
                        string parent = Path.GetDirectoryName(dstPath);
                        if (!string.IsNullOrEmpty(parent) && createdDirs.Add(parent))
                        {
                            if (!Directory.Exists(parent)) Directory.CreateDirectory(parent);
                        }
                        string err;
                        if (BackupCore.TryCopyShared(item.FullName, dstPath, item.LastWriteTimeUtc, out err))
                        {
                            result.SecondaryCopied++;
                            _secondaryMirrorIndex[item.RelPath] = new FileStamp { Length = item.Length, LastWriteTimeUtc = item.LastWriteTimeUtc };
                        }
                    }
                }
                catch { }
            }

            // Remove stale files from mirror & index
            List<string> toRemove = new List<string>();
            foreach (string relKey in _secondaryMirrorIndex.Keys)
            {
                if (!expectedRel.Contains(relKey)) toRemove.Add(relKey);
            }
            foreach (string relKey in toRemove)
            {
                try
                {
                    string stalePath = Path.Combine(mirrorDir, relKey);
                    if (File.Exists(stalePath)) File.Delete(stalePath);
                    _secondaryMirrorIndex.Remove(relKey);
                    result.SecondaryRemoved++;
                }
                catch { }
            }

            result.SecondarySynced = true;
        }

        private static bool HasAnyCloudZip(string cloudDir)
        {
            if (!Directory.Exists(cloudDir)) return false;
            return Directory.GetFiles(cloudDir, "antigravity_backup_*.zip").Length > 0;
        }

        private static void CreateCloudZipBackup(List<SourceFileEntry> sourceFiles, string cloudDir, int maxZips, BackupRunResult result)
        {
            Directory.CreateDirectory(cloudDir);
            string zipName = "antigravity_backup_" + DateTime.Now.ToString("yyyyMMdd_HHmmss") + ".zip";
            string tempZip = Path.Combine(Path.GetTempPath(), zipName + ".tmp");
            string finalZip = Path.Combine(cloudDir, zipName);

            if (File.Exists(tempZip)) File.Delete(tempZip);

            using (FileStream zipFs = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None))
            using (ZipArchive archive = new ZipArchive(zipFs, ZipArchiveMode.Create))
            {
                foreach (SourceFileEntry item in sourceFiles)
                {
                    try
                    {
                        string entryName = item.RelPath.Replace('\\', '/');
                        ZipArchiveEntry entry = archive.CreateEntry(entryName, CompressionLevel.Fastest);
                        entry.LastWriteTime = item.LastWriteTime;
                        using (FileStream src = new FileStream(item.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                        using (Stream dst = entry.Open())
                        {
                            src.CopyTo(dst, 65536);
                        }
                    }
                    catch { }
                }
            }

            File.Copy(tempZip, finalZip, true);
            File.Delete(tempZip);

            FileInfo fi = new FileInfo(finalZip);
            result.CloudSynced = true;
            result.CloudZipName = zipName;
            result.CloudZipBytes = fi.Length;

            string[] zips = Directory.GetFiles(cloudDir, "antigravity_backup_*.zip");
            if (zips.Length > maxZips)
            {
                Array.Sort(zips, StringComparer.OrdinalIgnoreCase);
                int toDel = zips.Length - maxZips;
                for (int i = 0; i < toDel; i++)
                {
                    try { File.Delete(zips[i]); } catch { }
                }
            }
        }

        private List<SourceFileEntry> CollectSourceFiles()
        {
            List<SourceFileEntry> list = new List<SourceFileEntry>();

            if (_settings.IncludeBrain)
            {
                CollectDirectory(Path.Combine(BackupCore.AntigravityRoot, "brain"), "brain", _settings.ExcludeHeavyCaches, list);
            }
            if (_settings.IncludeConversations)
            {
                CollectDirectory(Path.Combine(BackupCore.AntigravityRoot, "conversations"), "conversations", false, list);
            }
            if (_settings.IncludeStateFiles)
            {
                string[] rootFiles = new string[]
                {
                    "conversation_summaries.db",
                    "conversation_summaries.db-wal",
                    "conversation_summaries.db-shm",
                    "agyhub_summaries_proto.pb",
                    "antigravity_state.pbtxt"
                };
                foreach (string f in rootFiles)
                {
                    try
                    {
                        string full = Path.Combine(BackupCore.AntigravityRoot, f);
                        if (File.Exists(full))
                        {
                            FileInfo fi = new FileInfo(full);
                            list.Add(new SourceFileEntry
                            {
                                RelPath = f,
                                FullName = full,
                                Length = fi.Length,
                                LastWriteTimeUtc = fi.LastWriteTimeUtc,
                                LastWriteTime = fi.LastWriteTime
                            });
                        }
                    }
                    catch { }
                }
            }

            return list;
        }

        private static void CollectDirectory(string rootDir, string relPrefix, bool excludeCaches, List<SourceFileEntry> list)
        {
            if (!Directory.Exists(rootDir)) return;
            Stack<string> dirs = new Stack<string>();
            dirs.Push(rootDir);

            while (dirs.Count > 0)
            {
                string current = dirs.Pop();
                if (excludeCaches && BackupCore.IsExcludedCacheSubdir(current)) continue;
                try
                {
                    foreach (string sub in Directory.GetDirectories(current))
                    {
                        if (excludeCaches && BackupCore.IsExcludedCacheSubdir(sub)) continue;
                        dirs.Push(sub);
                    }
                    foreach (string file in Directory.GetFiles(current))
                    {
                        try
                        {
                            FileInfo fi = new FileInfo(file);
                            string rel = file.Substring(rootDir.Length).TrimStart('\\');
                            list.Add(new SourceFileEntry
                            {
                                RelPath = Path.Combine(relPrefix, rel),
                                FullName = file,
                                Length = fi.Length,
                                LastWriteTimeUtc = fi.LastWriteTimeUtc,
                                LastWriteTime = fi.LastWriteTime
                            });
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }

        private static Dictionary<string, FileStamp> BuildDirectoryIndex(string rootDir)
        {
            Dictionary<string, FileStamp> idx = new Dictionary<string, FileStamp>(StringComparer.OrdinalIgnoreCase);
            if (!Directory.Exists(rootDir)) return idx;

            Stack<string> dirs = new Stack<string>();
            dirs.Push(rootDir);
            while (dirs.Count > 0)
            {
                string d = dirs.Pop();
                try
                {
                    foreach (string sub in Directory.GetDirectories(d)) dirs.Push(sub);
                    foreach (string f in Directory.GetFiles(d))
                    {
                        if (string.Equals(Path.GetFileName(f), BackupCore.MetaFileName, StringComparison.OrdinalIgnoreCase)) continue;
                        try
                        {
                            FileInfo fi = new FileInfo(f);
                            string rel = f.Substring(rootDir.Length).TrimStart('\\');
                            idx[rel] = new FileStamp { Length = fi.Length, LastWriteTimeUtc = fi.LastWriteTimeUtc };
                        }
                        catch { }
                    }
                }
                catch { }
            }
            return idx;
        }

        private static bool HasChangesComparedToIndex(List<SourceFileEntry> sourceFiles, Dictionary<string, FileStamp> prevIndex)
        {
            if (prevIndex == null) return true;
            if (prevIndex.Count != sourceFiles.Count) return true;

            foreach (SourceFileEntry item in sourceFiles)
            {
                FileStamp prev;
                if (!prevIndex.TryGetValue(item.RelPath, out prev)) return true;
                if (prev.Length != item.Length) return true;
                if (Math.Abs((item.LastWriteTimeUtc - prev.LastWriteTimeUtc).TotalSeconds) > 2.0) return true;
            }

            return false;
        }

        private static void CleanupIncompleteSnapshots(string destRoot)
        {
            if (!Directory.Exists(destRoot)) return;
            foreach (string d in Directory.GetDirectories(destRoot, "snapshot_*"))
            {
                if (!File.Exists(Path.Combine(d, BackupCore.MetaFileName)))
                {
                    try { Directory.Delete(d, true); } catch { }
                }
            }
        }

        private static string FindLatestSnapshotDir(string destRoot)
        {
            if (!Directory.Exists(destRoot)) return null;
            string[] dirs = Directory.GetDirectories(destRoot, "snapshot_*");
            if (dirs.Length == 0) return null;
            Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
            for (int i = dirs.Length - 1; i >= 0; i--)
            {
                if (File.Exists(Path.Combine(dirs[i], BackupCore.MetaFileName))) return dirs[i];
            }
            return null;
        }

        private static string FindLatestLegacyBrainBackupDir(string destRoot)
        {
            if (!Directory.Exists(destRoot)) return null;
            string[] dirs = Directory.GetDirectories(destRoot, "brain_backup_*");
            if (dirs.Length == 0) return null;
            Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
            return dirs[dirs.Length - 1];
        }

        private static void PruneOldSnapshots(string destRoot, int maxKeep)
        {
            if (!Directory.Exists(destRoot)) return;
            string[] dirs = Directory.GetDirectories(destRoot, "snapshot_*");
            if (dirs.Length <= maxKeep) return;
            Array.Sort(dirs, StringComparer.OrdinalIgnoreCase);
            int toDelete = dirs.Length - maxKeep;
            for (int i = 0; i < toDelete; i++)
            {
                try { Directory.Delete(dirs[i], true); } catch { }
            }
        }

        private void RefreshSnapshotsList()
        {
            _listSnapshots.BeginUpdate();
            _listSnapshots.Items.Clear();

            string dest = _settings.DestinationDir;
            if (Directory.Exists(dest))
            {
                List<DirectoryInfo> allSnaps = new List<DirectoryInfo>();
                foreach (string d in Directory.GetDirectories(dest, "snapshot_*")) allSnaps.Add(new DirectoryInfo(d));
                foreach (string d in Directory.GetDirectories(dest, "brain_backup_*")) allSnaps.Add(new DirectoryInfo(d));

                allSnaps.Sort(delegate(DirectoryInfo a, DirectoryInfo b) { return b.Name.CompareTo(a.Name); });

                foreach (DirectoryInfo di in allSnaps)
                {
                    string metaPath = Path.Combine(di.FullName, BackupCore.MetaFileName);
                    SnapshotMeta meta = BackupCore.LoadJson<SnapshotMeta>(metaPath);
                    ListViewItem lvi = new ListViewItem(di.Name);
                    lvi.Tag = di.FullName;
                    lvi.SubItems.Add("Primary");

                    if (meta != null)
                    {
                        DateTime dt;
                        string dtText = DateTime.TryParse(meta.CreatedUtc, out dt)
                            ? dt.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
                            : di.CreationTime.ToString("yyyy-MM-dd HH:mm:ss");
                        lvi.SubItems.Add(dtText);
                        lvi.SubItems.Add(meta.TotalFiles.ToString());
                        lvi.SubItems.Add(meta.CopiedFiles + " (" + BackupCore.FormatBytes(meta.CopiedBytes) + ")");
                        lvi.SubItems.Add(meta.LinkedFiles.ToString());
                        lvi.SubItems.Add(meta.ErrorFiles > 0 ? meta.ErrorFiles + " skipped" : "OK (" + meta.DurationSeconds + "s)");
                    }
                    else
                    {
                        lvi.SubItems.Add(di.CreationTime.ToString("yyyy-MM-dd HH:mm:ss"));
                        lvi.SubItems.Add("-");
                        lvi.SubItems.Add("-");
                        lvi.SubItems.Add("-");
                        lvi.SubItems.Add(di.Name.StartsWith("brain_backup_") ? "Legacy PS1" : "Incomplete");
                    }
                    _listSnapshots.Items.Add(lvi);
                }
            }

            if (_settings.EnableSecondaryMirror && !string.IsNullOrEmpty(_settings.SecondaryMirrorDir))
            {
                string latest = Path.Combine(_settings.SecondaryMirrorDir, "Latest");
                if (Directory.Exists(latest))
                {
                    ListViewItem lvi = new ListViewItem("Latest (Off-SSD Mirror)");
                    lvi.Tag = latest;
                    lvi.SubItems.Add(Path.GetPathRoot(_settings.SecondaryMirrorDir));
                    lvi.SubItems.Add(Directory.GetLastWriteTime(latest).ToString("yyyy-MM-dd HH:mm:ss"));
                    lvi.SubItems.Add("-");
                    lvi.SubItems.Add("Live Mirror");
                    lvi.SubItems.Add("-");
                    lvi.SubItems.Add("Synced");
                    _listSnapshots.Items.Add(lvi);
                }
            }

            if (_settings.EnableCloudBackup && !string.IsNullOrEmpty(_settings.CloudBackupDir) && Directory.Exists(_settings.CloudBackupDir))
            {
                string[] zips = Directory.GetFiles(_settings.CloudBackupDir, "antigravity_backup_*.zip");
                Array.Sort(zips, StringComparer.OrdinalIgnoreCase);
                for (int i = zips.Length - 1; i >= 0; i--)
                {
                    FileInfo fi = new FileInfo(zips[i]);
                    ListViewItem lvi = new ListViewItem(fi.Name);
                    lvi.Tag = _settings.CloudBackupDir;
                    lvi.SubItems.Add("Cloud");
                    lvi.SubItems.Add(fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm:ss"));
                    lvi.SubItems.Add("-");
                    lvi.SubItems.Add(BackupCore.FormatBytes(fi.Length));
                    lvi.SubItems.Add("-");
                    lvi.SubItems.Add("Cloud Zip");
                    _listSnapshots.Items.Add(lvi);
                }
            }

            _listSnapshots.EndUpdate();
        }

        private void UpdateDiskInfo()
        {
            string dest = _settings.DestinationDir;
            int snapCount = 0;
            if (Directory.Exists(dest))
            {
                snapCount = Directory.GetDirectories(dest, "snapshot_*").Length;
            }

            string freeStr = "";
            try
            {
                string root = Path.GetPathRoot(Path.GetFullPath(dest));
                DriveInfo drive = new DriveInfo(root);
                freeStr = "Primary " + root + " " + BackupCore.FormatBytes(drive.AvailableFreeSpace) + " free";
            }
            catch { }

            string secStr = _settings.EnableSecondaryMirror ? ("Off-SSD: " + _settings.SecondaryMirrorDir) : "Off-SSD: Disabled";
            string cldStr = _settings.EnableCloudBackup ? ("Cloud: " + _settings.CloudBackupDir) : "Cloud: Disabled";

            _lblDiskInfo.Text = string.Format("Snapshots: {0}/{1} | {2}\n{3}\n{4}",
                snapCount, _settings.MaxSnapshots, freeStr, secStr, cldStr);
        }

        private void OpenSelectedSnapshot()
        {
            if (_listSnapshots.SelectedItems.Count == 0) return;
            OpenFolder(_listSnapshots.SelectedItems[0].Tag as string);
        }

        private static void OpenFolder(string path)
        {
            try
            {
                if (string.IsNullOrEmpty(path)) return;
                if (!Directory.Exists(path)) Directory.CreateDirectory(path);
                Process.Start("explorer.exe", path);
            }
            catch { }
        }

        private void AppendLog(string message)
        {
            string line = "[" + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "] " + message;
            if (_txtLog.TextLength > 24000)
            {
                _txtLog.Text = _txtLog.Text.Substring(_txtLog.TextLength - 12000);
            }
            _txtLog.AppendText(line + Environment.NewLine);
            try
            {
                string logPath = Path.Combine(BackupCore.DefaultInstallDir, "backup_manager.log");
                if (File.Exists(logPath) && new FileInfo(logPath).Length > 524288)
                {
                    File.WriteAllText(logPath, "");
                }
                File.AppendAllText(logPath, line + Environment.NewLine);
            }
            catch { }
        }

        private void MinimizeToTray()
        {
            Hide();
            ShowInTaskbar = false;
            if (!_trayHintShown)
            {
                _trayHintShown = true;
                _trayIcon.ShowBalloonTip(2500, BackupCore.AppTitle, "Running silently in the background. Double-click the tray icon to reopen.", ToolTipIcon.Info);
            }
        }

        private void RestoreFromTray()
        {
            Show();
            ShowInTaskbar = true;
            Opacity = 1;
            if (WindowState == FormWindowState.Minimized)
            {
                NativeMethods.ShowWindow(Handle, 9);
                WindowState = FormWindowState.Normal;
            }
            TopMost = true;
            TopMost = false;
            NativeMethods.SetForegroundWindow(Handle);
            Activate();
            BringToFront();
            RefreshSnapshotsList();
            UpdateDiskInfo();
        }

        private void ExitCompletely()
        {
            _allowExit = true;
            Close();
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            if (!_allowExit && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                MinimizeToTray();
                return;
            }

            _disposing = true;
            DisposeFileWatchers();
            if (_uiTimer != null) _uiTimer.Stop();
            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
            }
            base.OnFormClosing(e);
        }
    }

    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            bool startMinimized = false;
            bool forceWizard = false;
            bool preferRestore = false;

            foreach (string a in args)
            {
                if (string.Equals(a, "--minimized", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase))
                {
                    startMinimized = true;
                }
                else if (string.Equals(a, "--setup", StringComparison.OrdinalIgnoreCase))
                {
                    forceWizard = true;
                }
                else if (string.Equals(a, "--restore", StringComparison.OrdinalIgnoreCase))
                {
                    forceWizard = true;
                    preferRestore = true;
                }
            }

            string selfExe = Path.GetFullPath(Application.ExecutablePath);
            string installedExe = Path.GetFullPath(BackupCore.DefaultInstalledExePath);
            bool runningFromInstalled = string.Equals(selfExe, installedExe, StringComparison.OrdinalIgnoreCase);
            bool hasExistingSettings = File.Exists(BackupCore.DefaultSettingsPath);

            // If run from external drive / cloud setup exe OR on a fresh PC with no settings yet, show Setup/Restore Wizard
            if (forceWizard || (!startMinimized && (!runningFromInstalled || !hasExistingSettings)))
            {
                using (SetupWizardForm wiz = new SetupWizardForm(preferRestore || !hasExistingSettings))
                {
                    if (wiz.ShowDialog() != DialogResult.OK || !wiz.CompletedSuccessfully)
                    {
                        return;
                    }
                    if (!runningFromInstalled && File.Exists(BackupCore.DefaultInstalledExePath))
                    {
                        try
                        {
                            Process.Start(BackupCore.DefaultInstalledExePath);
                        }
                        catch { }
                        return;
                    }
                }
            }

            bool createdNew;
            using (Mutex mutex = new Mutex(true, @"Local\AntigravityBackupManager_SingleInstance", out createdNew))
            {
                EventWaitHandle showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\AntigravityBackupManager_ShowWindow");
                if (!createdNew)
                {
                    showEvent.Set();
                    return;
                }

                Application.Run(new MainForm(startMinimized, showEvent));
            }
        }
    }
}
