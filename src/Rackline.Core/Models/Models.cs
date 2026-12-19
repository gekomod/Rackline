using System.Text.Json.Serialization;
using Rackline.Infrastructure;

namespace Rackline.Models;

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum StatusKind { Ok, Warn, Down, Info, Muted }

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum DeviceType { Server, Switch, Router, AccessPoint, Ups, Storage, Hypervisor, Service }

public sealed class Client
{
    public string Initials { get; set; } = "";
    public string Name { get; set; } = "";
    public string Sla { get; set; } = "100%";
    public int AvatarIndex { get; set; }
    /// <summary>Alert thresholds for all devices of this client (null fields = global).</summary>
    public AlertThresholds? Thresholds { get; set; }
    /// <summary>3.21: helpdesk address for this client's tickets (empty = the address from the ticket settings).</summary>
    public string TicketEmail { get; set; } = "";
    /// <summary>3.21: public status page (Rackline Server / cloud: /status/&lt;company&gt;/&lt;slug&gt;).</summary>
    public StatusPage? StatusPage { get; set; }
}

/// <summary>3.21: what a client's public status page shows. No addresses, models or alert texts — only names and states.</summary>
public sealed class StatusPage
{
    public bool Enabled { get; set; }
    /// <summary>The random part of the address (a new one makes the old address stop working).</summary>
    public string Slug { get; set; } = "";
    public string Title { get; set; } = "";
    /// <summary>checks (service checks of the client) | all (all its devices) | list (<see cref="Hosts"/>).</summary>
    public string Show { get; set; } = "checks";
    public List<string> Hosts { get; set; } = new();

    public static string NewSlug() => string.Concat(System.Security.Cryptography.RandomNumberGenerator.GetBytes(16).Select(b => "abcdefghijkmnpqrstuvwxyz23456789"[b % 32]));
}

public sealed class Device : ObservableObject
{
    private StatusKind _status = StatusKind.Ok;
    private string _lastBackup = "—";
    private bool _lastBackupFailed;
    private string _uptime = "—";
    private string _model = "";
    private string _system = "";
    private DeviceLive? _live;
    private string? _pollError;

    public string Host { get; set; } = "";
    public string Ip { get; set; } = "";
    public DeviceType Type { get; set; }
    public string Model { get => _model; set => Set(ref _model, value); }
    public string System { get => _system; set => Set(ref _system, value); }
    public string Client { get; set; } = "";
    [ServerOwned] public string Uptime { get => _uptime; set => Set(ref _uptime, value); }
    public string Location { get; set; } = "";
    [ServerOwned] public StatusKind Status { get => _status; set { if (Set(ref _status, value)) OnPropertyChanged(nameof(StatusLabel)); } }
    [ServerOwned] public string LastBackup { get => _lastBackup; set => Set(ref _lastBackup, value); }
    [ServerOwned] public bool LastBackupFailed { get => _lastBackupFailed; set => Set(ref _lastBackupFailed, value); }

    /// <summary>Static sample data shown for demo devices (never polled).</summary>
    public DeviceDetail? Detail { get; set; }

