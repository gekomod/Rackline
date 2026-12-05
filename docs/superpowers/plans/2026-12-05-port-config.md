# Rackline 3.11 — konfiguracja portów: plan wykonania

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Edycja pojedynczego portu fizycznego (stan, opis, VLAN, PoE, prędkość) z zakładki „Interfejsy” dla MikroTik, Allied Telesis GS948MX i Cisco.

**Architecture:** Wspólny model `PortConfig` + diff/podsumowanie; trzy sterowniki `IPortDriver` (MikroTik REST/SSH, Allied SNMP SET + `write` przez SSH, Cisco CLI przez SSH) z czystymi, testowalnymi „plannerami” poleceń; okno edycji na `FormDialogViewModel` (formularz → podsumowanie → zastosuj), zdarzenie w `Hub.Event`, odświeżenie odczytu.

**Tech Stack:** .NET 8 WPF, SharpSnmpLib, SSH.NET (Renci), xUnit (nowy projekt testów).

**Spec:** `docs/superpowers/specs/2026-12-05-port-config-design.md`

## Global Constraints

- Wersja: `RacklineVersion` = `3.11.0` w `Directory.Build.props`.
- Uprawnienie `Access.Change`, nowa nazwa: `Aktualizacje, zasilanie, porty i szablony` (migracja zapisanych ról).
- Edycja tylko portów fizycznych (`IfStat.IsPhysical`), nie dla `Device.IsDemo`, tylko z `Shell.CanChange`.
- Nie tworzymy ani nie usuwamy VLAN-ów na urządzeniu — wybór tylko spośród istniejących.
- Teksty UI po polsku z pełnymi znakami diakrytycznymi.
- Zdarzenia: `Hub.Event(device, "action", kind, "Port {nazwa}: …", "… · użytkownik Rackline: {Shell.User.Name}")`.
- Testy GUI tylko z `Rackline.exe --data <katalog w scratchpadzie>`; nigdy nie dotykać `%LOCALAPPDATA%\Rackline`; bez SendKeys.
- Render okna sprawdzić przy wysokości 740 px i ~560 px.
- Przed każdym commitem: `git status` — nie może być `tools/LicenseGen`, `*.pem`, `*.lic`.

## Review Focus

1. Port, przez który Rackline łączy się z urządzeniem: wyłączenie / zmiana PVID bez zaznaczenia „Rozumiem…” musi być zablokowane (test w Task 2 i Task 7).
2. MikroTik: port „mieszany” (PVID 1 + tagged 10,20) — zmiana samego opisu nie może ruszyć członkostwa VLAN (test w Task 4).
3. MikroTik: wpis `vlan-ids=10,20` dzielony z innymi portami — zdjęcie portu z VLAN 20 nie może zmienić VLAN 10 dla innych portów (test w Task 4).
4. Cisco: `% Invalid input` w połowie zmian — brak `write memory`, błąd z treścią odpowiedzi (test w Task 5).
5. Allied: SET przeszedł, ale `write` przez SSH nie (brak loginu / błąd) — wynik „niezapisane na stałe”, nie sukces (test w Task 3).

---

### Task 1: Projekt testów, model `PortConfig`, listy VLAN, diff

**Files:**
- Create: `tests/Rackline.Tests/Rackline.Tests.csproj` (net8.0-windows, xUnit, `<UseWPF>true</UseWPF>`, ProjectReference `..\..\src\Rackline\Rackline.csproj`)
- Create: `src/Rackline/Models/PortConfig.cs`
- Test: `tests/Rackline.Tests/PortConfigTests.cs`

**Interfaces:**
- Produces:
  - `enum PortMode { Access, Trunk }`
  - `sealed record PortConfig(bool Enabled, string Description, int? Pvid, IReadOnlyList<int> Tagged, PortMode Mode, int? NativeVlan, bool? PoeOn, string? Speed)` — `Tagged` zawsze posortowane, bez duplikatów; `PoeOn == null` = port bez PoE; `Speed` = `"auto"` / `"10M"` / `"100M"` / `"1G"` / `"2.5G"` / `"10G"` lub null (nieobsługiwane).
  - `sealed record PortCapabilities(bool Enable, bool Description, bool Pvid, bool Tagged, bool Mode, bool Poe, bool Speed, IReadOnlyList<int> Vlans, string? VlanNote)` — `VlanNote` np. „bridge bez filtrowania VLAN”.
  - `static class VlanList { IReadOnlyList<int> Parse(string text); string Format(IEnumerable<int> vlans); }` — `Parse` rzuca `FormatException` z polskim komunikatem dla VLAN poza 1–4094 lub złej składni.
  - `static class PortDiff { IReadOnlyList<string> Lines(string port, PortConfig before, PortConfig after); }` — puste = brak zmian.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public void Parse_ranges_and_dedup() => Assert.Equal(new[] { 10, 20, 30, 31, 32 }, VlanList.Parse(" 20,10, 30-32,10 "));
