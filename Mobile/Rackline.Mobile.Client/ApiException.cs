using System.Globalization;

namespace Rackline.Mobile.Client;

/// <summary>A request that failed; <see cref="Exception.Message"/> is ready to show to the user.</summary>
public class ApiException(string message, int? status = null, string? reason = null) : Exception(message)
{
    public int? Status { get; } = status;
    /// <summary>The server's machine-readable reason, e.g. "unverified".</summary>
    public string? Reason { get; } = reason;

    private static readonly Dictionary<string, (string Pl, string En)> Texts = new()
    {
        ["deviceAddress"] = ("Podaj adres IP lub nazwę DNS (bez spacji).", "Enter an IP address or DNS name (no spaces)."),
        ["gone"] = ("Tego urządzenia nie ma już na serwerze.", "This device is no longer on the server."),
        ["conflict"] = ("Ktoś zmienił to urządzenie w międzyczasie. Otwórz edycję ponownie.", "Someone changed this device in the meantime. Open the editor again."),
        ["connection"] = ("Nie można połączyć się z serwerem. Sprawdź adres i połączenie z siecią.", "Cannot reach the server. Check the address and your network connection."),
        ["timeout"] = ("Serwer nie odpowiedział na czas. Spróbuj ponownie.", "The server did not answer in time. Try again."),
        ["server"] = ("Serwer zwrócił błąd {0}. Spróbuj ponownie za chwilę.", "The server returned error {0}. Try again in a moment."),
        ["format"] = ("Nieoczekiwana odpowiedź serwera. Czy to na pewno adres Rackline Server?", "Unexpected server response. Is this a Rackline Server address?"),
        ["expired"] = ("Sesja wygasła — zaloguj się ponownie.", "Your session has expired — please sign in again."),
        ["certificate"] = ("Serwer przedstawił certyfikat, którego telefon nie zna. Porównaj odcisk z wynikiem polecenia rackline-server id.", "The server presented a certificate the phone does not know. Compare the fingerprint with the output of rackline-server id."),
        ["cleartext"] = ("Bez szyfrowania (http://) można łączyć się tylko z serwerem w sieci lokalnej. Użyj https://.", "Unencrypted (http://) connections are allowed only to a server in the local network. Use https://."),
        ["address"] = ("Podaj poprawny adres serwera, np. https://cloud.rackline.pl.", "Enter a valid server address, e.g. https://cloud.rackline.pl."),
    };

    /// <summary>A general message in the phone's language (Polish or English).</summary>
    public static string Text(string key, params object[] args)
    {
        var (pl, en) = Texts[key];
        var t = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "pl" ? pl : en;
        return args.Length == 0 ? t : string.Format(CultureInfo.CurrentCulture, t, args);
    }
}

/// <summary>The token is no longer accepted: the app goes back to the sign-in page.</summary>
public sealed class SessionExpiredException(string message) : ApiException(message, 401);