    // ── Connection settings ──
    /// <summary>Sample device from the design: shown, never polled or connected to.</summary>
    public bool IsDemo { get; set; }
    /// <summary>Shared credential from the vault (used when <see cref="OwnCredential"/> is null).</summary>
    public string? CredentialId { get; set; }
    /// <summary>Login / password / SNMP entered directly for this device (takes precedence over the vault).</summary>
    public CredentialProfile? OwnCredential { get; set; }
    /// <summary>How the device is monitored: "rest" (MikroTik REST API), "snmp" or "ping".</summary>
    public string Access { get; set; } = "snmp";
    /// <summary>Type chosen in the add-device form (display label, e.g. "MikroTik — REST API").</summary>
    public string? Profile { get; set; }
    public int RestPort { get; set; } = 443;
    public bool RestHttps { get; set; } = true;
    /// <summary>Trusted HTTPS certificate of the REST API (SHA-256), stored on first connection.</summary>
    public string? CertThumbprint { get; set; }
    /// <summary>MAC address for Wake-on-LAN (filled automatically when known, editable).</summary>
    public string? Mac { get; set; }
    /// <summary>Per-device alert thresholds (null fields = client / global).</summary>
    public AlertThresholds? Thresholds { get; set; }
    /// <summary>Maintenance mode: no alerts and no notifications until this time.</summary>
    public DateTime? MaintenanceUntil { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public bool InMaintenance => MaintenanceUntil is { } m && m > DateTime.Now;
    public int SshPort { get; set; } = 22;
    public bool SnmpEnabled { get; set; } = true;
    public int SnmpPort { get; set; } = 161;
    /// <summary>Cisco CLI dialect detected from "show version": "Catalyst" or "SmallBusiness" (null = not checked yet).</summary>
    public string? CiscoDialect { get; set; }
    /// <summary>ifName of the WAN interface; null = detect automatically.</summary>
    public string? WanInterface { get; set; }
    /// <summary>Trusted SSH host key (SHA256 fingerprint), stored on first connection.</summary>
    public string? HostKey { get; set; }
    /// <summary>Overrides the vendor default command used for configuration backups.</summary>
    public string? BackupCommand { get; set; }
    public string? SysDescr { get; set; }
    /// <summary>Service check settings (Access "check": HTTP / TCP / DNS / ping).</summary>
    public ServiceCheck? Check { get; set; }
    /// <summary>Warranty / support contract end (Terminy).</summary>
    public DateTime? WarrantyUntil { get; set; }
    /// <summary>Hypervisor API: "proxmox" | "vmware" | "hyperv" (Access "hv").</summary>
    public string? HvKind { get; set; }

    /// <summary>Latest data collected over SNMP.</summary>
    [ServerOwned] public DeviceLive? Live { get => _live; set => Set(ref _live, value); }
    [JsonIgnore] public string? PollError { get => _pollError; set => Set(ref _pollError, value); }

    [JsonIgnore] public string StatusLabel => Status switch
    {
        StatusKind.Ok => "Online",
        StatusKind.Warn => "Ostrzeżenie",
        StatusKind.Down => "Offline",
        _ => "Nieznany"
    };
}

/// <summary>What a service check (Access "check") tests.</summary>
public sealed class ServiceCheck
{
    public string Kind { get; set; } = "http";        // http | tcp | dns | ping
    /// <summary>http: full URL; tcp: unused (device Ip + Port); dns: name to resolve.</summary>
    public string Target { get; set; } = "";
    public int Port { get; set; }
    /// <summary>http: text that must appear in the response; dns: expected address (empty = any answer).</summary>
    public string Expect { get; set; } = "";
    /// <summary>http: accepted status codes, e.g. "200-399" or "200,301".</summary>
    public string Status { get; set; } = "200-399";
    public int TimeoutMs { get; set; } = 10000;
    /// <summary>Slower answers raise a warning (0 = off).</summary>
    public int SlowMs { get; set; } = 3000;
    /// <summary>http: do not fail on certificate errors (the expiry is still reported).</summary>
    public bool IgnoreCertErrors { get; set; }
    /// <summary>dns: server to ask (empty = system resolver).</summary>
    public string DnsServer { get; set; } = "";
}

/// <summary>Something that expires: warranty, licence, domain, certificate, contract (Inwentarz → Terminy).</summary>
public sealed class Deadline
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Kind { get; set; } = "Licencja";    // Gwarancja | Licencja | Domena | Certyfikat | Umowa | Inne
    public string Name { get; set; } = "";
    public string Client { get; set; } = "";
    public DateTime? Expires { get; set; }
    public string Note { get; set; } = "";
    /// <summary>Domain: the expiry date is read from RDAP once a day.</summary>
    public bool AutoRdap { get; set; }
    public DateTime? CheckedAt { get; set; }
    public string? CheckError { get; set; }
}

/// <summary>PDF report e-mailed automatically (Raporty → Wysyłka automatyczna).</summary>
public sealed class ReportSchedule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Client { get; set; } = "";
    /// <summary>"monthly" (previous calendar month, on the given day) | "weekly" (previous 7 days, on Monday).</summary>
    public string Period { get; set; } = "monthly";
    public int Day { get; set; } = 1;
    public string Recipients { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public DateTime? LastSent { get; set; }
    public string? LastError { get; set; }
}

public sealed class DeviceDetail
{
    public string ModelLong { get; set; } = "";
    public string Area { get; set; } = "";
    public List<Metric> Metrics { get; set; } = new();
    public List<string> Ports { get; set; } = new();      // "up" | "down" | "dis" | "err"
    public List<Uplink> Uplinks { get; set; } = new();
    public List<InterfaceRow> Interfaces { get; set; } = new();
    public List<KeyValue> Info { get; set; } = new();
    public List<DeviceEvent> Events { get; set; } = new();
}

public sealed class Metric
{
    public string Label { get; set; } = "";
    public string Sub { get; set; } = "";
    public string Value { get; set; } = "";
    public double[] Spark { get; set; } = Array.Empty<double>();
}

public sealed class Uplink
{
    public string Name { get; set; } = "";
    public bool Up { get; set; }
}

