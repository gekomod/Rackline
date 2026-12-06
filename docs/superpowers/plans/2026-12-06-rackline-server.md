# Rackline Server Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Rackline Server (Windows service + Linux systemd/Docker) running the existing monitoring engine 24/7 on an encrypted database, with the WPF app as a local-or-remote client.

**Architecture:** Engine code (`Models`, `Data`, `Services`, `L`, `Fmt`) moves to `src/Rackline.Core` (`net8.0`). `src/Rackline.Server` (ASP.NET Core minimal API + SignalR) hosts the engine on a dedicated engine thread. WPF keeps `LocalStore` as its store; in server mode `LocalStore` gets a remote backend (row diffs over HTTPS) instead of SQLite, so ViewModels stay unchanged.

**Tech Stack:** .NET 8, WPF, ASP.NET Core 8, SignalR, SQLCipher (`SQLitePCLRaw.bundle_e_sqlcipher`), xUnit, `Microsoft.AspNetCore.Mvc.Testing`, WiX v5, Docker (Linux verification).

**Spec:** `docs/superpowers/specs/2026-12-06-rackline-server-design.md`

## Global Constraints
- Never stage `tools/LicenseGen`, `*.pem`, `*.lic`; before every commit `git diff --cached --name-only | grep -iE "licensegen|\.pem$|\.lic$"` must return rc=1.
- `LicenseFormat.cs` is linked by LicenseGen: no `L.T` in it, keep its path or update LicenseGen's link locally (never commit LicenseGen).
- Local (non-server) mode: identical look and behaviour; existing databases (DPAPI secrets, unencrypted SQLite) keep opening.
- Never delete `%LOCALAPPDATA%\Rackline` / `%ProgramData%\Rackline`; tests use scratch directories.
- CRLF files: edit with Edit tool or python `newline=''`, never `sed -i`.
- New user-visible Polish texts go through `L.T` and get English entries in `Assets/i18n/en/*.json` (coverage test).
- `RacklineVersion` = `3.18.0` in `Directory.Build.props`.
- Server port 8743, data dir `%ProgramData%\Rackline\Server` / `/var/lib/rackline`, key dir `…\Server\keys` / `/etc/rackline`.

## Review Focus
1. Upgrade of a 3.17 local database after the Core move and the SQLCipher switch: must open unchanged, secrets readable.
2. Two clients saving the same table concurrently: one's unrelated rows must not be deleted by the other's diff.
3. Server restart / copied data dir without key dir: refuses to open with a clear message, never creates a fresh empty DB over the encrypted one.
4. Engine thread exceptions on the server (a probe throwing): logged, engine keeps running.
5. Client losing connection mid-save: changes are kept and resent, UI goes read-only with a banner, no crash.

---

### Task 1: Rackline.Core project (engine moved, no WPF)

**Files:**
- Create: `src/Rackline.Core/Rackline.Core.csproj` (`net8.0`, Nullable, ImplicitUsings, packages: Lextm.SharpSnmpLib, MailKit, Microsoft.Data.Sqlite, SSH.NET and every other package the moved code uses, `System.Security.Cryptography.ProtectedData`, `System.Management`, `Microsoft.Win32.Registry`; `EmbeddedResource Assets\i18n\**\*.json`; `InternalsVisibleTo Rackline`, `Rackline.Tests`, `Rackline.Server`, `Rackline.Server.Tests`)
- Move (git mv, namespaces unchanged): `src/Rackline/{Models,Data,Services}/**`, `Infrastructure/AppInfo.cs`, `Assets/i18n/**`
- Split: `Infrastructure/Mvvm.cs` → `ObservableObject` to Core, `RelayCommand` stays; `Infrastructure/Localization.cs` → `L` to `src/Rackline.Core/Infrastructure/Localization.cs`, `TrConverter`/`XamlTranslator` stay in `src/Rackline/Infrastructure/XamlLocalization.cs`; `Fmt` (from `ViewModels/Core.cs`) to `src/Rackline.Core/Infrastructure/Fmt.cs` keeping namespace `Rackline.ViewModels`
- Create: `src/Rackline.Core/Infrastructure/UiContext.cs`, `src/Rackline/Infrastructure/DispatcherUiContext.cs`
- Modify: `src/Rackline/Rackline.csproj` (ProjectReference Core), `tests/Rackline.Tests/Rackline.Tests.csproj`, `Rackline.sln` if present / `build.ps1` paths, `installer` paths if they reference source files
- Test: `tests/Rackline.Tests/CoreSplitTests.cs`

