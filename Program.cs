using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Runtime.Serialization;
using System.Runtime.Serialization.Json;
using System.Text;
using System.Threading;
using System.Windows.Forms;

namespace bbwebInstaller
{
    [DataContract]
    class Manifest
    {
        [DataMember(Name = "installer")] public InstallerInfo Installer;
        [DataMember(Name = "projects")] public List<Project> Projects;
    }

    [DataContract]
    class InstallerInfo
    {
        [DataMember(Name = "version")] public string Version;
        [DataMember(Name = "download_url")] public string DownloadUrl;
    }

    [DataContract]
    class Project
    {
        [DataMember(Name = "id")] public string Id;
        [DataMember(Name = "name")] public string Name;
        [DataMember(Name = "version")] public string Version;
        [DataMember(Name = "url")] public string Url;
        [DataMember(Name = "file")] public string File;
        [DataMember(Name = "args")] public List<string> Args;
        [DataMember(Name = "installed_version_path")] public string InstalledVersionPath;
        [DataMember(Name = "latest_version_url")] public string LatestVersionUrl;
        [DataMember(Name = "description")] public string Description;
        [DataMember(Name = "subprograms")] public List<Project> Subprograms;
        public int Depth;
    }

    class AppStatus
    {
        public string Name;
        public string Installed;
        public string Latest;
        public bool Update;
    }

    class AppConfig
    {
        public string Language = "en";
        public bool Logging = false;
        public bool AlwaysShowTrayService = false;
        public bool AlwaysShowTray = false;
        public bool AutoClearCache = false;
    }

    static class Program
    {
        const string AppName = "bbweb Installer";
        const string CurrentVersion = "0.2";
        const string ManifestUrl = "https://raw.githubusercontent.com/timinside/bbwebInstaller/refs/heads/pages/manifest.json";

        static List<Project> Projects = new List<Project>();
        static List<Project> ProgramUpdates = new List<Project>();
        static InstallerInfo InstallerInfo;
        static bool UpdateAvailable = false;
        static string StartupLog = "";
        static List<string> LaunchArgs = new List<string>();
        static bool ServiceMode = false;
        static bool NoCheck = false;
        static string LogPath = null;
        static AppConfig Config = new AppConfig();
        static bool OperationRunning = false;
        static volatile bool CancelRequested = false;
        static Process CurrentChild = null;
        static System.Net.WebClient CurrentWebClient = null;
        static readonly object ChildLock = new object();
        static NotifyIcon Tray;
        static bool TrayAdded = false;
        static bool ServiceBalloonActive = false;
        static MainForm MainFormInstance;

        [STAThread]
        static void Main(string[] args)
        {
            EnableTls();
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            LaunchArgs = args.ToList();
            string manifestUrl = null;
            string productCheck = null;
            bool installed = false;
            bool service = false;
            bool updateAll = false;
            bool logs = false;
            bool nocheck = false;
            string checkUpdate = null;
            string updateProduct = null;
            bool help = false;
            bool uninstall = false;

            for (int i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--manifest-url": if (i + 1 < args.Length) { manifestUrl = args[++i]; } break;
                    case "--product-check": if (i + 1 < args.Length) { productCheck = args[++i]; } break;
                    case "--installed": installed = true; break;
                    case "--service": service = true; break;
                    case "--update-all": updateAll = true; break;
                    case "--logs": logs = true; break;
                    case "--nocheck": nocheck = true; break;
                    case "--check-update": if (i + 1 < args.Length) { checkUpdate = args[++i]; } break;
                    case "--update-product": if (i + 1 < args.Length) { updateProduct = args[++i]; } break;
                    case "--uninstall": uninstall = true; break;
                    case "--help":
                    case "-h":
                    case "/?": help = true; break;
                }
            }

            if (help)
            {
                ShowHelp();
                return;
            }

            Config = LoadConfig();
            InitLogs(logs || Config.Logging);
            NoCheck = nocheck;
            WriteLog("args: " + string.Join(" ", args));

            if (uninstall)
            {
                try { var d = SettingsDir(); if (Directory.Exists(d)) Directory.Delete(d, true); } catch { }
                try { var d = DownloadsDir(); if (Directory.Exists(d)) Directory.Delete(d, true); } catch { }
                WriteLog("Uninstall: removed settings and cache.");
                if (service)
                {
                    try
                    {
                        var dir = Path.GetDirectoryName(Application.ExecutablePath);
                        var u1 = Path.Combine(dir, "unins001.exe");
                        var u0 = Path.Combine(dir, "unins000.exe");
                        var target = File.Exists(u1) ? u1 : (File.Exists(u0) ? u0 : null);
                        if (target != null) Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
                    }
                    catch { }
                }
                return;
            }

            bool interactiveGui = !(installed && (service || updateAll || checkUpdate != null || updateProduct != null || productCheck != null));
            Mutex singleMutex = null;
            if (interactiveGui)
            {
                bool created;
                singleMutex = new Mutex(true, "Local\\bbwebInstaller.single", out created);
                if (!created)
                {
                    ActivateExisting();
                    return;
                }
            }

            Manifest manifest = null;
            string manifestError = null;
            try
            {
                manifest = LoadManifestSource(manifestUrl);
                WriteLog("Manifest loaded.");
            }
            catch (Exception e)
            {
                manifestError = e.Message;
                WriteLog("Manifest load failed: " + e.Message);
            }

            if (manifest == null)
            {
                if (!interactiveGui)
                {
                    ShowError("Launch error: no internet connection or failed to load manifest.");
                    return;
                }
                manifest = new Manifest();
                manifest.Installer = new InstallerInfo();
                manifest.Installer.Version = CurrentVersion;
                manifest.Installer.DownloadUrl = "";
                manifest.Projects = new List<Project>();
                StartupLog = (Config.Language == "ru" ? "Нет соединения с интернетом. Список программ недоступен." : "No internet connection. Software list is unavailable.")
                    + (string.IsNullOrEmpty(manifestError) ? "" : "\r\n" + manifestError)
                    + "\r\n\r\n" + (Config.Language == "ru" ? "Положите manifest.json рядом с exe или укажите --manifest-url <путь>." : "Place manifest.json next to the exe or use --manifest-url <path>.");
                RunApp();
                GC.KeepAlive(singleMutex);
                return;
            }

            bool installerUpdate = manifest.Installer != null && manifest.Installer.Version != CurrentVersion;

            if (installed)
            {
                var scan = ScanPrograms(manifest);
                var apps = scan.Apps;
                var programUpdates = scan.Updates;
                var scanLog = FormatScanLog(apps);
                WriteLog(scanLog);

                if (service)
                {
                    ServiceMode = true;
                    if (installerUpdate)
                    {
                        WriteLog("Service: self-update " + CurrentVersion + " -> " + manifest.Installer.Version);
                        try { SelfUpdate(manifest.Installer.DownloadUrl, null, LaunchArgs); } catch { }
                        return;
                    }
                    if (NoCheck || programUpdates.Count == 0)
                    {
                        if (Config.AlwaysShowTrayService)
                        {
                            WriteLog("Service: no updates, running in tray (always_show_tray_service).");
                            SetupState(manifest, apps, programUpdates, scanLog, false);
                            RunApp();
                            return;
                        }
                        WriteLog("Service: no updates, exiting.");
                        return;
                    }
                    WriteLog("Service: updates available.");
                    SetupState(manifest, apps, programUpdates, scanLog, false);
                    RunApp();
                    return;
                }

                if (updateAll)
                {
                    WriteLog("Update all: started.");
                    foreach (var p in programUpdates)
                    {
                        WriteLog("Update all: updating " + p.Name);
                        try { InstallProject(p, null); } catch { }
                    }
                    if (installerUpdate)
                    {
                        WriteLog("Update all: updating bbweb Installer " + CurrentVersion + " -> " + manifest.Installer.Version);
                        try { SelfUpdate(manifest.Installer.DownloadUrl, null, LaunchArgs); } catch { }
                        return;
                    }
                    WriteLog("Update all: completed.");
                    ShowInfo(scanLog + "\r\n\r\nUpdate all completed.");
                    return;
                }

                if (checkUpdate != null)
                {
                    var needle = checkUpdate.ToLowerInvariant();
                    var app = apps.FirstOrDefault(a => a.Name.ToLowerInvariant() == needle || a.Name.ToLowerInvariant().Contains(needle));
                    if (app != null)
                    {
                        if (app.Update)
                        {
                            WriteLog("check-update '" + checkUpdate + "': update available " + app.Installed + " -> " + (app.Latest ?? "?"));
                            Environment.Exit(100);
                        }
                        else
                        {
                            WriteLog("check-update '" + checkUpdate + "': no update (installed " + app.Installed + ")");
                            Environment.Exit(0);
                        }
                    }
                    else
                    {
                        var proj = FindProject(manifest.Projects, needle);
                        if (proj != null)
                        {
                            WriteLog("check-update '" + checkUpdate + "': not installed, latest " + (ResolveLatestVersion(proj) ?? "?"));
                            Environment.Exit(3);
                        }
                        WriteLog("check-update '" + checkUpdate + "': not found");
                        Environment.Exit(2);
                    }
                }

                if (updateProduct != null)
                {
                    var needle = updateProduct.ToLowerInvariant();
                    var proj = FindProject(manifest.Projects, needle);
                    if (proj != null)
                    {
                        WriteLog("update-product '" + updateProduct + "': starting");
                        try
                        {
                            var msg = InstallProject(proj, null);
                            WriteLog("update-product '" + updateProduct + "': " + msg);
                            Environment.Exit(0);
                        }
                        catch (Exception e)
                        {
                            WriteLog("update-product '" + updateProduct + "': " + e.Message);
                            Environment.Exit(1);
                        }
                    }
                    else
                    {
                        WriteLog("update-product '" + updateProduct + "': not found");
                        Environment.Exit(2);
                    }
                }

                if (productCheck != null)
                {
                    var needle = productCheck.ToLowerInvariant();
                    var filtered = apps.Where(a => a.Name.ToLowerInvariant().Contains(needle)).Select(a =>
                    {
                        if (a.Update) return a.Name + ": " + a.Installed + " -> " + (a.Latest ?? "?");
                        if (a.Latest != null) return a.Name + ": " + a.Installed + " (" + a.Latest + ")";
                        return a.Name + ": " + a.Installed;
                    }).ToList();
                    var msg = filtered.Count == 0 ? "No installed app info found for '" + productCheck + "'." : string.Join("\r\n", filtered.ToArray());
                    WriteLog("product-check '" + productCheck + "': " + msg);
                    ShowInfo(msg);
                    return;
                }
            }

