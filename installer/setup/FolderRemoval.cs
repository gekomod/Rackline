using System.Diagnostics;
using System.IO;

namespace RacklineSetup
{
    /// <summary>After the uninstaller exits: removes the uninstaller itself, then the install folder only if nothing else is in it.
    /// The folder may be one the user shares with other programs (/folder=C:\Tools), so never "rmdir /s".</summary>
    public static class FolderRemoval
    {
        public const string UninstallerName = "Uninstall.exe";

        public static string Command(string folder) =>
            $"/c ping 127.0.0.1 -n 3 > nul & del /f /q \"{Path.Combine(folder, UninstallerName)}\" & rmdir \"{folder}\"";

        public static void Schedule(string folder) =>
            Process.Start(new ProcessStartInfo("cmd.exe", Command(folder)) { CreateNoWindow = true, UseShellExecute = false, WindowStyle = ProcessWindowStyle.Hidden });
    }
}
