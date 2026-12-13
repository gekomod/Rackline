#if SERVER
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace RacklineSetup
{
    /// <summary>
    /// Rackline Server setup (built with -p:Server=true): the same wizard as the app's, installing the Windows service
    /// "RacklineServer" (virtual account NT SERVICE\RacklineServer, HTTPS 8743), its firewall rules and the first account.
    /// The encrypted database lives in %ProgramData%\Rackline\Server and is never removed unless the person asks.
    /// </summary>
    public static class Engine
    {
        public static readonly string Version = typeof(Engine).Assembly.GetName().Version.ToString(3);
        public const string Publisher = "MSP Serwis";
        public const string FolderName = "Rackline Server";
        public const string ExeName = "rackline-server.exe";
        public const string ServiceName = "RacklineServer";
        private const string UninstallKey = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\RacklineServer";
        private static readonly string[] FirewallRules = { "Rackline Server (HTTPS 8743)", "Rackline Server (Syslog 514)", "Rackline Server (SNMP traps 162)", "Rackline Server (NetFlow 2055, sFlow 6343)" };

        public static string DefaultFolder =>
            ExistingInstallFolder ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), FolderName);

        public static string ExistingInstallFolder
        {
            get { using (var k = Registry.LocalMachine.OpenSubKey(UninstallKey)) return k?.GetValue("InstallLocation") as string; }
        }

        public static bool AutostartEnabled => false;

        public static string ExistingVersion
        {
            get { using (var k = Registry.LocalMachine.OpenSubKey(UninstallKey)) return k?.GetValue("DisplayVersion") as string; }
        }

        /// <summary>The server's data folder (same default as Rackline.Server's ServerPaths on Windows).</summary>
        public static string UserDataFolder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Rackline", "Server");
        public static bool UserDataExists => File.Exists(Path.Combine(UserDataFolder, "rackline.db"));
        private static string SetupCodeFile => Path.Combine(UserDataFolder, "keys", "setup.code");

        // Shown on the last screen.
        public static string CertificateFingerprint { get; private set; }
        public static string RecoveryKey { get; private set; }
        public static string SetupCode { get; private set; }

        // ── Environment checks (as in the app's setup) ─────────────

        public static string WindowsName
        {
            get
            {
                using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                {
                    var name = k?.GetValue("ProductName") as string ?? "Windows";
                    var build = int.TryParse(k?.GetValue("CurrentBuild") as string, out var b) ? b : 0;
                    if (build >= 22000) name = name.Replace("Windows 10", "Windows 11");
                    var display = k?.GetValue("DisplayVersion") as string;
                    return display != null ? $"{name} {display}" : name;
                }
            }
        }

        /// <summary>Windows 10 1809+ / Windows Server 2019+, 64-bit.</summary>
        public static bool IsSupportedWindows
        {
            get
            {
                using (var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion"))
                    return Environment.Is64BitOperatingSystem && int.TryParse(k?.GetValue("CurrentBuild") as string, out var b) && b >= 17763;
            }
        }

        public static bool IsAdmin => new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

        public static long PayloadBytes
        {
            get
            {
#if PAYLOAD
                using (var s = Payload("payload." + ExeName)) return s.Length + 2_000_000;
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

        public static string SavedLanguage
        {
            get { using (var k = Registry.LocalMachine.OpenSubKey(UninstallKey)) return k?.GetValue("Language") as string; }
        }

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
            public bool Firewall = true;
            public string AdminName, AdminEmail, AdminPassword;   // null = no account now (existing data, or moving the app's database)
        }

        public static List<string> PlanSteps(Options o)
        {
            var steps = new List<string> { Strings.T("st_close_app"), Strings.T("st_copy"), Strings.T("st_register"), Strings.T("st_service") };
            if (o.Firewall) steps.Add(Strings.T("st_firewall"));
            if (o.AdminEmail != null) steps.Add(Strings.T("st_account"));
            steps.Add(Strings.T("st_start"));
            return steps;
        }

        public static void Install(Options o, Action<int, int, string> step, Action<double, string, string> progress, CancellationToken ct)
        {
#if PAYLOAD
            var steps = PlanSteps(o);
            int i = 0;
            var folder = Path.GetFullPath(o.Folder);
            var exe = Path.Combine(folder, ExeName);
            CertificateFingerprint = RecoveryKey = SetupCode = null;

            // 1. Stop a running service (it locks the exe)
            step(i, 1, "");
            progress(2, steps[i], "");
            var existed = ServiceExists();
            if (existed) StopService();
            step(i++, 2, Strings.T(existed ? "m_stopped" : "m_not_installed"));

            // 2. Files
            step(i, 1, "");
            Directory.CreateDirectory(folder);
            CopyResource("payload." + ExeName, exe, (done, total) => progress(5 + 60.0 * done / total, steps[1], exe), ct);
            CopyResource("payload.Uninstall.exe", Path.Combine(folder, "Uninstall.exe"), null, ct);
            File.WriteAllText(Path.Combine(folder, "THIRD-PARTY-NOTICES.txt"), ResourceText("THIRD-PARTY-NOTICES.txt"), Encoding.UTF8);
            foreach (var old in NotesFiles) TryDelete(Path.Combine(folder, old));
            File.WriteAllText(Path.Combine(folder, Strings.T("notes_file")), LicenseText, Encoding.UTF8);
            step(i++, 2, Size(new FileInfo(exe).Length));

            // 3. Apps & features
            step(i, 1, "");
            progress(68, steps[i], UninstallKey);
            using (var k = Registry.LocalMachine.CreateSubKey(UninstallKey))
            {
                k.SetValue("DisplayName", "Rackline Server");
                k.SetValue("DisplayVersion", Version);
                k.SetValue("Publisher", Publisher);
                k.SetValue("DisplayIcon", Path.Combine(folder, "Uninstall.exe") + ",0");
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

            // 4. Windows service (own virtual account; restarts twice after a failure, then stays stopped)
            step(i, 1, "");
            progress(72, steps[i], ServiceName);
            var bin = $"\"{exe}\"";
            if (ServiceExists())
                Sc($"config {ServiceName} binPath= \"{bin.Replace("\"", "\\\"")}\" start= delayed-auto obj= \"NT SERVICE\\{ServiceName}\" DisplayName= \"Rackline Server\"", true);
            else
                Sc($"create {ServiceName} binPath= \"{bin.Replace("\"", "\\\"")}\" start= delayed-auto obj= \"NT SERVICE\\{ServiceName}\" DisplayName= \"Rackline Server\"", true);
            Sc($"description {ServiceName} \"{Strings.T("comp_app_desc").Replace("\"", "'")}\"", false);
            Sc($"failure {ServiceName} reset= 86400 actions= restart/15000/restart/60000//0", false);
            EventSource(true);
            step(i++, 2, Strings.T("m_registered"));

            // 5. Firewall
            if (o.Firewall)
            {
                step(i, 1, "");
                progress(76, steps[i], "netsh advfirewall");
                Firewall(exe, true);
                step(i++, 2, Strings.T("m_created"));
            }
            else Firewall(null, false);

            // 6. First account (creates the encrypted database and its keys, before the service opens it)
            if (o.AdminEmail != null)
            {
                step(i, 1, "");
                progress(80, steps[i], UserDataFolder);
                var newDb = !UserDataExists;
                var r = Run(exe, $"init-admin \"{o.AdminEmail}\" \"{o.AdminName.Replace("\"", "'")}\"", o.AdminPassword + "\n", 120000);
                if (r.Code != 0) throw new InvalidOperationException(r.Output.Trim());
                var lines = r.Output.Split('\n').Select(l => l.Trim()).ToList();
                var at = lines.FindIndex(l => l.Contains("RECOVERY KEY"));
                if (at >= 0 && at + 1 < lines.Count) RecoveryKey = lines[at + 1];
                step(i++, 2, newDb ? Strings.T("m_new_db") : Strings.T("m_saved"));
            }

            // 7. Start and wait until it answers on 8743
            step(i, 1, "");
            progress(88, steps[i], "https://localhost:8743");
            Sc($"start {ServiceName}", false);
            var healthy = false;
            for (int t = 0; t < 45 && !healthy; t++)
            {
                healthy = Run(exe, "health", null, 10000).Code == 0;
                if (!healthy) Thread.Sleep(2000);
            }
            if (!healthy) throw new InvalidOperationException(Strings.T("err_service"));
            var id = Run(exe, "id", null, 60000).Output.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.StartsWith("Certificate SHA-256:"));
            CertificateFingerprint = id?.Substring("Certificate SHA-256:".Length).Trim();
            // No account yet: the service writes the setup code for moving the app's database (only while it has no account).
            for (int t = 0; t < 20 && o.AdminEmail == null && SetupCode == null; t++)
            {
                try { if (File.Exists(SetupCodeFile)) SetupCode = File.ReadAllText(SetupCodeFile).Trim(); } catch (IOException) { }
                if (SetupCode == null) Thread.Sleep(500);
            }
            step(i++, 2, Strings.T("m_running"));
            progress(100, Strings.T("ready"), "");