            var scan2 = ScanPrograms(manifest);
            SetupState(manifest, scan2.Apps, scan2.Updates, null, installerUpdate);
            StartupLog = BuildStartupLog(installerUpdate, manifest, scan2.Apps);
            WriteLog(StartupLog);
            RunApp();
            GC.KeepAlive(singleMutex);
        }
        static void SetupState(Manifest manifest, List<AppStatus> apps, List<Project> programUpdates, string scanLog, bool installerUpdate)
        {
            UpdateAvailable = installerUpdate;
            InstallerInfo = manifest.Installer;
            Projects = manifest.Projects ?? new List<Project>();
            ProgramUpdates = programUpdates ?? new List<Project>();
            if (scanLog != null) StartupLog = scanLog;
        }

        static string BuildStartupLog(bool installerUpdate, Manifest manifest, List<AppStatus> apps)
        {
            string log = installerUpdate
                ? "bbweb Installer v" + CurrentVersion + " -> v" + (manifest.Installer != null ? manifest.Installer.Version : "?")
                : "bbweb Installer v" + CurrentVersion;
            string scanLog = FormatScanLog(apps);
            if (!string.IsNullOrEmpty(scanLog)) log += "\r\n\r\n" + scanLog;
            return log;
        }

        static Project FindProject(List<Project> projects, string needle)
        {
            if (projects == null) return null;
            return projects.FirstOrDefault(p =>
                (p.Id ?? "").ToLowerInvariant() == needle ||
                (p.Name ?? "").ToLowerInvariant() == needle ||
                (p.Name ?? "").ToLowerInvariant().Contains(needle));
        }

