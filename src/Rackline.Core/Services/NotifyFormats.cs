using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Rackline.Infrastructure;
using Rackline.Models;

namespace Rackline.Services;

/// <summary>One alert event as an outside system sees it (3.21: webhooks, Slack, Teams, tickets).</summary>
/// <param name="Event">"alert" (opened) or "resolved".</param>
/// <param name="Severity">"critical" | "warning" | "info" — the severity the alert had, also for "resolved".</param>
public sealed record NotifyEvent(string Event, string Severity, string AlertId, string Host, string Ip, string Client, string Location,
    string Message, string Detail, DateTime Time, string Source)
{
    public bool Resolved => Event == "resolved";

    public static NotifyEvent From(Alert alert, Device device, string detail, bool resolved, StatusKind severity, DateTime time) => new(
        resolved ? "resolved" : "alert",
        severity switch { StatusKind.Down => "critical", StatusKind.Warn => "warning", _ => "info" },
        alert.Id, device.Host, device.Ip, device.Client, alert.Location ?? device.Client, alert.Message, detail, time, Environment.MachineName);

    /// <summary>One line for chat: "🔴 AWARIA · sw-core (Hotel) — Urządzenie nie odpowiada".</summary>
    public string Line => $"{Icon} {Label} · {Host}{(Client.Length > 0 ? $" ({Client})" : "")} — {Message}{(Detail.Length > 0 && Detail != Message ? " — " + Detail : "")}";

    public string Icon => Resolved ? "✅" : Severity switch { "critical" => "🔴", "warning" => "🟠", _ => "🔵" };
    public string Label => Resolved ? L.T("Rozwiązano") : Severity switch { "critical" => L.T("AWARIA"), "warning" => L.T("Ostrzeżenie"), _ => L.T("Informacja") };
}

/// <summary>Message formats of the outside channels. Pure functions: no network, easy to test.</summary>
public static class NotifyFormats
{
    // ── Slack (incoming webhook) ──

    /// <summary>Slack incoming webhook: mrkdwn text, bold subject, at most ~3500 characters.</summary>
    public static string Slack(string subject, string body)
    {
        var text = $"*{EscapeSlack(subject)}*\n{EscapeSlack(body)}";
        if (text.Length > 3500) text = text[..3500] + "…";
        return JsonSerializer.Serialize(new { text, username = "Rackline" });
    }

