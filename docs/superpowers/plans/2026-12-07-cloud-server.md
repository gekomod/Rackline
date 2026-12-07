# Chmura Rackline — serwer (plan 1 z 3) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Rackline Server obsługuje wiele firm w jednym procesie (tryb chmury) — każda firma z osobną zaszyfrowaną bazą i kluczem — z rejestracją, kontami właściciela i przenoszeniem danych; tryb jednofirmowy działa jak w 3.18.

**Architecture:** Globalny stan rdzenia (klucz sekretów, klucz plików, licencja, język, ujście błędów) dostaje wartość otoczenia `TenantScope` (AsyncLocal). Proces serwera dzieli się na `ServerHost` (ścieżki, klucz główny, certyfikat, sesje, rejestr firm) i `Engine` (jedna firma: baza, silnik, wątek). Każde żądanie rozwiązuje `Engine` z sesji. Plany 2 (aplikacja) i 3 (kolektor) budują na tym.

**Tech Stack:** .NET 8, ASP.NET Core minimal API, SignalR, SQLCipher (Microsoft.Data.Sqlite + istniejący `FileVault.Open`), MailKit (już używany w `Notifier`), xUnit + `WebApplicationFactory`.

**Spec:** `docs/superpowers/specs/2026-12-07-rackline-cloud-design.md` (sekcje 1–5; 6 = plan 2, 7 = plan 3)

## Global Constraints

- Bez `Rackline:Cloud:Enabled=true` serwer działa jak 3.18: ten sam układ `DataDir`/`KeyDir`, te same pliki (`rackline.db`, `dek.recovery`, `machine.key`, `server.pfx`, `setup.code`), te same odpowiedzi API.
- Firma: `tenants/<id>/` = układ katalogu danych 3.18; klucz firmy `keys/tenants/<id>.key`, owinięty kluczem HKDF(DEK główny, `"rackline-tenant:" + id`).
- `<id>` firmy: 26 znaków base32 (małe litery, cyfry), losowe — nigdy nazwa firmy ani e-mail w ścieżce.
- E-mail unikalny w całej chmurze (porównanie bez wielkości liter).
- Silnik firmy w chmurze: `Polling=false`, `Receivers=false` zawsze; zwalniany po 30 min bez sesji, połączeń SignalR i pracy.
- Rejestracja: kod 6 cyfr, ważny 30 min, 5 prób, ponowne wysłanie ≥ 60 s; 3 rejestracje / IP / godz., 10 / dobę; niepotwierdzone usuwane po 7 dniach; hasło ≥ 10 znaków; usunięte konto firmy kasowane po 30 dniach.
- Teksty dla użytkownika przez `L.T("…")` po polsku + wpis w `src/Rackline.Core/Assets/i18n/en/*.json`.
- Każda zmiana zachowania ma test; całe `dotnet test tests/Rackline.Server.Tests` i `tests/Rackline.Tests` zielone po każdym zadaniu.
- Commity kończą się `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`; nigdy `tools/LicenseGen`, `*.pem`, `*.lic`.

## Review Focus

- Dwie firmy z tym samym hostem urządzenia (`192.168.1.1`) — dane, historia, kopie konfiguracji i powiadomienia każdej zostają u niej (test w Task 4).
- Żądanie z tokenem firmy A do zasobu, który istnieje tylko w firmie B (`/api/configs/{host}`, `/api/secrets/unprotect`) → 404/403, nigdy dane B (Task 4).
- Serwer 3.18 z istniejącymi danymi po aktualizacji: start bez zmian plików kluczy, logowanie działa (Task 2).
- Administrator firmy dodaje użytkownika z e-mailem już używanym w innej firmie → odmowa 409, nic nie zapisane (Task 3).
- Zablokowana firma: otwarte sesje i połączenia SignalR przestają działać od razu (Task 6).

---

### Task 1: TenantScope — kontekst firmy w rdzeniu

