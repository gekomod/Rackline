using System.Globalization;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.ViewModels;

public sealed record ChannelRow(string Name, bool Enabled, string Summary, bool Configured)
{
    public StatusKind Kind => !Enabled ? StatusKind.Muted : Configured ? StatusKind.Ok : StatusKind.Warn;
    public string State => !Enabled ? L.T("Wyłączony") : Configured ? L.T("Włączony") : L.T("Do uzupełnienia");
}

public sealed record NotifyLogRow(string Time, string Channel, StatusKind Kind, string Text);
public sealed record ThresholdRow(string Scope, string Values, object? Target);

/// <summary>Ustawienia → Powiadomienia and Progi alertów (part of the settings page).</summary>
public sealed partial class SettingsViewModel
{
    private NotificationSettings N => Db.Settings.Notify;
    private const string Keep = FormDialogViewModel.KeepDialog;
    private const string SecretHint = "zapisane — pozostaw puste, aby nie zmieniać";

    // ── Background work ──
    public bool CloseToTray { get => Db.Settings.CloseToTray; set { Db.Settings.CloseToTray = value; Store.Save(); OnPropertyChanged(); } }
    public bool StartWithWindows
    {
        get => Db.Settings.StartWithWindows;
        set { Db.Settings.StartWithWindows = value; Store.Save(); if (!App.CustomDataFolder) TrayIcon.ApplyAutostart(value); OnPropertyChanged(); OnPropertyChanged(nameof(AutostartInfo)); }
    }
    public string AutostartInfo => TrayIcon.MachineAutostart()
        ? (StartWithWindows ? L.T("Autostart ustawiony przez instalator (dla wszystkich użytkowników) — Rackline startuje w zasobniku.") : L.T("Instalator ustawił autostart dla wszystkich użytkowników; po wyłączeniu Rackline zamknie się zaraz po starcie Windows."))
        : StartWithWindows ? L.T("Rackline uruchomi się w zasobniku po zalogowaniu do Windows.") : L.T("Rackline nie uruchamia się automatycznie.");

    // ── Channels ──
    public IReadOnlyList<ChannelRow> Channels => new[]
    {
        new ChannelRow("Windows", N.WindowsEnabled, L.T("powiadomienia systemowe z ikony w zasobniku"), true),
        new ChannelRow("E-mail", N.EmailEnabled, N.SmtpHost.Length > 0 ? $"{N.SmtpHost}:{N.SmtpPort} ({N.SmtpSecurity}) → {N.EmailTo}" : L.T("serwer SMTP nieskonfigurowany"),
            N.SmtpHost.Length > 0 && N.EmailTo.Contains('@')),
        new ChannelRow("Telegram", N.TelegramEnabled, N.TelegramChatId.Length > 0 ? L.T($"bot · czat {N.TelegramChatId}") : L.T("token bota i Chat ID nieskonfigurowane"),
            N.TelegramTokenEnc != null && N.TelegramChatId.Length > 0),
        new ChannelRow("Discord", N.DiscordEnabled, N.DiscordWebhookEnc != null ? L.T("webhook kanału zapisany") : L.T("webhook nieskonfigurowany"), N.DiscordWebhookEnc != null),
        new ChannelRow("Slack", N.SlackEnabled, N.SlackWebhookEnc != null ? L.T("webhook kanału zapisany") : L.T("webhook nieskonfigurowany"), N.SlackWebhookEnc != null),
        new ChannelRow("Microsoft Teams", N.TeamsEnabled, N.TeamsWebhookEnc != null ? L.T("webhook kanału zapisany (Workflows)") : L.T("webhook nieskonfigurowany"), N.TeamsWebhookEnc != null),
        new ChannelRow(TicketsChannel, T.Enabled, TicketSummary, T.Email.Contains('@') || T.WebhookUrlEnc != null || Db.Clients.Any(c => c.TicketEmail.Contains('@'))),
        new ChannelRow("Webhook", N.WebhookEnabled, N.WebhookUrlEnc != null ? L.T($"każde zdarzenie osobno · {WebhookFormatLabel(N.WebhookFormat)}") : L.T("adres nieskonfigurowany"), N.WebhookUrlEnc != null),
    };