public sealed class InterfaceRow
{
    public string Port { get; set; } = "";
    public string Description { get; set; } = "";
    public StatusKind Status { get; set; }
    public string State { get; set; } = "";
    public string Vlan { get; set; } = "";
    public string Speed { get; set; } = "";
    public string Traffic { get; set; } = "";
    public string Poe { get; set; } = "";
    /// <summary>The pencil button: physical port on a supported device, user with the Change permission.</summary>
    public bool CanEdit { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public System.Windows.Input.ICommand? EditCommand { get; set; }
}

public sealed class KeyValue
{
    public KeyValue() { }
    public KeyValue(string key, string value) { Key = key; Value = value; }
    public string Key { get; set; } = "";
    public string Value { get; set; } = "";
}

public sealed class DeviceEvent
{
    public string Time { get; set; } = "";
    public string Message { get; set; } = "";
}

public sealed class Alert : ObservableObject
{
    private string _state = "Nowy";
    private bool _muted;
    private StatusKind _severity;

    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Time { get; set; } = "";
    public StatusKind Severity { get => _severity; set { if (Set(ref _severity, value)) OnPropertyChanged(nameof(SeverityLabel)); } }
    public string Host { get; set; } = "";
    public string Client { get; set; } = "";
    public string Message { get; set; } = "";
    /// <summary>3.17: the Polish key the alert was raised with (the message is in the interface language of that moment).</summary>
    public string? Key { get; set; }
    public string State { get => _state; set => Set(ref _state, value); }
    public bool Muted { get => _muted; set => Set(ref _muted, value); }
    public string? Location { get; set; }
    /// <summary>3.21: when the alert was opened (older alerts: null — they never open a ticket).</summary>
    public DateTime? Raised { get; set; }
    /// <summary>3.21: ticket in the helpdesk — sent at, closed at (the close message went out), last error.</summary>
    public DateTime? TicketOpened { get; set; }
    public DateTime? TicketClosed { get; set; }
    public string? TicketError { get; set; }
    public string? Duration { get; set; }
    public string? Impact { get; set; }
    public System.Collections.ObjectModel.ObservableCollection<TimelineEntry> Timeline { get; set; } = new();

    [JsonIgnore] public bool IsResolved => Severity == StatusKind.Ok;
    [JsonIgnore] public string SeverityLabel => Severity switch
    {
        StatusKind.Down => L.T("Krytyczny"),
        StatusKind.Warn => L.T("Ostrzeżenie"),
        StatusKind.Info => L.T("Info"),
        _ => L.T("Rozwiązany")
    };
}

public sealed class TimelineEntry
{
    public string Time { get; set; } = "";
    public string Message { get; set; } = "";
    public StatusKind Kind { get; set; }
}

public sealed class BackupEntry : ObservableObject
{
    private string _when = "";
    private int _versions;
    private StatusKind _status;
    private string _result = "";

    public string Host { get; set; } = "";
    public string Client { get; set; } = "";
    public string Model { get; set; } = "";
    public string When { get => _when; set => Set(ref _when, value); }
    public int Versions { get => _versions; set => Set(ref _versions, value); }
    public StatusKind Status { get => _status; set => Set(ref _status, value); }
    public string Result { get => _result; set => Set(ref _result, value); }
    public ConfigDiff? Diff { get; set; }
}

/// <summary>RouterOS script template (Szablony MikroTik).</summary>
public sealed class ScriptTemplate
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    public string Description { get; set; } = "";
    public string Script { get; set; } = "";
    public Dictionary<string, string> Defaults { get; set; } = new();
}

/// <summary>One backup attempt (manual or scheduled) — the per-device backup log.</summary>
public sealed class BackupLogEntry
{
    public DateTime Time { get; set; }
    public string Host { get; set; } = "";
    public bool Ok { get; set; }
    public bool Changed { get; set; }
    public string Message { get; set; } = "";
    public string Command { get; set; } = "";
    public string? File { get; set; }
    public long Bytes { get; set; }
    public int Lines { get; set; }
    public bool Scheduled { get; set; }
}

public sealed class ConfigDiff
{
    public string Title { get; set; } = "";
    public int Added { get; set; }
    public int Removed { get; set; }
    public string RestoreVersion { get; set; } = "";
    public List<DiffLine> Lines { get; set; } = new();
}

public sealed class DiffLine
{
    public string Number { get; set; } = "";
    public char Kind { get; set; } = ' ';   // '+', '-', ' '
    public string Text { get; set; } = "";
    [JsonIgnore] public string Mark => Kind == '+' ? "+" : Kind == '-' ? "−" : "";
}

public sealed class User : ObservableObject
{
    private string _state = "Aktywne";
    private StatusKind _status = StatusKind.Ok;

    public string Initials { get; set; } = "";
    public string Name { get; set; } = "";
    public string Email { get; set; } = "";
    public string Role { get; set; } = "";
    public string Scope { get; set; } = "";
    public string Mfa { get; set; } = "—";
    public string LastActive { get; set; } = "—";
    public string State { get => _state; set => Set(ref _state, value); }
    public StatusKind Status { get => _status; set => Set(ref _status, value); }
    public int AvatarIndex { get; set; }
    [ServerSecret] public string? PasswordHash { get; set; }
    [ServerSecret] public string? PasswordSalt { get; set; }
}

