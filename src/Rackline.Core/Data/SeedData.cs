using Rackline.Infrastructure;
using Rackline.Models;

namespace Rackline.Data;

/// <summary>Sample data from the "Rackline v2" design, used on first run and on reset.</summary>
public static class SeedData
{
    public const string DefaultAdminEmail = "a.kowalczyk@msp-serwis.pl";
    public const string DefaultAdminPassword = "Rackline2026!";

    /// <summary>
    /// Removes everything that came from the design's sample data: demo devices and their alerts / backups,
    /// the sample topology, sample users without a password (except <paramref name="keep"/>) and sample clients
    /// that no longer have devices. Own devices, the vault and real users stay.
    /// </summary>
    public static void RemoveSamples(AppDatabase db, User? keep)
    {
        var sample = Create();
        var demoHosts = db.Devices.Where(d => d.IsDemo).Select(d => d.Host).Concat(sample.Devices.Select(d => d.Host))
            .Concat(sample.Alerts.Select(a => a.Host)).Concat(sample.Backups.Select(b => b.Host)).ToHashSet();
        var ownHosts = db.Devices.Where(d => !d.IsDemo).Select(d => d.Host).ToHashSet();
        demoHosts.ExceptWith(ownHosts);

        db.Devices.RemoveAll(d => d.IsDemo);
        db.Alerts.RemoveAll(a => demoHosts.Contains(a.Host));
        db.Backups.RemoveAll(b => demoHosts.Contains(b.Host));
        db.Topology.Clear();

        var sampleEmails = sample.Users.Select(u => u.Email).ToHashSet(StringComparer.OrdinalIgnoreCase);
        db.Users.RemoveAll(u => u != keep && sampleEmails.Contains(u.Email) && u.PasswordHash == null);

        var sampleClients = sample.Clients.Select(c => c.Name).ToHashSet();
        db.Clients.RemoveAll(c => sampleClients.Contains(c.Name) && !db.Devices.Any(d => d.Client == c.Name));
        if (db.Clients.Count == 0) db.Clients.Add(new Client { Name = L.T("Moja firma"), Initials = "MF", Sla = "99,9%", AvatarIndex = 0 });
    }

