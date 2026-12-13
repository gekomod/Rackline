using System.Globalization;
using System.Net;
using System.Text;
using Rackline.Infrastructure;
using Rackline.Models;

namespace Rackline.Services;

/// <summary>One line of a status page: a name, its state and the availability of the last days (oldest first).</summary>
public sealed record StatusItem(string Name, string State, double? Uptime, IReadOnlyList<double?> Days);

/// <summary>A client's status page as it is shown to the public.</summary>
public sealed record StatusPageData(string Title, string Overall, DateTime Time, DateTime FirstDay, IReadOnlyList<StatusItem> Items);

/// <summary>
/// 3.21: public status page of a client (Rackline Server / cloud, <c>/status/&lt;company&gt;/&lt;slug&gt;</c>). Shows only
/// names, states and availability — never addresses, models, credentials or alert texts.
/// </summary>
public static class StatusPages
{
    public const int Days = 90;

    /// <summary>State words (stored in English, shown translated).</summary>
    public const string Operational = "operational", Degraded = "degraded", Outage = "outage", Maintenance = "maintenance";

    /// <summary>The client whose page has this slug, or null (disabled pages answer nothing).</summary>
    public static Client? Find(AppDatabase db, string slug) =>
        slug.Length >= 12 ? db.Clients.FirstOrDefault(c => c.StatusPage is { Enabled: true } p && p.Slug == slug) : null;

    /// <summary>The devices a page shows.</summary>
    public static List<Device> Devices(AppDatabase db, Client c)
    {
        var p = c.StatusPage!;
        var mine = db.Devices.Where(d => !d.IsDemo && d.Client == c.Name);
        return (p.Show switch
        {
            "all" => mine,
            "list" => mine.Where(d => p.Hosts.Contains(d.Host, StringComparer.OrdinalIgnoreCase)),
            _ => mine.Where(d => d.Access == "check"),
        }).OrderBy(d => d.Host, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    public static string StateOf(Device d) =>
        d.InMaintenance ? Maintenance : d.Status switch { StatusKind.Down => Outage, StatusKind.Warn => Degraded, _ => Operational };

    /// <summary>The page's data (engine thread): current states and the daily availability from history.db.</summary>
    public static StatusPageData Build(AppDatabase db, HistoryStore history, Client c, DateTime? now = null)
    {
        var t = now ?? DateTime.Now;
        var first = t.Date.AddDays(-(Days - 1));
        var items = new List<StatusItem>();
        foreach (var d in Devices(db, c))
        {
            var days = history.DailyAvailability(d.Host, first, Days);
            var up = days.Sum(a => a.Up);
            var total = days.Sum(a => a.Total);
            items.Add(new StatusItem(d.Host, StateOf(d), total == 0 ? null : up * 100.0 / total, days.Select(a => a.Percent).ToList()));
        }
        var overall = items.Any(i => i.State == Outage) ? Outage : items.Any(i => i.State == Degraded) ? Degraded
            : items.Any(i => i.State == Maintenance) ? Maintenance : Operational;
        var title = c.StatusPage!.Title is { Length: > 0 } own ? own : c.Name;
        return new StatusPageData(title, overall, t, first, items);
    }

    private static string Label(string state) => state switch
    {
        Outage => L.T("Awaria"), Degraded => L.T("Utrudnienia"), Maintenance => L.T("Prace serwisowe"), _ => L.T("Działa"),
    };

    private static string Headline(string state) => state switch
    {
        Outage => L.T("Część usług nie działa"), Degraded => L.T("Część usług działa z utrudnieniami"),
        Maintenance => L.T("Trwają prace serwisowe"), _ => L.T("Wszystkie usługi działają"),
    };

    private static string Color(string state) => state switch { Outage => "#d92d20", Degraded => "#f79009", Maintenance => "#2e90fa", _ => "#12b76a" };

    private static string DayColor(double? p) => p switch
    {
        null => "#e4e7ec", >= 99.9 => "#12b76a", >= 99 => "#a6ef67", >= 95 => "#f79009", _ => "#d92d20",
    };

    private static string Pct(double? p) => p is { } v ? v.ToString(v >= 99.995 ? "0" : "0.##", CultureInfo.GetCultureInfo(L.IsPolish ? "pl-PL" : "en-GB")) + "%" : "—";

    /// <summary>The whole page: inline styles, no scripts, refreshes itself every minute.</summary>
    public static string Html(StatusPageData p)
    {
        static string E(string s) => WebUtility.HtmlEncode(s);
        var culture = CultureInfo.GetCultureInfo(L.IsPolish ? "pl-PL" : "en-GB");
        var sb = new StringBuilder();
        sb.Append($$"""
            <!DOCTYPE html>
            <html lang="{{(L.IsPolish ? "pl" : "en")}}"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
            <meta http-equiv="refresh" content="60"><meta name="robots" content="noindex">
            <title>{{E(p.Title)}} — {{E(L.T("Status usług"))}}</title>
            <style>
            body{margin:0;font:15px/1.5 -apple-system,"Segoe UI",Roboto,sans-serif;background:#f9fafb;color:#101828}
            main{max-width:760px;margin:0 auto;padding:32px 16px}
            h1{font-size:22px;margin:0 0 16px}
            .banner{border-radius:10px;color:#fff;padding:14px 18px;font-weight:600;margin-bottom:24px}
            .item{background:#fff;border:1px solid #eaecf0;border-radius:10px;padding:14px 18px;margin-bottom:12px}
            .row{display:flex;justify-content:space-between;gap:12px;align-items:baseline}
            .name{font-weight:600;overflow-wrap:anywhere}
            .state{font-size:13px;font-weight:600;white-space:nowrap}
            .bars{display:flex;gap:2px;height:28px;margin:10px 0 4px}
            .bars span{flex:1;border-radius:2px;min-width:2px}
            .meta{display:flex;justify-content:space-between;font-size:12px;color:#667085}
            footer{font-size:12px;color:#667085;margin-top:24px;text-align:center}
            @media (prefers-color-scheme:dark){body{background:#0c111d;color:#f5f5f6}.item{background:#161b26;border-color:#1f242f} }
            </style></head><body><main>
            <h1>{{E(p.Title)}}</h1>
            <div class="banner" style="background:{{Color(p.Overall)}}">{{E(Headline(p.Overall))}}</div>
            """);
        if (p.Items.Count == 0) sb.Append($"<div class=\"item\">{E(L.T("Brak usług na tej stronie."))}</div>");
        foreach (var i in p.Items)
        {
            sb.Append("<div class=\"item\"><div class=\"row\">");
            sb.Append($"<span class=\"name\">{E(i.Name)}</span><span class=\"state\" style=\"color:{Color(i.State)}\">{E(Label(i.State))}</span></div>");
            sb.Append("<div class=\"bars\">");
            for (var d = 0; d < i.Days.Count; d++)
            {
                var day = p.FirstDay.AddDays(d);
                sb.Append($"<span style=\"background:{DayColor(i.Days[d])}\" title=\"{E(day.ToString("d MMM yyyy", culture))}: {E(Pct(i.Days[d]))}\"></span>");
            }
            sb.Append("</div>");
            sb.Append($"<div class=\"meta\"><span>{E(L.T($"{Days} dni temu"))}</span><span>{E(L.T($"dostępność {Pct(i.Uptime)}"))}</span><span>{E(L.T("dziś"))}</span></div></div>");
        }
        sb.Append($"<footer>{E(L.T($"Aktualizacja {p.Time.ToString("g", culture)}"))} · Rackline</footer></main></body></html>");
        return sb.ToString();
    }
}