public sealed class Permission
{
    public string Name { get; set; } = "";
    public List<string> Cells { get; set; } = new();
}

public sealed class Snippet
{
    public string Vendor { get; set; } = "";
    public string Name { get; set; } = "";
    public string Command { get; set; } = "";
}

public sealed class TopologyNode
{
    public string Name { get; set; } = "";
    public string Model { get; set; } = "";
    public double X { get; set; }
    public double Y { get; set; }
    public StatusKind Status { get; set; }
    public string Ip { get; set; } = "";
    public string Neighbors { get; set; } = "—";
    public string Vlan { get; set; } = "—";
    public string Cpu { get; set; } = "—";
    public string StpRoot { get; set; } = "—";
}

public sealed class AppSettings
{
    [ClientOnly] public string? RememberedEmail { get; set; }
    [ClientOnly] public DateTime? RememberUntil { get; set; }
    public string BackupSchedule { get; set; } = "Codziennie o 02:00";
    public int RetentionDays { get; set; } = 90;
    [ServerOwned] public DateTime? LastScheduledBackup { get; set; }
    public bool PollingEnabled { get; set; } = true;
    // ── Internet and router clients (3.20) ──
    /// <summary>Alert when a device never seen before joins a router's network.</summary>
    public bool AlertNewDevices { get; set; } = true;
    /// <summary>Alert when a router client used more than this in the current month (GB, 0 = off).</summary>
    public double UsageAlertGb { get; set; }
    /// <summary>Link quality: ping these addresses every round (comma separated; empty = off).</summary>
    public string LinkQualityTargets { get; set; } = "1.1.1.1, 8.8.8.8";
    /// <summary>Alert above this packet loss (%), measured over 3 rounds in a row.</summary>
    public double LinkLossAlertPercent { get; set; } = 5;
    /// <summary>Alert above this average response time (ms), 3 rounds in a row.</summary>
    public double LinkLatencyAlertMs { get; set; } = 100;
    /// <summary>Speed test once a day (Cloudflare), from the computer running Rackline / Rackline Server.</summary>
    public bool SpeedTestEnabled { get; set; }
    public int SpeedTestHour { get; set; } = 3;
    /// <summary>When the last test started (on the machine that runs it: never sent from the app to the server).</summary>
    [ServerOwned] public DateTime? SpeedTestLast { get; set; }
    /// <summary>Speeds in the contract (Mb/s, 0 = unknown) and the share below which a test opens an alert.</summary>
    public double ContractDownMbps { get; set; }
    public double ContractUpMbps { get; set; }
    public double SpeedAlertPercent { get; set; } = 50;
    public int PollIntervalSeconds { get; set; } = 60;
    public int SnmpTimeoutMs { get; set; } = 2500;
    public bool RecordSessions { get; set; } = true;
    // Automatic discovery of devices to add
    public bool DiscoveryEnabled { get; set; } = true;
    public bool DiscoveryLocalSubnets { get; set; } = true;
    public int DiscoveryIntervalMinutes { get; set; } = 60;
    [ServerOwned] public DateTime? LastDiscovery { get; set; }
    public List<DiscoveryRange> DiscoveryRanges { get; set; } = new();
    [ClientOnly] public bool HideSampleBanner { get; set; }
    // Background work (tray)
    [ClientOnly] public bool CloseToTray { get; set; } = true;
    /// <summary>Colour theme: "light", "dark" or "system" (follows Windows).</summary>
    [ClientOnly] public string Theme { get; set; } = "light";
    /// <summary>Interface language: "pl", "en" or "" (follow Windows). Applied at the next start.</summary>
    [ClientOnly] public string Language { get; set; } = "";
    [ClientOnly] public bool StartWithWindows { get; set; } = true;
    [ClientOnly] public bool TrayHintShown { get; set; }
    /// <summary>Before 3.19.3: the 7 first built-in templates were added (never reached a server — see <see cref="SeededTemplates"/>).</summary>
    [ServerOwned] public bool TemplatesSeeded { get; set; }
    /// <summary>Ids of the built-in templates already added once (a deleted one is not added again).</summary>
    public List<string> SeededTemplates { get; set; } = new();
    // Full Rackline backup (folder / NAS)
    /// <summary>Topology positions moved by hand: "client|nodeId" → [x, y].</summary>
    [ClientOnly] public Dictionary<string, double[]> TopologyLayout { get; set; } = new();
    public string? FullBackupFolder { get; set; }
    public bool FullBackupDaily { get; set; }
    public int FullBackupKeep { get; set; } = 14;
    public string? FullBackupPasswordEnc { get; set; }
    [ServerOwned] public DateTime? LastFullBackup { get; set; }
    [ServerOwned] public string? LastFullBackupError { get; set; }
    // Notifications and alert thresholds
    public NotificationSettings Notify { get; set; } = new();
    /// <summary>3.21: tickets in a helpdesk / PSA for lasting problems.</summary>
    public TicketSettings Tickets { get; set; } = new();
    // Events pushed by devices
    public bool SyslogEnabled { get; set; } = true;
    public int SyslogPort { get; set; } = 514;
    public bool TrapsEnabled { get; set; } = true;
    public int TrapPort { get; set; } = 162;
    /// <summary>3.21: NetFlow v5 / v9 / IPFIX and sFlow v5 collector (top talkers on the device page).</summary>
    public bool FlowEnabled { get; set; } = true;
    public int FlowPort { get; set; } = 2055;
    public int SflowPort { get; set; } = 6343;
    /// <summary>Store syslog messages up to this severity (0 emerg … 7 debug).</summary>
    public int SyslogStoreLevel { get; set; } = 6;
    /// <summary>Raise an alert for syslog messages up to this severity (2 = crit).</summary>
    public int SyslogAlertLevel { get; set; } = 2;
    public AlertThresholds Thresholds { get; set; } = AlertThresholds.Defaults();
    // Application updates (GitHub Releases)
    [ClientOnly] public bool UpdateCheck { get; set; } = true;
    [ClientOnly] public DateTime? UpdateCheckedAt { get; set; }
    [ClientOnly] public string? UpdateSkipVersion { get; set; }
    // Deadlines: warning / critical alert this many days before expiry
    public int DeadlineWarnDays { get; set; } = 30;
    public int DeadlineCriticalDays { get; set; } = 7;
    [ServerOwned] public DateTime? DeadlinesCheckedAt { get; set; }
    // License (Ustawienia → Licencja): signed key from Rackline-LicenseGen, one-time Pro trial
    [ServerOwned] public string? LicenseKey { get; set; }
    [ServerOwned] public DateTime? LicenseTrialStarted { get; set; }
}