    public static AppDatabase Create()
    {
        var db = new AppDatabase();

        db.Clients.AddRange(new[]
        {
            new Client { Initials = "HB", Name = "Hotel Bałtyk", Sla = "99,98%", AvatarIndex = 0 },
            new Client { Initials = "KW", Name = "Kancelaria Wiśniewski", Sla = "100%", AvatarIndex = 1 },
            new Client { Initials = "LG", Name = "Logistyka Sp. z o.o.", Sla = "99,71%", AvatarIndex = 2 },
            new Client { Initials = "GB", Name = "Gmina Brzeziny", Sla = "99,95%", AvatarIndex = 3 },
        });

        Device D(StatusKind st, string host, string ip, DeviceType t, string model, string sys, string client, string up, string bk, string loc = "") =>
            new() { Status = st, Host = host, Ip = ip, Type = t, Model = model, System = sys, Client = client, Uptime = up, LastBackup = Day(bk), LastBackupFailed = bk.StartsWith("Błąd"), Location = loc, IsDemo = true };
        // "dziś 02:00" / "Błąd · 02:05": translate the leading word only
        static string Day(string s) => s.IndexOf(' ') is var i and > 0 ? L.T(s[..i]) + s[i..] : L.T(s);

        db.Devices.AddRange(new[]
        {
            D(StatusKind.Ok, "core-sw-01", "10.10.0.2", DeviceType.Switch, "Cisco C9300-48P", "IOS-XE 17.9.4", "Hotel Bałtyk", "142 d", "dziś 02:00", L.T("Serwerownia A")),
            D(StatusKind.Ok, "edge-rt-01", "10.10.0.1", DeviceType.Router, "MikroTik CCR2004", "RouterOS 7.16.1", "Hotel Bałtyk", "88 d", "dziś 02:00", L.T("Serwerownia A")),
            D(StatusKind.Warn, "ap-lobby-03", "10.10.20.13", DeviceType.AccessPoint, "Ubiquiti U6-Pro", "UniFi 6.6.77", "Hotel Bałtyk", "2 h", "dziś 02:01", "Lobby"),
            D(StatusKind.Ok, "srv-dc01", "192.168.1.10", DeviceType.Server, "Dell PowerEdge R650", "Windows Server 2022", "Kancelaria Wiśniewski", "31 d", "dziś 02:03"),
            D(StatusKind.Warn, "srv-files", "192.168.1.12", DeviceType.Server, "HPE ProLiant DL380", "Windows Server 2019", "Kancelaria Wiśniewski", "31 d", "dziś 02:04"),
            D(StatusKind.Ok, "sw-biuro-01", "192.168.1.2", DeviceType.Switch, "HPE Aruba 2930F", "WC.16.11", "Kancelaria Wiśniewski", "204 d", "dziś 02:00"),
            D(StatusKind.Ok, "fw-gw-01", "172.16.0.1", DeviceType.Router, "Juniper SRX345", "Junos 22.4R3", "Logistyka Sp. z o.o.", "67 d", "dziś 02:00"),
            D(StatusKind.Down, "sw-magazyn-02", "172.16.4.3", DeviceType.Switch, "Aruba CX 6100", "AOS-CX 10.13", "Logistyka Sp. z o.o.", "—", "wczoraj 02:00", L.T("Magazyn B")),
            D(StatusKind.Ok, "srv-erp", "172.16.0.20", DeviceType.Server, "HPE ProLiant DL360", "Ubuntu 22.04 LTS", "Logistyka Sp. z o.o.", "12 d", "Błąd · 02:05"),
            D(StatusKind.Ok, "rt-ug-01", "10.50.0.1", DeviceType.Router, "Cisco ISR 4331", "IOS-XE 17.6.5", "Gmina Brzeziny", "311 d", "dziś 09:15"),
            D(StatusKind.Warn, "sw-ug-core", "10.50.0.2", DeviceType.Switch, "Juniper EX2300-48P", "Junos 21.4R3", "Gmina Brzeziny", "96 d", "dziś 02:00"),
        });

        db.Devices[0].Detail = CoreSwitchDetail();

        Alert A(string time, StatusKind sev, string host, string client, string msg, string state) =>
            new() { Time = time, Severity = sev, Host = host, Client = client, Message = msg, State = state };

        db.Alerts.AddRange(new[]
        {
            A("14:32", StatusKind.Down, "sw-magazyn-02", "Logistyka Sp. z o.o.", L.T("Urządzenie nie odpowiada"), "Nowy"),
            A("14:18", StatusKind.Down, "fw-gw-01", "Logistyka Sp. z o.o.", L.T("Interfejs ge-0/0/3 nieaktywny"), "Nowy"),
            A("13:55", StatusKind.Warn, "srv-files", "Kancelaria Wiśniewski", L.T("Wolumin D: zajęty w 91%"), "M. Zieliński"),
            A("13:40", StatusKind.Warn, "sw-ug-core", "Gmina Brzeziny", L.T("CPU 87% przez 15 min"), "Nowy"),
            A("12:02", StatusKind.Warn, "ap-lobby-03", "Hotel Bałtyk", L.T("Restart urządzenia (watchdog)"), "P. Dąbrowski"),
            A("11:47", StatusKind.Warn, "srv-erp", "Logistyka Sp. z o.o.", L.T("Kopia konfiguracji nieudana"), "Nowy"),
            A("09:15", StatusKind.Info, "rt-ug-01", "Gmina Brzeziny", L.T("Wykryto zmianę konfiguracji"), "Nowy"),
            A("08:30", StatusKind.Ok, "edge-rt-01", "Hotel Bałtyk", L.T("Utrata pakietów WAN 4% — ustąpiła"), "Rozwiązany"),
            A("06:12", StatusKind.Ok, "srv-dc01", "Kancelaria Wiśniewski", L.T("Usługa NTDS zrestartowana"), "Rozwiązany"),
            A("02:04", StatusKind.Ok, "srv-backup", "Gmina Brzeziny", L.T("Temperatura dysku 58 °C — ustąpiła"), "Rozwiązany"),
        });
        var critical = db.Alerts[0];
        critical.Location = "Logistyka Sp. z o.o. · " + L.T("Magazyn B");
        critical.Duration = "4 min 12 s";
        critical.Impact = L.T("14 urządzeń");
        critical.Timeline = new()
        {
            new() { Time = "14:17", Message = L.T("Ruch na łączu do Magazyn B spada do zera"), Kind = StatusKind.Muted },
            new() { Time = "14:18", Message = L.T("fw-gw-01: ge-0/0/3 nieaktywny — prawdopodobna przyczyna"), Kind = StatusKind.Warn },
            new() { Time = "14:32", Message = L.T("Brak odpowiedzi ICMP i SNMP z 3 sond"), Kind = StatusKind.Down },
            new() { Time = "14:33", Message = L.T("Powiadomiono dyżur: Teams #noc-logistyka, SMS"), Kind = StatusKind.Info },
        };

        BackupEntry B(string host, string client, string model, string when, int versions, StatusKind st, string label) =>
            new() { Host = host, Client = client, Model = model, When = when, Versions = versions, Status = st, Result = label };

        db.Backups.AddRange(new[]
        {
            B("rt-ug-01", "Gmina Brzeziny", "Cisco ISR 4331", "dziś 09:15", 142, StatusKind.Info, "Zmiana"),
            B("core-sw-01", "Hotel Bałtyk", "Cisco C9300", "dziś 02:00", 87, StatusKind.Ok, "Bez zmian"),
            B("edge-rt-01", "Hotel Bałtyk", "MikroTik CCR2004", "dziś 02:00", 64, StatusKind.Info, "Zmiana"),
            B("sw-biuro-01", "Kancelaria Wiśniewski", "Aruba 2930F", "dziś 02:00", 51, StatusKind.Ok, "Bez zmian"),
            B("fw-gw-01", "Logistyka Sp. z o.o.", "Juniper SRX345", "dziś 02:00", 118, StatusKind.Info, "Zmiana"),
            B("srv-erp", "Logistyka Sp. z o.o.", "Ubuntu · /etc", "dziś 02:05", 40, StatusKind.Down, "Błąd"),
            B("sw-magazyn-02", "Logistyka Sp. z o.o.", "Aruba CX 6100", "wczoraj", 33, StatusKind.Down, "Błąd"),
            B("sw-ug-core", "Gmina Brzeziny", "Juniper EX2300", "dziś 02:00", 76, StatusKind.Ok, "Bez zmian"),
            B("hap-sala", "Gmina Brzeziny", "MikroTik hAP ax³", "dziś 02:00", 12, StatusKind.Ok, "Bez zmian"),
        });
        db.Backups[0].Diff = RtUgDiff();

        var (salt, hash) = PasswordHasher.Hash(DefaultAdminPassword);
        User U(string ini, string name, string email, string role, string scope, string mfa, string last, StatusKind st, string state, int i) =>
            new() { Initials = ini, Name = name, Email = email, Role = role, Scope = scope, Mfa = mfa, LastActive = last, Status = st, State = state, AvatarIndex = (i + 3) % 6 };

        db.Users.AddRange(new[]
        {
            U("AK", "Anna Kowalczyk", DefaultAdminEmail, "Administrator", "Wszyscy klienci", L.T("Aplikacja"), L.T("teraz"), StatusKind.Ok, "Aktywne", 0),
            U("MZ", "Marek Zieliński", "m.zielinski@msp-serwis.pl", "Inżynier sieci", "Hotel Bałtyk, Logistyka", L.T("Klucz FIDO2"), L.T($"{12} min temu"), StatusKind.Ok, "Aktywne", 1),
            U("PD", "Piotr Dąbrowski", "p.dabrowski@msp-serwis.pl", "Technik L1", "Hotel Bałtyk, Gmina", L.T("Aplikacja"), L.T($"{1} h temu"), StatusKind.Ok, "Aktywne", 2),
            U("KN", "Katarzyna Nowicka", "k.nowicka@msp-serwis.pl", "Inżynier sieci", "Kancelaria Wiśniewski", L.T("Aplikacja"), L.T("wczoraj"), StatusKind.Ok, "Aktywne", 3),
            U("EL", "Ewa Lewandowska", "audyt@kancelaria-wisniewski.pl", "Audytor", "Kancelaria Wiśniewski", "SMS", L.T($"{3} dni temu"), StatusKind.Info, "Gość", 4),
            U("TW", "Tomasz Wójcik", "t.wojcik@msp-serwis.pl", "Inżynier sieci", "Logistyka", "—", L.T($"{41} dni temu"), StatusKind.Warn, "Zawieszone", 5),
        });
        db.Users[0].PasswordSalt = salt;
        db.Users[0].PasswordHash = hash;

        db.Roles.AddRange(new[] { "Administrator", "Inżynier sieci", "Technik L1", "Audytor" });
        Permission P(string name, params string[] cells) => new() { Name = name, Cells = cells.ToList() };
        db.Permissions.AddRange(new[]
        {
            P("Podgląd urządzeń i metryk", "Pełny", "Pełny", "Pełny", "Odczyt"),
            P("Konsola SSH / Telnet", "Pełny", "Pełny", "Tylko show", "—"),
            P("Zmiana konfiguracji", "Pełny", "Pełny", "—", "—"),
            P("Przywracanie kopii", "Pełny", "Z akceptacją", "—", "—"),
            P("Sejf poświadczeń", "Pełny", "Użycie", "Użycie", "—"),
            P("Użytkownicy i klienci", "Pełny", "—", "—", "Odczyt"),
        });

        void S(string vendor, string name, string cmd) => db.Snippets.Add(new Snippet { Vendor = vendor, Name = name, Command = cmd });
        S("Cisco", L.T("Stan interfejsów"), "show ip interface brief");
        S("Cisco", L.T("Błędy portu"), "show interfaces {port} counters errors");
        S("Cisco", L.T("Sąsiedzi CDP"), "show cdp neighbors detail");
        S("Cisco", L.T("Tablica MAC"), "show mac address-table");
        S("Cisco", L.T("Zapis konfiguracji"), "copy run start");
        S("Cisco", L.T("Logi z ostatniej godziny"), "show logging | include {data}");
        S("MikroTik", L.T("Interfejsy"), "/interface print brief");
        S("MikroTik", L.T("Adresy IP"), "/ip address print");
        S("MikroTik", L.T("Sąsiedzi"), "/ip neighbor print");
        S("MikroTik", L.T("Eksport konfiguracji"), "/export compact");
        S("Linux", L.T("Obciążenie"), "uptime");
        S("Linux", L.T("Miejsce na dyskach"), "df -h");
        S("Linux", L.T("Usługi z błędami"), "systemctl --failed");
        S("Linux", L.T("Porty nasłuchujące"), "ss -tulpn");

        TopologyNode T(string name, string model, double x, double y, StatusKind st, string ip, string nb, string vlan, string cpu, string root) =>
            new() { Name = name, Model = model, X = x, Y = y, Status = st, Ip = ip, Neighbors = nb, Vlan = vlan, Cpu = cpu, StpRoot = root };
        db.Topology.AddRange(new[]
        {
            T("edge-rt-01", "MikroTik CCR2004", 290, 140, StatusKind.Ok, "10.10.0.1", "2", "4", "41%", L.T("Nie")),
            T("core-sw-01", "Cisco C9300-48P", 290, 260, StatusKind.Ok, "10.10.0.2", "6", "9", "34%", L.T("Tak")),
            T("srv-hv01", "Dell R650 · Hyper-V", 600, 260, StatusKind.Ok, "10.10.0.10", "1", "6", "22%", "—"),
            T("sw-p0", L.T("Aruba 2930F · recepcja"), 0, 400, StatusKind.Ok, "10.10.0.20", "3", "5", "9%", L.T("Nie")),
            T("sw-p1", L.T("Aruba 2930F · piętro 1"), 210, 400, StatusKind.Ok, "10.10.0.21", "2", "5", "7%", L.T("Nie")),
            T("sw-p2", L.T("Aruba 2930F · piętro 2"), 400, 400, StatusKind.Ok, "10.10.0.22", "2", "5", "8%", L.T("Nie")),
            T("nas-01", "Synology RS1221+", 590, 400, StatusKind.Ok, "10.10.0.30", "2", "1", "12%", "—"),
            T("ap-lobby-03", "U6-Pro · lobby", -40, 560, StatusKind.Warn, "10.10.20.13", "1", "2", "—", "—"),
            T("ap-p0-02", L.T("U6-Pro · restauracja"), 130, 560, StatusKind.Ok, "10.10.20.12", "1", "2", "—", "—"),
            T("ap-p1-01", L.T("U6-LR · korytarz"), 300, 560, StatusKind.Ok, "10.10.21.11", "1", "2", "—", "—"),
            T("ap-p2-01", L.T("U6-LR · korytarz"), 500, 560, StatusKind.Ok, "10.10.22.11", "1", "2", "—", "—"),
        });

        return db;
    }

