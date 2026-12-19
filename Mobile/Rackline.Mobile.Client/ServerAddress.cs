namespace Rackline.Mobile.Client;

public static class ServerAddress
{
    public const string Default = "https://cloud.rackline.pl";
    /// <summary>Rackline Server's own port (ServerPaths.DefaultPort); the cloud answers on 443.</summary>
    public const int ServerPort = 8743;
    private const string CloudHost = "cloud.rackline.pl";

    /// <summary>
    /// "cloud.rackline.pl/ " → "https://cloud.rackline.pl"; "192.168.1.10" → "https://192.168.1.10:8743" (like the desktop app:
    /// without a port a Rackline Server is on 8743; type ":443" for one behind a proxy). Only http and https are accepted.
    /// </summary>
    public static string Normalize(string input)
    {
        var s = (input ?? "").Trim();
        if (s.Length == 0) throw new ArgumentException(ApiException.Text("address"));
        if (!s.Contains("://")) s = "https://" + s;
        if (!Uri.TryCreate(s, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || uri.Host.Length == 0)
            throw new ArgumentException(ApiException.Text("address"));
        var b = new UriBuilder(uri);
        var portTyped = s.IndexOf(':', s.IndexOf("://", StringComparison.Ordinal) + 3) is var i && i > 0 && (s.IndexOf('/', s.IndexOf("://", StringComparison.Ordinal) + 3) is var slash && (slash < 0 || i < slash));
        if (!portTyped && uri.Scheme == Uri.UriSchemeHttps && !string.Equals(uri.Host, CloudHost, StringComparison.OrdinalIgnoreCase)) b.Port = ServerPort;
        return b.Uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }
}