/// <summary>Alert thresholds. null = inherit (device → client → global); 0 = disabled.</summary>
public sealed class AlertThresholds
{
    public double? Cpu { get; set; }          // %
    public double? Memory { get; set; }       // %
    public double? Disk { get; set; }         // % used
    public double? Temperature { get; set; }  // °C
    public double? WanMbps { get; set; }      // download Mb/s

    public static AlertThresholds Defaults() => new() { Cpu = 90, Memory = 90, Disk = 90, Temperature = 75, WanMbps = 0 };
    public bool IsEmpty => Cpu == null && Memory == null && Disk == null && Temperature == null && WanMbps == null;

    /// <summary>Effective values: first non-null of device, client, global.</summary>
    public static AlertThresholds Effective(AlertThresholds global, AlertThresholds? client, AlertThresholds? device) => new()
    {
        Cpu = device?.Cpu ?? client?.Cpu ?? global.Cpu,
        Memory = device?.Memory ?? client?.Memory ?? global.Memory,
        Disk = device?.Disk ?? client?.Disk ?? global.Disk,
        Temperature = device?.Temperature ?? client?.Temperature ?? global.Temperature,
        WanMbps = device?.WanMbps ?? client?.WanMbps ?? global.WanMbps,
    };
}

/// <summary>Where and when alerts are sent outside the application.</summary>
public sealed class NotificationSettings
{
    public string MinSeverity { get; set; } = "Warn";   // Info | Warn | Down
    public bool NotifyResolved { get; set; } = true;
    public bool QuietEnabled { get; set; }
    public string QuietFrom { get; set; } = "22:00";
    public string QuietTo { get; set; } = "07:00";
    public bool QuietAllowCritical { get; set; } = true;
    public DateTime? PausedUntil { get; set; }

    public bool WindowsEnabled { get; set; } = true;

    public bool EmailEnabled { get; set; }
    public string SmtpHost { get; set; } = "";
    public int SmtpPort { get; set; } = 587;
    public string SmtpSecurity { get; set; } = "STARTTLS";  // STARTTLS | SSL | Brak
    public string SmtpUser { get; set; } = "";
    public string? SmtpPasswordEnc { get; set; }
    public string EmailFrom { get; set; } = "";
    public string EmailTo { get; set; } = "";              // comma separated

    public bool TelegramEnabled { get; set; }
    public string? TelegramTokenEnc { get; set; }
    public string TelegramChatId { get; set; } = "";

    public bool DiscordEnabled { get; set; }
    public string? DiscordWebhookEnc { get; set; }