    private static double[] Spark(int seed, double @base, double amp) =>
        Enumerable.Range(0, 24).Select(i => @base + Math.Sin(i * 0.9 + seed) * amp + Math.Sin(i * 2.3 + seed) * amp * 0.4).ToArray();

    private static DeviceDetail CoreSwitchDetail()
    {
        string PortState(int n) => n == 12 ? "err" : n == 47 ? "dis" : new[] { 19, 23, 31, 35, 39, 43, 44, 48 }.Contains(n) ? "down" : "up";
        InterfaceRow I(string port, string desc, string st, string vlan, string speed, string traffic, string poe) => new()
        {
            Port = port, Description = desc, Vlan = vlan, Speed = speed, Traffic = traffic, Poe = poe,
            State = st == "up" ? L.T("Aktywny") : st == "err" ? L.T("Błędy CRC") : L.T("Brak linku"),
            Status = st == "up" ? StatusKind.Ok : st == "err" ? StatusKind.Down : StatusKind.Muted,
        };

        return new DeviceDetail
        {
            ModelLong = "Cisco Catalyst 9300-48P",
            Area = L.T("Serwerownia A"),
            Metrics = new()
            {
                new() { Label = "CPU", Sub = L.T("4 rdzenie"), Value = "34%", Spark = Spark(1, 0.35, 0.12) },
                new() { Label = L.T("Pamięć"), Sub = "4,9 / 8 GB", Value = "61%", Spark = Spark(3, 0.6, 0.04) },
                new() { Label = L.T("Temperatura"), Sub = L.T("wlot"), Value = "41 °C", Spark = Spark(5, 0.45, 0.06) },
                new() { Label = "PoE", Sub = L.T("z 740 W"), Value = "312 W", Spark = Spark(2, 0.42, 0.08) },
            },
            Ports = Enumerable.Range(1, 48).Select(PortState).ToList(),
            Uplinks = new() { new() { Name = "Te1", Up = true }, new() { Name = "Te2", Up = true }, new() { Name = "Te3" }, new() { Name = "Te4" } },
            Interfaces = new()
            {
                I("Te1/1/1", "Uplink edge-rt-01", "up", "trunk", "10G", "2,1 Gb/s / 640 Mb/s", "—"),
                I("Te1/1/2", "srv-hv01 · Po1", "up", "trunk", "10G", "1,4 Gb/s / 1,9 Gb/s", "—"),
                I("Gi1/0/1", L.T("sw-p0 recepcja"), "up", "trunk", "1G", "212 / 96 Mb/s", "—"),
                I("Gi1/0/12", "ap-lobby-03", "err", "20, 30", "1G", "CRC: 1 284 / h", "15,4 W"),
                I("Gi1/0/14", L.T("Kamera hol"), "up", "40", "100M", "4,2 / 0,1 Mb/s", "6,1 W"),
                I("Gi1/0/19", L.T("Rezerwa"), "down", "1", "—", "—", "—"),
            },
            Info = new()
            {
                new(L.T("Adres IP"), "10.10.0.2"), new("MAC", "a0:3d:6f:12:8c:40"), new(L.T("Nr seryjny"), "FOC2741X0LQ"), new(L.T("Lokalizacja"), L.T("Szafa 2, U32")),
                new("Uptime", L.T("142 dni")), new("Monitoring", "SNMP v3 · 60 s"), new(L.T("Gwarancja"), L.T("do 14.03.2028")), new(L.T("Ostatnia kopia"), L.T("dziś") + " 02:00"),
            },
            Events = new()
            {
                new() { Time = L.T("dziś, 12:02"), Message = L.T("Gi1/0/12 — wzrost błędów CRC") },
                new() { Time = L.T("dziś, 02:00"), Message = L.T("Kopia v87 — bez zmian") },
                new() { Time = "28.11, 16:40", Message = L.T("Zmiana VLAN 30 (M. Zieliński)") },
                new() { Time = "21.11, 09:12", Message = L.T("Aktualizacja do IOS-XE 17.9.4") },
            },
        };
    }