[Fact] public void Parse_rejects_4095() => Assert.Throws<FormatException>(() => VlanList.Parse("4095"));
[Fact] public void Parse_rejects_garbage() => Assert.Throws<FormatException>(() => VlanList.Parse("10,a"));
[Fact] public void Parse_empty_is_empty() => Assert.Empty(VlanList.Parse(""));
[Fact] public void Format_compacts_ranges() => Assert.Equal("10,20,30-32", VlanList.Format(new[] { 32, 10, 30, 31, 20 }));
[Fact] public void Diff_lists_only_changes()
{
    var a = new PortConfig(true, "serwer", 10, new[] { 20 }, PortMode.Access, null, true, "auto");
    var b = a with { Pvid = 30, Description = "drukarka" };
    Assert.Equal(new[] { "ether5: opis „serwer” → „drukarka”", "ether5: VLAN bez tagu 10 → 30" }, PortDiff.Lines("ether5", a, b));
}
[Fact] public void Diff_no_change_is_empty()
{
    var a = new PortConfig(true, "", 1, Array.Empty<int>(), PortMode.Access, null, null, null);
    Assert.Empty(PortDiff.Lines("ether1", a, a with { Tagged = new List<int>() }));
}
```

- [ ] **Step 2: Run to verify fail** — `dotnet test tests/Rackline.Tests` → błąd kompilacji (brak typów).
- [ ] **Step 3: Implement** `PortConfig.cs` (porównanie `Tagged` po wartościach w `PortDiff`, nie referencjach). Teksty linii: `stan włączony → wyłączony`, `opis „a” → „b”`, `VLAN bez tagu a → b`, `VLAN-y z tagiem a → b` (przez `VlanList.Format`, pusty = `brak`), `tryb access → trunk`, `native VLAN a → b`, `PoE auto → wyłączone`, `prędkość auto → 1G`.
- [ ] **Step 4: Run** — `dotnet test tests/Rackline.Tests` → PASS.
- [ ] **Step 5: Commit** — `git add tests src/Rackline/Models/PortConfig.cs && git commit -m "3.11: model konfiguracji portu i testy"`

---

### Task 2: Wykrywanie portu zarządzania

**Files:**
- Create: `src/Rackline/Services/ManagementPort.cs`
- Test: `tests/Rackline.Tests/ManagementPortTests.cs`

**Interfaces:**
- Consumes: `Device`, `DeviceLive` (`Interfaces`, `Fdb`, `Arp`, `WanName`), `IfStat`.
- Produces: `static class ManagementPort { (string IfName, string Reason)? Find(Device d, DeviceLive live, IReadOnlyCollection<string> localMacs); }`
  - Kolejność: (1) port z `live.WanName` → „port WAN / uplink”; (2) port fizyczny, na którym FDB widzi MAC z `localMacs` (MAC-i karty komputera Rackline i jego bramy z ARP) → „przez ten port łączy się Rackline”; (3) brak → null.
  - `localMacs` w aplikacji: MAC-i lokalnych kart (`NetworkInterface.GetAllNetworkInterfaces()`) + MAC bramy domyślnej z `live.Arp` jeśli jest.

- [ ] **Step 1: Failing tests**

```csharp
[Fact] public void Wan_port_wins()  // live.WanName = "ether1"
    => Assert.Equal("ether1", ManagementPort.Find(dev, LiveWith(wan: "ether1"), Array.Empty<string>())?.IfName);
[Fact] public void Fdb_mac_of_rackline_marks_port() // FDB: aa:bb:cc:00:00:01 on ifIndex 5 (ether5)
    => Assert.Equal("ether5", ManagementPort.Find(dev, LiveWithFdb("aa:bb:cc:00:00:01", 5), new[] { "aa:bb:cc:00:00:01" })?.IfName);
