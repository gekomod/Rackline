using System.Diagnostics;
using System.IO;
using RacklineSetup;

namespace Rackline.Tests;

/// <summary>The folder can be any folder (/folder=C:\Tools): the uninstaller removes what it installed, never the rest.</summary>
public class SetupFolderRemovalTests
{
    private static void RunNow(string folder)
    {
        var command = FolderRemoval.Command(folder).Replace("ping 127.0.0.1 -n 3 > nul & ", "");
        Assert.StartsWith("/c ", command);   // never an interactive cmd.exe
        using var p = Process.Start(new ProcessStartInfo("cmd.exe", command) { CreateNoWindow = true, UseShellExecute = false, RedirectStandardInput = true })!;
        if (!p.WaitForExit(15000)) p.Kill();
    }

    [Fact]
    public void Files_that_are_not_the_installers_stay_with_their_folder()
    {
        var folder = Directory.CreateTempSubdirectory("rl-tools-").FullName;
        try
        {
            File.WriteAllText(Path.Combine(folder, "Uninstall.exe"), "x");
            File.WriteAllText(Path.Combine(folder, "putty.exe"), "cudzy plik");
            RunNow(folder);
            Assert.False(File.Exists(Path.Combine(folder, "Uninstall.exe")));
            Assert.True(File.Exists(Path.Combine(folder, "putty.exe")));
        }
        finally { Directory.Delete(folder, true); }
    }

    [Fact]
    public void A_folder_left_empty_is_removed()
    {
        var folder = Directory.CreateTempSubdirectory("rl-own-").FullName;
        File.WriteAllText(Path.Combine(folder, "Uninstall.exe"), "x");
        RunNow(folder);
        Assert.False(Directory.Exists(folder));
    }
}