**Interfaces:**
- Produces:
  ```csharp
  public interface IUiContext {
      Task<T> InvokeAsync<T>(Func<T> f); Task InvokeAsync(Action a);
      void Invoke(Action a); void Post(Action a);
      IDisposable StartTimer(TimeSpan every, Func<Task> tick); }
  ```
  `ServiceHub(LocalStore, IUiContext)`, `PollingService(..., IUiContext)`, `Discovery/EventReceiver/Notifier/Scheduler(..., IUiContext)`; `DispatcherUiContext(Dispatcher)` in WPF (timer = `DispatcherTimer` Background, same as today).
  `L` resolves dictionaries from `typeof(L).Assembly` (Core).
  `HypervisorProbe` returns error `"Monitoring Hyper-V wymaga serwera Rackline na Windows"` when `!OperatingSystem.IsWindows()`.

- [ ] Step 1: Write `CoreSplitTests`: `Core_has_no_wpf_reference` (Core assembly references contain no `PresentationFramework`, `PresentationCore`, `WindowsBase`, `System.Windows.Forms`); `Core_targets_portable_net8` (TargetFrameworkAttribute = `.NETCoreApp,Version=v8.0`, no `-windows`); `English_dictionary_loads_from_core` (`L.SetLanguage("en"); L.T("Urządzenia") == "Devices"`).
- [ ] Step 2: Run `dotnet test tests/Rackline.Tests --filter CoreSplitTests` → FAIL (type/assembly missing).
- [ ] Step 3: Create project, move files, introduce `IUiContext` (replace every `_ui.InvokeAsync/Invoke/BeginInvoke` and the two `DispatcherTimer`s), fix `using System.Windows.Threading`, wire `App.xaml.cs` with `new DispatcherUiContext(Dispatcher)`.
- [ ] Step 4: `dotnet build` (whole solution) 0 errors; `dotnet test tests/Rackline.Tests` → all pass (456 + 3).
- [ ] Step 5: Commit `3.18: Rackline.Core — silnik bez WPF (net8.0)`.

### Task 2: Pluggable secret protection and license host

**Files:**
- Modify: `src/Rackline.Core/Services/Secrets.cs`, `Services/Licensing.cs`
- Create: `src/Rackline.Core/Services/Protection.cs`
- Test: `tests/Rackline.Tests/ProtectionTests.cs`

**Interfaces:**
- Produces:
  ```csharp
  public interface ISecretProtector { string? Protect(string? plain); string Unprotect(string? cipher); }
  public sealed class DpapiUserProtector : ISecretProtector   // today's bytes exactly
  public sealed class AesGcmProtector(byte[] key32) : ISecretProtector  // "srv1:" + base64(nonce12|tag16|cipher)
  public static class Secrets { public static ISecretProtector Protector { get; set; } = new DpapiUserProtector(); ... }
  public interface ILicenseHost { string MachineId { get; } bool TrialUsed(); void MarkTrial(DateTime day); }
  public sealed class RegistryLicenseHost : ILicenseHost      // today's behaviour
  public sealed class FileLicenseHost(string installIdPath, string trialPath) : ILicenseHost
  Licensing.Host (static, default RegistryLicenseHost)
  ```