[Fact] public void Unknown_is_null() => Assert.Null(ManagementPort.Find(dev, LiveWith(wan: null), new[] { "aa:bb:cc:00:00:09" }));
```
- [ ] **Step 2:** `dotnet test --filter ManagementPortTests` → FAIL.
- [ ] **Step 3:** Implement (MAC porównywane lowercase).
- [ ] **Step 4:** PASS.
- [ ] **Step 5: Commit** — `"3.11: wykrywanie portu zarządzania"`

---

### Task 3: Allied Telesis — SNMP SET + `write` przez SSH

**Files:**
- Modify: `src/Rackline/Services/Snmp.cs` (nowa metoda w `SnmpSession`; nowy konstruktor-parametr `bool write`)
- Modify: `src/Rackline/Models/Models.cs:487-507` (`CredentialProfile.WriteCommunityEnc`)
- Create: `src/Rackline/Services/Ports/IPortDriver.cs`, `src/Rackline/Services/Ports/QBridge.cs`, `src/Rackline/Services/Ports/AlliedPortDriver.cs`, `src/Rackline/Services/Ports/SwitchCli.cs`
- Test: `tests/Rackline.Tests/QBridgeTests.cs`, `tests/Rackline.Tests/AlliedPlanTests.cs`, `tests/Rackline.Tests/SwitchCliTests.cs`

**Interfaces:**
- Consumes: `PortConfig`, `PortCapabilities` (Task 1).
- Produces:
  - `SnmpSession(string host, int port, CredentialProfile? cred, int timeoutMs, bool write = false)` — `write` + v2c ⇒ community z `WriteCommunityEnc` (brak ⇒ `InvalidOperationException("Brak community z zapisem — ustaw je w danych logowania.")`); v3 ⇒ ten sam użytkownik.
  - `void SnmpSession.Set(IReadOnlyList<Variable> vars)` — v2c `Messenger.Set`, v3 `SetRequestMessage` z `_privacy`/`_report`; błąd PDU (`noAccess`, `notWritable`, `authorizationError`, `noSuchName`) ⇒ `SnmpWriteException(string message)` z tekstem „Switch odmówił zapisu ({status}) — ustaw community z zapisem / użytkownika SNMPv3 z prawem zapisu.”.
  - `List<Variable> SnmpSession.Get(params string[] oids)` (jeśli nie istnieje).
  - `interface IPortDriver { Task<(PortConfig Config, PortCapabilities Caps)> ReadAsync(PortContext ctx, string ifName, CancellationToken ct); Task<PortApplyResult> ApplyAsync(PortContext ctx, string ifName, PortConfig before, PortConfig after, CancellationToken ct); }`
  - `sealed record PortContext(Device Device, CredentialProfile Cred, IfStat Port, Action<string> OnCert, Action<string> OnHostKey)`
  - `sealed record PortApplyResult(bool Saved, string Message, IReadOnlyList<string> Notes)` — `Saved=false` ⇒ „niezapisane na stałe”.
  - `static class QBridge { byte[] SetBit(byte[] portList, int bridgePort, bool on); bool GetBit(byte[] portList, int bridgePort); }` — bit 1 = MSB pierwszego bajtu (RFC 4363 PortList); tablica rozszerzana, gdy za krótka.
  - `static class AlliedPlan { IReadOnlyList<(string Oid, ISnmpData Value)> Build(int ifIndex, int bridgePort, PortConfig before, PortConfig after, IReadOnlyDictionary<int,(byte[] Egress, byte[] Untagged)> vlanPorts); }` — OID-y: `ifAdminStatus 1.3.6.1.2.1.2.2.1.7.{ifIndex}` (1/2), `ifAlias 1.3.6.1.2.1.31.1.1.1.18.{ifIndex}`, `dot1qPvid 1.3.6.1.2.1.17.7.1.4.5.1.1.{bridgePort}`, `dot1qVlanStaticEgressPorts 1.3.6.1.2.1.17.7.1.4.3.1.2.{vlan}`, `dot1qVlanStaticUntaggedPorts 1.3.6.1.2.1.17.7.1.4.3.1.4.{vlan}`. Zmiana PVID: bit portu włączony w Egress+Untagged nowego VLAN-u, zdjęty z Untagged (i Egress) starego.
  - `static class SwitchCli { string Run(SshClient client, IEnumerable<string> lines, Func<string,bool> isError, int stepMs = 800); }` — shell stream jak w `PowerControl.SwitchReload`, `terminal length 0`, zwraca całe wyjście, rzuca `InvalidOperationException("Przełącznik odrzucił „{linia}”: {ostatnia linia odpowiedzi}")` przy pierwszej linii z błędem i **nie wysyła dalszych linii**. `static bool SwitchCli.IsError(string output)` — `% Invalid`, `% Incomplete`, `% Error`, `% Ambiguous`, `% Unknown command`.
  - `AlliedPortDriver : IPortDriver` — capabilities: Enable, Description, Pvid (Tagged/Mode/Poe/Speed = false). Apply: SET → odczyt kontrolny (niezgodność ⇒ `InvalidOperationException`) → jeśli `Cred.Username` niepusty: `SwitchCli.Run(["enable", "write"])` (`copy running-config startup-config` gdy `write` zwróci błąd) ⇒ `Saved=true`; brak loginu / wyjątek SSH ⇒ `Saved=false`, nota „Zmiana działa, ale nie jest zapisana na stałe — zginie po restarcie switcha.”.

- [ ] **Step 1: Failing tests**

```csharp
[Fact] public void SetBit_port1_is_msb() => Assert.Equal(new byte[] { 0x80 }, QBridge.SetBit(new byte[] { 0 }, 1, true));
[Fact] public void SetBit_port10_grows() => Assert.Equal(new byte[] { 0, 0x40 }, QBridge.SetBit(new byte[] { 0 }, 10, true));
[Fact] public void Pvid_change_moves_untagged()
{
    var vlans = new Dictionary<int,(byte[],byte[])> { [10] = (new byte[]{0x08}, new byte[]{0x08}), [20] = (new byte[]{0}, new byte[]{0}) }; // port 5 in VLAN 10
    var ops = AlliedPlan.Build(5, 5, Cfg(pvid: 10), Cfg(pvid: 20), vlans);
    Assert.Contains(ops, o => o.Oid == "1.3.6.1.2.1.17.7.1.4.5.1.1.5" && o.Value.ToString() == "20");
    Assert.Contains(ops, o => o.Oid == "1.3.6.1.2.1.17.7.1.4.3.1.4.20" && ((OctetString)o.Value).GetRaw()[0] == 0x08);
    Assert.Contains(ops, o => o.Oid == "1.3.6.1.2.1.17.7.1.4.3.1.4.10" && ((OctetString)o.Value).GetRaw()[0] == 0x00);
}
[Fact] public void Description_only_is_one_op() => Assert.Single(AlliedPlan.Build(5, 5, Cfg(), Cfg() with { Description = "x" }, Empty));
[Theory, InlineData("% Invalid input detected at '^' marker."), InlineData("% Incomplete command.")]
public void Cli_error_detected(string s) => Assert.True(SwitchCli.IsError(s));
[Fact] public void Cli_ok_not_error() => Assert.False(SwitchCli.IsError("awplus#write\nBuilding configuration...\n[OK]"));
[Fact] public void Unsaved_when_no_ssh_login() // AlliedPortDriver.SaveAsync with empty Username
    => Assert.False(AlliedPortDriver.Save(CredWithoutSsh(), dev, _ => { }).Saved);