**Files:**
- Create: `src/Rackline.Core/Services/TenantScope.cs`
- Modify: `src/Rackline.Core/Services/Secrets.cs` (`Protector`), `src/Rackline.Core/Data/FileVault.cs` (`Key`), `src/Rackline.Core/Services/Licensing.cs` (`Host`, cache `_current`), `src/Rackline.Core/Services/BackgroundErrors.cs` (`Sink`), `src/Rackline.Core/Infrastructure/Localization.cs` (`Language`, `_map`)
- Test: `tests/Rackline.Tests/TenantScopeTests.cs`

**Interfaces:**
- Produces:
  - `public sealed class TenantScope { public ISecretProtector? Protector { get; init; } public byte[]? FileKey { get; init; } public ILicenseHost? LicenseHost { get; init; } public Action<Exception,string>? ErrorSink { get; init; } public string? Language { get; init; } public static TenantScope? Current { get; } public IDisposable Enter(); }`
  - `Enter()` ustawia `Current` (AsyncLocal) i przy `Dispose` przywraca poprzedni. Zakres trzyma też własny cache licencji i mapę języka (pola wewnętrzne, leniwie).
  - Istniejące statyczne settery zostają: bez zakresu działa wartość statyczna (aplikacja, serwer jednofirmowy).

- [ ] **Step 1: Write the failing tests** (`TenantScopeTests`)

```csharp
[Fact] public void Secrets_use_the_scope_protector()
{
    var a = new TenantScope { Protector = new AesGcmProtector(RandomNumberGenerator.GetBytes(32)) };
    var b = new TenantScope { Protector = new AesGcmProtector(RandomNumberGenerator.GetBytes(32)) };
    string cipher;
    using (a.Enter()) cipher = Secrets.Protect("haslo-a")!;
    using (a.Enter()) Assert.Equal("haslo-a", Secrets.Unprotect(cipher));
    using (b.Enter()) Assert.Equal("", Secrets.Unprotect(cipher));
}
[Fact] public async Task Scope_flows_through_await_TaskRun_and_timers()   // Protector widoczny w Task.Run, po await i w System.Threading.Timer callback
[Fact] public void Outside_a_scope_the_static_value_applies()            // Secrets.Protector bez zakresu == ustawiony statycznie
[Fact] public void Language_is_per_scope()                               // L.T("Brak uprawnień do tej operacji.") w zakresie "en" == "You do not have permission for this operation." (wartość z en/*.json), w "pl" == polski
[Fact] public void License_state_is_per_scope()                          // dwa FileLicenseHost z różnymi InstallId → Licensing.MachineId różne w zakresach
[Fact] public void File_key_is_per_scope()                               // FileVault.Write w zakresie A, Read w zakresie B rzuca / nie zwraca tekstu A
```

- [ ] **Step 2: Run** `dotnet test tests/Rackline.Tests --filter TenantScopeTests` — Expected: FAIL (brak `TenantScope`).
- [ ] **Step 3: Implement** `TenantScope` (`static readonly AsyncLocal<TenantScope?> _current`) i getterów: `Secrets.Protector => TenantScope.Current?.Protector ?? _static`; analogicznie `FileVault.Key`, `BackgroundErrors.Sink`, `Licensing.Host` (cache `_current` przenieś do zakresu, gdy jest), `L.Language`/mapa (zakres z `Language` ładuje mapę raz przez `L.Load`, cache po kodzie języka). `Secrets.Unprotect` dla szyfrogramu DPAPI w zakresie z `Protector` zwraca `""` (w chmurze nie ma DPAPI).
- [ ] **Step 4: Run** `dotnet test tests/Rackline.Tests` i `tests/Rackline.Server.Tests` — Expected: PASS (wszystkie).
- [ ] **Step 5: Commit** `3.19: TenantScope — klucze, licencja i język per firma`

---

### Task 2: ServerHost i Engine jednej firmy