    private TicketSettings T => Db.Settings.Tickets;
    private const string TicketsChannel = "Zgłoszenia (helpdesk)";
    private string TicketSummary
    {
        get
        {
            var target = new List<string>();
            if (T.Email.Contains('@')) target.Add(T.Email);
            if (T.WebhookUrlEnc != null) target.Add(L.T("webhook"));
            var own = Db.Clients.Count(c => c.TicketEmail.Contains('@'));
            if (own > 0) target.Add(L.T($"własny adres: {own} {Fmt.Pl(own, "klient", "klientów", "klientów")}"));
            if (target.Count == 0) return L.T("adres helpdesku nieskonfigurowany");
            return string.Join(", ", target) + " · " + (T.MinSeverity == "Warn" ? L.T("ostrzeżenia i awarie") : L.T("awarie")) + L.T($" trwające ≥ {T.DelayMinutes} min");
        }
    }

    private const string FmtRackline = "Rackline (JSON, wszystkie pola)", FmtText = "Tekst — {\"text\": …} (Mattermost, Rocket.Chat, Google Chat)", FmtCustom = "Własny szablon";
    private static string WebhookFormatLabel(string f) => f switch { NotifyFormats.FormatText => L.T("format tekstowy"), NotifyFormats.FormatCustom => L.T("własny szablon"), _ => L.T("JSON Rackline") };

    public string RulesText =>
        L.T($"Wysyłane: {N.MinSeverity switch { "Down" => L.T("tylko awarie"), "Info" => L.T("wszystkie alerty"), _ => L.T("ostrzeżenia i awarie") }}") +
        (N.NotifyResolved ? L.T(" · także rozwiązanie problemu") : "") +
        (N.QuietEnabled ? L.T($" · cisza nocna {N.QuietFrom}–{N.QuietTo}{(N.QuietAllowCritical ? L.T(" (awarie przechodzą)") : "")}") : "") +
        (N.PausedUntil > DateTime.Now ? L.T($" · WSTRZYMANE do {N.PausedUntil:HH:mm}") : "");

    public IReadOnlyList<NotifyLogRow> NotifyLog => Hub.Notifier.Log
        .Select(l => new NotifyLogRow(l.Time.ToString("dd.MM HH:mm:ss"), l.Channel, l.Ok ? StatusKind.Ok : StatusKind.Down, l.Text)).ToList();

    private RelayCommand? _configure, _test, _toggle, _rules, _editGlobal, _editClient;
    public RelayCommand ConfigureChannelCommand => _configure ??= new RelayCommand(p => { if (p is ChannelRow r) Configure(r.Name); }, _ => Shell.IsAdmin);
    public RelayCommand TestChannelCommand => _test ??= new RelayCommand(async p => { if (p is ChannelRow r) await Test(r.Name); });
    public RelayCommand ToggleChannelCommand => _toggle ??= new RelayCommand(p => { if (p is ChannelRow r) Toggle(r.Name); }, _ => Shell.IsAdmin);
    public RelayCommand EditRulesCommand => _rules ??= new RelayCommand(EditRules, () => Shell.IsAdmin);
    public RelayCommand EditGlobalThresholdsCommand => _editGlobal ??= new RelayCommand(() => EditThresholds(null), () => Shell.IsAdmin);
    public RelayCommand EditClientThresholdsCommand => _editClient ??= new RelayCommand(p => { if (p is ThresholdRow { Target: Client c }) EditThresholds(c); }, _ => Shell.IsAdmin);

    private void RaiseNotify()
    {
        foreach (var p in new[] { nameof(Channels), nameof(RulesText), nameof(NotifyLog), nameof(ThresholdRows), nameof(GlobalThresholdText) }) OnPropertyChanged(p);
    }

    private void Toggle(string name)
    {
        switch (name)
        {
            case "Windows": N.WindowsEnabled = !N.WindowsEnabled; break;
            case "E-mail": N.EmailEnabled = !N.EmailEnabled; break;
            case "Telegram": N.TelegramEnabled = !N.TelegramEnabled; break;
            case "Discord": N.DiscordEnabled = !N.DiscordEnabled; break;
            case "Slack": N.SlackEnabled = !N.SlackEnabled; break;
            case "Microsoft Teams": N.TeamsEnabled = !N.TeamsEnabled; break;
            case "Webhook": N.WebhookEnabled = !N.WebhookEnabled; break;
            case TicketsChannel: T.Enabled = !T.Enabled; break;
        }
        Store.Save();
        RaiseNotify();
    }

