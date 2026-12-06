using Rackline.Services;

namespace Rackline.Server;

/// <summary>A start refused before anything listens (keys that do not open the data): one clear line and exit code 3,
/// so systemd (RestartPreventExitStatus=3), Docker and the Windows service manager stop instead of retrying.</summary>
public static class ServerStart
{
    public const int KeysRefused = 3;

    public static int Refuse(KeyStoreException ex, TextWriter error)
    {
        error.WriteLine("Rackline Server did not start: " + ex.Message);
        error.Flush();
        return KeysRefused;
    }
}
