using Rackline.Infrastructure;
using Rackline.Models;

namespace Rackline.Services;

/// <summary>
/// 3.23: what changed on a router's Internet link between two readings — dropped PPPoE sessions, the port towards the
/// ONT losing link or speed, loss to the operator's gateway — written to the timeline (kind "wan") and raised as alerts.
/// Owner thread (called from the polling round's Apply).
/// </summary>
public sealed class WanWatch
{
    public const string NoSession = "Brak sesji WAN";
    public const string Unstable = "Łącze WAN niestabilne";
    public const string SlowPort = "Port WAN z obniżoną prędkością";
    public const string GatewayLoss = "Straty do bramy operatora";

    private sealed class State
    {
        public readonly List<DateTime> Drops = new();
        public long MaxSpeed;
        public string? SpeedPort;
        public DateTime? SlowSince;
        /// <summary>The gateway answered ping at least once — many concentrators never do (100% loss is then not a fault).</summary>
        public bool GatewayAnswers;
    }
    private readonly Dictionary<string, State> _state = new();

    /// <param name="rebooted">The router itself restarted between the readings (its counters start from zero).</param>
    public void Check(AppDatabase db, Device d, WanStatus? old, WanStatus? now, bool rebooted, Action<StatusKind, string, string?> evt, DateTime? at = null)
    {
        if (now == null) return;
        var time = at ?? DateTime.Now;
        if (!_state.TryGetValue(d.Host, out var st))
        {
            if (_state.Count > db.Devices.Count + 20)
                foreach (var gone in _state.Keys.Where(h => !db.Devices.Any(x => x.Host == h)).ToList()) _state.Remove(gone);
            _state[d.Host] = st = new State();
        }
        st.Drops.RemoveAll(t => time - t > TimeSpan.FromHours(1));
        var name = now.Kind == "PPPoE" ? "PPPoE" : "WAN";

        if (old != null && old.Kind == now.Kind && old.Interface == now.Interface && !rebooted)
        {
            // A dropped session: the drop counter went up, or (no counter) the session started again.
            var drops = now.Reconnects is { } r && old.Reconnects is { } o ? Math.Max(0, r - o)
                : now.Up && old.Up && now.SessionSeconds is { } s1 && old.SessionSeconds is { } s0 && s1 < s0 ? 1 : 0;
            if (drops > 0)
            {
                for (var i = 0; i < Math.Min(drops, 10); i++) st.Drops.Add(time);
                var lasted = old.SessionSeconds is { } ls ? L.T($" — trwała {Format.Minutes(ls / 60.0)}") : "";
                evt(StatusKind.Warn, drops > 1 ? L.T($"Sesja {name} zerwana {drops}×") : now.Up ? L.T($"Sesja {name} zerwana i wznowiona{lasted}") : L.T($"Sesja {name} zerwana{lasted}"),
                    now.Reconnects is { } total ? L.T($"{now.Interface}: zerwań od uruchomienia routera {total}") : now.Interface);
            }
            if (old.Up && !now.Up) evt(StatusKind.Down, L.T($"Brak sesji {name} ({now.Interface})"), null);
            else if (!old.Up && now.Up && drops == 0) evt(StatusKind.Ok, L.T($"Sesja {name} połączona ({now.Interface})"), now.PublicIp);

            if (now.Port != null && now.Port == old.Port)
            {
                if (now.PortLinkDowns is { } pd && old.PortLinkDowns is { } po && pd > po)
                    evt(StatusKind.Warn, L.T($"Port {now.Port} (do ONT / modemu) stracił link"), L.T($"Zaników linku od uruchomienia routera: {pd}"));
                if (now.PortSpeedMbps is { } sp && old.PortSpeedMbps is { } so && sp != so && sp > 0)
                    evt(sp < so ? StatusKind.Warn : StatusKind.Info, L.T($"Port {now.Port}: prędkość {so} → {sp} Mb/s"), null);
            }
        }

        // Alerts
        if (!now.Up && old is { Up: false })
            Alerts.Raise(db, d, StatusKind.Down, NoSession, L.T($"Brak sesji {name} — brak Internetu"), L.T($"{now.Interface} nie jest połączony w dwóch kolejnych odczytach"));
        else if (now.Up) Alerts.Resolve(db, d, NoSession, L.T($"Sesja {name} połączona"));

        if (st.Drops.Count >= 3)
            Alerts.Raise(db, d, StatusKind.Warn, Unstable, L.T($"Łącze WAN niestabilne ({st.Drops.Count} zerwań w godzinę)"),
                L.T($"Sesja {name} na {now.Interface} zrywa się — sprawdź linię / ONT albo zgłoś operatorowi"));
        else if (st.Drops.Count == 0) Alerts.Resolve(db, d, Unstable, L.T("Godzina bez zerwań sesji"));

        if (now.PortSpeedMbps is { } speed && speed > 0)
        {
            // The baseline belongs to one port; a lower speed that stays for a day (new ONT, port set on purpose) becomes the new normal.
            if (st.SpeedPort != now.Port) { st.SpeedPort = now.Port; st.MaxSpeed = 0; st.SlowSince = null; }
            if (speed > st.MaxSpeed) st.MaxSpeed = speed;
            if (speed < st.MaxSpeed && st.SlowSince is { } since && time - since > TimeSpan.FromHours(24)) { st.MaxSpeed = speed; st.SlowSince = null; }
            if (speed < st.MaxSpeed)
            {
                st.SlowSince ??= time;
                Alerts.Raise(db, d, StatusKind.Warn, SlowPort, L.T($"Port {now.Port} pracuje z prędkością {speed} Mb/s (było {st.MaxSpeed})"),
                    L.T("Spadek prędkości portu do ONT / modemu: zwykle kabel, wtyczka albo port w ONT"));
            }
            else { st.SlowSince = null; Alerts.Resolve(db, d, SlowPort, L.T($"Port {now.Port}: {speed} Mb/s")); }
        }

        if (now.GatewayLoss is { } loss)
        {
            if (loss < 100) st.GatewayAnswers = true;
            if (loss >= 30 && old?.GatewayLoss is >= 30 && st.GatewayAnswers)
                Alerts.Raise(db, d, StatusKind.Warn, GatewayLoss, L.T($"Straty do bramy operatora ({loss:0}%)"),
                    L.T($"Ping z routera do {now.Gateway}: strata {loss:0}% w dwóch kolejnych odczytach — problem po stronie linii lub operatora"));
            else if (loss < 10) Alerts.Resolve(db, d, GatewayLoss, L.T($"Strata do bramy {loss:0}%"));
        }
    }
}
