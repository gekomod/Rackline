namespace Rackline.Mobile.Client;

public static class ServerAddress
{
    public const string Default = "https://cloud.rackline.pl";

    /// <summary>"cloud.rackline.pl/ " → "https://cloud.rackline.pl"; only http and https are accepted.</summary>
    public static string Normalize(string input)
    {
        var s = (input ?? "").Trim();
        if (s.Length == 0) throw new ArgumentException(ApiException.Text("address"));
        if (!s.Contains("://")) s = "https://" + s;
        if (!Uri.TryCreate(s, UriKind.Absolute, out var uri) || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) || uri.Host.Length == 0)
            throw new ArgumentException(ApiException.Text("address"));
        return uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }
}