- [ ] Step 1: Tests: `Dpapi_protector_reads_existing_cipher` (cipher produced via `ProtectedData.Protect` with entropy `Rackline.Vault.v1` decrypts); `AesGcm_roundtrip_and_prefix`; `AesGcm_tampered_returns_empty`; `AesGcm_other_key_returns_empty`; `Unprotect_dispatches_by_prefix` (Secrets with AesGcm protector still reads a DPAPI cipher on Windows — needed by migration); `FileLicenseHost_keeps_id_and_trial`.
- [ ] Step 2: Run → FAIL.
- [ ] Step 3: Implement.
- [ ] Step 4: Full test suite green.
- [ ] Step 5: Commit `3.18: wymienne szyfrowanie sekretów i host licencji`.

### Task 3: Server key store (DEK / KEK / recovery key)

**Files:**
- Create: `src/Rackline.Core/Services/KeyStore.cs`
- Test: `tests/Rackline.Tests/KeyStoreTests.cs`

**Interfaces:**
- Produces:
  ```csharp
  public interface IMachineSecret { byte[] LoadOrCreate(); }          // 32 random bytes
  public sealed class DpapiMachineSecret(string path) : IMachineSecret // DPAPI LocalMachine
  public sealed class FileMachineSecret(string path) : IMachineSecret  // chmod 0600 on Unix
  public sealed record KeyOpenResult(byte[] Dek, string? NewRecoveryKey); // recovery key only on first creation
  public sealed class KeyStore(string keyDir, IMachineSecret machine) {
      string InstallId { get; }                     // random 128-bit hex, install.id
      KeyOpenResult OpenOrCreate(bool dataExists);  // throws KeyStoreException when dataExists && keys missing/unwrap fails
      byte[] Recover(string recoveryKey);           // unwrap dek.recovery, rewrap for this machine
      string Rekey(...)                             // new DEK + new recovery key (re-encrypt done by caller)
      static string FormatRecovery(byte[] k)        // 32 base32 chars, groups of 4 with '-'
  }
  KEK = HKDF-SHA256(ikm: machine secret, salt: SHA256(InstallId), info: "rackline-db-v1", 32)
  ```
- [ ] Step 1: Tests: `First_open_creates_dek_and_recovery`; `Second_open_same_dek_no_recovery`; `Other_machine_secret_throws`; `Data_exists_without_keys_throws_not_creates`; `Recover_on_new_machine_returns_same_dek`; `Recovery_key_format` (regex `^([A-Z2-7]{4}-){7}[A-Z2-7]{4}$`); `Unix_secret_file_mode_0600` (skip on Windows).
- [ ] Step 2: Run → FAIL. Step 3: Implement. Step 4: Suite green.
- [ ] Step 5: Commit `3.18: magazyn kluczy serwera (klucz danych, klucz maszyny, klucz odzyskiwania)`.

### Task 4: Encrypted storage (SQLCipher + encrypted files)

**Files:**
- Modify: `src/Rackline.Core/Rackline.Core.csproj` (`Microsoft.Data.Sqlite.Core` + `SQLitePCLRaw.bundle_e_sqlcipher` instead of `Microsoft.Data.Sqlite`), `Data/LocalStore.cs`, `Services/MetricsStore.cs` (`HistoryStore`), `Services/ConfigBackup.cs` and every reader of `ConfigsDirectory`, `Services/RacklineBackup.cs`
- Create: `src/Rackline.Core/Data/FileVault.cs`
- Test: `tests/Rackline.Tests/EncryptedStoreTests.cs`

**Interfaces:**
- Produces: `LocalStore(string? directory = null, byte[]? dbKey = null)`, `HistoryStore(..., byte[]? dbKey = null)` (key → `Password` in connection string as hex), `FileVault` static `Write(string path, string text)`, `Read(string path)`, `FileVault.Key` (null = plain files as today; set = AES-GCM with magic header `RLV1`, reader accepts plain legacy files).
- [ ] Step 1: Tests: `Plain_317_database_still_opens` (create DB with current code path without key, reopen → same devices); `Keyed_database_unreadable_without_key` (open with plain `SqliteConnection` → `SqliteException` "file is not a database"); `Keyed_database_roundtrip`; `History_keyed_roundtrip`; `FileVault_plain_when_no_key`, `FileVault_encrypted_has_header_and_roundtrips`, `FileVault_reads_legacy_plain`; `Config_backup_written_through_vault`.
- [ ] Step 2: FAIL. Step 3: Implement (`SQLitePCL.Batteries_V2.Init()` once). Step 4: Suite green, plus run the app once on a scratch data dir (`--data`) to confirm SQLCipher native lib loads in the single-file publish (`build.ps1 -SkipInstaller -SkipMsi`).
- [ ] Step 5: Commit `3.18: szyfrowana baza (SQLCipher) i pliki kopii`.