```
- [ ] **Step 2:** `dotnet test` → FAIL.
- [ ] **Step 3:** Implement. Mapowanie ifIndex → bridge port: walk `dot1dBasePortIfIndex 1.3.6.1.2.1.17.1.4.1.2`. Lista VLAN-ów: walk `dot1qVlanStaticName 1.3.6.1.2.1.17.7.1.4.3.1.1`. `AlliedPortDriver.Save(CredentialProfile, Device, Action<string>)` publiczne statyczne (testowalne bez sieci dla przypadku bez loginu).
- [ ] **Step 4:** PASS.
- [ ] **Step 5: Integration (stanowisko):** agent SNMP w scratchpadzie z profilem „allied” przyjmującym SET (ifAdminStatus, ifAlias, dot1qPvid, Q-BRIDGE static) + serwer SSH z promptem `awplus#` przyjmujący `enable`/`write`. Uruchomić harness: zmiana PVID 10→20 i opisu, odczyt kontrolny zgodny, `Saved=true`; z wyłączonym SSH `Saved=false`. Oczekiwane: oba przypadki zgodnie z opisem.
- [ ] **Step 6: Commit** — `"3.11: Allied Telesis — SNMP SET i zapis przez SSH"`

---

### Task 4: MikroTik — planner VLAN i sterownik REST/SSH

**Files:**
- Create: `src/Rackline/Services/Ports/MikroTikPortPlan.cs`, `src/Rackline/Services/Ports/MikroTikPortDriver.cs`
- Test: `tests/Rackline.Tests/MikroTikPortPlanTests.cs`