**Files:**
- Create: `src/Rackline.Server/ServerHost.cs`, `src/Rackline.Server/TenantKeys.cs`
- Modify: `src/Rackline.Server/Engine.cs`, `EngineThread.cs`, `Program.cs`, `Auth.cs`, `SyncApi.cs`, `DataApi.cs`, `Migration.cs`, `Cli.cs`, `tests/Rackline.Server.Tests/ServerFixture.cs`
- Test: `tests/Rackline.Server.Tests/HostTests.cs`

**Interfaces:**
- Consumes: `TenantScope` (Task 1).
- Produces:
  - `public sealed class ServerHost : IDisposable { ServerPaths Paths; string InstallId; X509Certificate2 Certificate; string Fingerprint; bool Cloud; SessionStore Sessions; Engine? Default /* null w chmurze */; Task<Engine?> EngineForAsync(string tenantId); string? PendingRecoveryKey; void AcknowledgeRecoveryKey(); }`
  - `public sealed record EngineOptions(string Id, string DataDir, byte[] DataKey, string InstallId, bool Polling, bool Receivers, string? SetupCodeFile);`
  - `Engine(EngineOptions o, ILogger log)` — bez certyfikatu i KeyStore; `Engine.Scope : TenantScope`; `Engine.Id`; `Engine.Group => "t:" + Id`; `Engine.LastUsed` (UTC); `Engine.Touch()`.
  - `SessionStore.Open(string tenantId, string email)`, `Touch(token) → (string TenantId, string Email)?`, `CloseTenant(string tenantId)`.
  - DI: `ServerHost` singleton; `Engine` scoped = `HttpContext.Items["rackline.engine"] ?? host.Default` (filtr `RequireUser` ustawia firmę z sesji i wchodzi w `engine.Scope` na czas żądania).
  - `EngineThread` wchodzi w `TenantScope` silnika przed każdym zadaniem.
  - SignalR: przy połączeniu `Groups.AddToGroupAsync(conn, engine.Group)`; `Engine.Send` → `Clients.Group(Group)`.

- [ ] **Step 1: Write the failing tests** (`HostTests`)

```csharp
[Fact] public async Task Single_server_keeps_the_318_layout()   // TestServer bez chmury: pliki rackline.db, dek.recovery, keys/machine.key na miejscu; brak cloud.db i tenants/
[Fact] public async Task Data_from_318_opens_after_upgrade()   // katalog z danymi utworzonymi przez Engine w trybie jednofirmowym (zapisany user + device + sekret) → nowy TestServer na tych samych katalogach: login 200, /api/secrets/unprotect zwraca sekret, sumy SHA-256 plików kluczy bez zmian
[Fact] public async Task Hub_still_delivers_changed_notices()   // jednofirmowy: połączenie SignalR z tokenem dostaje "changed" po PUT /api/records (grupa t:default)
```

- [ ] **Step 2: Run** `dotnet test tests/Rackline.Server.Tests --filter HostTests` — Expected: FAIL.
- [ ] **Step 3: Implement.** Przenieś z `Engine` do `ServerHost`: `Paths`, `KeyStore`, `InstallId`, certyfikat, `PendingRecoveryKey`, `Sessions`. Tryb jednofirmowy: `Default = new Engine(new EngineOptions("default", Paths.DataDir, dek, InstallId, polling, receivers, Path.Combine(Paths.KeyDir,"setup.code")))`. Zamiast globalnych setterów `Engine` tworzy `Scope = new TenantScope { Protector = new AesGcmProtector(Derive("secrets")), FileKey = Derive("files"), LicenseHost = new FileLicenseHost(o.InstallId, Path.Combine(o.DataDir,"license-trial")), ErrorSink = …, Language = db.Settings.Language }` (te same wyprowadzenia co 3.18 → te same klucze). W trybie jednofirmowym dodatkowo ustaw wartości statyczne jak dziś (CLI, testy). Endpointy zostają przy parametrze `Engine e`; `/api/health` i `/api/security` biorą dane z `ServerHost`.
- [ ] **Step 4: Run** wszystkie testy serwera i rdzenia — Expected: PASS.
- [ ] **Step 5: Commit** `3.19: ServerHost i silnik jednej firmy`