    private async Task Test(string name)
    {
        Shell.ShowToast(L.T($"Wysyłanie testu: {name}…"));
        var error = name == TicketsChannel ? await Hub.Tickets.TestAsync() : await Hub.Notifier.TestAsync(name);
        Shell.ShowToast(error == null ? L.T($"{name}: wiadomość testowa wysłana") : $"{name}: {error}", error != null);
        RaiseNotify();
    }

    private void Configure(string name)
    {
        FormField F(string key, string label, string value = "", string placeholder = "") => new() { Key = key, Label = L.T(label), Value = value, Placeholder = L.T(placeholder) };
        FormField Secret(string key, string label, bool stored, string hint) => new() { Key = key, Label = L.T(label), IsSecret = true, Placeholder = L.T(stored ? SecretHint : hint) };
        switch (name)
        {
            case "E-mail":
                Shell.ShowDialog(new FormDialogViewModel(Shell, L.T("Powiadomienia e-mail"), L.T("Serwer SMTP, przez który Rackline wysyła alerty. Gmail / Microsoft 365: użyj hasła aplikacji."), L.T("Zapisz i włącz"),
                    new[]
                    {
                        F("host", "Serwer SMTP", N.SmtpHost, "np. smtp.gmail.com"),
                        F("port", "Port", N.SmtpPort.ToString()),
                        new FormField { Key = "sec", Label = L.T("Zabezpieczenie"), Options = new[] { "STARTTLS", "SSL", "Brak" }.OrderBy(x => x != N.SmtpSecurity).ToList() },
                        F("user", "Użytkownik (login SMTP)", N.SmtpUser, "np. alerty@firma.pl"),
                        Secret("pass", "Hasło SMTP", N.SmtpPasswordEnc != null, "hasło lub hasło aplikacji"),
                        F("from", "Nadawca (puste = użytkownik)", N.EmailFrom),
                        F("to", "Adresaci (po przecinku)", N.EmailTo, "np. admin@firma.pl, serwis@firma.pl"),
                    },
                    v =>
                    {
                        if (v["host"].Length == 0) return L.T("Podaj serwer SMTP.");
                        if (!int.TryParse(v["port"], out var port) || port is < 1 or > 65535) return L.T("Nieprawidłowy port.");
                        if (!v["to"].Contains('@')) return L.T("Podaj co najmniej jednego adresata.");
                        if (v["from"].Length == 0 && !v["user"].Contains('@')) return L.T("Podaj adres nadawcy.");
                        N.SmtpHost = v["host"]; N.SmtpPort = port; N.SmtpSecurity = v["sec"]; N.SmtpUser = v["user"];
                        if (v["pass"].Length > 0) N.SmtpPasswordEnc = Secrets.Protect(v["pass"]);
                        N.EmailFrom = v["from"]; N.EmailTo = v["to"]; N.EmailEnabled = true;
                        Store.Save(); RaiseNotify();
                        return null;
                    }));
                break;
            case "Telegram":
                Shell.ShowDialog(new FormDialogViewModel(Shell, L.T("Powiadomienia Telegram"),
                    L.T("Utwórz bota u @BotFather (/newbot) i skopiuj token. Napisz do bota (lub dodaj go do grupy), a Chat ID odczytasz z https://api.telegram.org/bot<token>/getUpdates."), L.T("Zapisz i włącz"),
                    new[] { Secret("token", "Token bota", N.TelegramTokenEnc != null, "np. 123456:ABC-DEF…"), F("chat", "Chat ID", N.TelegramChatId, "np. 123456789 lub -100… dla grupy") },
                    v =>
                    {
                        if (v["token"].Length == 0 && N.TelegramTokenEnc == null) return L.T("Podaj token bota.");
                        if (v["token"].Length > 0 && !v["token"].Contains(':')) return L.T("Token ma postać 123456:ABC…");
                        if (!long.TryParse(v["chat"], out _)) return L.T("Chat ID to liczba (dla grup ujemna).");
                        if (v["token"].Length > 0) N.TelegramTokenEnc = Secrets.Protect(v["token"]);
                        N.TelegramChatId = v["chat"]; N.TelegramEnabled = true;
                        Store.Save(); RaiseNotify();
                        return null;
                    }));
                break;
            case "Discord":
                Shell.ShowDialog(new FormDialogViewModel(Shell, L.T("Powiadomienia Discord"), L.T("Ustawienia kanału → Integracje → Webhooki → Nowy webhook → Kopiuj adres URL."), L.T("Zapisz i włącz"),
                    new[] { Secret("url", "Adres webhooka", N.DiscordWebhookEnc != null, "https://discord.com/api/webhooks/…") },
                    v =>
                    {
                        if (v["url"].Length == 0 && N.DiscordWebhookEnc == null) return L.T("Podaj adres webhooka.");
                        if (v["url"].Length > 0 && !v["url"].StartsWith("https://discord")) return L.T("To nie wygląda na adres webhooka Discord.");
                        if (v["url"].Length > 0) N.DiscordWebhookEnc = Secrets.Protect(v["url"]);
                        N.DiscordEnabled = true;
                        Store.Save(); RaiseNotify();
                        return null;
                    }));
                break;
            case "Slack":
                Shell.ShowDialog(new FormDialogViewModel(Shell, L.T("Powiadomienia Slack"),
                    L.T("api.slack.com/apps → Create New App → Incoming Webhooks → włącz → Add New Webhook to Workspace → wybierz kanał → skopiuj adres."), L.T("Zapisz i włącz"),
                    new[] { Secret("url", "Adres webhooka", N.SlackWebhookEnc != null, "https://hooks.slack.com/services/…") },
                    v =>
                    {
                        if (v["url"].Length == 0 && N.SlackWebhookEnc == null) return L.T("Podaj adres webhooka.");
                        if (v["url"].Length > 0 && !v["url"].StartsWith("https://hooks.slack.com/")) return L.T("To nie wygląda na adres webhooka Slack (https://hooks.slack.com/…).");
                        if (v["url"].Length > 0) N.SlackWebhookEnc = Secrets.Protect(v["url"]);
                        N.SlackEnabled = true;
                        Store.Save(); RaiseNotify();
                        return null;
                    }));
                break;
            case "Microsoft Teams":
                Shell.ShowDialog(new FormDialogViewModel(Shell, L.T("Powiadomienia Microsoft Teams"),
                    L.T("W kanale Teams: ••• → Workflows → „Wyślij alerty webhook do kanału” (Post to a channel when a webhook request is received) → skopiuj adres. Stare łączniki Office 365 (Incoming Webhook) zostały wyłączone przez Microsoft."), L.T("Zapisz i włącz"),
                    new[] { Secret("url", "Adres webhooka Workflows", N.TeamsWebhookEnc != null, "https://….logic.azure.com/… lub https://….powerplatform.com/…") },
                    v =>
                    {
                        if (v["url"].Length == 0 && N.TeamsWebhookEnc == null) return L.T("Podaj adres webhooka.");
                        if (v["url"].Length > 0 && !v["url"].StartsWith("https://")) return L.T("Adres webhooka zaczyna się od https://");
                        if (v["url"].Length > 0) N.TeamsWebhookEnc = Secrets.Protect(v["url"]);
                        N.TeamsEnabled = true;
                        Store.Save(); RaiseNotify();
                        return null;
                    }));
                break;
            case "Webhook":
                ConfigureWebhook();
                break;
            case TicketsChannel:
                ConfigureTickets();
                break;
            default:
                Toggle(name);
                break;
        }
    }