**Interfaces:**
- Consumes: `IPortDriver`, `PortContext`, `PortApplyResult` (Task 3), `MikroTikRest.For`, `MikroTikRest.ListAsync/PostAsync`.
- Produces:
  - `sealed record BridgeVlan(string Id, string Bridge, IReadOnlyList<int> VlanIds, IReadOnlyList<string> Tagged, IReadOnlyList<string> Untagged, bool Dynamic)`
  - `sealed record RosOp(string Command, IReadOnlyDictionary<string,string> Args)` — `Command` w formie ścieżki REST, np. `interface/ethernet/set`, `interface/bridge/port/set`, `interface/bridge/vlan/set`, `interface/bridge/vlan/add`.
  - `static class MikroTikPortPlan { IReadOnlyList<RosOp> Build(string port, string ethId, string? bridgePortId, PortConfig before, PortConfig after, IReadOnlyList<BridgeVlan> vlans); string ToCli(RosOp op); }`
    - Pomija wpisy `Dynamic`.
    - Gdy zmiana członkostwa dotyczy tylko części `VlanIds` wpisu: `set` wpisu na pozostałe VLAN-y (porty bez zmian) + `add` nowego wpisu dla zmienianych VLAN-ów (ten sam bridge, te same porty) z uwzględnieniem zmiany.
    - PVID: `bridge/port/set pvid=N` + port w `untagged` wpisu VLAN N, zdjęty z `untagged` starego.
    - Tagged: dodanie/zdjęcie tylko tego portu w `tagged`.
    - Ethernet: `disabled=yes|no`, `comment`, `poe-out=auto-on|off`, `auto-negotiation=yes` (Speed `auto`) lub `auto-negotiation=no speed=1Gbps` itd.
    - `ToCli`: `interface/bridge/vlan/set` + `.id=*5` → `/interface bridge vlan set *5 tagged=ether1,ether2`; wartości ze spacjami w cudzysłowie z escapowaniem `"` i `\`.
  - `MikroTikPortDriver : IPortDriver` — REST gdy `Device.Access == "rest"`, inaczej SSH (każde polecenie `ToCli` osobnym `CreateCommand`; `failure:` / `syntax error` / `expected` w wyjściu przerywa kolejne). Read: `interface/ethernet` (poe-out, speed, auto-negotiation, disabled, comment), `interface/bridge` (vlan-filtering), `interface/bridge/port`, `interface/bridge/vlan`. Bridge bez `vlan-filtering=true` ⇒ `Caps.Pvid = Caps.Tagged = false`, `VlanNote = "bridge bez filtrowania VLAN"`. Port poza bridge ⇒ `VlanNote = "port poza bridge"`. RouterOS zapisuje zmiany od razu ⇒ `Saved=true`.

- [ ] **Step 1: Failing tests**

```csharp
// vlans: *1 {10,20} tagged=ether1,ether5 untagged=; *2 {1} untagged=ether5 dynamic=true
[Fact] public void Description_only_touches_ethernet()
{
    var ops = MikroTikPortPlan.Build("ether5", "*E5", "*B5", Mixed, Mixed with { Description = "AP" }, Vlans);
    Assert.Single(ops); Assert.Equal("interface/ethernet/set", ops[0].Command); Assert.Equal("AP", ops[0].Args["comment"]);
}
[Fact] public void Removing_vlan20_splits_shared_entry()
{
    var ops = MikroTikPortPlan.Build("ether5", "*E5", "*B5", Mixed, Mixed with { Tagged = new[] { 10 } }, Vlans);
    Assert.Contains(ops, o => o.Command == "interface/bridge/vlan/set" && o.Args[".id"] == "*1" && o.Args["vlan-ids"] == "10" && o.Args["tagged"] == "ether1,ether5");
    Assert.Contains(ops, o => o.Command == "interface/bridge/vlan/add" && o.Args["vlan-ids"] == "20" && o.Args["tagged"] == "ether1");
}
[Fact] public void Dynamic_entries_ignored()
    => Assert.DoesNotContain(MikroTikPortPlan.Build("ether5", "*E5", "*B5", Mixed, Mixed with { Pvid = 10 }, Vlans), o => o.Args.GetValueOrDefault(".id") == "*2");
[Fact] public void Cli_quotes_comment()
    => Assert.Equal("/interface ethernet set *E5 comment=\"AP \\\"hol\\\"\"", MikroTikPortPlan.ToCli(new RosOp("interface/ethernet/set", new Dictionary<string,string> { [".id"] = "*E5", ["comment"] = "AP \"hol\"" })));