---

### Task 3: Rejestr firm i tryb chmury

**Files:**
- Create: `src/Rackline.Server/Cloud/CloudRegistry.cs`, `src/Rackline.Server/Cloud/TenantEngines.cs`
- Modify: `ServerHost.cs`, `Auth.cs` (login), `SyncApi.cs` (PUT users), `tests/Rackline.Server.Tests/ServerFixture.cs` (`TestServer(cloud: true)`)
- Test: `tests/Rackline.Server.Tests/CloudTests.cs`

**Interfaces:**
- Consumes: `ServerHost`, `Engine`, `EngineOptions`, `SessionStore` (Task 2).
- Produces:
  - `public sealed record Tenant(string Id, string Company, string AdminEmail, DateTime Created, DateTime? Verified, DateTime? Blocked, DateTime? DeleteAfter, DateTime LastActive);`
  - `public sealed class CloudRegistry : IDisposable` (plik `cloud.db` przez `FileVault.Open(path, masterKey)`): `Tenant Create(string company, string adminEmail)`, `Tenant? Find(string id)`, `string? TenantOfEmail(string email)`, `bool ClaimEmail(string tenantId, string email)` (false = zajęty gdzie indziej), `void ReleaseEmail(string tenantId, string email)`, `void SyncEmails(string tenantId, IEnumerable<string> emails)`, `IReadOnlyList<Tenant> All()`, `void Update(Tenant t)`, `void Delete(string id)`.
  - `TenantKeys.LoadOrCreate(string keyDir, string tenantId, byte[] masterDek) → byte[]` (AES-GCM, nonce w pliku, AD = id).
  - `TenantEngines`: `Task<Engine> GetAsync(string id)` (ładuje, `Polling=false`, `Receivers=false`), `void UnloadIdle(TimeSpan idle)`, `void Unload(string id)`; zegar `Func<DateTime> Now`.
  - Login w chmurze: `TenantOfEmail` → silnik → istniejąca logika; firma zablokowana lub niepotwierdzona → 403 z tekstem `"To konto firmy jest zablokowane."` / `"Potwierdź adres e-mail kodem z wiadomości."`.
  - `Engine.Store.Saved` w chmurze → `registry.SyncEmails(id, db.Users.Select(u=>u.Email))`; `PUT /api/records` z wierszem `users`, którego e-mail należy do innej firmy → 409 `{"error":"Adres e-mail {0} jest już używany w innej firmie."}` przed zapisem.

- [ ] **Step 1: Write the failing tests** (`CloudTests`, serwer z `Rackline:Cloud:Enabled=true`, firmy tworzone przez `CloudRegistry` + konto przez silnik firmy)

```csharp
[Fact] public async Task Two_companies_with_the_same_device_host_see_only_their_own()   // obie mają "192.168.1.1" z innym Model, sekretem, plikiem kopii i zdarzeniem historii; /api/db, /api/configs/192.168.1.1, /api/history/events, /api/secrets/unprotect — każda dostaje swoje
[Fact] public async Task Token_of_company_A_never_reads_company_B()   // szyfrogram sekretu B wysłany tokenem A → 403; /api/configs/{host tylko w B} tokenem A → pusta lista
[Fact] public async Task Each_company_has_its_own_data_file_and_key()   // tenants/<a>/rackline.db i tenants/<b>/rackline.db istnieją, keys/tenants/<a>.key != <b>.key; plik bazy B nie otwiera się kluczem A (SqliteException)
[Fact] public async Task Email_used_in_another_company_is_refused()   // PUT /api/records users z e-mailem z firmy B tokenem admina A → 409, baza A bez zmian
[Fact] public async Task Idle_company_engine_is_unloaded_and_reloads()   // Now += 31 min, UnloadIdle → silnik zwolniony; następne żądanie ładuje go z tymi samymi danymi
[Fact] public async Task Cloud_engines_do_not_poll_or_listen()   // Engine.Hub.Poller nieuruchomiony, brak gniazd 514/162
[Fact] public async Task Hub_notices_reach_only_their_company()   // połączenia SignalR firm A i B; zmiana w A → "changed" tylko u A
```