### Task 5: Server host, engine thread, CLI

**Files:**
- Create: `src/Rackline.Server/Rackline.Server.csproj` (`net8.0`, `Microsoft.NET.Sdk.Web`, `Microsoft.Extensions.Hosting.WindowsServices`, `Microsoft.Extensions.Hosting.Systemd`, AssemblyName `rackline-server`), `Program.cs`, `EngineThread.cs`, `ServerPaths.cs`, `ServerCertificate.cs`, `Cli.cs`, `appsettings.json`
- Create: `tests/Rackline.Server.Tests/` (`net8.0`, xUnit, `Microsoft.AspNetCore.Mvc.Testing`), `EngineThreadTests.cs`, `ServerStartupTests.cs`

**Interfaces:**
- Produces: `EngineThread : IUiContext, IDisposable` (one dedicated thread + queue; exceptions in posted work logged via `ILogger`, thread continues); `ServerPaths(DataDir, KeyDir)` from config `Rackline:DataDir`, `Rackline:KeyDir`, env `RACKLINE_DATA`, `RACKLINE_KEYS`, defaults per OS; `Engine` singleton (`LocalStore` keyed, `HistoryStore`, `ServiceHub` on `EngineThread`, `Secrets.Protector = AesGcmProtector(HKDF(dek,"secrets"))`, `FileVault.Key`, `Licensing.Host = FileLicenseHost`); `ServerCertificate.LoadOrCreate(path)` self-signed RSA 3072, 5 years, SAN = machine name + IPs, PFX encrypted with DEK-derived password; CLI verbs: `id`, `init-admin <email> <name>` (password from stdin), `recover <key>`, `rekey`, `version`; `GET /api/health` → `{version, installId, fingerprint}` (no auth).
- [ ] Step 1: Tests: `Engine_thread_runs_posted_work_in_order_on_one_thread`; `Engine_thread_survives_exception`; `Health_returns_version_and_fingerprint` (WebApplicationFactory with temp dirs); `Startup_refuses_when_data_exists_and_keys_missing` (host build throws `KeyStoreException`, DB file unchanged byte-for-byte); `First_start_logs_recovery_key_once`.
- [ ] Step 2: FAIL. Step 3: Implement. Step 4: `dotnet test` both test projects green.
- [ ] Step 5: Commit `3.18: Rackline.Server — host, wątek silnika, polecenia`.

### Task 6: Authentication and permissions

**Files:**
- Create: `src/Rackline.Server/Auth.cs`
- Test: `tests/Rackline.Server.Tests/AuthTests.cs`

**Interfaces:**
- Produces: `POST /api/login {email,password}` → `{token, expires, user}` (token 32 random bytes base64url, 12 h sliding, in-memory map); `POST /api/logout`; header `Authorization: Bearer`; lockout 5 failures / 5 min per email; `RequirePermission(string permission)` endpoint filter using `Access.Has(db, user, permission)`; inactive users rejected; license user limit enforced at login (`Licensing.CountUsers` over limit → only admins).
- [ ] Step 1: Tests: `Login_ok_returns_token`; `Wrong_password_401`; `Lockout_after_five_failures`; `No_token_401_on_api_db`; `Expired_token_401`; `Viewer_cannot_write_devices_403`.
- [ ] Step 2: FAIL. Step 3–4: Implement, green. Step 5: Commit `3.18: serwer — logowanie i uprawnienia`.

### Task 7: Sync API (snapshot, row diffs, notifications, live state)

