using System.Globalization;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;
using Rackline.Models;
using Rackline.Infrastructure;

namespace Rackline.Services;

/// <summary>Monthly client report (PDF): availability (SLA), incidents with duration, WAN traffic and configuration backups.</summary>
public static class ReportGenerator
{
    private static readonly CultureInfo Pl = CultureInfo.GetCultureInfo("pl-PL");
    private static readonly Color Ink = new(0x10, 0x18, 0x28), Muted = new(0x66, 0x70, 0x85), Line = new(0xEA, 0xEC, 0xF0),
        Head = new(0xF9, 0xFA, 0xFB), Accent = new(0x4F, 0x46, 0xE5), Red = new(0xD9, 0x2D, 0x20), Green = new(0x02, 0x7A, 0x48), Amber = new(0xB5, 0x47, 0x08);

    public sealed record Incident(DateTime Start, DateTime? End, string Host, string Message, StatusKind Severity)
    {
        public TimeSpan? Duration => End - Start;
    }

    public sealed record DeviceRow(Device Device, double? Sla, TimeSpan Downtime, double? Cpu, double? Mem, int Alerts);

    public sealed record ReportData(string Client, DateTime From, DateTime To, List<DeviceRow> Devices, List<Incident> Incidents,
        List<(Device Router, double AvgIn, double AvgOut, double PeakIn, double PeakOut, double GbIn, double GbOut)> Wan,
        List<(string Host, int Ok, int Failed, int Changed, DateTime? Last)> Backups)
    {
        public double? Sla => Devices.Where(d => d.Sla != null).Select(d => d.Sla!.Value).DefaultIfEmpty().Average() is var a && Devices.Any(d => d.Sla != null) ? a : null;
    }

    /// <summary>Collects the numbers for a client (null = all clients) and period.</summary>
    public static ReportData Collect(AppDatabase db, HistoryStore history, string? client, DateTime from, DateTime to, ISet<string>? allowed = null)
    {
        var devices = db.Devices.Where(d => !d.IsDemo && (client == null || d.Client == client) && (allowed == null || allowed.Contains(d.Client))).OrderBy(d => d.Client).ThenBy(d => d.Host).ToList();
        var interval = Math.Max(15, db.Settings.PollIntervalSeconds);
        var hosts = devices.Select(d => d.Host).ToHashSet();
        var events = history.Events(from, to, kind: "alert", client: client, limit: 100000).Where(e => hosts.Contains(e.Host)).OrderBy(e => e.Time).ToList();

        // Pair "X" with the following "X — rozwiązano" on the same host.
        // 3.17: event texts are written in the interface language, so accept the Polish and the translated suffix.
        var suffixes = L.Forms("{0} — rozwiązano").Where(f => f.StartsWith("{0}")).Select(f => f[3..]).ToList();
        var incidents = new List<Incident>();
        foreach (var e in events.Where(e => !suffixes.Any(s => e.Message.EndsWith(s, StringComparison.Ordinal)) && e.Severity is StatusKind.Down or StatusKind.Warn))
        {
            var end = events.FirstOrDefault(r => r.Host == e.Host && r.Time >= e.Time && suffixes.Any(s => r.Message == e.Message + s))?.Time;
            incidents.Add(new Incident(e.Time, end, e.Host, e.Message, e.Severity));
        }

        var rows = devices.Select(d =>
        {
            var av = history.AvailabilityOf(d.Host, from, to);
            var samples = history.Range(d.Host, from, to);
            double? Avg(Func<MetricSample, double?> f) { var v = samples.Select(f).Where(x => x != null).Select(x => x!.Value).ToList(); return v.Count == 0 ? null : v.Average(); }
            return new DeviceRow(d, av.Percent, TimeSpan.FromSeconds((av.Total - av.Up) * (double)interval), Avg(s => s.Cpu), Avg(s => s.Mem), incidents.Count(i => i.Host == d.Host));
        }).ToList();

        var wan = new List<(Device, double, double, double, double, double, double)>();
        foreach (var r in devices.Where(d => d.Type == DeviceType.Router))
        {
            var s = history.Range(r.Host, from, to).Where(x => x.WanIn != null || x.WanOut != null).ToList();
            if (s.Count == 0) continue;
            var avgIn = s.Average(x => x.WanIn ?? 0); var avgOut = s.Average(x => x.WanOut ?? 0);
            var seconds = (Math.Min(to.Ticks, DateTime.Now.Ticks) - Math.Max(from.Ticks, s[0].Time.Ticks)) / (double)TimeSpan.TicksPerSecond;
            wan.Add((r, avgIn, avgOut, s.Max(x => x.WanIn ?? 0), s.Max(x => x.WanOut ?? 0), avgIn * seconds / 8 / 1e9, avgOut * seconds / 8 / 1e9));
        }

        var backups = devices.Select(d =>
        {
            var log = db.BackupLog.Where(l => l.Host == d.Host && l.Time >= from && l.Time <= to).ToList();
            return (d.Host, log.Count(l => l.Ok), log.Count(l => !l.Ok), log.Count(l => l.Changed), log.Select(l => (DateTime?)l.Time).Max());
        }).Where(b => b.Item2 + b.Item3 > 0).ToList();

        return new ReportData(client ?? L.T("Wszyscy klienci"), from, to, rows, incidents, wan, backups);
    }

