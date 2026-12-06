using System;
using System.IO;
using System.Linq;
using System.Windows;

namespace RacklineSetup
{
    public partial class App : Application
    {
#if SERVER && PAYLOAD
        /// <summary>
        /// Unattended server install (scripts, deployment tools):
        ///   Rackline-Server-Setup.exe /quiet [/log=file] [/nofirewall] [/folder=dir]
        ///                             [/admin-email=x /admin-name="Full Name" /admin-password-file=file]
        /// The password file is deleted once read. Without an account the setup code for moving the app's database is logged.
        /// Exit code 0 = the service answers on 8743.
        /// </summary>
        private static int QuietServerInstall(string[] raw)
        {
            string Arg(string name) => raw.Where(a => a.StartsWith("/" + name + "=", StringComparison.OrdinalIgnoreCase)).Select(a => a.Substring(name.Length + 2).Trim('"')).FirstOrDefault();
            var log = Arg("log");
            var lines = new System.Collections.Generic.List<string>();
            void Write(string line)
            {
                lines.Add(line);
                if (log != null) try { File.WriteAllLines(log, lines); } catch (Exception) { }
            }
            try
            {
                var o = new Engine.Options
                {
                    Folder = Arg("folder") ?? Engine.DefaultFolder,
                    Firewall = !raw.Any(a => a.Equals("/nofirewall", StringComparison.OrdinalIgnoreCase)),
                };
                var email = Arg("admin-email");
                if (email != null)   // with existing data: adds the account or sets its new password
                {
                    var file = Arg("admin-password-file");
                    if (file == null || !File.Exists(file)) throw new InvalidOperationException("/admin-password-file is required with /admin-email");
                    var password = File.ReadAllText(file).Trim('\r', '\n');
                    try { File.Delete(file); } catch (Exception) { }
                    if (password.Length < 8) throw new InvalidOperationException(Strings.T("err_pass_short"));
                    o.AdminEmail = email;
                    o.AdminName = Arg("admin-name") ?? email;
                    o.AdminPassword = password;
                }
                Engine.Install(o, (i, state, meta) => { if (state == 2) Write($"[{i + 1}] ok {meta}"); }, (_, __, ___) => { }, System.Threading.CancellationToken.None);
                Write("Folder: " + Path.GetFullPath(o.Folder));
                if (Engine.CertificateFingerprint != null) Write("Certificate SHA-256: " + Engine.CertificateFingerprint);
                if (Engine.RecoveryKey != null) Write("RECOVERY KEY: " + Engine.RecoveryKey);
                if (Engine.SetupCode != null) Write("Setup code: " + Engine.SetupCode);
                Write("OK");
                return 0;
            }
            catch (Exception ex)
            {
                Write("FAILED: " + ex.Message);
                return 1;
            }
        }
#endif
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            var args = e.Args.Select(a => a.ToLowerInvariant()).ToArray();
            var uninstall = args.Contains("/uninstall");
            // Language: "/lang=pl|en", else the one chosen at install time (uninstaller, /update), else Windows' display language.
            var lang = args.FirstOrDefault(a => a.StartsWith("/lang="))?.Substring(6);
            Strings.Current = new Strings(Strings.Detect(System.Globalization.CultureInfo.CurrentUICulture.Name, lang ?? Engine.SavedLanguage));
#if SERVER
            Strings.Current.IsServer = true;
#endif
#if !PAYLOAD
            uninstall = true; // Uninstall.exe only uninstalls
#endif
            if (uninstall && args.Contains("/quiet"))
            {
                // Silent uninstall ("QuietUninstallString"): keep user data.
                var folder = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
                Engine.Uninstall(folder, false, (_, __, ___) => { });
                Engine.ScheduleFolderRemoval(folder);
                Shutdown(0);
                return;
            }
#if SERVER && PAYLOAD
            if (!uninstall && args.Contains("/quiet"))
            {
                Shutdown(QuietServerInstall(e.Args));
                return;
            }
#endif
            MainWindow = new SetupWindow(uninstall, args.Contains("/update"));
            MainWindow.Show();
        }
    }
}