**Files:**
- Create: `src/Rackline.Server/SyncApi.cs`, `src/Rackline.Server/RacklineHub.cs`, `src/Rackline.Core/Data/RecordSync.cs`
- Modify: `src/Rackline.Core/Data/LocalStore.cs` (expose table metadata: name, key, item type; row-level change set)
- Test: `tests/Rackline.Server.Tests/SyncTests.cs`, `tests/Rackline.Tests/RecordSyncTests.cs`

**Interfaces:**
- Produces:
  ```csharp
  public sealed record RowChange(string Table, string Key, string? Json, long BaseVersion); // Json null = delete
  public sealed record Snapshot(long Version, Dictionary<string, List<string>> Tables, string SettingsJson);
  public static class RecordSync {
      Snapshot Take(LocalStore s, long version, Func<string,bool> tableAllowed);
      List<RowChange> Diff(Snapshot baseline, LocalStore current);          // client side
      ApplyResult Apply(LocalStore s, IEnumerable<RowChange> changes);      // server side, per-row
  }
  ```
  `GET /api/db` → Snapshot (device runtime fields `Status`, `Live`, `LastSeen` and metrics excluded via a `[ServerOwned]` attribute; `Credentials` secret fields stripped); `PUT /api/records` (list of RowChange) → `{version, conflicts:[keys]}` (row whose server version > BaseVersion = conflict, not applied); SignalR hub `/hub`: `changed(version, table, keys)`, `live(states[])` every poll cycle, `toast(title, text, error)`; `AppSettings` client-only fields (`Theme`, `Language`, `CloseToTray`, `StartWithWindows`, `RememberedEmail`, `TopologyLayout`) marked `[ClientOnly]`, never sent nor applied.
- [ ] Step 1: Tests: `Diff_detects_add_edit_delete_by_key`; `Apply_keeps_other_clients_rows` (Review Focus 2); `Stale_base_version_is_conflict`; `Snapshot_excludes_server_owned_and_secrets`; `Client_only_settings_not_applied`; `Changed_notification_after_put` (SignalR test client); `Live_state_pushed_after_poll_cycle`.
- [ ] Step 2: FAIL. Step 3–4: Implement, green. Step 5: Commit `3.18: serwer — synchronizacja rekordów i powiadomienia`.

### Task 8: Secrets, history, config backup, migration and license endpoints

**Files:**
- Create: `src/Rackline.Server/DataApi.cs`, `src/Rackline.Server/Migration.cs`
- Test: `tests/Rackline.Server.Tests/DataApiTests.cs`, `MigrationTests.cs`

**Interfaces:**
- Produces: `GET /api/secrets/{credentialId}` (plaintext over TLS, permission `Access.Devices` + device access; logged in audit), `PUT /api/devices/{id}/hostkey` (only when empty), `GET /api/history/{deviceId}?from&to`, `GET /api/configs/{deviceId}` list / `GET /api/configs/{deviceId}/{file}`, `POST /api/license` (activate key text) / `DELETE /api/license`, `POST /api/migrate` (body: full local DB export with secrets decrypted client-side; rules from spec "Rozstrzygnięcia": first migration = full import incl. settings, later = merge by keys, license limits checked first → 409 whole refusal, machine-bound foreign `LicenseKey` not imported) → `MigrationReport {added: {table:n}, skipped: {table:n}, licenseImported, hypervWarnings:[hosts]}`; `init-admin` alternative.
- [ ] Step 1: Tests: `Secret_requires_permission`; `Hostkey_not_overwritten`; `History_range`; `Config_files_listed_and_decrypted`; `First_migration_imports_everything`; `Second_migration_merges_and_reports_skipped`; `Migration_over_license_limit_refused_unchanged`; `Bound_license_not_imported`; `Hyperv_devices_warned_on_linux` (simulate via flag).
- [ ] Step 2: FAIL. Step 3–4: Implement, green. Step 5: Commit `3.18: serwer — sekrety, historia, kopie, licencja, migracja`.

### Task 9: WPF client (connection choice, remote backend)

