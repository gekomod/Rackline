using System.Globalization;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.ViewModels;

public sealed record ChannelRow(string Name, bool Enabled, string Summary, bool Configured)
{
    public StatusKind Kind => !Enabled ? StatusKind.Muted : Configured ? StatusKind.Ok : StatusKind.Warn;
    public string State => !Enabled ? "Wyłączony" : Configured ? "Włączony" : "Do uzupełnienia";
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
        ? (StartWithWindows ? "Autostart ustawiony przez instalator (dla wszystkich użytkowników) — Rackline startuje w zasobniku." : "Instalator ustawił autostart dla wszystkich użytkowników; po wyłączeniu Rackline zamknie się zaraz po starcie Windows.")
        : StartWithWindows ? "Rackline uruchomi się w zasobniku po zalogowaniu do Windows." : "Rackline nie uruchamia się automatycznie.";

    // ── Channels ──
    public IReadOnlyList<ChannelRow> Channels => new[]
    {
        new ChannelRow("Windows", N.WindowsEnabled, "powiadomienia systemowe z ikony w zasobniku", true),
        new ChannelRow("E-mail", N.EmailEnabled, N.SmtpHost.Length > 0 ? $"{N.SmtpHost}:{N.SmtpPort} ({N.SmtpSecurity}) → {N.EmailTo}" : "serwer SMTP nieskonfigurowany",
            N.SmtpHost.Length > 0 && N.EmailTo.Contains('@')),
        new ChannelRow("Telegram", N.TelegramEnabled, N.TelegramChatId.Length > 0 ? $"bot · czat {N.TelegramChatId}" : "token bota i Chat ID nieskonfigurowane",
            N.TelegramTokenEnc != null && N.TelegramChatId.Length > 0),
        new ChannelRow("Discord", N.DiscordEnabled, N.DiscordWebhookEnc != null ? "webhook kanału zapisany" : "webhook nieskonfigurowany", N.DiscordWebhookEnc != null),
    };