```
(`Mixed` = Enabled, opis "", Pvid 1, Tagged {10,20}.)
- [ ] **Step 2:** FAIL.
- [ ] **Step 3:** Implement.
- [ ] **Step 4:** PASS.
- [ ] **Step 5: Integration (stanowisko):** rozszerzyć fałszywy RouterOS REST (scratchpad, :8443) o `interface/ethernet/set`, `interface/bridge`, `interface/bridge/port[/set]`, `interface/bridge/vlan[/set|/add]` z pamięcią stanu; harness: Read → zmiana PVID i tagged → ponowny Read zgodny z oczekiwanym. To samo przez SSH (serwer :2222 loguje polecenia; sprawdzić dokładne linie CLI).
- [ ] **Step 6: Commit** — `"3.11: MikroTik — konfiguracja portów i VLAN na bridge"`

---

### Task 5: Cisco — dialekt, polecenia CLI, sterownik

**Files:**
- Modify: `src/Rackline/Models/Models.cs` (`CredentialProfile.EnableEnc`, `Device.CiscoDialect` string?)
- Create: `src/Rackline/Services/Ports/CiscoPortPlan.cs`, `src/Rackline/Services/Ports/CiscoPortDriver.cs`
- Test: `tests/Rackline.Tests/CiscoPortPlanTests.cs`

**Interfaces:**
- Consumes: `SwitchCli` (Task 3), `IPortDriver`, `PortContext`, `PortApplyResult`, SNMP odczyt (`IfStat.Name` = ifName/ifDescr).
- Produces:
  - `enum CiscoDialect { Catalyst, SmallBusiness }`; `static CiscoDialect CiscoPortPlan.Detect(string showVersion)` — „Small Business”, „SG3”, „SG5”, „CBS” ⇒ SmallBusiness; inaczej Catalyst.
  - `static string CiscoPortPlan.CliName(string ifName)` — `GigabitEthernet1/0/5` bez zmian; `gi1/0/5` → `GigabitEthernet1/0/5`; `Gi5`/`gi5` (SMB) → `gi5`; `Te1/1/1` → `TenGigabitEthernet1/1/1`.
  - `static IReadOnlyList<string> CiscoPortPlan.Build(CiscoDialect d, string cliName, PortConfig before, PortConfig after)` — zaczyna od `configure terminal`, `interface {cliName}`, potem tylko zmienione: `shutdown`/`no shutdown`, `description {text}` (pusty ⇒ `no description`), `switchport mode access` + `switchport access vlan N`, `switchport mode trunk` + `switchport trunk allowed vlan {VlanList.Format}` + `switchport trunk native vlan N`, `power inline auto|never`; kończy `end`. Bez zmian ⇒ pusta lista.
  - `static IReadOnlyList<string> CiscoPortPlan.Save(CiscoDialect d)` — Catalyst `["write memory"]`; SmallBusiness `["copy running-config startup-config", "Y"]`.
  - `CiscoPortDriver : IPortDriver` — Read: `show version` (dialekt, zapis w `Device.CiscoDialect`), `show running-config interface {cli}` (mode, access/native/allowed VLAN, description, shutdown), `show power inline {cli}` (PoE; błąd ⇒ `PoeOn=null`), `show vlan brief` (lista VLAN-ów). Apply: sesja `SwitchCli.Run`: `enable` (+ hasło z `EnableEnc` gdy prompt `Password:`), linie `Build`, potem `Save` — błąd w `Build` ⇒ wyjątek, **bez** `Save`.

- [ ] **Step 1: Failing tests**

```csharp
[Fact] public void Detect_sb() => Assert.Equal(CiscoDialect.SmallBusiness, CiscoPortPlan.Detect("Cisco Small Business SG350-28 ..."));
[Fact] public void Detect_catalyst() => Assert.Equal(CiscoDialect.Catalyst, CiscoPortPlan.Detect("Cisco IOS Software, C2960X Software ..."));
[Fact] public void CliName_expands() => Assert.Equal("GigabitEthernet1/0/5", CiscoPortPlan.CliName("Gi1/0/5"));
[Fact] public void Access_vlan_change()
    => Assert.Equal(new[] { "configure terminal", "interface GigabitEthernet1/0/5", "switchport mode access", "switchport access vlan 20", "end" },
        CiscoPortPlan.Build(CiscoDialect.Catalyst, "GigabitEthernet1/0/5", Acc(10), Acc(20)));
[Fact] public void Trunk_lines()
    => Assert.Contains("switchport trunk allowed vlan 10,20,30-32", CiscoPortPlan.Build(CiscoDialect.Catalyst, "Gi1/0/1", Acc(1), Trunk(native: 1, tagged: new[] { 10, 20, 30, 31, 32 })));
[Fact] public void No_change_no_lines() => Assert.Empty(CiscoPortPlan.Build(CiscoDialect.Catalyst, "Gi1/0/1", Acc(1), Acc(1)));
[Fact] public void Error_midway_skips_save() // fake shell: odpowiada "% Invalid input" na "switchport access vlan 20"
{
    var shell = new FakeCiscoShell(failOn: "switchport access vlan 20");
    Assert.Throws<InvalidOperationException>(() => CiscoPortDriver.ApplyLines(shell, CiscoDialect.Catalyst, CiscoPortPlan.Build(CiscoDialect.Catalyst, "Gi1/0/5", Acc(10), Acc(20)), null));
    Assert.DoesNotContain("write memory", shell.Sent);
}
```
- [ ] **Step 2:** FAIL.
- [ ] **Step 3:** Implement. Aby test 7 działał bez sieci: `SwitchCli` operuje na interfejsie `ICliShell { void WriteLine(string s); string Read(int ms); }` (adapter nad `ShellStream`), a `CiscoPortDriver.ApplyLines(ICliShell shell, CiscoDialect d, IReadOnlyList<string> lines, string? enablePassword)` jest publiczne statyczne. `SwitchCli.Run(SshClient …)` z Task 3 deleguje do wersji z `ICliShell`.
- [ ] **Step 4:** PASS.
- [ ] **Step 5: Integration (stanowisko):** serwer SSH w scratchpadzie z trybem „cisco” (prompt `sw1#`, `show version` Catalyst i wariant SG350, przyjmuje i loguje linie, `% Invalid input` dla nieznanych). Harness: zmiana access VLAN → log zawiera dokładnie linie z `Build` + `write memory`.
- [ ] **Step 6: Commit** — `"3.11: Cisco — konfiguracja portów przez CLI"`

---

### Task 6: Dane logowania i uprawnienie