- [ ] **Step 2: Run** `dotnet test tests/Rackline.Server.Tests --filter CloudTests` — Expected: FAIL.
- [ ] **Step 3: Implement** zgodnie z Interfaces; `ServerHost` w chmurze tworzy `CloudRegistry` i `TenantEngines`, timer co 1 min wywołuje `UnloadIdle(30 min)`.
- [ ] **Step 4: Run** wszystkie testy — Expected: PASS.
- [ ] **Step 5: Commit** `3.19: rejestr firm i tryb chmury`

---

### Task 4: Rejestracja, potwierdzenie e-mailem, usunięcie konta

**Files:**
- Create: `src/Rackline.Server/Cloud/SignupApi.cs`, `src/Rackline.Server/Cloud/CloudMailer.cs`, `src/Rackline.Server/Cloud/RateLimit.cs`
- Modify: `CloudRegistry.cs` (tabela `signups`), `Program.cs`, `src/Rackline.Core/Assets/i18n/en/server.json` (lub istniejący plik serwera)
- Test: `tests/Rackline.Server.Tests/SignupTests.cs`

**Interfaces:**
- Consumes: `CloudRegistry`, `TenantEngines`, `SessionStore` (Task 3).
- Produces:
  - `public interface ICloudMailer { Task SendCodeAsync(string email, string code, string language); Task SendAlreadyRegisteredAsync(string email, string language); }`; `SmtpCloudMailer` z `Rackline:Cloud:Smtp:{Host,Port,User,Password,From,Ssl}` (MailKit jak w `Notifier`); w testach `FakeMailer` (lista wysłanych); `Rackline:Cloud:Mailer=log` → `LogCloudMailer` (kod tylko do logu kategorii `Engine.SecretsLogCategory`; do testów na maszynie bez SMTP).
  - `POST /api/cloud/signup {company, name, email, password, language}` → zawsze `202 {}` przy poprawnych polach (także dla zajętego e-maila — wtedy `SendAlreadyRegisteredAsync`); `400` dla pustych pól / hasła < 10; `429` po limicie IP.
  - `POST /api/cloud/verify {email, code}` → `200 {token, expires, user}` (firma aktywna, konto Administrator z imieniem, wersja próbna Pro startuje); błędny kod → `400`, po 5 błędach kod unieważniony → `410`.
  - `POST /api/cloud/resend {email}` → `202` (≥ 60 s od poprzedniego, inaczej `429`).
  - `DELETE /api/cloud/account {password}` (administrator firmy) → `202`; firma `DeleteAfter = Now + 30 dni`, sesje firmy zamknięte, logowanie → 403 `"Konto firmy zostało usunięte."`.
  - `CloudJanitor.Run(DateTime now)`: kasuje niepotwierdzone starsze niż 7 dni i firmy po `DeleteAfter` (katalog, klucz, e-maile); wywoływany co godzinę.

- [ ] **Step 1: Write the failing tests** (`SignupTests`)

