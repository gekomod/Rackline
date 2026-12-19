namespace Rackline.Mobile.Client;

// The shapes Rackline Server returns (src/Rackline.Server/WebPanel.cs, Auth.cs, Services/MetricsStore.cs).
// Statuses stay strings ("Ok", "Warn", "Down", "Info", "Muted"): a status added on the server never breaks the app.

public sealed record UserInfo(string Email, string Name, string Role, string? Scope, string Initials);

public sealed record LoginResult(string Token, DateTime Expires, UserInfo User);

public sealed record WebClient(string Name, double Down, double Up);

public sealed record WebDevice(string Host, string Ip, string Client, string Type, string Model, string Location, string Status, string Uptime,
    double? Cpu, double? Mem, double? Temp, double? WanIn, double? WanOut, int Clients, IReadOnlyList<WebClient> Top, string? Seen);

public sealed record WebAlert(string Time, string Severity, string Host, string Client, string Message, string State);

public sealed record WebQuality(string Target, double? Rtt, double? Jitter, double Loss, string Time);

public sealed record WebSpeed(double? Down, double? Up, double? Ping, string Time, string Source, string? Error);

public sealed record WebSummary(string Version, string User, string Language, string Time, int Devices, int Ok, int Warn, int Down,
    IReadOnlyList<WebDevice> DeviceList, IReadOnlyList<WebAlert> Alerts, IReadOnlyList<WebQuality> Quality, WebSpeed? Speed);

/// <summary>One poll result; <see cref="T"/> = unix seconds.</summary>
public sealed record MetricSample(long T, double? Cpu, double? Mem, double? Temp, double? WanIn, double? WanOut, bool? Up)
{
    public DateTime Time => DateTimeOffset.FromUnixTimeSeconds(T).LocalDateTime;
}

public sealed record EventEntry(long Id, DateTime Time, string Host, string Client, string Kind, string Severity, string Message, string? Detail);