    // 3.21: Slack (incoming webhook), Microsoft Teams (Workflows webhook) and a webhook with a template
    public bool SlackEnabled { get; set; }
    public string? SlackWebhookEnc { get; set; }
    public bool TeamsEnabled { get; set; }
    public string? TeamsWebhookEnc { get; set; }
    public bool WebhookEnabled { get; set; }
    public string? WebhookUrlEnc { get; set; }
    /// <summary>Optional extra header, e.g. "Authorization: Bearer …" (encrypted: it usually holds a token).</summary>
    public string? WebhookHeaderEnc { get; set; }
    /// <summary>rackline | text | custom (<see cref="Rackline.Services.NotifyFormats"/>).</summary>
    public string WebhookFormat { get; set; } = "rackline";
    public string WebhookTemplate { get; set; } = "";
}

/// <summary>3.21: a ticket per lasting problem, by e-mail to the helpdesk (and / or a webhook), closed when it is resolved.</summary>
public sealed class TicketSettings
{
    public bool Enabled { get; set; }
    /// <summary>Helpdesk intake address (clients may have their own: <see cref="Client.TicketEmail"/>).</summary>
    public string Email { get; set; } = "";
    /// <summary>Optional: the same events as JSON (event ticket_open / ticket_close).</summary>
    public string? WebhookUrlEnc { get; set; }
    public string MinSeverity { get; set; } = "Down";   // Down | Warn
    /// <summary>A ticket opens only when the problem lasts this long (flapping links do not flood the helpdesk).</summary>
    public int DelayMinutes { get; set; } = 5;
    /// <summary>Send the closing message when the alert is resolved.</summary>
    public bool CloseOnResolve { get; set; } = true;
}

/// <summary>Network range scanned by automatic discovery (in addition to the local subnets).</summary>
public sealed class DiscoveryRange
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Cidr { get; set; } = "";
    public string Description { get; set; } = "";
    public string? Client { get; set; }
    public bool Enabled { get; set; } = true;
}

/// <summary>A host found on the network that is not in the inventory (yet).</summary>
public sealed class DiscoveredDevice
{
    public string Ip { get; set; } = "";
    public string Name { get; set; } = "";
    public string? Mac { get; set; }
    public DeviceType Type { get; set; } = DeviceType.Server;
    public string Model { get; set; } = "";
    public string SysDescr { get; set; } = "";
    /// <summary>How it was found: ping, ARP, SNMP, LLDP/CDP (comma separated).</summary>
    public string Source { get; set; } = "";
    public string? CredentialId { get; set; }
    public bool SnmpOk { get; set; }
    /// <summary>No SNMP and no hint (gateway / MAC vendor / name) — type is unknown.</summary>
    public bool TypeUnknown { get; set; }
    public string? Client { get; set; }
    public string? SeenBy { get; set; }
    public DateTime FirstSeen { get; set; } = DateTime.Now;
    public DateTime LastSeen { get; set; } = DateTime.Now;
    public bool Ignored { get; set; }
}

/// <summary>Credential profile from the vault. Secrets are encrypted with Windows DPAPI (current user).</summary>
public sealed class CredentialProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "";
    // SSH
    public string Username { get; set; } = "";
    public string? PasswordEnc { get; set; }
    public string? PrivateKeyPath { get; set; }
    public string? PassphraseEnc { get; set; }
    // SNMP
    public string SnmpVersion { get; set; } = "v2c";      // v2c | v3
    public string? CommunityEnc { get; set; }
    /// <summary>SNMP v2c community with write access (port changes on Allied Telesis); null = none.</summary>
    public string? WriteCommunityEnc { get; set; }
    /// <summary>Cisco "enable" password (optional; empty = the login lands in privileged mode).</summary>
    public string? EnableEnc { get; set; }
    public string? V3User { get; set; }
    public string V3Auth { get; set; } = "SHA";           // SHA | SHA256 | MD5 | none
    public string? V3AuthEnc { get; set; }
    public string V3Priv { get; set; } = "AES";           // AES | DES | none
    public string? V3PrivEnc { get; set; }

    [JsonIgnore] public string Summary =>
        $"{(Username.Length > 0 ? "SSH: " + Username + (PrivateKeyPath != null ? L.T(" (klucz)") : PasswordEnc != null ? L.T(" (hasło)") : "") : L.T("bez SSH"))} · SNMP {SnmpVersion}{(SnmpVersion == "v3" ? " " + V3User : "")}";
}

