#if !SERVER
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace RacklineSetup
{
    /// <summary>Install / uninstall logic: files, shortcuts, "Apps &amp; features" entry, autostart, first-run account.</summary>
    public static class Engine
    {
        public static readonly string Version = typeof(Engine).Assembly.GetName().Version.ToString(3);
        public const string Publisher = "MSP Serwis";
        public const string FolderName = "Rackline";
        public const string ExeName = "Rackline.exe";
        private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\Rackline";
        private const string RunKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";

        public static string DefaultFolder =>
            ExistingInstallFolder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Rackline");

        /// <summary>Folder of a previous installation made by this installer (for upgrades).</summary>
        public static string ExistingInstallFolder
        {
            get
            {
                using (var k = Registry.LocalMachine.OpenSubKey(UninstallKey))
                    return k?.GetValue("InstallLocation") as string;
            }
        }

        /// <summary>Rackline starts at sign-in (HKLM Run value written by this installer).</summary>
        public static bool AutostartEnabled
        {
            get
            {
                using (var k = Registry.LocalMachine.OpenSubKey(RunKey))
                    return k?.GetValue("Rackline") != null;
            }
        }

        public static string ExistingVersion
        {
            get
            {
                using (var k = Registry.LocalMachine.OpenSubKey(UninstallKey))
                    return k?.GetValue("DisplayVersion") as string;
            }
        }

        /// <summary>Per-user data of the app (database, metrics, configs) for the current Windows user.</summary>
        public static string UserDataFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Rackline");
        public static bool UserDataExists => File.Exists(Path.Combine(UserDataFolder, "rackline-db.json"));

        /// <summary>First-run settings for new app databases on this machine (read by Rackline on first start).</summary>
        public static string ProvisionFile => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Rackline", "provision.json");

        // ── Environment checks ────────────────────────────────────

        public static string WindowsName
        {
            get
            {
                using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                {
                    var name = k?.GetValue("ProductName") as string ?? "Windows";
                    var build = int.TryParse(k?.GetValue("CurrentBuild") as string, out var b) ? b : 0;
                    if (build >= 22000) name = name.Replace("Windows 10", "Windows 11"); // ProductName still says 10 on 11
                    var display = k?.GetValue("DisplayVersion") as string;
                    return display != null ? $"{name} {display}" : name;
                }
            }
        }

        public static bool IsSupportedWindows
        {
            get
            {
                using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                    return Environment.Is64BitOperatingSystem && int.TryParse(k?.GetValue("CurrentBuild") as string, out var b) && b >= 17763; // Windows 10 1809+
            }
        }

        public static bool IsAdmin => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

        public static long PayloadBytes
        {
            get
            {
#if PAYLOAD
                using (var s = Payload("payload.Rackline.exe")) return s.Length + 2_000_000;
#else
                return 0;
#endif
            }
        }

        public static long FreeBytes(string folder)
        {
            try { return new DriveInfo(Path.GetPathRoot(Path.GetFullPath(folder))).AvailableFreeSpace; }
            catch (Exception) { return -1; }
        }

        public static string Size(long bytes) => bytes >= 1L << 30
            ? (bytes / (double)(1L << 30)).ToString("0.#", Strings.Current.Culture) + " GB"
            : $"{Math.Max(1, bytes / (1 << 20))} MB";

        /// <summary>Installer language saved at install time (read by the uninstaller and, later, by the app).</summary>
        public static string SavedLanguage
        {
            get
            {
                using (var k = Registry.LocalMachine.OpenSubKey(UninstallKey))
                    return k?.GetValue("Language") as string;
            }
        }

        /// <summary>Release notes / licence text in the installer's language.</summary>
        public static string LicenseText => ResourceText(Strings.Current.IsPolish ? "License.txt" : "License.en.txt");

        public static Stream Payload(string name) =>
            Assembly.GetExecutingAssembly().GetManifestResourceStream(name) ?? throw new InvalidOperationException("Brak zasobu " + name);

        public static string ResourceText(string name)
        {
            using (var r = new StreamReader(Payload(name), Encoding.UTF8)) return r.ReadToEnd();
        }

        // ── Install ───────────────────────────────────────────────

        public sealed class Options
        {
            public string Folder;
            public bool StartMenu = true;
            public bool Desktop = true;
            public bool Autostart;
            public string AdminName, AdminEmail, AdminPassword;   // null = keep existing data / defaults
            public bool KeepSampleData = true;
        }

        /// <summary>Install steps in display order (labels used by the progress list).</summary>
        public static List<string> PlanSteps(Options o)
        {
            var steps = new List<string> { Strings.T("st_close_app"), Strings.T("st_copy"), Strings.T("st_register") };
            if (o.StartMenu || o.Desktop) steps.Add(Strings.T(o.StartMenu && o.Desktop ? "st_shortcuts_both" : o.StartMenu ? "st_shortcut_start" : "st_shortcut_desktop"));
            steps.Add(Strings.T(o.Autostart ? "st_autostart_on" : "st_autostart_off"));
            if (o.AdminEmail != null) steps.Add(Strings.T("st_account"));
            return steps;
        }

        /// <param name="step">(index, state: 1 active / 2 done, meta)</param>
        /// <param name="progress">(percent 0–100, current action, current file)</param>
        public static void Install(Options o, Action<int, int, string> step, Action<double, string, string> progress, CancellationToken ct)
        {
#if PAYLOAD
            var steps = PlanSteps(o);
            int i = 0;
            var folder = Path.GetFullPath(o.Folder);
            var exe = Path.Combine(folder, "Rackline.exe");

            // 1. Close a running copy (it locks Rackline.exe)
            step(i, 1, "");
            progress(2, steps[i], "");
            var running = Process.GetProcessesByName("Rackline").Where(p => SameFile(p, exe)).ToList();
            foreach (var p in running)
            {
                try { p.CloseMainWindow(); if (!p.WaitForExit(8000)) { p.Kill(); p.WaitForExit(5000); } } catch (Exception) { }
            }
            step(i++, 2, Strings.T(running.Count > 0 ? "m_closed" : "m_not_running"));

            // 2. Files
            step(i, 1, "");
            Directory.CreateDirectory(folder);
            CopyResource("payload.Rackline.exe", exe, (done, total) => progress(5 + 75.0 * done / total, steps[1], exe), ct);
            CopyResource("payload.Uninstall.exe", Path.Combine(folder, "Uninstall.exe"), null, ct);
            File.WriteAllText(Path.Combine(folder, "THIRD-PARTY-NOTICES.txt"), ResourceText("THIRD-PARTY-NOTICES.txt"), Encoding.UTF8);
            foreach (var old in NotesFiles) TryDelete(Path.Combine(folder, old));
            File.WriteAllText(Path.Combine(folder, Strings.T("notes_file")), LicenseText, Encoding.UTF8);
            step(i++, 2, Size(new FileInfo(exe).Length));

            // 3. Apps & features
            step(i, 1, "");
            progress(84, steps[2], UninstallKey);
            using (var k = Registry.LocalMachine.CreateSubKey(UninstallKey))
            {
                k.SetValue("DisplayName", "Rackline");
                k.SetValue("DisplayVersion", Version);
                k.SetValue("Publisher", Publisher);
                k.SetValue("DisplayIcon", exe + ",0");
                k.SetValue("InstallLocation", folder);
                k.SetValue("InstallDate", DateTime.Now.ToString("yyyyMMdd"));
                k.SetValue("UninstallString", $"\"{Path.Combine(folder, "Uninstall.exe")}\" /uninstall");
                k.SetValue("QuietUninstallString", $"\"{Path.Combine(folder, "Uninstall.exe")}\" /uninstall /quiet");
                k.SetValue("EstimatedSize", (int)(DirSize(folder) / 1024), RegistryValueKind.DWord);
                k.SetValue("NoModify", 1, RegistryValueKind.DWord);
                k.SetValue("NoRepair", 1, RegistryValueKind.DWord);
                k.SetValue("Language", Strings.Current.Language);
            }
            step(i++, 2, Strings.T("m_registered"));

            // 4. Shortcuts
            var startLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "Rackline.lnk");
            var deskLnk = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "Rackline.lnk");
            if (o.StartMenu || o.Desktop)
            {
                step(i, 1, "");
                progress(88, steps[i], "");
                if (o.StartMenu) CreateShortcut(startLnk, exe, folder); else TryDelete(startLnk);
                if (o.Desktop) CreateShortcut(deskLnk, exe, folder); else TryDelete(deskLnk);
                step(i++, 2, Strings.T("m_created"));
            }
            else { TryDelete(startLnk); TryDelete(deskLnk); }

            // 5. Autostart (all users)
            step(i, 1, "");
            progress(92, steps[i], RunKey);
            using (var run = Registry.LocalMachine.CreateSubKey(RunKey))
            {
                if (o.Autostart) run.SetValue("Rackline", $"\"{exe}\" --tray");
                else run.DeleteValue("Rackline", false);
            }
            step(i++, 2, Strings.T(o.Autostart ? "m_on" : "m_off"));
            // Firewall: Syslog (UDP 514) and SNMP traps (UDP 162) sent by devices to Rackline.
            Firewall(exe, true);

            // 6. First-run account for new app databases
            if (o.AdminEmail != null)
            {
                step(i, 1, "");
                progress(96, steps[i], ProvisionFile);
                WriteProvision(o);
                step(i++, 2, Strings.T("m_saved"));
            }
            progress(100, Strings.T("ready"), "");
#else
            throw new InvalidOperationException(Strings.T("only_uninstaller"));
#endif
        }

        private static bool SameFile(Process p, string exe)
        {
            try { return string.Equals(Path.GetFullPath(p.MainModule.FileName), exe, StringComparison.OrdinalIgnoreCase); }
            catch (Exception) { return true; } // can't inspect → assume it's ours (single-instance app)
        }

        private static void CopyResource(string name, string target, Action<long, long> onProgress, CancellationToken ct)
        {
            var tmp = target + ".new";
            using (var src = Payload(name))
            using (var dst = File.Create(tmp))
            {
                var buffer = new byte[1 << 20];
                long done = 0, total = src.Length;
                int n;
                while ((n = src.Read(buffer, 0, buffer.Length)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    dst.Write(buffer, 0, n);
                    done += n;
                    onProgress?.Invoke(done, total);
                }
            }
            if (File.Exists(target)) File.Delete(target);
            File.Move(tmp, target);
        }

        private static void CreateShortcut(string lnk, string target, string workDir)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(lnk));
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
            dynamic s = shell.CreateShortcut(lnk);
            s.TargetPath = target;
            s.WorkingDirectory = workDir;
            s.IconLocation = target + ",0";
            s.Description = Strings.T("shortcut_desc");
            s.Save();
        }

        /// <summary>Same PBKDF2 parameters as Rackline's PasswordHasher (SHA-256, 210 000 iterations, 16-byte salt, 32-byte key).</summary>
        private static void WriteProvision(Options o)
        {
            var salt = new byte[16];
            using (var rng = RandomNumberGenerator.Create()) rng.GetBytes(salt);
            byte[] hash;
            using (var kdf = new Rfc2898DeriveBytes(o.AdminPassword, salt, 210_000, HashAlgorithmName.SHA256)) hash = kdf.GetBytes(32);

            string J(string s) => "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
            var json = "{\n" +
                       $"  \"AdminName\": {J(o.AdminName)},\n" +
                       $"  \"AdminEmail\": {J(o.AdminEmail)},\n" +
                       $"  \"PasswordSalt\": {J(Convert.ToBase64String(salt))},\n" +
                       $"  \"PasswordHash\": {J(Convert.ToBase64String(hash))},\n" +
                       $"  \"KeepSampleData\": {(o.KeepSampleData ? "true" : "false")},\n" +
                       $"  \"Language\": {J(Strings.Current.Language)}\n" +
                       "}\n";
            Directory.CreateDirectory(Path.GetDirectoryName(ProvisionFile));
            File.WriteAllText(ProvisionFile, json, new UTF8Encoding(false));
        }

        private static long DirSize(string dir) => new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);

        /// <summary>Inbound rule for Syslog / SNMP traps (netsh; best effort).</summary>
        private static void Firewall(string exe, bool add)
        {
            void Netsh(string args)
            {
                try
                {
                    using (var p = Process.Start(new ProcessStartInfo("netsh", args) { CreateNoWindow = true, UseShellExecute = false }))
                        p?.WaitForExit(15000);
                }
                catch (Exception) { }
            }
            Netsh("advfirewall firewall delete rule name=\"Rackline - Syslog i trapy SNMP\"");
            if (add) Netsh($"advfirewall firewall add rule name=\"Rackline - Syslog i trapy SNMP\" dir=in action=allow protocol=UDP localport=514,162 program=\"{exe}\" profile=private,domain");
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch (Exception) { }
        }

        // ── Uninstall ─────────────────────────────────────────────

        /// <summary>Release-notes file names written by any language of the installer.</summary>
        private static readonly string[] NotesFiles = { "Informacje o wersji.txt", "Release notes.txt" };

        public static List<string> UninstallSteps(bool removeData) => new List<string>
        {
            Strings.T("su_close_app"), Strings.T("su_shortcuts"), Strings.T("su_files"), Strings.T("su_unregister"),
        }.Concat(removeData ? new[] { Strings.T("su_user_data") } : new string[0]).ToList();

        public static void Uninstall(string folder, bool removeData, Action<int, int, string> step)
        {
            int i = 0;
            var exe = Path.Combine(folder, "Rackline.exe");

            step(i, 1, "");
            foreach (var p in Process.GetProcessesByName("Rackline"))
                try { p.CloseMainWindow(); if (!p.WaitForExit(8000)) p.Kill(); } catch (Exception) { }
            step(i++, 2, "");

            step(i, 1, "");
            TryDelete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "Rackline.lnk"));
            TryDelete(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "Rackline.lnk"));
            using (var run = Registry.LocalMachine.OpenSubKey(RunKey, true)) run?.DeleteValue("Rackline", false);
            Firewall(null, false);
            step(i++, 2, "");

            step(i, 1, "");
            foreach (var f in new[] { exe, Path.Combine(folder, "THIRD-PARTY-NOTICES.txt") }.Concat(NotesFiles.Select(n => Path.Combine(folder, n))))
                for (int attempt = 0; attempt < 10 && File.Exists(f); attempt++)
                    try { File.Delete(f); } catch (IOException) { Thread.Sleep(300); } catch (UnauthorizedAccessException) { Thread.Sleep(300); }
            step(i++, 2, File.Exists(exe) ? Strings.T("m_files_in_use") : "");

            step(i, 1, "");
            Registry.LocalMachine.DeleteSubKeyTree(UninstallKey, false);
            TryDelete(ProvisionFile);
            step(i++, 2, "");

            if (removeData)
            {
                step(i, 1, "");
                try { if (Directory.Exists(UserDataFolder)) Directory.Delete(UserDataFolder, true); } catch (Exception) { }
                step(i++, 2, "");
            }
        }

        /// <summary>Deletes the install folder (incl. Uninstall.exe) after this process exits.</summary>
        public static void ScheduleFolderRemoval(string folder)
        {
            var cmd = $"/c ping 127.0.0.1 -n 3 > nul & rmdir /s /q \"{folder}\"";
            Process.Start(new ProcessStartInfo("cmd.exe", cmd) { CreateNoWindow = true, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden });
        }

        /// <summary>Starts a program as the signed-in (non-elevated) user via Explorer.</summary>
        public static void LaunchUnelevated(string path)
        {
            try { Process.Start("explorer.exe", $"\"{path}\""); }
            catch (Exception) { Process.Start(path); }
        }
    }
}
#endif