**Files:**
- Modify: `src/Rackline/ViewModels/AdminPages.cs` i `src/Rackline/ViewModels/DeviceDialog.cs` (formularze danych logowania: pola obok community — „Community z zapisem” (secret, tylko v2c), „Hasło enable (Cisco)” (secret, opcjonalne)); `src/Rackline/Services/Detect.cs` jeśli kopiuje pola profili.
- Modify: `src/Rackline/Models/Access.cs` — `Change = "Aktualizacje, zasilanie, porty i szablony"`; w `EnsureMatrix` przed porównaniem: zmień `Name` istniejącego wpisu `"Aktualizacje, zasilanie i szablony MikroTik"` na nową nazwę (komórki zachowane).
- Test: `tests/Rackline.Tests/AccessMigrationTests.cs`

**Interfaces:**
- Consumes: `CredentialProfile.WriteCommunityEnc` (Task 3), `CredentialProfile.EnableEnc` (Task 5).
- Produces: zaszyfrowane (`Secrets.Protect`) wartości w profilu; puste pole w formularzu przy edycji = bez zmiany (jak hasło SSH).

- [ ] **Step 1: Failing test**

```csharp
[Fact] public void Rename_keeps_admin_cells()
{
    var db = DbWithPermission("Aktualizacje, zasilanie i szablony MikroTik", cells: new[] { "Pełny", "Pełny", "—", "—" });
    Access.EnsureMatrix(db);
    Assert.Equal(new[] { "Pełny", "Pełny", "—", "—" }, db.Permissions.Single(p => p.Name == Access.Change).Cells);
}
```
- [ ] **Step 2:** FAIL. **Step 3:** Implement migrację i pola formularzy. **Step 4:** PASS.
- [ ] **Step 5: Commit** — `"3.11: community z zapisem, hasło enable, nazwa uprawnienia"`

---

### Task 7: Okno edycji portu w zakładce Interfejsy

**Files:**
- Create: `src/Rackline/Services/Ports/PortDrivers.cs`, `src/Rackline/ViewModels/PortEditor.cs`
- Modify: `src/Rackline/Models/Models.cs:175` (`InterfaceRow`: `bool CanEdit`, `ICommand? EditCommand`, `int IfIndex`)
- Modify: `src/Rackline/ViewModels/DevicePages.cs:1167-1178` (wypełnienie `CanEdit`/`EditCommand`; podpowiedź dla urządzeń „tylko ping”)
- Modify: `src/Rackline/Views/DeviceDetailPage.xaml:16-59` (kolumna z ikoną edycji w `InterfacesTable`, widoczna gdy `CanEdit`)
- Test: `tests/Rackline.Tests/PortDriversTests.cs`, `tests/Rackline.Tests/PortEditorTests.cs`

**Interfaces:**
- Consumes: wszystkie sterowniki, `ManagementPort.Find`, `PortDiff.Lines`, `VlanList`, `FormDialogViewModel` (+ `KeepDialog`), `Hub.Event`, `Hub.CredentialFor`.
- Produces:
  - `static IPortDriver? PortDrivers.For(Device d)` — MikroTik: `MikroTikUpdates.Supported(d)`; Allied: `SysDescr`/`Model`/`System` zawiera „Allied” / „AlliedWare” / „AW+” albo `SshBanner` „AtiSSH”; Cisco: `SysDescr` zawiera „Cisco” (**nie** `Vendors.Detect`, który domyślnie zwraca Cisco). Inaczej null. `IsDemo` ⇒ null.
  - `static class PortEditor { IReadOnlyList<FormField> Fields(PortConfig cfg, PortCapabilities caps, bool isManagement); PortConfig Parse(IReadOnlyDictionary<string,string> v, PortConfig before, PortCapabilities caps); string? Guard(PortConfig before, PortConfig after, (string IfName, string Reason)? mgmt, string port, bool acknowledged); }`
    - Klucze pól: `enabled` (Włączony/Wyłączony), `descr`, `mode` (Access/Trunk — tylko gdy `caps.Mode`), `pvid` (opcje: `caps.Vlans` jako tekst), `tagged` (tekst „10,20,30-35”), `native`, `poe` (Auto/Wyłączone), `speed` (Auto/10M/100M/1G/2.5G/10G), `ack` (Nie/Tak — tylko gdy port zarządzania; etykieta „Rozumiem, że mogę stracić połączenie z urządzeniem”).
    - `Guard` zwraca komunikat błędu (np. „ether1 to port zarządzania (port WAN / uplink). Zaznacz „Rozumiem…”, aby kontynuować.”) gdy: wyłączenie, zmiana PVID, usunięcie native VLAN, PoE → wyłączone, a `acknowledged == false`; VLAN spoza `caps.Vlans` ⇒ „VLAN 99 nie istnieje na urządzeniu.”.
  - Przepływ: ikona → `ReadAsync` (toast „Odczyt portu…”) → formularz „Port {nazwa} · {host}” (podtytuł: `VlanNote` / ostrzeżenie o nieustalonym porcie zarządzania) → submit: `Parse`, `Guard`, `PortDiff.Lines` (puste ⇒ błąd „Brak zmian.”) → `KeepDialog` + drugi `FormDialogViewModel` „Podsumowanie zmian” (podtytuł = linie diff + noty z planu, np. rozdzielenie wpisu VLAN; przycisk „Zastosuj”) → `ApplyAsync` → `Hub.Event` (Info przy `Saved`, Warn gdy `!Saved`, Down przy wyjątku) + toast + odświeżenie urządzenia (istniejąca metoda odświeżenia w `DeviceDetailViewModel`).