/// <summary>Snapshot of a device collected over SNMP.</summary>
public sealed class DeviceLive
{
    public DateTime Time { get; set; }
    public string SysName { get; set; } = "";
    public long UptimeSeconds { get; set; }
    public double? Cpu { get; set; }
    public double? Memory { get; set; }
    public string? MemoryText { get; set; }
    public double? Temperature { get; set; }
    public double? PoeUsedW { get; set; }
    public double? PoeTotalW { get; set; }
    public string? WanName { get; set; }
    public double? WanInBps { get; set; }
    public double? WanOutBps { get; set; }
    public List<IfStat> Interfaces { get; set; } = new();
    /// <summary>3.23: the Internet link of a router (PPPoE / DHCP, the port towards the ONT, the operator's gateway).</summary>
    public WanStatus? Wan { get; set; }
    /// <summary>Neighbours discovered via LLDP, CDP or the MikroTik neighbour table.</summary>
    public List<Neighbor> Neighbors { get; set; } = new();
    /// <summary>ARP table (IP → MAC) — routers / L3 switches.</summary>
    public List<ArpEntry> Arp { get; set; } = new();
    /// <summary>Bridge forwarding table (MAC → port) — switches.</summary>
    public List<FdbEntry> Fdb { get; set; } = new();
    /// <summary>MAC addresses of this device's own interfaces.</summary>
    public List<string> OwnMacs { get; set; } = new();
    /// <summary>Server management controller (iDRAC / iLO): overall hardware health and model.</summary>
    public string? HardwareStatus { get; set; }      // "ok" | "warn" | "critical"
    public string? HardwareModel { get; set; }
    public string? ServiceTag { get; set; }
    public double? PowerW { get; set; }
    /// <summary>Redfish power readings (iLO / iDRAC): capacity and the controller's own min / average / max window.</summary>
    public double? PowerCapacityW { get; set; }
    public double? PowerMinW { get; set; }
    public double? PowerAvgW { get; set; }
    public double? PowerMaxW { get; set; }
    public int? PowerWindowMin { get; set; }
    /// <summary>Redfish (HTTPS API of iLO / iDRAC): last successful read and the last error (null = OK).</summary>
    public DateTime? RedfishTime { get; set; }
    public string? RedfishError { get; set; }
    public DateTime? NicTime { get; set; }
    /// <summary>Sensors and inventory from iDRAC / iLO: temperatures, fans, power supplies, CPUs, memory, disks.</summary>
    public List<HwComponent> Hardware { get; set; } = new();
    public List<HwLogEntry> HardwareLog { get; set; } = new();
    /// <summary>Clients connected to a router (Xiaomi device list).</summary>
    public List<NetClient> Clients { get; set; } = new();
    public DateTime? InventoryTime { get; set; }
    public DateTime? LogTime { get; set; }
    /// <summary>Service check: response time, result text, HTTP status and the server certificate.</summary>
    public double? ResponseMs { get; set; }
    public string? CheckResult { get; set; }
    public int? HttpStatus { get; set; }
    public DateTime? CertExpires { get; set; }
    public string? CertSubject { get; set; }
    public string? CertIssuer { get; set; }
    /// <summary>3.21: when the management interface's certificate was last read (devices other than service checks) and on which port.</summary>
    public DateTime? CertTime { get; set; }
    public int? CertPort { get; set; }
    /// <summary>UPS: battery charge, runtime left, output load, on battery, battery needs replacing.</summary>
    public double? BatteryPercent { get; set; }
    public double? RuntimeMin { get; set; }
    public double? LoadPercent { get; set; }
    public bool? OnBattery { get; set; }
    public bool? BatteryReplace { get; set; }
    public double? InputVoltage { get; set; }
    /// <summary>Firmware inventory (Redfish): read every 6 h.</summary>
    public DateTime? FirmwareTime { get; set; }
    /// <summary>3.21: firewall sessions (FortiGate) / pf states (pfSense, OPNsense).</summary>
    public long? Sessions { get; set; }
    /// <summary>Hypervisor: running / all virtual machines.</summary>
    public int? VmRunning { get; set; }
    public int? VmTotal { get; set; }
}

public sealed class HwComponent
{
    public string Kind { get; set; } = "";       // temp | fan | psu | cpu | mem | disk | nic | volt | raid | vol | fw | vm | battery | ups
    public string Name { get; set; } = "";
    public string Value { get; set; } = "";
    public string Detail { get; set; } = "";
    public string Status { get; set; } = "ok";   // ok | warn | critical | unknown
    public double? Number { get; set; }          // °C, RPM, W, GB…
    public double? UsedPercent { get; set; }     // disks: % used
    /// <summary>Second reading: PSU input voltage (V), NIC speed (Mb/s), temperature critical threshold (°C), fan unit 1 = percent.</summary>
    public double? Number2 { get; set; }
    public double? Max { get; set; }             // capacity / threshold for gauges
}

public sealed class NetClient
{
    public string Name { get; set; } = "";
    public string Ip { get; set; } = "";
    public string Mac { get; set; } = "";
    public string Link { get; set; } = "";       // LAN | Wi-Fi 2,4 GHz | Wi-Fi 5 GHz …
    public long OnlineSeconds { get; set; }
    public double DownBps { get; set; }
    public double UpBps { get; set; }
    /// <summary>Bytes the router counted for the client (since it connected; Xiaomi) — data usage per day comes from their growth.</summary>
    public long DownBytes { get; set; }
    public long UpBytes { get; set; }
}