    /// <summary>Slack treats &amp;, &lt; and &gt; as control characters.</summary>
    private static string EscapeSlack(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    // ── Microsoft Teams (Workflows: "When a Teams webhook request is received") ──

    /// <summary>
    /// Teams channel through a Workflows webhook (the Office 365 connectors are retired): a message with one Adaptive Card,
    /// one text block per line so the line breaks survive.
    /// </summary>
    public static string Teams(string subject, string body, StatusKind worst)
    {
        var blocks = new JsonArray
        {
            new JsonObject
            {
                ["type"] = "TextBlock", ["text"] = subject, ["weight"] = "Bolder", ["size"] = "Medium", ["wrap"] = true,
                ["color"] = worst switch { StatusKind.Down => "Attention", StatusKind.Warn => "Warning", StatusKind.Ok => "Good", _ => "Default" },
            },
        };
        var spacing = "Medium";
        foreach (var line in body.Replace("\r", "").Split('\n'))
        {
            if (line.Length == 0) { spacing = "Medium"; continue; }
            blocks.Add(new JsonObject { ["type"] = "TextBlock", ["text"] = line, ["wrap"] = true, ["spacing"] = spacing });
            spacing = "None";
        }
        var card = new JsonObject
        {
            ["$schema"] = "http://adaptivecards.io/schemas/adaptive-card.json",
            ["type"] = "AdaptiveCard",
            ["version"] = "1.4",
            ["body"] = blocks,
        };
        var message = new JsonObject
        {
            ["type"] = "message",
            ["attachments"] = new JsonArray { new JsonObject { ["contentType"] = "application/vnd.microsoft.card.adaptive", ["contentUrl"] = null, ["content"] = card } },
        };
        return message.ToJsonString();
    }

    // ── Webhook with a template ──

    /// <summary>Ready templates (the stored value of <see cref="NotificationSettings.WebhookFormat"/>).</summary>
    public const string FormatRackline = "rackline", FormatText = "text", FormatCustom = "custom";

    /// <summary>Rackline's own JSON: every field of the event.</summary>
    public const string RacklineTemplate = """
        {
          "event": "{{event}}",
          "severity": "{{severity}}",
          "alert_id": "{{alert_id}}",
          "host": "{{host}}",
          "ip": "{{ip}}",
          "client": "{{client}}",
          "location": "{{location}}",
          "message": "{{message}}",
          "detail": "{{detail}}",
          "time": "{{time}}",
          "source": "{{source}}",
          "text": "{{text}}"
        }
        """;

    /// <summary>{"text": …} — Mattermost, Rocket.Chat, Google Chat, Zulip, n8n / Make / Zapier triggers.</summary>
    public const string TextTemplate = """{"text": "{{text}}"}""";

    public static readonly IReadOnlyList<string> Placeholders = new[]
    {
        "event", "severity", "alert_id", "host", "ip", "client", "location", "message", "detail", "time", "source", "text", "label",
    };

    public static string TemplateFor(string format, string custom) => format switch
    {
        FormatText => TextTemplate,
        FormatCustom => custom,
        _ => RacklineTemplate,
    };

    private static readonly Regex Placeholder = new(@"\{\{\s*([a-z_]+)\s*\}\}", RegexOptions.Compiled);

    /// <summary>Fills a template. Values are escaped as JSON string content, so they belong inside quotes in the template.</summary>
    public static string Render(string template, NotifyEvent e) => Placeholder.Replace(template, m => Json(Value(m.Groups[1].Value, e) ?? m.Value));

    private static string? Value(string name, NotifyEvent e) => name switch
    {
        "event" => e.Event,
        "severity" => e.Severity,
        "alert_id" => e.AlertId,
        "host" => e.Host,
        "ip" => e.Ip,
        "client" => e.Client,
        "location" => e.Location,
        "message" => e.Message,
        "detail" => e.Detail,
        "time" => new DateTimeOffset(e.Time).ToString("yyyy-MM-ddTHH:mm:sszzz"),
        "source" => e.Source,
        "text" => e.Line,
        "label" => e.Label,
        _ => null,
    };

    /// <summary>The inside of a JSON string literal (no quotes).</summary>
    private static string Json(string value)
    {
        var s = JsonSerializer.Serialize(value, new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        return s[1..^1];
    }

    /// <summary>Checks a custom template: it must render to valid JSON. Returns null or the error.</summary>
    public static string? Validate(string template)
    {
        if (template.Trim().Length == 0) return L.T("Szablon jest pusty.");
        var unknown = Placeholder.Matches(template).Select(m => m.Groups[1].Value).Where(n => !Placeholders.Contains(n)).Distinct().ToList();
        if (unknown.Count > 0) return L.T($"Nieznane pola: {string.Join(", ", unknown.Select(u => "{{" + u + "}}"))}");
        try { using var _ = JsonDocument.Parse(Render(template, Sample)); return null; }
        catch (JsonException ex) { return L.T($"Szablon nie daje poprawnego JSON: {ex.Message}"); }
    }

    /// <summary>An event for tests and previews.</summary>
    public static NotifyEvent Sample => new("alert", "critical", "0123456789abcdef", "sw-core-01", "10.0.0.2", "Hotel \"Bałtyk\"", "Hotel · serwerownia",
        L.T("Urządzenie nie odpowiada"), L.T("Brak odpowiedzi na ping od 3 odczytów"), DateTime.Now, Environment.MachineName);

    /// <summary>"Authorization: Bearer x" → (name, value); null when empty or malformed.</summary>
    public static (string Name, string Value)? Header(string line)
    {
        var i = line.IndexOf(':');
        if (i <= 0) return null;
        var name = line[..i].Trim();
        var value = line[(i + 1)..].Trim();
        if (name.Length == 0 || name.Any(c => c <= ' ' || c >= 127 || "()<>@,;:\\\"/[]?={}".Contains(c))) return null;
        return (name, value);
    }
}