    private void ConfigureTickets()
    {
        const string sevDown = "Tylko awarie", sevWarn = "Ostrzeżenia i awarie", yes = "Tak", no = "Nie";
        Shell.ShowDialog(new FormDialogViewModel(Shell, L.T("Zgłoszenia w helpdesku"),
            L.T("Problem trwający dłużej niż podany czas otwiera zgłoszenie: e-mail na adres, z którego helpdesk tworzy zgłoszenia (HaloPSA, Freshdesk, Zendesk, Jira Service Management, osTicket, Autotask, ConnectWise…). Po rozwiązaniu Rackline wysyła odpowiedź w tym samym wątku. Wysyłka przez serwer SMTP z kanału E-mail. Klient może mieć własny adres (Klienci → Edytuj)."), L.T("Zapisz i włącz"),
            new[]
            {
                new FormField { Key = "email", Label = L.T("Adres helpdesku"), Value = T.Email, Placeholder = L.T("np. support@firma.halopsa.com") },
                new FormField { Key = "sev", Label = L.T("Zgłaszaj"), Options = (T.MinSeverity == "Warn" ? new[] { sevWarn, sevDown } : new[] { sevDown, sevWarn }) },
                new FormField { Key = "delay", Label = L.T("Gdy problem trwa co najmniej (min)"), Value = T.DelayMinutes.ToString() },
                new FormField { Key = "close", Label = L.T("Wysyłaj zamknięcie po rozwiązaniu"), Options = T.CloseOnResolve ? new[] { yes, no } : new[] { no, yes } },
                new FormField { Key = "hook", Label = L.T("Webhook zgłoszeń (opcjonalnie, JSON: ticket_open / ticket_close)"), IsSecret = true,
                    Placeholder = T.WebhookUrlEnc != null ? L.T("zapisany — wpisz „-”, aby usunąć") : "https://…" },
            },
            v =>
            {
                var email = v["email"].Trim();
                if (email.Length > 0 && (!email.Contains('@') || email.Contains(' '))) return L.T("Nieprawidłowy adres e-mail helpdesku.");
                if (!int.TryParse(v["delay"], out var delay) || delay is < 0 or > 1440) return L.T("Czas podaj w minutach (0–1440).");
                var hook = v["hook"].Trim();
                if (hook.Length > 0 && hook != "-" && (!Uri.TryCreate(hook, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http"))) return L.T("Adres musi zaczynać się od https:// (albo http:// w sieci lokalnej).");
                var hasHook = hook == "-" ? false : hook.Length > 0 || T.WebhookUrlEnc != null;
                if (email.Length == 0 && !hasHook && !Db.Clients.Any(c => c.TicketEmail.Contains('@'))) return L.T("Podaj adres helpdesku albo webhook.");
                if (email.Length > 0 && N.SmtpHost.Length == 0) return L.T("Najpierw skonfiguruj serwer SMTP w kanale E-mail.");
                T.Email = email;
                T.MinSeverity = v["sev"] == sevWarn ? "Warn" : "Down";
                T.DelayMinutes = delay;
                T.CloseOnResolve = v["close"] == yes;
                if (hook == "-") T.WebhookUrlEnc = null;
                else if (hook.Length > 0) T.WebhookUrlEnc = Secrets.Protect(hook);
                T.Enabled = true;
                Store.Save(); RaiseNotify();
                return null;
            }));
    }

    private void ConfigureWebhook()
    {
        var current = N.WebhookFormat switch { NotifyFormats.FormatText => FmtText, NotifyFormats.FormatCustom => FmtCustom, _ => FmtRackline };
        var fields = string.Join(" ", NotifyFormats.Placeholders.Select(p => "{{" + p + "}}"));
        Shell.ShowDialog(new FormDialogViewModel(Shell, L.T("Webhook"),
            L.T($"Rackline wysyła POST z JSON-em osobno dla każdego alertu i jego rozwiązania (event: alert / resolved, ten sam alert_id) — do n8n, Make, Zapier, Home Assistant, systemu zgłoszeń albo własnego skryptu. Pola szablonu: {fields}. Wartości są już przygotowane do wstawienia w cudzysłów."), L.T("Zapisz i włącz"),
            new[]
            {
                new FormField { Key = "url", Label = L.T("Adres (URL)"), IsSecret = true, Placeholder = N.WebhookUrlEnc != null ? L.T(SecretHint) : "https://…" },
                new FormField { Key = "header", Label = L.T("Dodatkowy nagłówek (opcjonalnie)"), IsSecret = true, Placeholder = N.WebhookHeaderEnc != null ? L.T("zapisany — wpisz „-”, aby usunąć") : L.T("np. Authorization: Bearer abc123") },
                new FormField { Key = "fmt", Label = L.T("Format"), Options = new[] { FmtRackline, FmtText, FmtCustom }.OrderBy(x => x != current).ToList() },
                new FormField { Key = "tpl", Label = L.T("Własny szablon JSON (dla „Własny szablon”)"), IsMultiline = true,
                    Value = N.WebhookTemplate.Length > 0 ? N.WebhookTemplate : NotifyFormats.RacklineTemplate },
            },
            v =>
            {
                var url = v["url"].Trim();
                if (url.Length == 0 && N.WebhookUrlEnc == null) return L.T("Podaj adres webhooka.");
                if (url.Length > 0 && (!Uri.TryCreate(url, UriKind.Absolute, out var u) || u.Scheme is not ("https" or "http"))) return L.T("Adres musi zaczynać się od https:// (albo http:// w sieci lokalnej).");
                var header = v["header"].Trim();
                if (header.Length > 0 && header != "-" && NotifyFormats.Header(header) == null) return L.T("Nagłówek ma postać Nazwa: wartość, np. Authorization: Bearer abc123");
                var format = v["fmt"] == FmtText ? NotifyFormats.FormatText : v["fmt"] == FmtCustom ? NotifyFormats.FormatCustom : NotifyFormats.FormatRackline;
                if (format == NotifyFormats.FormatCustom && NotifyFormats.Validate(v["tpl"]) is { } err) return err;
                if (url.Length > 0) N.WebhookUrlEnc = Secrets.Protect(url);
                if (header == "-") N.WebhookHeaderEnc = null;
                else if (header.Length > 0) N.WebhookHeaderEnc = Secrets.Protect(header);
                N.WebhookFormat = format;
                if (format == NotifyFormats.FormatCustom) N.WebhookTemplate = v["tpl"];
                N.WebhookEnabled = true;
                Store.Save(); RaiseNotify();
                return null;
            }));
    }

    private void EditRules()
    {
        const string sevDown = "Tylko awarie", sevWarn = "Ostrzeżenia i awarie", sevInfo = "Wszystkie (także informacje)";
        var sev = N.MinSeverity switch { "Down" => sevDown, "Info" => sevInfo, _ => sevWarn };
        Shell.ShowDialog(new FormDialogViewModel(Shell, L.T("Zasady powiadomień"), L.T("Kiedy wysyłać alerty poza aplikację. Alerty z ~20 s są łączone w jedną wiadomość."), L.T("Zapisz"),
            new[]
            {
                new FormField { Key = "sev", Label = L.T("Wysyłaj"), Options = new[] { sevWarn, sevDown, sevInfo }.OrderBy(x => x != sev).ToList() },
                new FormField { Key = "res", Label = L.T("Powiadamiaj o rozwiązaniu problemu"), Options = N.NotifyResolved ? new[] { "Tak", "Nie" } : new[] { "Nie", "Tak" } },
                new FormField { Key = "quiet", Label = L.T("Cisza nocna"), Options = N.QuietEnabled ? new[] { "Włączona", "Wyłączona" } : new[] { "Wyłączona", "Włączona" } },
                new FormField { Key = "from", Label = L.T("Cisza od (GG:MM)"), Value = N.QuietFrom },
                new FormField { Key = "to", Label = L.T("Cisza do (GG:MM)"), Value = N.QuietTo },
                new FormField { Key = "crit", Label = L.T("Awarie w czasie ciszy"), Options = N.QuietAllowCritical ? new[] { "Wysyłaj mimo ciszy", "Wstrzymaj" } : new[] { "Wstrzymaj", "Wysyłaj mimo ciszy" } },
            },
            v =>
            {
                if (!TimeSpan.TryParseExact(v["from"], "hh\\:mm", CultureInfo.InvariantCulture, out _) || !TimeSpan.TryParseExact(v["to"], "hh\\:mm", CultureInfo.InvariantCulture, out _))
                    return L.T("Godziny podaj w formacie GG:MM, np. 22:00.");
                N.MinSeverity = v["sev"] == sevDown ? "Down" : v["sev"] == sevInfo ? "Info" : "Warn";
                N.NotifyResolved = v["res"] == "Tak";
                N.QuietEnabled = v["quiet"] == "Włączona";
                N.QuietFrom = v["from"]; N.QuietTo = v["to"];
                N.QuietAllowCritical = v["crit"] == "Wysyłaj mimo ciszy";
                Store.Save(); RaiseNotify();
                return null;
            }));
    }

    // ── Thresholds ──

    private static string Fmt1(double? v, string unit, bool inherit) => v switch
    {
        null => inherit ? L.T("domyślnie") : "—",
        0 => L.T("wyłączone"),
        { } x => $"{x:0.#}{unit}",
    };

    public static string Describe(AlertThresholds t, bool inherit) =>
        L.T($"CPU {Fmt1(t.Cpu, " %", inherit)} · RAM {Fmt1(t.Memory, " %", inherit)} · dysk {Fmt1(t.Disk, " %", inherit)} · temperatura {Fmt1(t.Temperature, " °C", inherit)} · WAN {Fmt1(t.WanMbps, " Mb/s", inherit)}");

    public string GlobalThresholdText => Describe(Db.Settings.Thresholds, false);

    public IReadOnlyList<ThresholdRow> ThresholdRows =>
        Db.Clients.Select(c => new ThresholdRow(L.T($"Klient: {c.Name}"), c.Thresholds is { IsEmpty: false } t ? Describe(t, true) : L.T("jak globalne"), c))
            .Concat(Db.Devices.Where(d => !d.IsDemo && d.Thresholds is { IsEmpty: false })
                .Select(d => new ThresholdRow(L.T($"Urządzenie: {d.Host}"), Describe(d.Thresholds!, true) + L.T(" (zmiana w edycji urządzenia)"), null)))
            .ToList();

    private static string Field(double? v) => v?.ToString("0.#", CultureInfo.InvariantCulture) ?? "";

    /// <summary>Parses a threshold field: "" = inherit (null), "0" = off, number = limit.</summary>
    public static bool TryThreshold(string text, double max, out double? value)
    {
        value = null;
        text = text.Trim().Replace(',', '.');
        if (text.Length == 0) return true;
        if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || v < 0 || v > max) return false;
        value = v;
        return true;
    }

    private void EditThresholds(Client? client)
    {
        var t = client == null ? Db.Settings.Thresholds : client.Thresholds ?? new AlertThresholds();
        var hint = client == null ? L.T("0 = wyłączone") : L.T("puste = jak globalne, 0 = wyłączone");
        Shell.ShowDialog(new FormDialogViewModel(Shell, client == null ? L.T("Progi alertów — globalne") : L.T($"Progi alertów — {client.Name}"),
            client == null ? L.T("Obowiązują dla wszystkich urządzeń, chyba że klient lub urządzenie ma własne.") : L.T("Dotyczą wszystkich urządzeń tego klienta (urządzenie może mieć własne w edycji)."), L.T("Zapisz"),
            new[]
            {
                new FormField { Key = "cpu", Label = L.T("Obciążenie CPU (%)"), Value = Field(t.Cpu), Placeholder = hint },
                new FormField { Key = "mem", Label = L.T("Użycie pamięci RAM (%)"), Value = Field(t.Memory), Placeholder = hint },
                new FormField { Key = "disk", Label = L.T("Zajętość dysku (%) — serwery przez SSH"), Value = Field(t.Disk), Placeholder = hint },
                new FormField { Key = "temp", Label = L.T("Temperatura (°C)"), Value = Field(t.Temperature), Placeholder = hint },
                new FormField { Key = "wan", Label = L.T("Ruch WAN — pobieranie (Mb/s)"), Value = Field(t.WanMbps), Placeholder = hint },
            },
            v =>
            {
                if (!TryThreshold(v["cpu"], 100, out var cpu) || !TryThreshold(v["mem"], 100, out var mem) || !TryThreshold(v["disk"], 100, out var disk)
                    || !TryThreshold(v["temp"], 150, out var temp) || !TryThreshold(v["wan"], 100000, out var wan))
                    return L.T("Podaj liczby (procenty 0–100, temperatura 0–150 °C).");
                var n = new AlertThresholds { Cpu = cpu, Memory = mem, Disk = disk, Temperature = temp, WanMbps = wan };
                if (client == null)
                {
                    // Global: an empty field means "off".
                    n.Cpu ??= 0; n.Memory ??= 0; n.Disk ??= 0; n.Temperature ??= 0; n.WanMbps ??= 0;
                    Db.Settings.Thresholds = n;
                }
                else client.Thresholds = n.IsEmpty ? null : n;
                Store.Save(); RaiseNotify();
                Shell.ShowToast(L.T("Progi zapisane — zostaną użyte przy najbliższym odczycie."));
                return null;
            }));
    }
}