    public string RulesText =>
        $"Wysyłane: {N.MinSeverity switch { "Down" => "tylko awarie", "Info" => "wszystkie alerty", _ => "ostrzeżenia i awarie" }}" +
        (N.NotifyResolved ? " · także rozwiązanie problemu" : "") +
        (N.QuietEnabled ? $" · cisza nocna {N.QuietFrom}–{N.QuietTo}{(N.QuietAllowCritical ? " (awarie przechodzą)" : "")}" : "") +
        (N.PausedUntil > DateTime.Now ? $" · WSTRZYMANE do {N.PausedUntil:HH:mm}" : "");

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
        }
        Store.Save();
        RaiseNotify();
    }

    private async Task Test(string name)
    {
        Shell.ShowToast($"Wysyłanie testu: {name}…");
        var error = await Hub.Notifier.TestAsync(name);
        Shell.ShowToast(error == null ? $"{name}: wiadomość testowa wysłana" : $"{name}: {error}", error != null);
        RaiseNotify();
    }

    private void Configure(string name)
    {
        FormField F(string key, string label, string value = "", string placeholder = "") => new() { Key = key, Label = label, Value = value, Placeholder = placeholder };
        FormField Secret(string key, string label, bool stored, string hint) => new() { Key = key, Label = label, IsSecret = true, Placeholder = stored ? SecretHint : hint };
        switch (name)
        {
            case "E-mail":
                Shell.ShowDialog(new FormDialogViewModel(Shell, "Powiadomienia e-mail", "Serwer SMTP, przez który Rackline wysyła alerty. Gmail / Microsoft 365: użyj hasła aplikacji.", "Zapisz i włącz",
                    new[]
                    {
                        F("host", "Serwer SMTP", N.SmtpHost, "np. smtp.gmail.com"),
                        F("port", "Port", N.SmtpPort.ToString()),
                        new FormField { Key = "sec", Label = "Zabezpieczenie", Options = new[] { "STARTTLS", "SSL", "Brak" }.OrderBy(x => x != N.SmtpSecurity).ToList() },
                        F("user", "Użytkownik (login SMTP)", N.SmtpUser, "np. alerty@firma.pl"),
                        Secret("pass", "Hasło SMTP", N.SmtpPasswordEnc != null, "hasło lub hasło aplikacji"),
                        F("from", "Nadawca (puste = użytkownik)", N.EmailFrom),
                        F("to", "Adresaci (po przecinku)", N.EmailTo, "np. admin@firma.pl, serwis@firma.pl"),
                    },
                    v =>
                    {
                        if (v["host"].Length == 0) return "Podaj serwer SMTP.";
                        if (!int.TryParse(v["port"], out var port) || port is < 1 or > 65535) return "Nieprawidłowy port.";
                        if (!v["to"].Contains('@')) return "Podaj co najmniej jednego adresata.";
                        if (v["from"].Length == 0 && !v["user"].Contains('@')) return "Podaj adres nadawcy.";
                        N.SmtpHost = v["host"]; N.SmtpPort = port; N.SmtpSecurity = v["sec"]; N.SmtpUser = v["user"];
                        if (v["pass"].Length > 0) N.SmtpPasswordEnc = Secrets.Protect(v["pass"]);
                        N.EmailFrom = v["from"]; N.EmailTo = v["to"]; N.EmailEnabled = true;
                        Store.Save(); RaiseNotify();
                        return null;
                    }));
                break;
            case "Telegram":
                Shell.ShowDialog(new FormDialogViewModel(Shell, "Powiadomienia Telegram",
                    "Utwórz bota u @BotFather (/newbot) i skopiuj token. Napisz do bota (lub dodaj go do grupy), a Chat ID odczytasz z https://api.telegram.org/bot<token>/getUpdates.", "Zapisz i włącz",
                    new[] { Secret("token", "Token bota", N.TelegramTokenEnc != null, "np. 123456:ABC-DEF…"), F("chat", "Chat ID", N.TelegramChatId, "np. 123456789 lub -100… dla grupy") },
                    v =>
                    {
                        if (v["token"].Length == 0 && N.TelegramTokenEnc == null) return "Podaj token bota.";
                        if (v["token"].Length > 0 && !v["token"].Contains(':')) return "Token ma postać 123456:ABC…";
                        if (!long.TryParse(v["chat"], out _)) return "Chat ID to liczba (dla grup ujemna).";
                        if (v["token"].Length > 0) N.TelegramTokenEnc = Secrets.Protect(v["token"]);
                        N.TelegramChatId = v["chat"]; N.TelegramEnabled = true;
                        Store.Save(); RaiseNotify();
                        return null;
                    }));
                break;
            case "Discord":
                Shell.ShowDialog(new FormDialogViewModel(Shell, "Powiadomienia Discord", "Ustawienia kanału → Integracje → Webhooki → Nowy webhook → Kopiuj adres URL.", "Zapisz i włącz",
                    new[] { Secret("url", "Adres webhooka", N.DiscordWebhookEnc != null, "https://discord.com/api/webhooks/…") },
                    v =>
                    {
                        if (v["url"].Length == 0 && N.DiscordWebhookEnc == null) return "Podaj adres webhooka.";
                        if (v["url"].Length > 0 && !v["url"].StartsWith("https://discord")) return "To nie wygląda na adres webhooka Discord.";
                        if (v["url"].Length > 0) N.DiscordWebhookEnc = Secrets.Protect(v["url"]);
                        N.DiscordEnabled = true;
                        Store.Save(); RaiseNotify();
                        return null;
                    }));
                break;
            default:
                Toggle(name);
                break;
        }
    }

    private void EditRules()
    {
        const string sevDown = "Tylko awarie", sevWarn = "Ostrzeżenia i awarie", sevInfo = "Wszystkie (także informacje)";
        var sev = N.MinSeverity switch { "Down" => sevDown, "Info" => sevInfo, _ => sevWarn };
        Shell.ShowDialog(new FormDialogViewModel(Shell, "Zasady powiadomień", "Kiedy wysyłać alerty poza aplikację. Alerty z ~20 s są łączone w jedną wiadomość.", "Zapisz",
            new[]
            {
                new FormField { Key = "sev", Label = "Wysyłaj", Options = new[] { sevWarn, sevDown, sevInfo }.OrderBy(x => x != sev).ToList() },
                new FormField { Key = "res", Label = "Powiadamiaj o rozwiązaniu problemu", Options = N.NotifyResolved ? new[] { "Tak", "Nie" } : new[] { "Nie", "Tak" } },
                new FormField { Key = "quiet", Label = "Cisza nocna", Options = N.QuietEnabled ? new[] { "Włączona", "Wyłączona" } : new[] { "Wyłączona", "Włączona" } },
                new FormField { Key = "from", Label = "Cisza od (GG:MM)", Value = N.QuietFrom },
                new FormField { Key = "to", Label = "Cisza do (GG:MM)", Value = N.QuietTo },
                new FormField { Key = "crit", Label = "Awarie w czasie ciszy", Options = N.QuietAllowCritical ? new[] { "Wysyłaj mimo ciszy", "Wstrzymaj" } : new[] { "Wstrzymaj", "Wysyłaj mimo ciszy" } },
            },
            v =>
            {
                if (!TimeSpan.TryParseExact(v["from"], "hh\\:mm", CultureInfo.InvariantCulture, out _) || !TimeSpan.TryParseExact(v["to"], "hh\\:mm", CultureInfo.InvariantCulture, out _))
                    return "Godziny podaj w formacie GG:MM, np. 22:00.";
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
        null => inherit ? "domyślnie" : "—",
        0 => "wyłączone",
        { } x => $"{x:0.#}{unit}",
    };

    public static string Describe(AlertThresholds t, bool inherit) =>
        $"CPU {Fmt1(t.Cpu, " %", inherit)} · RAM {Fmt1(t.Memory, " %", inherit)} · dysk {Fmt1(t.Disk, " %", inherit)} · temperatura {Fmt1(t.Temperature, " °C", inherit)} · WAN {Fmt1(t.WanMbps, " Mb/s", inherit)}";

    public string GlobalThresholdText => Describe(Db.Settings.Thresholds, false);

    public IReadOnlyList<ThresholdRow> ThresholdRows =>
        Db.Clients.Select(c => new ThresholdRow($"Klient: {c.Name}", c.Thresholds is { IsEmpty: false } t ? Describe(t, true) : "jak globalne", c))
            .Concat(Db.Devices.Where(d => !d.IsDemo && d.Thresholds is { IsEmpty: false })
                .Select(d => new ThresholdRow($"Urządzenie: {d.Host}", Describe(d.Thresholds!, true) + " (zmiana w edycji urządzenia)", null)))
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
        var hint = client == null ? "0 = wyłączone" : "puste = jak globalne, 0 = wyłączone";
        Shell.ShowDialog(new FormDialogViewModel(Shell, client == null ? "Progi alertów — globalne" : $"Progi alertów — {client.Name}",
            client == null ? "Obowiązują dla wszystkich urządzeń, chyba że klient lub urządzenie ma własne." : "Dotyczą wszystkich urządzeń tego klienta (urządzenie może mieć własne w edycji).", "Zapisz",
            new[]
            {
                new FormField { Key = "cpu", Label = "Obciążenie CPU (%)", Value = Field(t.Cpu), Placeholder = hint },
                new FormField { Key = "mem", Label = "Użycie pamięci RAM (%)", Value = Field(t.Memory), Placeholder = hint },
                new FormField { Key = "disk", Label = "Zajętość dysku (%) — serwery przez SSH", Value = Field(t.Disk), Placeholder = hint },
                new FormField { Key = "temp", Label = "Temperatura (°C)", Value = Field(t.Temperature), Placeholder = hint },
                new FormField { Key = "wan", Label = "Ruch WAN — pobieranie (Mb/s)", Value = Field(t.WanMbps), Placeholder = hint },
            },
            v =>
            {
                if (!TryThreshold(v["cpu"], 100, out var cpu) || !TryThreshold(v["mem"], 100, out var mem) || !TryThreshold(v["disk"], 100, out var disk)
                    || !TryThreshold(v["temp"], 150, out var temp) || !TryThreshold(v["wan"], 100000, out var wan))
                    return "Podaj liczby (procenty 0–100, temperatura 0–150 °C).";
                var n = new AlertThresholds { Cpu = cpu, Memory = mem, Disk = disk, Temperature = temp, WanMbps = wan };
                if (client == null)
                {
                    // Global: an empty field means "off".
                    n.Cpu ??= 0; n.Memory ??= 0; n.Disk ??= 0; n.Temperature ??= 0; n.WanMbps ??= 0;
                    Db.Settings.Thresholds = n;
                }
                else client.Thresholds = n.IsEmpty ? null : n;
                Store.Save(); RaiseNotify();
                Shell.ShowToast("Progi zapisane — zostaną użyte przy najbliższym odczycie.");
                return null;
            }));
    }
}