```csharp
[Fact] public async Task Signup_then_verify_gives_a_working_company()      // 202 → kod z FakeMailer → verify 200 → token działa na /api/me (Role == "Administrator") i /api/license (trial == true)
[Fact] public async Task Signup_on_a_taken_email_looks_the_same()          // 202 jak zwykle, FakeMailer dostał "already registered", nowa firma nie powstała
[Fact] public async Task Wrong_code_five_times_kills_the_code()             // 5 × 400, 6. próba poprawnym kodem → 410
[Fact] public async Task Expired_code_is_refused()                          // Now += 31 min → 410
[Fact] public async Task Fourth_signup_from_one_address_in_an_hour_is_refused()   // 3 × 202, 4. → 429
[Fact] public async Task Short_password_is_refused()                        // "123456789" → 400
[Fact] public async Task Unverified_company_is_removed_after_7_days()       // Janitor(Now + 7 d + 1 min) → brak w rejestrze, e-mail wolny, katalog skasowany
[Fact] public async Task Deleted_account_is_purged_after_30_days()          // DELETE → login 403; Janitor(+30 d) → katalog i klucz skasowane
```

- [ ] **Step 2: Run** `--filter SignupTests` — Expected: FAIL.
- [ ] **Step 3: Implement.** Kod: 6 cyfr z `RandomNumberGenerator.GetInt32(0, 1_000_000)`, w rejestrze tylko hash (SHA-256 + sól), porównanie `FixedTimeEquals`. IP z `HttpContext.Connection.RemoteIpAddress` (za odwrotnym proxy: `Rackline:Cloud:TrustProxy=true` → `X-Forwarded-For`). Teksty e-maili pl/en.
- [ ] **Step 4: Run** wszystkie testy — Expected: PASS.
- [ ] **Step 5: Commit** `3.19: rejestracja w chmurze i usuwanie konta`

---

### Task 5: Przenoszenie do chmury i z chmury

**Files:**
- Modify: `src/Rackline.Server/Migration.cs`
- Create: `src/Rackline.Server/ExportApi.cs`
- Test: `tests/Rackline.Server.Tests/CloudMigrationTests.cs`

**Interfaces:**
- Consumes: `CloudRegistry.ClaimEmail` (Task 3), `MigrationPayload.Serialize` (Core).
- Produces:
  - `/api/migrate` w chmurze: autoryzacja = sesja administratora firmy, która jest świeża (1 konto, 0 urządzeń poza demo); konto zakładającego zostaje (dopisane do przeniesionych). E-maile przenoszonych kont zajęte w innej firmie → 409 `{"error": …, "emails": [..]}` przed jakąkolwiek zmianą.
  - `GET /api/export` (uprawnienie Ustawienia) → `{ db: <MigrationPayload>, configs: [{host,name,text}] }` — format zgodny z `MigrationRequest`, żeby aplikacja wysłała go 1:1 na docelowy serwer.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public async Task Fresh_company_takes_a_local_database()        // baza z 2 urządzeniami, sekretem, 1 kontem, plikiem kopii → raport Added devices == 2; sekret czytelny przez /api/secrets/unprotect; konto zakładającego nadal loguje się