**Files:**
- Create: `src/Rackline/Services/RemoteBackend.cs` (HttpClient + SignalR client, certificate pinning by SHA-256), `src/Rackline/ViewModels/ConnectViewModel.cs`, view part in the login screen (`Views/LoginView.xaml` or the existing login view)
- Modify: `src/Rackline.Core/Data/LocalStore.cs` (`IStoreBackend`: `SqliteBackend` (today) / remote implementation provided by WPF), `App.xaml.cs` (remote mode: no ServiceHub, no Scheduler/EventReceiver), settings page (“Przenieś bazę na serwer”, “Bezpieczeństwo serwera”), `ShellView` status bar (connection banner), `Assets/i18n/en/*.json`
- Test: `tests/Rackline.Tests/RemoteBackendTests.cs` (against in-process server via `Rackline.Server.Tests` factory exposed through a shared test helper project or by referencing `Rackline.Server`)

**Interfaces:**
- Consumes: Task 7/8 endpoints.
- Produces: `ClientSettings` in `%LOCALAPPDATA%\Rackline\client.json` (`Mode` "local"|"server", `ServerUrl`, `PinnedFingerprint`, client-only fields); `Shell.IsRemote`.
- [ ] Step 1: Tests: `Remote_save_sends_only_changed_rows`; `Remote_receives_changed_and_updates_db`; `Live_state_applied_to_devices_without_save`; `Connection_loss_queues_and_resends` (Review Focus 5); `Fingerprint_mismatch_refuses`; `Local_mode_unchanged` (existing tests).
- [ ] Step 2: FAIL. Step 3–4: Implement, green; render check of login/connect screen and banner in PL and EN at 1100×740 (harness `render`).
- [ ] Step 5: Commit `3.18: aplikacja — tryb klienta serwera Rackline`.

### Task 10: Packaging (Windows MSI, Linux tar.gz/.deb, Docker) and Linux verification

**Files:**
- Create: `installer/server/RacklineServer.wixproj`, `installer/server/Package.wxs` (service install `rackline-server`, LocalSystem → `NT SERVICE\RacklineServer` virtual account, firewall rule 8743, data/keys ACL), `packaging/linux/install.sh`, `packaging/linux/rackline-server.service` (User=rackline, `ProtectSystem=strict`, `ReadWritePaths=/var/lib/rackline /etc/rackline`, `NoNewPrivileges=yes`, `AmbientCapabilities=CAP_NET_RAW CAP_NET_BIND_SERVICE`), `packaging/linux/make-deb.py` (ar+tar in Python, no dpkg-deb on build host), `packaging/docker/Dockerfile`
- Modify: `build.ps1` (publish server `win-x64`, `linux-x64`, `linux-arm64` self-contained single-file; produce `artifacts/server/…`)
- [ ] Step 1: Build all artifacts via `build.ps1`.
- [ ] Step 2: Linux verification in Docker (`debian:12-slim` and `ubuntu:24.04`): install `.deb` / run `install.sh` without systemd start, run `rackline-server init-admin`, start the binary, `curl -k https://localhost:8743/api/health`, login, `GET /api/db`; restart → same data; copy `/var/lib/rackline` to a new container without `/etc/rackline` → refuses (Review Focus 3). Docker image built from `Dockerfile` with secret mount.
- [ ] Step 3: Windows verification: install MSI on this machine into a scratch data dir? (MSI uses `%ProgramData%\Rackline\Server`, separate from the app's data — allowed; uninstall afterwards keeps data), service starts, WPF client connects, migrate a scratch local DB.
- [ ] Step 4: Commit `3.18: paczki serwera (MSI, tar.gz, .deb, Docker)`.

### Task 11: Docs, version, final

**Files:** `Directory.Build.props` (3.18.0), `README.md`, `README.pl.md`, `DEVELOPERS.md` (section “Rackline Server (3.18)”: install Windows/Linux/Docker, keys and recovery, API overview), `docs/superpowers/specs/...` (decisions made while building).
- [ ] Full suites green, coverage test green; commit `3.18: dokumentacja i wersja 3.18.0`.