#else
            throw new InvalidOperationException(Strings.T("only_uninstaller"));
#endif
        }

        private static bool ServiceExists() => Run("sc.exe", $"query {ServiceName}", null, 15000).Code == 0;

        private static void StopService()
        {
            Sc($"stop {ServiceName}", false);
            for (int t = 0; t < 60; t++)
            {
                if (Run("sc.exe", $"query {ServiceName}", null, 15000).Output.Contains("STOPPED")) break;
                Thread.Sleep(500);
            }
            // The process may linger a moment after STOPPED while it flushes the database.
            foreach (var p in Process.GetProcessesByName("rackline-server"))
                try { p.WaitForExit(10000); } catch (Exception) { }
        }

        private static void Sc(string args, bool required)
        {
            var r = Run("sc.exe", args, null, 30000);
            if (required && r.Code != 0) throw new InvalidOperationException("sc " + args.Split(' ')[0] + ": " + r.Output.Trim());
        }

        private struct RunResult { public int Code; public string Output; }

        private static RunResult Run(string file, string args, string input, int timeoutMs)
        {
            var psi = new ProcessStartInfo(file, args)
            {
                CreateNoWindow = true, UseShellExecute = false,
                RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = input != null,
                StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
            };
            try
            {
                using (var p = Process.Start(psi))
                {
                    var output = new StringBuilder();
                    p.OutputDataReceived += (_, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
                    p.ErrorDataReceived += (_, e) => { if (e.Data != null) lock (output) output.AppendLine(e.Data); };
                    p.BeginOutputReadLine();
                    p.BeginErrorReadLine();
                    if (input != null) { p.StandardInput.Write(input); p.StandardInput.Close(); }
                    if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch (Exception) { } return new RunResult { Code = -1, Output = output.ToString() }; }
                    p.WaitForExit();
                    return new RunResult { Code = p.ExitCode, Output = output.ToString() };
                }
            }
            catch (System.ComponentModel.Win32Exception ex) { return new RunResult { Code = -1, Output = ex.Message }; }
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

        private static long DirSize(string dir) => new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length);

        /// <summary>Inbound rules for the apps (TCP 8743) and for devices (UDP 514 Syslog, UDP 162 traps).</summary>
        private static void Firewall(string exe, bool add)
        {
            foreach (var name in FirewallRules) Run("netsh", $"advfirewall firewall delete rule name=\"{name}\"", null, 15000);
            if (!add) return;
            Run("netsh", $"advfirewall firewall add rule name=\"{FirewallRules[0]}\" dir=in action=allow protocol=TCP localport=8743 program=\"{exe}\" profile=any", null, 15000);
            Run("netsh", $"advfirewall firewall add rule name=\"{FirewallRules[1]}\" dir=in action=allow protocol=UDP localport=514 program=\"{exe}\" profile=any", null, 15000);
            Run("netsh", $"advfirewall firewall add rule name=\"{FirewallRules[2]}\" dir=in action=allow protocol=UDP localport=162 program=\"{exe}\" profile=any", null, 15000);
            Run("netsh", $"advfirewall firewall add rule name=\"{FirewallRules[3]}\" dir=in action=allow protocol=UDP localport=2055,6343 program=\"{exe}\" profile=any", null, 15000);
        }

        /// <summary>Event log source of the service's log (the service account may not create it). Best effort: logging is not worth a failed install.</summary>
        private static void EventSource(bool add)
        {
            try
            {
                if (add && !System.Diagnostics.EventLog.SourceExists(EventLogSource)) System.Diagnostics.EventLog.CreateEventSource(EventLogSource, "Application");
                else if (!add && System.Diagnostics.EventLog.SourceExists(EventLogSource)) System.Diagnostics.EventLog.DeleteEventSource(EventLogSource);
            }
            catch (Exception ex) when (ex is System.Security.SecurityException || ex is InvalidOperationException || ex is ArgumentException) { }
        }

        private const string EventLogSource = "Rackline Server";

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch (Exception) { }
        }

        // ── Uninstall ─────────────────────────────────────────────

        private static readonly string[] NotesFiles = { "Informacje o wersji.txt", "Release notes.txt" };

        public static List<string> UninstallSteps(bool removeData) => new List<string>
        {
            Strings.T("su_close_app"), Strings.T("su_shortcuts"), Strings.T("su_files"), Strings.T("su_unregister"),
        }.Concat(removeData ? new[] { Strings.T("su_user_data") } : new string[0]).ToList();

        public static void Uninstall(string folder, bool removeData, Action<int, int, string> step)
        {
            int i = 0;
            var exe = Path.Combine(folder, ExeName);

            step(i, 1, "");
            if (ServiceExists()) StopService();
            step(i++, 2, "");

            step(i, 1, "");
            Sc($"delete {ServiceName}", false);
            Firewall(null, false);
            EventSource(false);
            step(i++, 2, "");

            step(i, 1, "");
            foreach (var f in new[] { exe, Path.Combine(folder, "THIRD-PARTY-NOTICES.txt") }.Concat(NotesFiles.Select(n => Path.Combine(folder, n))))
                for (int attempt = 0; attempt < 10 && File.Exists(f); attempt++)
                    try { File.Delete(f); } catch (IOException) { Thread.Sleep(500); } catch (UnauthorizedAccessException) { Thread.Sleep(500); }
            step(i++, 2, File.Exists(exe) ? Strings.T("m_files_in_use") : "");

            step(i, 1, "");
            Registry.LocalMachine.DeleteSubKeyTree(UninstallKey, false);
            step(i++, 2, "");

            if (removeData)
            {
                step(i, 1, "");
                try { if (Directory.Exists(UserDataFolder)) Directory.Delete(UserDataFolder, true); } catch (Exception) { }
                step(i++, 2, "");
            }
        }

        public static void ScheduleFolderRemoval(string folder)
        {
            FolderRemoval.Schedule(folder);
        }

        public static void LaunchUnelevated(string path)
        {
            try { Process.Start("explorer.exe", $"\"{path}\""); }
            catch (Exception) { Process.Start(path); }
        }
    }
}
#endif