[Fact] public async Task Company_with_devices_refuses_the_session_migration()   // po pierwszej migracji druga → 401/409, dane bez zmian
[Fact] public async Task Migration_with_an_email_of_another_company_is_refused() // 409, emails == ["x@inna.pl"], baza bez zmian
[Fact] public async Task Export_goes_into_an_own_server()               // GET /api/export z chmury → POST /api/migrate na drugim TestServer (jednofirmowym, kod konfiguracji) → te same urządzenia, sekret odczytany, plik kopii ten sam
[Fact] public async Task Export_needs_the_settings_permission()         // Audytor → 403
```

- [ ] **Step 2: Run** `--filter CloudMigrationTests` — Expected: FAIL.
- [ ] **Step 3: Implement.** Eksport: w zakresie firmy `MigrationPayload.Serialize(db)` (sekrety → `new1:`) + kopie konfiguracji z `ConfigsDirectory` przez `FileVault.Read`.
- [ ] **Step 4: Run** wszystkie testy — Expected: PASS.
- [ ] **Step 5: Commit** `3.19: przenoszenie bazy do chmury i z chmury`

---

### Task 6: Właściciel chmury — API i wiersz poleceń

**Files:**
- Create: `src/Rackline.Server/Cloud/OwnerApi.cs`
- Modify: `CloudRegistry.cs` (tabela `owners`), `src/Rackline.Server/Cli.cs`
- Test: `tests/Rackline.Server.Tests/OwnerTests.cs`

**Interfaces:**
- Consumes: `CloudRegistry`, `TenantEngines`, `SessionStore.CloseTenant` (Tasks 2–4).
- Produces:
  - `rackline-server owner-add <e-mail>` (hasło ze stdin, ≥ 12 znaków; tylko w chmurze; przy zatrzymanej usłudze jak `init-admin`); `rackline-server tenants list|block|unblock|delete <id>`.
  - `POST /api/owner/login {email,password}` (osobne sesje właściciela, ta sama blokada 5 prób); `GET /api/owner/tenants` → `[{id, company, adminEmail, created, verified, blocked, lastActive, devices, users, collectors, plan, dataBytes}]`; `POST /api/owner/tenants/{id}/block|unblock`; `DELETE /api/owner/tenants/{id}` (jak usunięcie konta: 30 dni). Token właściciela nie działa na `/api/*` firm i odwrotnie.
  - Blokada: `SessionStore.CloseTenant(id)` + `Clients.Group("t:"+id)` dostaje `"blocked"` i połączenia są zamykane.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public async Task Owner_lists_companies_without_their_data()     // lista ma company/devices/users; odpowiedź nie zawiera hostów ani adresów IP urządzeń
[Fact] public async Task Blocking_ends_sessions_at_once()               // token firmy działa → block → ten sam token na /api/db → 401; login → 403
[Fact] public async Task Owner_token_does_not_open_company_api()        // token właściciela na /api/db → 401
[Fact] public void Owner_add_needs_cloud_mode()                         // Cli.Run(["owner-add", …]) bez chmury → kod 2 i komunikat
```

- [ ] **Step 2: Run** `--filter OwnerTests` — Expected: FAIL.
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run** wszystkie testy — Expected: PASS.
- [ ] **Step 5: Commit** `3.19: konta właściciela chmury`

---

### Task 7: Sprawdzenie na Dellu i dokumentacja

**Files:**
- Modify: `DEVELOPERS.md` (sekcja „Chmura Rackline (3.19)”: konfiguracja `Rackline:Cloud:*`, układ danych, API rejestracji i właściciela, polecenia), `packaging/docker/Dockerfile` (bez zmian, jeśli niepotrzebne)

- [ ] **Step 1:** Zbuduj `linux-x64`, na Dellu uruchom **osobny** kontener `rackline-test-cloud` (port 18744, wolumeny `rackline-test-cloud-data/keys`, `Rackline__Cloud__Enabled=true`, SMTP wyłączony → `Rackline:Cloud:Mailer=log` zapisuje kod do logu tylko w tym trybie testowym). Kontener `rackline` nietknięty.
- [ ] **Step 2:** Z Windowsa: dwie rejestracje (kody z logu), w każdej firmie urządzenie `192.168.1.1`, sprawdź `/api/db` obu tokenów — każda widzi swoje. Właściciel: `owner-add`, lista firm, blokada działa.
- [ ] **Step 3:** Kopia wolumenów kontenera `rackline` (Twoje dane 3.18.1) do `rackline-test-upg-*`, start obrazu 3.19 bez chmury na tej kopii → `/api/health` + logowanie znanym kontem przez aplikację użytkownika **nie** — tylko sprawdzenie, że start nie zgłasza błędu kluczy i pliki kluczy mają te same sumy SHA-256. Sprzątnij kontenery i wolumeny `rackline-test-*`.
- [ ] **Step 4: Commit** `3.19: dokumentacja chmury`