    private static ConfigDiff RtUgDiff()
    {
        DiffLine L(string n, char k, string t) => new() { Number = n, Kind = k, Text = t };
        return new ConfigDiff
        {
            Title = Rackline.Infrastructure.L.T("v142 (dziś 09:15) ↔ v141 (wczoraj 02:00)"),
            Added = 4, Removed = 2, RestoreVersion = "v141",
            Lines = new()
            {
                L("41", ' ', "!"), L("42", ' ', "interface GigabitEthernet0/0/1"), L("43", ' ', " description LAN-UG"),
                L("44", '-', " ip address 10.50.0.1 255.255.255.0"), L("44", '+', " ip address 10.50.0.1 255.255.254.0"),
                L("45", ' ', " ip nat inside"), L("46", ' ', " negotiation auto"), L("47", ' ', "!"),
                L("88", ' ', "ip access-list extended MGMT-IN"), L("89", ' ', " permit tcp 10.50.0.0 0.0.0.255 any eq 22"),
                L("90", '+', " permit tcp host 10.0.99.5 any eq 22"), L("91", '+', " permit udp host 10.0.99.5 any eq snmp"),
                L("92", ' ', " deny   ip any any log"), L("93", ' ', "!"),
                L("121", ' ', "ntp server 0.pl.pool.ntp.org"), L("122", '-', "ntp server 1.pl.pool.ntp.org"), L("122", '+', "ntp server tempus1.gum.gov.pl prefer"),
                L("123", ' ', "!"), L("140", ' ', "line vty 0 4"), L("141", ' ', " transport input ssh"), L("142", ' ', " exec-timeout 15 0"),
            },
        };
    }
}
