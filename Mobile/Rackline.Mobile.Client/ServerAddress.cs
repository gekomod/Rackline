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
    public static bool IsCloud(Uri uri) => string.Equals(uri.Host, CloudHost, StringComparison.OrdinalIgnoreCase);

    /// <summary>Loopback, private (10/8, 172.16/12, 192.168/16, fc00::/7), link-local, a single-label name ("nas") or *.local.</summary>
    public static bool IsLocal(Uri uri)
    {
        if (uri.IsLoopback) return true;
        if (System.Net.IPAddress.TryParse(uri.DnsSafeHost, out var ip))
        {
            if (ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6)
                return ip.IsIPv6LinkLocal || ip.IsIPv6UniqueLocal || ip.IsIPv6SiteLocal || (ip.IsIPv4MappedToIPv6 && IsLocal(new Uri("http://" + ip.MapToIPv4())));
            var b = ip.GetAddressBytes();
            return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
        }
        return !uri.Host.Contains('.') || uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase);
    }

    public static string Normalize(string input)
    {
        var s = (input ?? "").Trim();
        if (s.Length == 0) throw new ArgumentException(ApiException.Text("address"));
        if (!s.Contains("://")) s = "https://" + s;
        if (!Uri.TryCreate(s, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || uri.Host.Length == 0)
            throw new ArgumentException(ApiException.Text("address"));
        // The password and the token must not cross the internet in clear text: http only to a LAN address or name.
        if (uri.Scheme == Uri.UriSchemeHttp && !IsLocal(uri)) throw new ArgumentException(ApiException.Text("cleartext"));
        var b = new UriBuilder(uri);
        var portTyped = s.IndexOf(':', s.IndexOf("://", StringComparison.Ordinal) + 3) is var i && i > 0 && (s.IndexOf('/', s.IndexOf("://", StringComparison.Ordinal) + 3) is var slash && (slash < 0 || i < slash));
        if (!portTyped && uri.Scheme == Uri.UriSchemeHttps && !string.Equals(uri.Host, CloudHost, StringComparison.OrdinalIgnoreCase)) b.Port = ServerPort;
        return b.Uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }
}
