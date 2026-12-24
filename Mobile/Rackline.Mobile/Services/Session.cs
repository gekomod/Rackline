using Rackline.Mobile.Client;

namespace Rackline.Mobile.Services;

/// <summary>
/// The signed-in state: server address and e-mail in Preferences, the token in SecureStorage (never the password),
/// and the last summary the pages share.
/// </summary>
public sealed class Session(RacklineApi api)
{
    private const string TokenKey = "rackline.token";
    private const string ServerKey = "rackline.server";
    private const string EmailKey = "rackline.email";
    private const string PinPrefix = "rackline.pin.";

    private static string PinKey(Uri server) => PinPrefix + server.GetLeftPart(UriPartial.Authority).ToLowerInvariant();

    /// <summary>The certificate fingerprint the user confirmed for this server, if any.</summary>
    public static string? PinFor(Uri server) => Preferences.Get(PinKey(server), (string?)null);

    /// <summary>The user compared the fingerprint with `rackline-server id` and trusts it.</summary>
    public static void Trust(string server, string fingerprint) => Preferences.Set(PinKey(new Uri(ServerAddress.Normalize(server))), fingerprint);

    public RacklineApi Api { get; } = api;
    public WebSummary? Last { get; private set; }
    public DateTime? LastTime { get; private set; }
    /// <summary>A message for the sign-in page (e.g. "session expired"), shown once.</summary>
    public string? Notice { get; set; }

    public event Action? Changed;

    /// <summary>"Anna Kowalczyk" → "AK" for the avatar.</summary>
    public string Initials
    {
        get
        {
            var name = Last?.User ?? SavedEmail;
            var parts = name.Split([' ', '.', '@'], StringSplitOptions.RemoveEmptyEntries);
            return parts.Length switch
            {
                0 => "?",
                1 => parts[0][..Math.Min(2, parts[0].Length)].ToUpperInvariant(),
                _ => $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[1][0])}",
            };
        }
    }

    /// <summary>The avatar menu: who is signed in, to which server, and signing out.</summary>
    public async Task AccountAsync()
    {
        var title = $"{Last?.User ?? SavedEmail}\n{SavedServer}";
        var choice = await Shell.Current.DisplayActionSheetAsync(title, Strings.Get("Cancel"), Strings.Get("SignOut"));
        if (choice == Strings.Get("SignOut")) await SignOutAsync();
    }

    public string SavedServer => Preferences.Get(ServerKey, ServerAddress.Default);
    public string SavedEmail => Preferences.Get(EmailKey, "");

    /// <summary>True when a saved token still works (or the server cannot be reached right now: the dashboard retries).</summary>
    public async Task<bool> RestoreAsync()
    {
        var token = await SafeGetToken();
        if (string.IsNullOrEmpty(token)) return false;
        Api.BaseAddress = new Uri(SavedServer);
        Api.Token = token;
        try
        {
            await RefreshAsync();
            return true;
        }
        catch (SessionExpiredException) { await ClearAsync(); return false; }
        catch (ApiException) { return true; }
    }

    /// <param name="signedIn">Called once the server has accepted the password, before the devices are loaded.</param>
    public async Task SignInAsync(string server, string email, string password, Action? signedIn = null)
    {
        var address = ServerAddress.Normalize(server);   // ArgumentException with a message for the user
        Api.BaseAddress = new Uri(address);
        var r = await Api.LoginAsync(email.Trim(), password);
        Preferences.Set(ServerKey, address);
        Preferences.Set(EmailKey, email.Trim());
        await SecureStorage.SetAsync(TokenKey, r.Token);
        Last = null;
        signedIn?.Invoke();
        // Signed in already: a failed first load is the dashboard's to report and retry, not a failed sign-in.
        try { await RefreshAsync(); }
        catch (ApiException ex) when (ex is not SessionExpiredException) { }
    }

    public async Task RefreshAsync()
    {
        Last = await Api.SummaryAsync();
        LastTime = DateTime.Now;
        Changed?.Invoke();
    }

    public async Task SignOutAsync()
    {
        await Api.LogoutAsync();
        await ClearAsync();
        await Shell.Current.GoToAsync("//login");
    }

    /// <summary>Runs a request of a page: an expired session goes back to sign-in; other errors come back as text.</summary>
    public async Task<string?> RunAsync(Func<Task> action)
    {
        try
        {
            await action();
            return null;
        }
        catch (SessionExpiredException ex)
        {
            await ClearAsync();
            Notice = ex.Message;
            await Shell.Current.GoToAsync("//login");
            return null;
        }
        catch (ApiException ex) { return ex.Status == 403 && ex.Message.Length == 0 ? Strings.Get("NoPermission") : ex.Message; }
    }

    private async Task ClearAsync()
    {
        SecureStorage.Remove(TokenKey);
        Api.Token = null;
        Last = null;
        LastTime = null;
        await Task.CompletedTask;
    }

    private static async Task<string?> SafeGetToken()
    {
        try { return await SecureStorage.GetAsync(TokenKey); }
        catch (Exception) { return null; }   // a keystore reset after a backup restore: sign in again
    }
}
