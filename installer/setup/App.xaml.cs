using System;
using System.IO;
using System.Linq;
using System.Windows;

namespace RacklineSetup
{
    public partial class App : Application
    {
        protected override void OnStartup(StartupEventArgs e)
        {
            base.OnStartup(e);
            var args = e.Args.Select(a => a.ToLowerInvariant()).ToArray();
            var uninstall = args.Contains("/uninstall");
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
            MainWindow = new SetupWindow(uninstall, args.Contains("/update"));
            MainWindow.Show();
        }
    }
}