public sealed class HwLogEntry
{
    public DateTime? Time { get; set; }
    public string Severity { get; set; } = "ok";
    public string Message { get; set; } = "";
    /// <summary>Log the entry comes from: IML, IEL, SEL… (empty = SNMP).</summary>
    public string Source { get; set; } = "";
}

public sealed class ArpEntry
{
    public string Ip { get; set; } = "";
    public string Mac { get; set; } = "";
    public int IfIndex { get; set; }
}

public sealed class FdbEntry
{
    public string Mac { get; set; } = "";
    public int IfIndex { get; set; }
}

/// <summary>A directly connected device seen by a discovery protocol.</summary>
public sealed class Neighbor
{
    public string Protocol { get; set; } = "";     // LLDP | CDP | MNDP
    public int? LocalIfIndex { get; set; }
    public string LocalPort { get; set; } = "";
    public string Name { get; set; } = "";
    public string Port { get; set; } = "";
    public string? Ip { get; set; }
    public string Platform { get; set; } = "";
    public string? Mac { get; set; }
}

/// <summary>
/// 3.23: a router's Internet link as the router itself sees it — the line signal (dBm) lives only in the ONT, so Rackline
/// shows what proves a failing line from the router's side: dropped sessions, the port towards the ONT, the gateway.
/// </summary>
public sealed class WanStatus
{
    public string Kind { get; set; } = "";            // PPPoE | DHCP
    public string Interface { get; set; } = "";       // pppoe-out1
    public bool Up { get; set; }
    public long? SessionSeconds { get; set; }
    /// <summary>The session's drops since the router started (RouterOS "link-downs").</summary>
    public long? Reconnects { get; set; }
    public string? AcName { get; set; }
    public string? PublicIp { get; set; }
    public string? Gateway { get; set; }
    /// <summary>The physical port the session runs over (towards the ONT / modem).</summary>
    public string? Port { get; set; }
    public bool? PortUp { get; set; }
    public long? PortSpeedMbps { get; set; }
    public long? PortLinkDowns { get; set; }
    public ulong? PortErrorsDelta { get; set; }
    public double? GatewayMs { get; set; }
    public double? GatewayLoss { get; set; }
    /// <summary>The ONT's management address when the router has an address in its network (Huawei: 192.168.100.1).</summary>
    public string? OntIp { get; set; }
    public double? OntMs { get; set; }
    public double? OntLoss { get; set; }
}

public sealed class IfStat
{
    public int Index { get; set; }
    public string Name { get; set; } = "";
    public string Alias { get; set; } = "";
    public int IfType { get; set; }
    public bool AdminUp { get; set; }
    public bool OperUp { get; set; }
    public long SpeedMbps { get; set; }
    public ulong InOctets { get; set; }
    public ulong OutOctets { get; set; }
    public ulong InErrors { get; set; }
    public double InBps { get; set; }
    public double OutBps { get; set; }
    public ulong ErrorsDelta { get; set; }
    public int? Pvid { get; set; }

    /// <summary>Physical Ethernet-like port (shown on the port panel).</summary>
    [JsonIgnore] public bool IsPhysical => IfType is 6 or 62 or 69 or 117 or 7;
    /// <summary>"up" | "down" | "dis" | "err" — matches the port-panel colour keys.</summary>
    [JsonIgnore] public string State => !AdminUp ? "dis" : !OperUp ? "down" : ErrorsDelta > 0 ? "err" : "up";
}

/// <summary>Root object persisted to the local JSON database file.</summary>
public sealed class AppDatabase
{
    public int SchemaVersion { get; set; } = 3;
    public List<Client> Clients { get; set; } = new();
    public List<Device> Devices { get; set; } = new();
    public List<Alert> Alerts { get; set; } = new();
    public List<BackupEntry> Backups { get; set; } = new();
    public List<User> Users { get; set; } = new();
    public List<Permission> Permissions { get; set; } = new();
    public List<string> Roles { get; set; } = new();
    public List<Snippet> Snippets { get; set; } = new();
    public List<TopologyNode> Topology { get; set; } = new();
    public List<CredentialProfile> Credentials { get; set; } = new();
    public List<DiscoveredDevice> Discovered { get; set; } = new();
    public List<BackupLogEntry> BackupLog { get; set; } = new();
    public List<ScriptTemplate> Templates { get; set; } = new();
    public List<Deadline> Deadlines { get; set; } = new();
    public List<ReportSchedule> ReportSchedules { get; set; } = new();
    public AppSettings Settings { get; set; } = new();
}