        static string SettingsDir()
        {
            var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (string.IsNullOrEmpty(baseDir)) baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(baseDir)) baseDir = Path.GetTempPath();
            var dir = Path.Combine(baseDir, "bbwebInstaller");
            Directory.CreateDirectory(dir);
            return dir;
        }

        static string ConfigPath()
        {
            return Path.Combine(SettingsDir(), "config.ini");
        }

        static string AppDir()
        {
            var baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(baseDir)) baseDir = Path.GetTempPath();
            var dir = Path.Combine(baseDir, "bbwebInstaller");
            Directory.CreateDirectory(dir);
            return dir;
        }

        static string DownloadsDir()
        {
            var dir = Path.Combine(AppDir(), "downloads");
            Directory.CreateDirectory(dir);
            return dir;
        }

        static string SystemDefaultLanguage()
        {
            try
            {
                int lang = GetUserDefaultUILanguage();
                if ((lang & 0x00ff) == 0x19) return "ru";
            }
            catch { }
            return "en";
        }

        static AppConfig LoadConfig()
        {
            var cfg = new AppConfig();
            var path = ConfigPath();
            if (!File.Exists(path))
            {
                cfg.Language = SystemDefaultLanguage();
                return cfg;
            }
            foreach (var raw in File.ReadAllLines(path))
            {
                var line = raw.Trim();
                if (line.Length == 0 || line.StartsWith("#") || line.StartsWith(";") || line.StartsWith("[")) continue;
                var idx = line.IndexOf('=');
                if (idx < 0) continue;
                var k = line.Substring(0, idx).Trim().ToLowerInvariant();
                var v = line.Substring(idx + 1).Trim();
                switch (k)
                {
                    case "language":
                        if (v.Equals("ru", StringComparison.OrdinalIgnoreCase) || v.Equals("russian", StringComparison.OrdinalIgnoreCase) || v == "Русский") cfg.Language = "ru";
                        else cfg.Language = "en";
                        break;
                    case "logging":
                        cfg.Logging = IsTrue(v);
                        break;
                    case "always_show_tray_service":
                    case "always_show_tray_as_service":
                        cfg.AlwaysShowTrayService = IsTrue(v);
                        break;
                    case "always_show_tray":
                    case "always_show_tray_icon":
                        cfg.AlwaysShowTray = IsTrue(v);
                        break;
                    case "auto_clear_cache":
                        cfg.AutoClearCache = IsTrue(v);
                        break;
                }
            }
            return cfg;
        }

        static bool IsTrue(string v)
        {
            if (v == null) return false;
            v = v.Trim().ToLowerInvariant();
            return v == "1" || v == "true" || v == "yes" || v == "on";
        }

        static void SaveConfig(AppConfig cfg)
        {
            var path = ConfigPath();
            var content = "[bbwebInstaller]\r\n"
                + "language=" + (cfg.Language == "ru" ? "ru" : "en") + "\r\n"
                + "logging=" + (cfg.Logging ? "true" : "false") + "\r\n"
                + "always_show_tray_service=" + (cfg.AlwaysShowTrayService ? "true" : "false") + "\r\n"
                + "always_show_tray=" + (cfg.AlwaysShowTray ? "true" : "false") + "\r\n"
                + "auto_clear_cache=" + (cfg.AutoClearCache ? "true" : "false") + "\r\n";
            File.WriteAllText(path, content, Encoding.UTF8);
        }

        static void InitLogs(bool enabled)
        {
            if (!enabled) return;
            try
            {
                var home = Environment.GetEnvironmentVariable("USERPROFILE");
                if (string.IsNullOrEmpty(home)) return;
                var dir = Path.Combine(Path.Combine(home, ".bbweb"), "logs");
                Directory.CreateDirectory(dir);
                LogPath = Path.Combine(dir, "bbwebinstaller.log");
                WriteLog("--- bbweb Installer v" + CurrentVersion + " started ---");
            }
            catch { }
        }

        static void WriteLog(string msg)
        {
            try
            {
                if (LogPath == null) return;
                File.AppendAllText(LogPath, (msg ?? "").Replace("\r\n", "\n") + Environment.NewLine, Encoding.UTF8);
            }
            catch { }
        }

        static void ClearDownloadCache()
        {
            try
            {
                var dir = DownloadsDir();
                if (!Directory.Exists(dir)) return;
                foreach (var f in Directory.GetFiles(dir))
                {
                    try { File.Delete(f); } catch { }
                }
            }
            catch { }
        }

        static string ReadTextFile(string path)
        {
            return File.ReadAllText(path);
        }

        static string FetchText(string url, string destName)
        {
            var dir = AppDir();
            var dest = Path.Combine(dir, destName);
            using (var wc = new System.Net.WebClient())
            {
                wc.Headers.Add("User-Agent", "bbwebInstaller");
                wc.DownloadFile(url, dest);
            }
            return ReadTextFile(dest);
        }

        static Manifest LoadManifestSource(string source)
        {
            string data;
            if (!string.IsNullOrEmpty(source))
            {
                if (source.StartsWith("http://") || source.StartsWith("https://"))
                    data = FetchText(source, "manifest_override.json");
                else
                    data = ReadTextFile(source);
            }
            else
            {
                var exe = Application.ExecutablePath;
                var dir = Path.GetDirectoryName(exe);
                var local = dir != null ? Path.Combine(dir, "manifest.json") : null;
                if (local != null && File.Exists(local))
                    data = ReadTextFile(local);
                else
                    data = FetchText(ManifestUrl, "manifest.json");
            }
            var serializer = new DataContractJsonSerializer(typeof(Manifest));
            using (var ms = new MemoryStream(Encoding.UTF8.GetBytes(data)))
            {
                var m = (Manifest)serializer.ReadObject(ms);
                if (m.Projects == null) m.Projects = new List<Project>();
                m.Projects = FlattenProjects(m.Projects);
                return m;
            }
        }

        static List<Project> FlattenProjects(List<Project> projects)
        {
            var all = new List<Project>();
            if (projects == null) return all;
            foreach (var p in projects) AddProject(all, p, 0);
            return all;
        }

        static void AddProject(List<Project> all, Project p, int depth)
        {
            if (p == null) return;
            p.Depth = depth;
            all.Add(p);
            if (p.Subprograms == null) return;
            foreach (var child in p.Subprograms) AddProject(all, child, depth + 1);
        }

        static string NormalizeVer(string s)
        {
            if (s == null) return "";
            s = s.Trim();
            if (s.StartsWith("v")) s = s.Substring(1);
            else if (s.StartsWith("V")) s = s.Substring(1);
            return s.Trim();
        }

        static string ResolveLatestVersion(Project p)
        {
            if (p == null || string.IsNullOrEmpty(p.Version)) return null;
            var v = p.Version.Trim();
            if (v.StartsWith("http://") || v.StartsWith("https://"))
            {
                try
                {
                    var safe = new string(p.Id.Where(char.IsLetterOrDigit).ToArray());
                    var text = FetchText(v, "ver_" + safe + ".txt");
                    var n = NormalizeVer(text);
                    return string.IsNullOrEmpty(n) ? null : n;
                }
                catch { return null; }
            }
            var n2 = NormalizeVer(v);
            return string.IsNullOrEmpty(n2) ? null : n2;
        }

        class ScanResult
        {
            public List<AppStatus> Apps = new List<AppStatus>();
            public List<Project> Updates = new List<Project>();
        }

        static ScanResult ScanPrograms(Manifest manifest)
        {
            var results = new List<AppStatus>();
            var updateProjects = new List<Project>();
            var seen = new HashSet<string>();
            var projects = manifest.Projects ?? new List<Project>();
            foreach (var p in projects)
            {
                var key = !string.IsNullOrEmpty(p.InstalledVersionPath) ? p.InstalledVersionPath : (p.Id ?? "");
                if (!seen.Add(key)) continue;
                if (string.IsNullOrEmpty(p.InstalledVersionPath)) continue;
                string installed = null;
                try
                {
                    if (File.Exists(p.InstalledVersionPath))
                    {
                        var v = NormalizeVer(File.ReadAllText(p.InstalledVersionPath));
                        if (!string.IsNullOrEmpty(v)) installed = v;
                    }
                }
                catch { }
                if (installed == null) continue;
                var latest = ResolveLatestVersion(p);
                bool update = latest != null && latest != installed;
                if (update) updateProjects.Add(p);
                results.Add(new AppStatus { Name = p.Name, Installed = installed, Latest = latest, Update = update });
            }
            return new ScanResult { Apps = results, Updates = updateProjects };
        }

        static string FormatScanLog(List<AppStatus> apps)
        {
            var sb = new StringBuilder();
            sb.Append("Installed apps:");
            if (apps == null || apps.Count == 0)
            {
                sb.Append("\r\n  (none found)");
            }
            else
            {
                foreach (var a in apps)
                {
                    if (a.Update)
                        sb.Append("\r\n  - " + a.Name + ": " + a.Installed + " -> " + (a.Latest ?? "?"));
                    else if (a.Latest != null)
                        sb.Append("\r\n  - " + a.Name + ": " + a.Installed + " (" + a.Latest + ")");
                    else
                        sb.Append("\r\n  - " + a.Name + ": " + a.Installed);
                }
            }
            return sb.ToString();
        }

        static string ProjectDisplayName(Project p, List<AppStatus> apps)
        {
            AppStatus status = null;
            if (apps != null)
            {
                foreach (var a in apps)
                {
                    if (a.Name == p.Name)
                    {
                        status = a;
                        break;
                    }
                }
            }
            if (status != null)
            {
                if (status.Update) return p.Name + " (" + status.Installed + " -> " + (status.Latest ?? "?") + ")";
                if (status.Latest != null) return p.Name + " (installed: " + status.Installed + ", " + status.Latest + ")";
                return p.Name + " (installed: " + status.Installed + ")";
            }
            var v = ResolveLatestVersion(p);
            if (v != null) return p.Name + " (" + v + ")";
            return p.Name;
        }
        static string Quote(string s)
        {
            if (s == null) return "\"\"";
            return "\"" + s.Replace("\"", "\\\"") + "\"";
        }

        static void DownloadFileWithProgress(string url, string dest, string name, TextBox statusBox)
        {
            using (var wc = new System.Net.WebClient())
            {
                wc.Headers.Add("User-Agent", "bbwebInstaller");
                lock (ChildLock) { CurrentWebClient = wc; }
                var done = new ManualResetEvent(false);
                Exception error = null;
                wc.DownloadProgressChanged += delegate(object sender, System.Net.DownloadProgressChangedEventArgs e)
                {
                    try
                    {
                        if (CancelRequested) { try { wc.CancelAsync(); } catch { } return; }
                        string msg;
                        if (e.TotalBytesToReceive > 0)
                            msg = "Downloading " + name + "... " + e.ProgressPercentage + "% (" + e.BytesReceived + "/" + e.TotalBytesToReceive + ")";
                        else
                            msg = "Downloading " + name + "... " + e.BytesReceived + " bytes";
                        SetStatus(statusBox, msg);
                    }
                    catch { }
                };
                wc.DownloadFileCompleted += delegate(object sender, System.ComponentModel.AsyncCompletedEventArgs e)
                {
                    error = e.Error;
                    try { done.Set(); } catch { }
                };
                wc.DownloadFileAsync(new Uri(url), dest);
                while (!done.WaitOne(200))
                {
                    if (CancelRequested) { try { wc.CancelAsync(); } catch { } }
                }
                lock (ChildLock) { CurrentWebClient = null; }
                if (CancelRequested) throw new Exception("Operation cancelled.");
                if (error != null) throw error;
            }
        }

        static string FormatProgress(string name, string chunk)
        {
            var s = (chunk ?? "").Replace('\r', ' ').Replace('\n', ' ');
            var parts = s.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 4)
            {
                double dummy;
                if (double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out dummy))
                {
                    var pct = parts[0];
                    var total = parts[1];
                    var recv = parts[3];
                    if (pct != "100" || !string.IsNullOrEmpty(recv))
                        return "Downloading " + name + "... " + pct + "% (" + recv + "/" + total + ")";
                }
            }
            foreach (var t in parts)
            {
                if (t.EndsWith("%")) return "Downloading " + name + "... " + t;
            }
            return null;
        }

        static void SetStatus(TextBox box, string text)
        {
            if (box == null) return;
            if (box.InvokeRequired)
            {
                try { box.BeginInvoke(new Action(() => { box.Text = text; })); } catch { }
            }
            else
            {
                box.Text = text;
            }
        }

        static void SetCurrentChild(Process p)
        {
            lock (ChildLock) { CurrentChild = p; }
        }

        static void KillCurrentChild()
        {
            Process p;
            System.Net.WebClient wc;
            lock (ChildLock) { p = CurrentChild; wc = CurrentWebClient; }
            if (wc != null) { try { wc.CancelAsync(); } catch { } }
            if (p == null) return;
            try
            {
                var psi = new ProcessStartInfo("taskkill.exe")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    Arguments = "/PID " + p.Id + " /T /F"
                };
                using (var k = Process.Start(psi)) { k.WaitForExit(); }
            }
            catch { }
            try { if (!p.HasExited) p.Kill(); } catch { }
        }

        static string InstallProject(Project p, TextBox statusBox)
        {
            if (CancelRequested) throw new Exception("Operation cancelled.");
            var dir = DownloadsDir();
            var dest = Path.Combine(dir, p.File);
            var log = "Downloading " + p.Name + "...";
            SetStatus(statusBox, log);

            try
            {
                DownloadFileWithProgress(p.Url, dest, p.Name, statusBox);
            }
            catch (Exception ex)
            {
                try { if (File.Exists(dest)) File.Delete(dest); } catch { }
                var err = CancelRequested ? "Operation cancelled." : ("Download failed for " + p.Name + ": " + ex.Message);
                SetStatus(statusBox, err);
                WriteLog(err);
                throw new Exception(err);
            }

            if (CancelRequested) throw new Exception("Operation cancelled.");
            log = "Downloading " + p.Name + "... done\r\nRunning installer...";
            SetStatus(statusBox, log);

            var psi2 = new ProcessStartInfo(dest)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                Arguments = JoinArgs(p.Args)
            };
            using (var installer = Process.Start(psi2))
            {
                SetCurrentChild(installer);
                installer.WaitForExit();
                SetCurrentChild(null);
                if (CancelRequested)
                {
                    var err = "Operation cancelled.";
                    SetStatus(statusBox, err);
                    throw new Exception(err);
                }
                if (installer.ExitCode != 0)
                {
                    var err = "Installer for " + p.Name + " exited with status: " + installer.ExitCode;
                    SetStatus(statusBox, err);
                    WriteLog(err);
                    throw new Exception(err);
                }
            }

            if (Config.AutoClearCache)
            {
                try { if (File.Exists(dest)) File.Delete(dest); } catch { }
            }
            log += "\r\nInstalled " + p.Name;
            SetStatus(statusBox, log);
            return "Installed " + p.Name;
        }

        static string JoinArgs(List<string> args)
        {
            if (args == null || args.Count == 0) return "";
            var sb = new StringBuilder();
            foreach (var a in args)
            {
                if (sb.Length > 0) sb.Append(' ');
                if (a == null) { sb.Append("\"\""); continue; }
                if (a.Length > 0 && a.IndexOfAny(new[] { ' ', '\t', '"' }) < 0) { sb.Append(a); continue; }
                sb.Append('"');
                foreach (var c in a)
                {
                    if (c == '"') sb.Append("\\\"");
                    else sb.Append(c);
                }
                sb.Append('"');
            }
            return sb.ToString();
        }

        static string SelfUpdate(string downloadUrl, TextBox statusBox, List<string> restartArgs)
        {
            var currentExe = Application.ExecutablePath;
            var dir = AppDir();
            var newExe = Path.Combine(dir, "bbwebinstaller_update.exe");
            var log = "Downloading bbweb Installer update...";
            SetStatus(statusBox, log);

            try
            {
                DownloadFileWithProgress(downloadUrl, newExe, "bbweb Installer", statusBox);
            }
            catch (Exception ex)
            {
                try { if (File.Exists(newExe)) File.Delete(newExe); } catch { }
                var err = CancelRequested ? "Operation cancelled." : ("Update download failed: " + ex.Message);
                SetStatus(statusBox, err);
                WriteLog(err);
                throw new Exception(err);
            }

            SetStatus(statusBox, "Download complete. Replacing executable...");
            var oldExe = Path.Combine(Path.GetDirectoryName(currentExe), Path.GetFileNameWithoutExtension(currentExe) + ".old.exe");
            try { if (File.Exists(oldExe)) File.Delete(oldExe); } catch { }
            File.Move(currentExe, oldExe);
            try
            {
                File.Copy(newExe, currentExe, true);
            }
            catch (Exception e)
            {
                try { File.Move(oldExe, currentExe); } catch { }
                throw new Exception("Failed to install new exe: " + e.Message);
            }
            try { File.Delete(newExe); } catch { }

            var start = new ProcessStartInfo(currentExe)
            {
                UseShellExecute = false,
                Arguments = JoinArgs(restartArgs)
            };
            Process.Start(start);
            Environment.Exit(0);
            return "Updated";
        }
        static void ShowError(string text)
        {
            try { MessageBox.Show(text, AppName, MessageBoxButtons.OK, MessageBoxIcon.Error); } catch { }
        }

        static void ShowInfo(string text)
        {
            try { MessageBox.Show(text, AppName, MessageBoxButtons.OK, MessageBoxIcon.Information); } catch { }
        }

        static void ShowHelp()
        {
            var text = "bbweb Installer\r\n\r\nUsage:\r\n  bbwebinstaller.exe [options]\r\n\r\nOptions:\r\n  --manifest-url <url|path>     Override manifest source\r\n  --logs                        Write logs to C:\\Users\\<user>\\.bbweb\\logs\\bbwebinstaller.log\r\n  --nocheck                     Suppress update notifications\r\n  --installed                   Installed-apps context (scan/update/service flows)\r\n  --service                     Service check mode (with --installed): balloon if updates, else exit\r\n  --check-update <id|name>      Check update for a project (with --installed)\r\n                                Exit codes: 100 update, 0 none, 3 not installed, 2 not found\r\n  --update-product <id|name>    Install/update only that project (with --installed)\r\n                                Exit codes: 0 success, 1 error, 2 not found\r\n  --update-all                  Update all available projects (with --installed)\r\n  --product-check <id|name>     Show installed/latest info dialog (with --installed)\r\n  --uninstall                   Remove settings and cache; with --service run unins001.exe/unins000.exe next to the app\r\n  --help, -h, /?                Show this help";
            ShowInfo(text);
        }

        static void EnableTls()
        {
            try
            {
                var t = typeof(System.Net.ServicePointManager);
                var p = t.GetProperty("SecurityProtocol");
                if (p != null)
                {
                    int current = (int)p.GetValue(null, null);
                    current |= 192;
                    current |= 768;
                    current |= 3072;
                    p.SetValue(null, current, null);
                }
            }
            catch { }
            try { System.Net.ServicePointManager.Expect100Continue = true; } catch { }
        }

        static void ActivateExisting()
        {
            try
            {
                var hwnd = FindWindow("WindowsForms10.Window.8.app.0.141b42a_r6_ad1", AppName);
                if (hwnd == IntPtr.Zero) hwnd = FindWindow(null, AppName);
                if (hwnd != IntPtr.Zero)
                {
                    if (IsIconic(hwnd)) { ShowWindow(hwnd, SW_RESTORE); }
                    else { ShowWindow(hwnd, SW_SHOW); }
                    SetForegroundWindow(hwnd);
                }
            }
            catch { }
        }

        static void RunApp()
        {
            MainFormInstance = new MainForm();
            if (ServiceMode)
            {
                MainFormInstance.ShowInTaskbar = false;
                MainFormInstance.WindowState = FormWindowState.Minimized;
                MainFormInstance.Load += delegate { MainFormInstance.Hide(); MainFormInstance.SetupServiceMode(); };
                Application.Run(MainFormInstance);
            }
            else
            {
                Application.Run(MainFormInstance);
            }
        }

        static string Tr(string en, string ru)
        {
            return Config.Language == "ru" ? ru : en;
        }

        static void EnsureTray(MainForm form)
        {
            if (Tray != null) return;
            Tray = new NotifyIcon();
            try
            {
                Tray.Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
            }
            catch
            {
                Tray.Icon = SystemIcons.Application;
            }
            Tray.Text = AppName;
            Tray.Visible = true;
            var menu = new ContextMenuStrip();
            var miUpdate = new ToolStripMenuItem(Tr("Update all", "Обновить всё"));
            var miShow = new ToolStripMenuItem(Tr("Show", "Показать"));
            var miExit = new ToolStripMenuItem(Tr("Exit", "Выход"));
            miUpdate.Click += delegate { form.BeginInvoke(new Action(delegate { form.StartUpdateAll(true); })); };
            miShow.Click += delegate { form.BeginInvoke(new Action(delegate { form.ShowFromTray(); })); };
            miExit.Click += delegate { form.BeginInvoke(new Action(delegate { form.ExitApp(); })); };
            menu.Items.Add(miUpdate);
            menu.Items.Add(miShow);
            menu.Items.Add(miExit);
            Tray.ContextMenuStrip = menu;
            Tray.MouseClick += delegate(object sender, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left)
                {
                    form.BeginInvoke(new Action(delegate
                    {
                        ServiceBalloonActive = false;
                        form.StartUpdateAll(true);
                    }));
                }
            };
            Tray.DoubleClick += delegate { form.BeginInvoke(new Action(delegate { ServiceBalloonActive = false; form.StartUpdateAll(true); })); };
            Tray.BalloonTipClicked += delegate { form.BeginInvoke(new Action(delegate { ServiceBalloonActive = false; form.StartUpdateAll(true); })); };
            Tray.BalloonTipClosed += delegate
            {
                form.BeginInvoke(new Action(delegate
                {
                    if (ServiceMode && ServiceBalloonActive)
                    {
                        ServiceBalloonActive = false;
                        form.RemoveTray();
                        form.ExitApp();
                    }
                }));
            };
            TrayAdded = true;
        }

        static void TrayBalloon(string title, string info)
        {
            if (Tray == null) return;
            Tray.BalloonTipTitle = title;
            Tray.BalloonTipText = info;
            Tray.ShowBalloonTip(10000);
        }

        static void RemoveTray()
        {
            if (Tray == null) return;
            try { Tray.Visible = false; Tray.Dispose(); } catch { }
            Tray = null;
            TrayAdded = false;
        }

        static string TrayUpdatesTitle(List<Project> updates)
        {
            var names = updates.Select(p => p.Name).ToList();
            if (names.Count == 0) return Tr("bbweb Installer update available", "Доступно обновление bbweb Installer");
            if (names.Count == 1) return Config.Language == "ru" ? ("Доступно обновление: " + names[0]) : (names[0] + " has new update available");
            if (names.Count == 2) return Config.Language == "ru" ? ("Доступны обновления: " + names[0] + " и " + names[1]) : (names[0] + " and " + names[1] + " have new updates available");
            return Config.Language == "ru" ? ("Доступны обновления: " + names[0] + ", " + names[1] + " и другие") : (names[0] + ", " + names[1] + " and more have new updates available");
        }

        [DllImport("user32.dll")] static extern IntPtr FindWindow(string lpClassName, string lpWindowName);
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr hWnd);
        [DllImport("user32.dll")] static extern bool IsIconic(IntPtr hWnd);
        [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("kernel32.dll")] static extern int GetUserDefaultUILanguage();
        const int SW_SHOW = 5;
        const int SW_RESTORE = 9;
        class MainForm : Form
        {
            Panel sidePanel;
            Panel footerPanel;
            Panel contentPanel;
            Panel welcomePanel;
            Panel selectPanel;
            Panel installPanel;
            Panel finishPanel;
            CheckedListBox projectList;
            Label selectDesc;
            TextBox installStatus;
            TextBox finishDetails;
            Label finishMessage;
            ProgressBar progressBar;
            Button backBtn;
            Button primaryBtn;
            Button restartBtn;
            ComboBox langCombo;
            CheckBox chkLogging;
            CheckBox chkTrayService;
            CheckBox chkTrayAlways;
            CheckBox chkAutoClear;
            UpdateForm updateForm;
            int currentStep = 0;
            readonly List<Project> selectList = new List<Project>();

            static readonly Color Bg = Color.FromArgb(24, 24, 24);
            static readonly Color PanelBg = Color.FromArgb(32, 32, 32);
            static readonly Color SideBg = Color.FromArgb(16, 16, 16);
            static readonly Color Green = Color.FromArgb(254, 225, 25);
            static readonly Color TextWhite = Color.FromArgb(240, 240, 240);
            static readonly Color TextGray = Color.FromArgb(165, 165, 165);
            static readonly Color LineGray = Color.FromArgb(52, 52, 52);
            static readonly Color ErrorColor = Color.FromArgb(232, 116, 116);
            static readonly Image LogoImage = LoadLogo();

            static Image LoadLogo()
            {
                try { return Image.FromStream(new MemoryStream(Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAGQAAABkCAYAAABw4pVUAAAAAXNSR0IArs4c6QAAAARnQU1BAACxjwv8YQUAAAAJcEhZcwAADsMAAA7DAcdvqGQAAAhLSURBVHhe7Zx7qBRVHMe3zLKH/aHdnXN2vRomRdHjjx5EiUJ/ZZFJDySK6PVPRGgWBhllGD1JiOgPgx5kREgopr2sNEorwjAou+Vj58zcqyZlEJapO3um3xl/c7t37pndmd2dM2e284EvXO6cx++c38xvfnPm7JQMBoPBYDAYDEWDM3JTw6Hv1m0yxG3refy3IQ+4QxZxh/qjxKw1eNigEr7POtVz6J9Rh3iMcr6X9GExgyq4U5kfdcawXGs5FjOoQtw3pM4AeTYZxGIGFfh76CmeTf+SOSMQA+2zyljckDVNw1UoE7bU0SxchTJhSxEtw1UoEbYOmrCVOYnCVSgTtrInSbgKZcJWxiQOV6FM2MqWVOEqlAlb2ZEmXIUyYavL+FtL47lLrm445FXPsQ7LJr2VPGb9wh2yhLulk7FZQxp8vzTOd+hMcMKLnkP3yya5HcH9h3uM7uZ2dZn/43mnYXcGGVk5IU7GORJUOyFOxjkApKT3e7b1m2yC8hQ4p+HbdBWa+f8AnHGrbDK0EqMvo7kdwQerF0J2uBESiyOeQw5zmzyLh/QBDPxMOgkaCSbwAJrbNtydMgmiwO9j2y8vwCJ64LnWH2ON1EtwNn+F5rYNZ+Qhedt0PxbRA7hs18kM1UvkATS3bSBR+EbeNqhGpmGx/IHs6kS4ef4gNTRngV0eZH0viQwQzW0LCFdVkb3J+gjUpXtUV4E083J4Cl9bZ/Sg1GhFCtJeh34tthX5u+lUNK8jRBYp6ysU3KOGsKiewBl1GWfWaojdY7b2ZCVwwnZIMJZC3zPQjK4B7W6S9TmsIr33z9I5WTohxN9Dz4Crri7rf5R0TIFb0Q3nqHDCSODsv0dmR1R1h9awSjGp12Q5fXM1mPURVlcGOP8DmS1RiXtXoZdqfEbfkA2sqRi9G6srgQ9MnpjqNYFLHsWqxYM7/WdJBxWjII4r3ucLJ0CqZSFw3gBWLSZpFiRzClep3mrCSdPgvHQSVi8evp0ibCkOV6k3YQxLs7WtNCQNW7mEK5vcILOllTxGvscmikmSsJVTuFops6WVPJt4vl86HpspHonClupwtbU03mMdrGK71p3YVPHwnanTpYNC5RSu5shsSSqxMoxNFRM4G2PDVj7hynpFZktSeQ49ik0VE+7S12UDC6Q6XPmlcTChnW/SYORGbLJ4xGVb8KB1hA9VJmMxJcDT9myZLWkFScEmbLKYwOR/N2ZQjL6AhzMFrorjuEMuaTDyFFwddtSOdgT3EV4XuywZeZwPnDMRuyoO4s0jTMqnYu0IJuUnsV200zd9zRCpKe4jewZS1R2ySe2aWHBf+RWcs4IPTK6gCQbh4BGb+fZKJ0+B0Dmv8Z19Sl4haIVvT5vAncp1EI5WwETktqMyTsG7IWat5rW+i9Dk3kOsQwVOcOib4ARlr5E7VeAcm7znO/0zcSjFhbtTJsF953Zwwqr2FgX1UnAvZfRzvsu6FodYDLhrnQ9OWB880UsG1gvybOsQd6rLcMj64tt9BIw9IBtEj+oRHLqeQDq5WGJ0z0okJTh0PWm41scyw7MWhEjp/7OXtQ2HrifcLj8oN7w3BSfCEzh0fYF7yBcy43tN4Ix1Ip3HYWcHdHY9dLYS0rxtvlO9Gf+dCj5YvYq7ZAM45+/oQIosuGewBqPLOatcgUPNFnDE0jGGDNKH8XBbBJu+xe5IkX2JPbfR9jWX+H2kWNoRSzxi0ROHlT3c6a8Ey+tRgxzyDxbpGD5UOVss6AVrR5F+dBLYF2yPBSdcjKarBwxZGDUsVLuhqxm+Pe1MuHKWizMQHiLjf+uhQNB/A5ywNYgQcNKgifkCV8IWmbFCEG6+xGKZECyz2NVlgXPEl08lNnRb4AQPIsJm+HsB9F9FU/RAGCTOkqjRocSvXLFo5hxbiKQLxX6qZja1I7Ee1WDkE/h7Ad9dtrBL/QADY8NVKL/W/bDVCrENFBKBRLvdW6nBrDViszY2rTfNwlUor2ZtxuJKabUtKbkqc7FJvWkVrkJBbM9tKw3cw1L/dmWkYHwHYZzF+FoRGNwyXA2rVpmP1ZQCqfLbUnsSCu4b72BT+pMkXIXyamQLVlMK31W+QGZPcuVzIqUGcu7+NJlMnZGj8LR6AlZXCjwntPXqV2RWfMek07EZ/RjeZNDm++16bcTnlvzSBGw2c7hN1srsaaUG1MMm9KFTJ8RJXF2qnAPp75UyG1rJd6w7sIl8ycoJcVLhnLSrx2BTXfyuHavnh3iVqsIJcRITwWvkMTSna0C2JZ6ypX3KBOFqA1bND25X7pIZl4tsMgfN6grQ3jXSfmJF7sWq+QEhqvl3QFSKkY1oVtcIsiZZXxEdyx7789+369lEm2048ED2NJrVNcQSjqyvqLJeoU4MGJP6C9VZKDhDa9Wu74+Fq+42WX9jRRZhlXwRD24wGd/KjVSjYO3JpbegSV2nnmBXpO+Up2NxPQh+BaXwdSk44RDcv9aJ/bz+/r5MP/oCY9oqsyGUOI5F9WSUc7q40UClE0bCWeU+mT3/iSzBovrD3SkzOnFOXk4YiQjLELbi1+Bsci4WLRa+XZ4nHVCMwIm2Lu8VwJbtchutn7FIMYEzPvFyBFwZz2G13IGrW/5lOUYXY5FiAoNI/s7aJZdiNS2IPpM0GP1QrOHh4WLCa2TWyEHFSYQriN3qdu4lhDvluZBiPwknyyz8V/GB55aWPznTKVz1PDDh70cdMEaahaueRuzmljoBpWu46mmahS0TrnIAJn591BHDMuFKPXFhy7PJThOucsJj1rbRzqAN36Xz8LBBNWKNSHzhus6o3XCstyBUzcZDBoPBYDAYDAZDbpRK/wLVIxBcQDUocQAAAABJRU5ErkJggg=="))); }
                catch { return null; }
            }

            public MainForm()
            {
                Text = AppName;
                Width = 980;
                Height = 620;
                MinimumSize = new Size(980, 620);
                FormBorderStyle = FormBorderStyle.FixedSingle;
                MaximizeBox = false;
                StartPosition = FormStartPosition.CenterScreen;
                BackColor = Bg;
                ForeColor = TextWhite;
                Font = new Font("Segoe UI", 9f, FontStyle.Regular, GraphicsUnit.Point);
                try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

                sidePanel = new Panel();
                sidePanel.Dock = DockStyle.Left;
                sidePanel.Width = 240;
                sidePanel.BackColor = SideBg;
                sidePanel.Paint += PaintSide;
                Controls.Add(sidePanel);

                footerPanel = new Panel();
                footerPanel.Dock = DockStyle.Bottom;
                footerPanel.Height = 58;
                footerPanel.BackColor = PanelBg;
                footerPanel.Paint += PaintFooter;
                Controls.Add(footerPanel);

                contentPanel = new Panel();
                contentPanel.Dock = DockStyle.Fill;
                contentPanel.BackColor = Bg;
                contentPanel.Padding = new Padding(36, 26, 36, 18);
                Controls.Add(contentPanel);
                contentPanel.BringToFront();

                backBtn = MakeButton(Tr("BACK", "НАЗАД"), false);
                backBtn.Location = new Point(18, 13);
                backBtn.Size = new Size(115, 32);
                backBtn.Click += delegate { if (!OperationRunning) ShowStep(0); };
                footerPanel.Controls.Add(backBtn);

                primaryBtn = MakeButton(Tr("NEXT", "ДАЛЕЕ"), true);
                primaryBtn.Location = new Point(584, 13);
                primaryBtn.Size = new Size(138, 32);
                primaryBtn.Click += delegate { OnPrimary(); };
                footerPanel.Controls.Add(primaryBtn);

                restartBtn = MakeButton(Tr("START OVER", "НАЧАТЬ ЗАНОВО"), false);
                restartBtn.Location = new Point(446, 13);
                restartBtn.Size = new Size(130, 32);
                restartBtn.Visible = false;
                restartBtn.Click += delegate { if (!OperationRunning) { RefreshProjectList(); ShowStep(0); } };
                footerPanel.Controls.Add(restartBtn);

                BuildWelcome();
                BuildSelect();
                BuildInstall();
                BuildFinish();

                contentPanel.Controls.Add(welcomePanel);
                contentPanel.Controls.Add(selectPanel);
                contentPanel.Controls.Add(installPanel);
                contentPanel.Controls.Add(finishPanel);

                FormClosing += OnFormClosing;
                ShowStep(0);
            }

            void BuildWelcome()
            {
                welcomePanel = new Panel();
                welcomePanel.Dock = DockStyle.Fill;
                welcomePanel.BackColor = Bg;

                var title = MakeLabel("WELCOME", 22f, FontStyle.Bold, TextWhite);
                title.Location = new Point(0, 0);
                title.AutoSize = true;
                welcomePanel.Controls.Add(title);

                var sub = MakeLabel(Tr("This wizard installs and updates bbweb software.", "Мастер установки и обновления программ bbweb."), 10f, FontStyle.Regular, TextGray);
                sub.Location = new Point(2, 44);
                sub.AutoSize = true;
                welcomePanel.Controls.Add(sub);

                var line = new Panel();
                line.BackColor = Green;
                line.Location = new Point(2, 76);
                line.Size = new Size(640, 2);
                welcomePanel.Controls.Add(line);

                string body = Tr(
                    "Click Next to choose which software to install or update.\r\n\r\nSelect the components you need, then run the installation.\r\nExisting versions are shown next to each product.",
                    "Нажмите Далее, чтобы выбрать программы для установки или обновления.\r\n\r\nОтметьте нужные компоненты и запустите установку.\r\nУстановленные версии показываются рядом с названием продукта.");
                var bodyLabel = MakeLabel(body, 9.5f, FontStyle.Regular, TextWhite);
                bodyLabel.Location = new Point(2, 96);
                bodyLabel.Size = new Size(640, 90);
                welcomePanel.Controls.Add(bodyLabel);

                var settingsTitle = MakeLabel(Tr("SETTINGS", "НАСТРОЙКИ"), 9f, FontStyle.Bold, Green);
                settingsTitle.Location = new Point(2, 204);
                settingsTitle.AutoSize = true;
                welcomePanel.Controls.Add(settingsTitle);

                var lblLang = MakeLabel(Tr("Language", "Язык"), 9f, FontStyle.Regular, TextGray);
                lblLang.Location = new Point(2, 230);
                lblLang.AutoSize = true;
                welcomePanel.Controls.Add(lblLang);

                langCombo = new ComboBox();
                langCombo.DropDownStyle = ComboBoxStyle.DropDownList;
                langCombo.Location = new Point(78, 226);
                langCombo.Size = new Size(130, 26);
                langCombo.Font = new Font("Segoe UI", 9f);
                langCombo.BackColor = Color.FromArgb(45, 45, 45);
                langCombo.ForeColor = TextWhite;
                langCombo.FlatStyle = FlatStyle.Flat;
                langCombo.Items.Add("English");
                langCombo.Items.Add("Русский");
                langCombo.SelectedIndex = Config.Language == "ru" ? 1 : 0;
                langCombo.SelectedIndexChanged += delegate { Config.Language = langCombo.SelectedIndex == 1 ? "ru" : "en"; SaveConfig(Config); };
                welcomePanel.Controls.Add(langCombo);

                var langDesc = MakeLabel(Tr("Interface language. Restart to apply.", "Язык интерфейса. Нужен перезапуск."), 8.25f, FontStyle.Regular, Color.FromArgb(130,130,130));
                langDesc.Location = new Point(220, 230);
                langDesc.Size = new Size(420, 18);
                welcomePanel.Controls.Add(langDesc);

                chkLogging = MakeCheck(Tr("Logging", "Логи"), Config.Logging);
                chkLogging.Location = new Point(2, 260);
                chkLogging.CheckedChanged += delegate { Config.Logging = chkLogging.Checked; SaveConfig(Config); };
                welcomePanel.Controls.Add(chkLogging);
                var logDesc = MakeLabel(Tr("Write log to %USERPROFILE%\\.bbweb\\logs\\bbwebinstaller.log", "Писать лог в %USERPROFILE%\\.bbweb\\logs\\bbwebinstaller.log"), 8.25f, FontStyle.Regular, Color.FromArgb(130,130,130));
                logDesc.Location = new Point(22, 280);
                logDesc.Size = new Size(620, 16);
                welcomePanel.Controls.Add(logDesc);

                chkTrayAlways = MakeCheck(Tr("Always show tray icon", "Всегда показывать иконку в трее"), Config.AlwaysShowTray);
                chkTrayAlways.Location = new Point(2, 300);
                chkTrayAlways.CheckedChanged += delegate { Config.AlwaysShowTray = chkTrayAlways.Checked; SaveConfig(Config); if (Config.AlwaysShowTray) EnsureTray(this); };
                welcomePanel.Controls.Add(chkTrayAlways);
                var trayDesc = MakeLabel(Tr("Keep the app in tray when the window is closed.", "Оставлять приложение в трее при закрытии окна."), 8.25f, FontStyle.Regular, Color.FromArgb(130,130,130));
                trayDesc.Location = new Point(22, 320);
                trayDesc.Size = new Size(620, 16);
                welcomePanel.Controls.Add(trayDesc);

                chkTrayService = MakeCheck(Tr("Keep tray icon as service", "Оставлять иконку в трее как служба"), Config.AlwaysShowTrayService);
                chkTrayService.Location = new Point(2, 340);
                chkTrayService.CheckedChanged += delegate { Config.AlwaysShowTrayService = chkTrayService.Checked; SaveConfig(Config); };
                welcomePanel.Controls.Add(chkTrayService);
                var svcDesc = MakeLabel(Tr("In --service mode stay running in tray instead of exiting.", "В режиме --service оставаться в трее вместо выхода."), 8.25f, FontStyle.Regular, Color.FromArgb(130,130,130));
                svcDesc.Location = new Point(22, 360);
                svcDesc.Size = new Size(620, 16);
                welcomePanel.Controls.Add(svcDesc);

                chkAutoClear = MakeCheck(Tr("Auto clear cache after operation", "Авто-очистка кэша после операции"), Config.AutoClearCache);
                chkAutoClear.Location = new Point(2, 380);
                chkAutoClear.CheckedChanged += delegate { Config.AutoClearCache = chkAutoClear.Checked; SaveConfig(Config); };
                welcomePanel.Controls.Add(chkAutoClear);
                var cacheDesc = MakeLabel(Tr("Delete downloaded installers after installation.", "Удалять скачанные установщики после установки."), 8.25f, FontStyle.Regular, Color.FromArgb(130,130,130));
                cacheDesc.Location = new Point(22, 400);
                cacheDesc.Size = new Size(620, 16);
                welcomePanel.Controls.Add(cacheDesc);

                var note = MakeLabel(Tr("Restart required to apply language changes.", "Для применения языка нужен перезапуск."), 8.5f, FontStyle.Italic, TextGray);
                note.Location = new Point(2, 426);
                note.AutoSize = true;
                welcomePanel.Controls.Add(note);
            }

            void BuildSelect()
            {
                selectPanel = new Panel();
                selectPanel.Dock = DockStyle.Fill;
                selectPanel.BackColor = Bg;

                var title = MakeLabel(Tr("SELECT SOFTWARE", "ВЫБОР ПРОГРАММ"), 22f, FontStyle.Bold, TextWhite);
                title.Location = new Point(0, 0);
                title.AutoSize = true;
                selectPanel.Controls.Add(title);

                var hint = MakeLabel(Tr("Check the products you want to install or update.", "Отметьте продукты для установки или обновления."), 10f, FontStyle.Regular, TextGray);
                hint.Location = new Point(2, 44);
                hint.AutoSize = true;
                selectPanel.Controls.Add(hint);

                var line = new Panel();
                line.BackColor = Green;
                line.Location = new Point(2, 76);
                line.Size = new Size(640, 2);
                selectPanel.Controls.Add(line);

                projectList = new CheckedListBox();
                projectList.CheckOnClick = true;
                projectList.BorderStyle = BorderStyle.FixedSingle;
                projectList.IntegralHeight = false;
                projectList.BackColor = Color.FromArgb(34, 34, 34);
                projectList.ForeColor = TextWhite;
                projectList.Font = new Font("Segoe UI", 10f);
                projectList.Location = new Point(2, 92);
                projectList.Size = new Size(640, 276);
                projectList.SelectedIndexChanged += delegate { UpdateSelectionDescription(); };
                selectPanel.Controls.Add(projectList);

                selectDesc = MakeLabel("", 8.5f, FontStyle.Regular, TextGray);
                selectDesc.Location = new Point(2, 374);
                selectDesc.Size = new Size(640, 22);
                selectPanel.Controls.Add(selectDesc);

                var checkAll = MakeButton(Tr("SELECT ALL", "ВЫБРАТЬ ВСЕ"), false);
                checkAll.Location = new Point(2, 402);
                checkAll.Size = new Size(140, 30);
                checkAll.Click += delegate { SetAllChecked(true); };
                selectPanel.Controls.Add(checkAll);

                var checkNone = MakeButton(Tr("CLEAR", "СБРОСИТЬ"), false);
                checkNone.Location = new Point(152, 402);
                checkNone.Size = new Size(110, 30);
                checkNone.Click += delegate { SetAllChecked(false); };
                selectPanel.Controls.Add(checkNone);

                var reload = MakeButton(Tr("REFRESH LIST", "ОБНОВИТЬ СПИСОК"), false);
                reload.Location = new Point(482, 402);
                reload.Size = new Size(160, 30);
                reload.Click += delegate { ReloadManifest(); };
                selectPanel.Controls.Add(reload);
            }

            void BuildInstall()
            {
                installPanel = new Panel();
                installPanel.Dock = DockStyle.Fill;
                installPanel.BackColor = Bg;

                var title = MakeLabel(Tr("INSTALLING", "УСТАНОВКА"), 22f, FontStyle.Bold, TextWhite);
                title.Location = new Point(0, 0);
                title.AutoSize = true;
                installPanel.Controls.Add(title);

                var sub = MakeLabel(Tr("Please wait while the selected software is installed.", "Подождите, выполняется установка выбранных программ."), 10f, FontStyle.Regular, TextGray);
                sub.Location = new Point(2, 44);
                sub.AutoSize = true;
                installPanel.Controls.Add(sub);

                progressBar = new ProgressBar();
                progressBar.Location = new Point(2, 76);
                progressBar.Size = new Size(640, 8);
                progressBar.Style = ProgressBarStyle.Marquee;
                progressBar.MarqueeAnimationSpeed = 22;
                installPanel.Controls.Add(progressBar);

                installStatus = new TextBox();
                installStatus.Multiline = true;
                installStatus.ReadOnly = true;
                installStatus.ScrollBars = ScrollBars.Vertical;
                installStatus.BorderStyle = BorderStyle.FixedSingle;
                installStatus.BackColor = Color.FromArgb(30, 30, 30);
                installStatus.ForeColor = Color.FromArgb(212, 212, 212);
                installStatus.Location = new Point(2, 96);
                installStatus.Size = new Size(640, 330);
                installStatus.Font = new Font("Consolas", 9f);
                installPanel.Controls.Add(installStatus);
            }

            void BuildFinish()
            {
                finishPanel = new Panel();
                finishPanel.Dock = DockStyle.Fill;
                finishPanel.BackColor = Bg;

                var title = MakeLabel(Tr("FINISH", "ГОТОВО"), 22f, FontStyle.Bold, TextWhite);
                title.Location = new Point(0, 0);
                title.AutoSize = true;
                finishPanel.Controls.Add(title);

                finishMessage = MakeLabel("", 11f, FontStyle.Regular, TextWhite);
                finishMessage.Location = new Point(2, 48);
                finishMessage.Size = new Size(640, 26);
                finishPanel.Controls.Add(finishMessage);

                var line = new Panel();
                line.BackColor = Green;
                line.Location = new Point(2, 84);
                line.Size = new Size(640, 2);
                finishPanel.Controls.Add(line);

                finishDetails = new TextBox();
                finishDetails.Multiline = true;
                finishDetails.ReadOnly = true;
                finishDetails.ScrollBars = ScrollBars.Vertical;
                finishDetails.BorderStyle = BorderStyle.FixedSingle;
                finishDetails.BackColor = Color.FromArgb(30, 30, 30);
                finishDetails.ForeColor = Color.FromArgb(212, 212, 212);
                finishDetails.Location = new Point(2, 100);
                finishDetails.Size = new Size(640, 320);
                finishDetails.Font = new Font("Consolas", 9f);
                finishPanel.Controls.Add(finishDetails);
            }

            Label MakeLabel(string text, float size, FontStyle style, Color color)
            {
                var l = new Label();
                l.Text = text;
                l.ForeColor = color;
                l.Font = new Font("Segoe UI", size, style, GraphicsUnit.Point);
                l.BackColor = Color.Transparent;
                return l;
            }

            CheckBox MakeCheck(string text, bool value)
            {
                var c = new CheckBox();
                c.Text = text;
                c.Checked = value;
                c.ForeColor = TextGray;
                c.BackColor = Color.Transparent;
                c.Font = new Font("Segoe UI", 9f, FontStyle.Regular, GraphicsUnit.Point);
                c.AutoSize = true;
                return c;
            }

            Button MakeButton(string text, bool primary)
            {
                var b = new Button();
                b.Text = text;
                b.FlatStyle = FlatStyle.Flat;
                b.FlatAppearance.BorderSize = 1;
                b.FlatAppearance.BorderColor = primary ? Green : Color.FromArgb(88, 88, 88);
                b.BackColor = primary ? Green : Color.FromArgb(45, 45, 45);
                b.ForeColor = primary ? Color.FromArgb(20, 20, 20) : TextWhite;
                b.Font = new Font("Segoe UI", 8.5f, FontStyle.Bold, GraphicsUnit.Point);
                b.Cursor = Cursors.Hand;
                return b;
            }

            void ShowStep(int step)
            {
                currentStep = step;
                welcomePanel.Visible = step == 0;
                selectPanel.Visible = step == 1;
                installPanel.Visible = step == 2;
                finishPanel.Visible = step == 3;
                backBtn.Visible = step == 1 && !OperationRunning;
                restartBtn.Visible = step == 3 && !OperationRunning;
                if (step == 0) primaryBtn.Text = Tr("NEXT", "ДАЛЕЕ");
                else if (step == 1) primaryBtn.Text = Tr("INSTALL", "УСТАНОВИТЬ");
                else if (step == 2) primaryBtn.Text = Tr("CANCEL", "ОТМЕНА");
                else primaryBtn.Text = Tr("CLOSE", "ЗАКРЫТЬ");
                sidePanel.Invalidate();
            }

            void OnPrimary()
            {
                if (currentStep == 2)
                {
                    if (OperationRunning)
                    {
                        CancelRequested = true;
                        KillCurrentChild();
                        primaryBtn.Text = Tr("CANCELLING...", "ОТМЕНА...");
                    }
                    return;
                }
                if (currentStep == 3)
                {
                    ExitApp();
                    return;
                }
                if (currentStep == 0)
                {
                    RefreshProjectList();
                    ShowStep(1);
                    return;
                }
                var chosen = new List<Project>();
                foreach (int i in projectList.CheckedIndices)
                {
                    if (i >= 0 && i < selectList.Count) chosen.Add(selectList[i]);
                }
                if (chosen.Count == 0)
                {
                    MessageBox.Show(Tr("Select at least one product.", "Выберите хотя бы один продукт."), AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                ShowStep(2);
                installStatus.Text = "";
                StartInstall(chosen, false);
            }

            void SetAllChecked(bool value)
            {
                for (int i = 0; i < projectList.Items.Count; i++) projectList.SetItemChecked(i, value);
            }

            void RefreshProjectList()
            {
                projectList.Items.Clear();
                selectList.Clear();
                var scan = ScanPrograms(new Manifest { Installer = InstallerInfo, Projects = Projects });
                foreach (var p in Projects)
                {
                    selectList.Add(p);
                    var prefix = p.Depth > 0 ? new string(' ', p.Depth * 3) + "- " : "";
                    projectList.Items.Add(prefix + ProjectDisplayName(p, scan.Apps));
                }
                SetAllChecked(true);
                if (projectList.Items.Count > 0) projectList.SelectedIndex = 0;
                UpdateSelectionDescription();
            }

            void UpdateSelectionDescription()
            {
                if (selectDesc == null) return;
                int i = projectList.SelectedIndex;
                if (i >= 0 && i < selectList.Count && !string.IsNullOrEmpty(selectList[i].Description))
                    selectDesc.Text = selectList[i].Description;
                else
                    selectDesc.Text = "";
            }

            void ReloadManifest()
            {
                string manifestUrl = null;
                for (int i = 0; i < LaunchArgs.Count - 1; i++)
                {
                    if (LaunchArgs[i] == "--manifest-url") { manifestUrl = LaunchArgs[i + 1]; break; }
                }
                try
                {
                    var manifest = LoadManifestSource(manifestUrl);
                    bool installerUpdate = manifest.Installer != null && manifest.Installer.Version != CurrentVersion;
                    var scan = ScanPrograms(manifest);
                    UpdateAvailable = installerUpdate;
                    InstallerInfo = manifest.Installer;
                    Projects = manifest.Projects ?? new List<Project>();
                    ProgramUpdates = scan.Updates;
                    StartupLog = BuildStartupLog(installerUpdate, manifest, scan.Apps);
                    RefreshProjectList();
                }
                catch (Exception e)
                {
                    MessageBox.Show(Tr("Failed to update the list: ", "Не удалось обновить список: ") + e.Message, AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }

            void StartInstall(List<Project> projects, bool includeSelfUpdate)
            {
                SetBusy(true);
                installStatus.Text = Tr("Preparing...", "Подготовка...");
                RunProjects(projects, installStatus, includeSelfUpdate, delegate(bool ok, string details) { FinishInstall(ok, details); });
            }

            void FinishInstall(bool ok, string details)
            {
                SetBusy(false);
                finishMessage.Text = ok
                    ? Tr("Installation completed successfully.", "Установка успешно завершена.")
                    : Tr("Installation finished with problems.", "Установка завершена с ошибками.");
                finishMessage.ForeColor = ok ? Green : ErrorColor;
                finishDetails.Text = details;
                ShowStep(3);
            }

            void SetBusy(bool busy)
            {
                if (progressBar == null) return;
                progressBar.Visible = busy;
                progressBar.Style = busy ? ProgressBarStyle.Marquee : ProgressBarStyle.Continuous;
                backBtn.Visible = currentStep == 1 && !busy;
            }

            void RunProjects(List<Project> projects, TextBox box, bool includeSelfUpdate, Action<bool, string> done)
            {
                OperationRunning = true;
                CancelRequested = false;
                var list = projects.ToList();
                var args = LaunchArgs.ToList();
                ThreadPool.QueueUserWorkItem(delegate
                {
                    var details = new StringBuilder();
                    bool anyErr = false;
                    string lastErr = "";
                    foreach (var p in list)
                    {
                        if (CancelRequested) break;
                        WriteLog("Installing " + p.Name);
                        try
                        {
                            InstallProject(p, box);
                            details.AppendLine("OK   " + p.Name);
                        }
                        catch (Exception e)
                        {
                            anyErr = true;
                            lastErr = e.Message;
                            details.AppendLine("FAIL " + p.Name + " - " + e.Message);
                            if (CancelRequested) break;
                        }
                    }
                    if (!CancelRequested && includeSelfUpdate && UpdateAvailable && !anyErr)
                    {
                        try
                        {
                            if (InstallerInfo != null && !string.IsNullOrEmpty(InstallerInfo.DownloadUrl))
                                SelfUpdate(InstallerInfo.DownloadUrl, box, args);
                        }
                        catch (Exception e)
                        {
                            anyErr = true;
                            lastErr = e.Message;
                            details.AppendLine("FAIL self-update - " + e.Message);
                        }
                    }
                    bool cancelled = CancelRequested;
                    bool ok = !anyErr && !cancelled && list.Count > 0;
                    string summary;
                    if (cancelled) summary = Tr("Operation cancelled.", "Операция отменена.");
                    else if (anyErr) summary = lastErr;
                    else summary = Tr("All operations completed.", "Все операции завершены.");
                    string det = details.ToString();
                    WriteLog(summary);
                    try
                    {
                        BeginInvoke(new Action(delegate
                        {
                            OperationRunning = false;
                            CancelRequested = false;
                            lock (ChildLock) { CurrentChild = null; CurrentWebClient = null; }
                            SetBusy(false);
                            MaybeAutoClearCache();
                            if (done != null) done(ok, summary + "\r\n\r\n" + det);
                        }));
                    }
                    catch { }
                });
            }

            void MaybeAutoClearCache()
            {
                if (Config.AutoClearCache) ClearDownloadCache();
            }

            void SetStatusOn(TextBox box, string text)
            {
                if (box == null) return;
                if (box.InvokeRequired) { try { box.BeginInvoke(new Action(delegate { box.Text = text; })); } catch { } }
                else box.Text = text;
            }

            public void SetupServiceMode()
            {
                bool anyUpdates = UpdateAvailable || ProgramUpdates.Count > 0;
                if (!NoCheck && anyUpdates)
                {
                    EnsureTray(this);
                    var title = TrayUpdatesTitle(ProgramUpdates);
                    TrayBalloon(title, Tr("Ready to download. Click to update all.", "Готово к загрузке. Нажмите для обновления."));
                    WriteLog("Notification: " + title);
                    if (!Config.AlwaysShowTrayService) ServiceBalloonActive = true;
                }
                else
                {
                    if (Config.AlwaysShowTrayService) EnsureTray(this);
                    else ExitApp();
                }
            }

            public void StartUpdateAll(bool fromTray)
            {
                if (OperationRunning)
                {
                    CancelRequested = true;
                    KillCurrentChild();
                    if (fromTray && ServiceMode && updateForm != null) updateForm.AllowClose = true;
                    return;
                }
                if (ServiceMode && !Config.AlwaysShowTrayService) { RemoveTray(); ServiceBalloonActive = false; }
                ServiceBalloonActive = false;

                string manifestUrl = null;
                for (int i = 0; i < LaunchArgs.Count - 1; i++)
                {
                    if (LaunchArgs[i] == "--manifest-url") { manifestUrl = LaunchArgs[i + 1]; break; }
                }
                try
                {
                    var manifest = LoadManifestSource(manifestUrl);
                    bool installerUpdate = manifest.Installer != null && manifest.Installer.Version != CurrentVersion;
                    var scan = ScanPrograms(manifest);
                    UpdateAvailable = installerUpdate;
                    InstallerInfo = manifest.Installer;
                    Projects = manifest.Projects ?? new List<Project>();
                    ProgramUpdates = scan.Updates;
                    StartupLog = BuildStartupLog(installerUpdate, manifest, scan.Apps);
                    RefreshProjectList();
                }
                catch (Exception e)
                {
                    WriteLog("Update check failed: " + e.Message);
                    MessageBox.Show(Tr("Failed to check for updates: ", "Не удалось проверить обновления: ") + e.Message, AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                    if (fromTray && ServiceMode && !Config.AlwaysShowTrayService) ExitApp();
                    return;
                }

                var updates = ProgramUpdates.ToList();
                bool self = UpdateAvailable;
                if (updates.Count == 0 && !self)
                {
                    WriteLog("Update all: no updates.");
                    MessageBox.Show(Tr("No updates available.", "Нет доступных обновлений."), AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    if (fromTray && ServiceMode && !Config.AlwaysShowTrayService) ExitApp();
                    return;
                }

                var names = new StringBuilder();
                foreach (var p in updates) names.AppendLine("- " + p.Name);
                if (self) names.AppendLine("- bbweb Installer");
                var confirm = MessageBox.Show(Tr("Install updates?\r\n\r\n", "Установить обновления?\r\n\r\n") + names.ToString(), AppName, MessageBoxButtons.YesNo, MessageBoxIcon.Question);
                if (confirm != DialogResult.Yes)
                {
                    if (fromTray && ServiceMode && !Config.AlwaysShowTrayService) ExitApp();
                    return;
                }

                if (fromTray && ServiceMode)
                {
                    EnsureUpdateWindow();
                    updateForm.Show();
                    updateForm.BringToFront();
                    updateForm.StatusBox.Text = Tr("Starting updates...", "Запуск обновлений...");
                    WriteLog("Starting Update all.");
                    RunProjects(updates, updateForm.StatusBox, self, delegate(bool ok, string details)
                    {
                        if (updateForm != null && !updateForm.IsDisposed) { updateForm.AllowClose = true; updateForm.Close(); }
                    });
                }
                else
                {
                    ShowFromTray();
                    ShowStep(2);
                    installStatus.Text = "";
                    WriteLog("Starting Update all.");
                    StartInstall(updates, self);
                }
            }

            void EnsureUpdateWindow()
            {
                if (updateForm == null || updateForm.IsDisposed) updateForm = new UpdateForm(this);
            }

            public void ShowFromTray()
            {
                ServiceBalloonActive = false;
                Show();
                ShowInTaskbar = true;
                WindowState = FormWindowState.Normal;
                Activate();
            }

            public void RemoveTray() { Program.RemoveTray(); }

            public void ExitApp()
            {
                Program.RemoveTray();
                try { Close(); } catch { }
                try { Application.Exit(); } catch { }
            }

            void OnFormClosing(object sender, FormClosingEventArgs e)
            {
                if (OperationRunning || Config.AlwaysShowTray)
                {
                    e.Cancel = true;
                    EnsureTray(this);
                    Hide();
                }
                else
                {
                    Program.RemoveTray();
                }
            }

            protected override void OnShown(EventArgs e)
            {
                base.OnShown(e);
                if (ServiceMode) return;
                bool anyUpdates = UpdateAvailable || ProgramUpdates.Count > 0;
                if (!NoCheck && anyUpdates)
                {
                    EnsureTray(this);
                    var title = TrayUpdatesTitle(ProgramUpdates);
                    TrayBalloon(title, Tr("Ready to download. Click to update all.", "Готово к загрузке. Нажмите для обновления."));
                    WriteLog("Notification: " + title);
                }
            }

            void PaintSide(object sender, PaintEventArgs e)
            {
                var g = e.Graphics;
                g.Clear(SideBg);
                if (LogoImage != null) g.DrawImage(LogoImage, 28, 34, 40, 40);
                using (var b = new SolidBrush(TextWhite))
                {
                    g.DrawString("BBWEB", new Font("Segoe UI", 20f, FontStyle.Bold), b, 76, 32);
                }
                using (var b = new SolidBrush(Green))
                {
                    g.DrawString("INSTALLER", new Font("Segoe UI", 9f, FontStyle.Regular), b, 78, 68);
                }
                using (var p = new Pen(LineGray, 1)) { g.DrawLine(p, 28, 110, 212, 110); }
                var steps = new[]
                {
                    Tr("WELCOME", "ПРИВЕТСТВИЕ"),
                    Tr("SELECT SOFTWARE", "ВЫБОР ПРОГРАММ"),
                    Tr("INSTALL", "УСТАНОВКА"),
                    Tr("FINISH", "ГОТОВО")
                };
                for (int i = 0; i < steps.Length; i++)
                {
                    bool active = i == currentStep;
                    bool done = i < currentStep;
                    var col = active ? Green : (done ? Color.FromArgb(150, 150, 150) : Color.FromArgb(84, 84, 84));
                    using (var p = new Pen(col, 1)) { g.DrawEllipse(p, 30, 140 + i * 46, 18, 18); }
                    if (active) { using (var b = new SolidBrush(Green)) { g.FillEllipse(b, 34, 144 + i * 46, 10, 10); } }
                    else if (done) { using (var b = new SolidBrush(Color.FromArgb(150, 150, 150))) { g.FillEllipse(b, 36, 146 + i * 46, 6, 6); } }
                    using (var b = new SolidBrush(active ? TextWhite : (done ? Color.FromArgb(160, 160, 160) : Color.FromArgb(110, 110, 110))))
                    {
                        g.DrawString(steps[i], new Font("Segoe UI", 8.5f, active ? FontStyle.Bold : FontStyle.Regular), b, 58, 139 + i * 46);
                    }
                }
                using (var p = new Pen(LineGray, 1)) { g.DrawLine(p, 239, 0, 239, sidePanel.Height); }
            }

            void PaintFooter(object sender, PaintEventArgs e)
            {
                using (var p = new Pen(LineGray, 1)) { e.Graphics.DrawLine(p, 0, 0, footerPanel.Width, 0); }
                using (var b = new SolidBrush(Color.FromArgb(130, 130, 130)))
                {
                    e.Graphics.DrawString("v" + CurrentVersion, new Font("Segoe UI", 8.5f), b, 760, 20);
                }
            }
        }

        class UpdateForm : Form
        {
            public TextBox StatusBox;
            public bool AllowClose = false;
            MainForm owner;

            public UpdateForm(MainForm owner)
            {
                this.owner = owner;
                Text = Tr("bbweb Installer - Update", "bbweb Installer - Обновление");
                Width = 640;
                Height = 340;
                FormBorderStyle = FormBorderStyle.FixedSingle;
                MaximizeBox = false;
                StartPosition = FormStartPosition.CenterScreen;
                BackColor = Color.FromArgb(26, 26, 26);
                ForeColor = Color.FromArgb(240, 240, 240);
                try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
                var top = new Panel();
                top.Dock = DockStyle.Top;
                top.Height = 4;
                top.BackColor = Color.FromArgb(118, 185, 0);
                Controls.Add(top);
                StatusBox = new TextBox();
                StatusBox.Multiline = true;
                StatusBox.ReadOnly = true;
                StatusBox.ScrollBars = ScrollBars.Vertical;
                StatusBox.BorderStyle = BorderStyle.FixedSingle;
                StatusBox.BackColor = Color.FromArgb(32, 32, 32);
                StatusBox.ForeColor = Color.FromArgb(210, 210, 210);
                StatusBox.Location = new Point(16, 20);
                StatusBox.Size = new Size(592, 260);
                StatusBox.Font = new Font("Consolas", 9f);
                StatusBox.Text = Tr("Starting updates...", "Запуск обновлений...");
                Controls.Add(StatusBox);
                FormClosing += delegate(object sender, FormClosingEventArgs e)
                {
                    if (OperationRunning && !AllowClose) { CancelRequested = true; KillCurrentChild(); e.Cancel = true; Hide(); }
                };
            }
        }
    }
}

