    public static void WritePdf(ReportData r, string path)
    {
        PdfFonts.Install();
        var doc = new Document();
        doc.Info.Title = L.T($"Raport Rackline — {r.Client}");
        doc.Info.Author = "Rackline";
        var normal = doc.Styles[StyleNames.Normal]!;
        normal.Font.Name = "Segoe UI";
        normal.Font.Size = 9;
        normal.Font.Color = Ink;

        var sec = doc.AddSection();
        sec.PageSetup.PageFormat = PageFormat.A4;
        sec.PageSetup.LeftMargin = sec.PageSetup.RightMargin = Unit.FromCentimeter(1.8);
        sec.PageSetup.TopMargin = Unit.FromCentimeter(1.6);
        sec.PageSetup.BottomMargin = Unit.FromCentimeter(1.8);
        var footer = sec.Footers.Primary.AddParagraph();
        footer.Format.Font.Size = 7.5; footer.Format.Font.Color = Muted;
        footer.AddText(L.T($"Rackline {Infrastructure.AppInfo.Version} · wygenerowano {DateTime.Now:dd.MM.yyyy HH:mm} · strona "));
        footer.AddPageField(); footer.AddText(L.T(" z ")); footer.AddNumPagesField();

        var title = sec.AddParagraph(L.T("Raport stanu infrastruktury"));
        title.Format.Font.Size = 20; title.Format.Font.Bold = true;
        var sub = sec.AddParagraph($"{r.Client} · {r.From:dd.MM.yyyy} – {r.To.AddSeconds(-1):dd.MM.yyyy}");
        sub.Format.Font.Size = 11; sub.Format.Font.Color = Muted; sub.Format.SpaceAfter = 14;

        // KPIs
        var kpi = sec.AddTable();
        kpi.Borders.Width = 0;
        for (var i = 0; i < 4; i++) kpi.AddColumn(Unit.FromCentimeter(4.35));
        var row = kpi.AddRow();
        void Kpi(int c, string label, string value, Color color)
        {
            var cell = row.Cells[c];
            cell.Shading.Color = Head;
            cell.Borders.Width = 0.5; cell.Borders.Color = Line;
            var p = cell.AddParagraph(label); p.Format.Font.Color = Muted; p.Format.Font.Size = 8; p.Format.SpaceBefore = 6; p.Format.LeftIndent = 6;
            var v = cell.AddParagraph(value); v.Format.Font.Size = 16; v.Format.Font.Bold = true; v.Format.Font.Color = color; v.Format.SpaceAfter = 6; v.Format.LeftIndent = 6;
        }
        var downs = r.Incidents.Count(i => i.Severity == StatusKind.Down);
        Kpi(0, L.T("Dostępność (średnia)"), r.Sla is { } sla ? $"{sla:0.00} %" : L.T("brak danych"), r.Sla is >= 99.9 ? Green : r.Sla is >= 99 ? Amber : r.Sla == null ? Muted : Red);
        Kpi(1, L.T("Urządzenia"), r.Devices.Count.ToString(), Ink);
        Kpi(2, L.T("Awarie / ostrzeżenia"), $"{downs} / {r.Incidents.Count - downs}", downs > 0 ? Red : Ink);
        Kpi(3, L.T("Kopie udane / nieudane"), $"{r.Backups.Sum(b => b.Ok)} / {r.Backups.Sum(b => b.Failed)}", r.Backups.Sum(b => b.Failed) > 0 ? Amber : Ink);

        Heading(sec, L.T("Dostępność urządzeń"));
        Note(sec, L.T("Dostępność = odsetek odczytów, w których urządzenie odpowiadało; przestój szacowany z liczby nieudanych odczytów × interwał odczytu."));
        var t = Table(sec, (L.T("Urządzenie"), 4.2), (L.T("Typ / IP"), 3.6), (L.T("Dostępność"), 2.3), (L.T("Przestój"), 2.0), (L.T("Śr. CPU"), 1.7), (L.T("Śr. RAM"), 1.7), (L.T("Alerty"), 1.4));
        foreach (var d in r.Devices)
        {
            var x = t.AddRow();
            x.Cells[0].AddParagraph(d.Device.Host).Format.Font.Bold = true;
            if (r.Client == L.T("Wszyscy klienci")) x.Cells[0].AddParagraph(d.Device.Client).Format.Font.Color = Muted;
            x.Cells[1].AddParagraph($"{TypeName(d.Device.Type)} · {d.Device.Ip}");
            var s = x.Cells[2].AddParagraph(d.Sla is { } v ? $"{v:0.00} %" : "—");
            s.Format.Font.Bold = true; s.Format.Font.Color = d.Sla is >= 99.9 ? Green : d.Sla is >= 99 ? Amber : d.Sla == null ? Muted : Red;
            x.Cells[3].AddParagraph(d.Downtime.TotalMinutes < 1 ? "—" : Dur(d.Downtime));
            x.Cells[4].AddParagraph(d.Cpu is { } c ? $"{c:0} %" : "—");
            x.Cells[5].AddParagraph(d.Mem is { } m ? $"{m:0} %" : "—");
            x.Cells[6].AddParagraph(d.Alerts.ToString());
        }

        Heading(sec, L.T("Incydenty"));
        if (r.Incidents.Count == 0) Note(sec, L.T("Brak awarii i ostrzeżeń w tym okresie."));
        else
        {
            var it = Table(sec, (L.T("Początek"), 2.8), (L.T("Urządzenie"), 3.3), (L.T("Zdarzenie"), 7.4), (L.T("Czas trwania"), 3.4));
            foreach (var i in r.Incidents.OrderBy(i => i.Start).Take(300))
            {
                var x = it.AddRow();
                x.Cells[0].AddParagraph(i.Start.ToString("dd.MM HH:mm"));
                x.Cells[1].AddParagraph(i.Host);
                var m = x.Cells[2].AddParagraph(i.Message); m.Format.Font.Color = i.Severity == StatusKind.Down ? Red : Ink;
                x.Cells[3].AddParagraph(i.Duration is { } dd ? Dur(dd) : L.T("trwa / brak rozwiązania"));
            }
            if (r.Incidents.Count > 300) Note(sec, L.T($"… oraz {r.Incidents.Count - 300} kolejnych (pełna lista: Rackline → Zdarzenia → Eksport CSV)."));
        }

        if (r.Wan.Count > 0)
        {
            Heading(sec, L.T("Łącze internetowe (WAN)"));
            var wt = Table(sec, ("Router", 4.0), (L.T("Średnio ↓ / ↑"), 3.8), (L.T("Szczyt ↓ / ↑"), 3.8), (L.T("Przesłano ↓ / ↑"), 5.3));
            foreach (var w in r.Wan)
            {
                var x = wt.AddRow();
                x.Cells[0].AddParagraph(w.Router.Host).Format.Font.Bold = true;
                x.Cells[1].AddParagraph($"{Mbps(w.AvgIn)} / {Mbps(w.AvgOut)}");
                x.Cells[2].AddParagraph($"{Mbps(w.PeakIn)} / {Mbps(w.PeakOut)}");
                x.Cells[3].AddParagraph($"{w.GbIn.ToString("0.#", Pl)} GB / {w.GbOut.ToString("0.#", Pl)} GB");
            }
        }

        Heading(sec, L.T("Kopie konfiguracji"));
        if (r.Backups.Count == 0) Note(sec, L.T("Brak kopii w tym okresie (kopie wymagają loginu SSH urządzenia i uruchomionego Rackline)."));
        else
        {
            var bt = Table(sec, (L.T("Urządzenie"), 5.0), (L.T("Udane"), 2.4), (L.T("Nieudane"), 2.4), (L.T("Zmiany konfiguracji"), 3.6), (L.T("Ostatnia kopia"), 3.5));
            foreach (var b in r.Backups)
            {
                var x = bt.AddRow();
                x.Cells[0].AddParagraph(b.Host).Format.Font.Bold = true;
                x.Cells[1].AddParagraph(b.Ok.ToString());
                var f = x.Cells[2].AddParagraph(b.Failed.ToString()); if (b.Failed > 0) f.Format.Font.Color = Red;
                x.Cells[3].AddParagraph(b.Changed.ToString());
                x.Cells[4].AddParagraph(b.Last?.ToString("dd.MM HH:mm") ?? "—");
            }
        }

        var renderer = new PdfDocumentRenderer { Document = doc };
        renderer.RenderDocument();
        renderer.PdfDocument.Save(path);
    }

    private static void Heading(Section sec, string text)
    {
        var p = sec.AddParagraph(text);
        p.Format.Font.Size = 12.5; p.Format.Font.Bold = true; p.Format.SpaceBefore = 18; p.Format.SpaceAfter = 4; p.Format.KeepWithNext = true;
    }

    private static void Note(Section sec, string text)
    {
        var p = sec.AddParagraph(text);
        p.Format.Font.Color = Muted; p.Format.Font.Size = 8; p.Format.SpaceAfter = 6;
    }

    private static Table Table(Section sec, params (string Title, double Cm)[] cols)
    {
        var t = sec.AddTable();
        t.Borders.Bottom.Width = 0.5; t.Borders.Bottom.Color = Line;
        t.TopPadding = 3; t.BottomPadding = 3; t.LeftPadding = 4;
        foreach (var c in cols) t.AddColumn(Unit.FromCentimeter(c.Cm));
        var h = t.AddRow();
        h.HeadingFormat = true; h.Shading.Color = Head; h.Format.Font.Bold = true; h.Format.Font.Color = Muted; h.Format.Font.Size = 8;
        for (var i = 0; i < cols.Length; i++) h.Cells[i].AddParagraph(cols[i].Title);
        t.Rows.LeftIndent = 0;
        return t;
    }

    private static string TypeName(DeviceType t) => t switch { DeviceType.Router => "Router", DeviceType.Switch => "Switch", DeviceType.AccessPoint => "Access point", DeviceType.Ups => "UPS", DeviceType.Storage => L.T("NAS / macierz"), DeviceType.Hypervisor => L.T("Hiperwizor"), DeviceType.Service => L.T("Usługa"), _ => L.T("Serwer") };
    private static string Mbps(double bps) => (bps / 1e6).ToString(bps < 10e6 ? "0.0" : "0", Pl) + " Mb/s";
    private static string Dur(TimeSpan d) => d.TotalDays >= 1 ? $"{(int)d.TotalDays} d {d.Hours} h" : d.TotalHours >= 1 ? $"{(int)d.TotalHours} h {d.Minutes} min" : $"{Math.Max(1, (int)Math.Round(d.TotalMinutes))} min";
}