- [ ] **Step 1: Failing tests**

```csharp
[Fact] public void Unknown_vendor_switch_has_no_driver() => Assert.Null(PortDrivers.For(new Device { Type = DeviceType.Switch, SysDescr = "Netgear GS108" }));
[Fact] public void Allied_by_sysdescr() => Assert.IsType<AlliedPortDriver>(PortDrivers.For(new Device { SysDescr = "Allied Telesis AT-GS948MX" }));
[Fact] public void Demo_has_no_driver() => Assert.Null(PortDrivers.For(new Device { SysDescr = "RouterOS", IsDemo = true }));
[Fact] public void Guard_blocks_disabling_mgmt_port()
    => Assert.NotNull(PortEditor.Guard(Cfg(), Cfg() with { Enabled = false }, ("ether1", "port WAN / uplink"), "ether1", acknowledged: false));
[Fact] public void Guard_allows_with_ack()
    => Assert.Null(PortEditor.Guard(Cfg(), Cfg() with { Enabled = false }, ("ether1", "port WAN / uplink"), "ether1", acknowledged: true));
[Fact] public void Guard_allows_description_on_mgmt_port()
    => Assert.Null(PortEditor.Guard(Cfg(), Cfg() with { Description = "x" }, ("ether1", "port WAN / uplink"), "ether1", acknowledged: false));
[Fact] public void Guard_rejects_unknown_vlan() => Assert.Equal("VLAN 99 nie istnieje na urządzeniu.", PortEditor.Guard(Cfg(), Cfg() with { Pvid = 99 }, null, "ether5", false, vlans: new[] { 1, 10 }));
[Fact] public void Fields_hide_unsupported() => Assert.DoesNotContain(PortEditor.Fields(Cfg(), AlliedCaps, false), f => f.Key is "tagged" or "poe" or "speed" or "mode" or "ack");
```
(`Guard` dostaje dodatkowy parametr `IReadOnlyList<int>? vlans = null` — uwzględnić w sygnaturze.)
- [ ] **Step 2:** FAIL. **Step 3:** Implement. **Step 4:** PASS.
- [ ] **Step 5: GUI (stanowisko, `--data` w scratchpadzie):** urządzenia testowe: MikroTik (fałszywy REST), Allied (agent SNMP „allied” + SSH), Cisco (SSH „cisco” + SNMP „switch”). Przez UI Automation: otworzyć kartę → Interfejsy → edycja portu → zmiana VLAN → podsumowanie → Zastosuj. Oczekiwane: zdarzenie „Port …” w zakładce Zdarzenia, nowa wartość VLAN po odświeżeniu. Użytkownik bez uprawnienia Change — brak ikony edycji.
- [ ] **Step 6: Render:** okno edycji i podsumowania (najdłuższy wariant: MikroTik z PoE, prędkością, polem ack) przy 740 px i 560 px — wszystkie pola i przyciski osiągalne (ScrollViewer).
- [ ] **Step 7: Commit** — `"3.11: okno edycji portu w zakładce Interfejsy"`

---

### Task 8: Wersja, dokumentacja, build, wydanie

**Files:**
- Modify: `Directory.Build.props` (`RacklineVersion` 3.11.0), `DEVELOPERS.md` (sekcja „Konfiguracja portów”: sterowniki, OID-y, zapis Cisco/Allied, stanowisko testowe), `README.md` / `README.pl.md` (lista funkcji).

- [ ] **Step 1:** `dotnet test tests/Rackline.Tests` → wszystkie PASS.
- [ ] **Step 2:** `powershell -ExecutionPolicy Bypass -File .\build.ps1` → „Gotowe: …Rackline-Setup-3.11.0.exe” i „…Rackline-3.11.0-x64.msi”, 0 błędów.
- [ ] **Step 3:** `git status` — brak `tools/LicenseGen`, `*.pem`, `*.lic`; commit `"Rackline 3.11.0: konfiguracja portów (MikroTik, Allied Telesis, Cisco)"`, push, tag `v3.11.0`, push tagu.
- [ ] **Step 4:** Wydanie GitHub „Rackline 3.11.0” z obu plików (API jak przy 3.10.0); sprawdzić `releases/latest` → `v3.11.0` i oba `browser_download_url`.
