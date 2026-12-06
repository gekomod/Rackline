using System.Diagnostics;
using System.IO;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.ViewModels;

public sealed record FullBackupRow(string Name, string Created, string Size, string Info, string Path);

/// <summary>Ustawienia → Kopia Rackline: full backup to a folder / NAS, daily schedule, restore.</summary>
public sealed partial class SettingsViewModel
{
    public bool IsFullBackup => Tab == "Kopia Rackline";
    public string BackupFolderText => Db.Settings.FullBackupFolder ?? L.T("nie wybrano — wskaż folder lokalny, dysk USB lub udział sieciowy (np. \\\\nas\\kopie)");
    public bool BackupDaily
    {
        get => Db.Settings.FullBackupDaily;
        set { Db.Settings.FullBackupDaily = value; Store.Save(); OnPropertyChanged(); OnPropertyChanged(nameof(BackupStatus)); }
    }
    public bool HasBackupPassword => Db.Settings.FullBackupPasswordEnc != null;
    public string BackupPasswordText => HasBackupPassword
        ? L.T("Hasło kopii ustawione — hasła urządzeń są w kopii zaszyfrowane AES-256 i kopię można przywrócić na innym komputerze.")
        : L.T("Bez hasła kopii hasła urządzeń da się odczytać tylko na tym koncie Windows. Ustaw hasło, aby kopia działała na innym komputerze.");
    public string BackupStatus =>
        (Db.Settings.LastFullBackup is { } t ? L.T($"Ostatnia kopia: {t:dd.MM.yyyy HH:mm}") : L.T("Jeszcze nie wykonano kopii")) +
        (Db.Settings.FullBackupDaily ? L.T($" · automatycznie codziennie, przechowywane {Db.Settings.FullBackupKeep} najnowszych") : L.T(" · kopia automatyczna wyłączona")) +
        (Db.Settings.LastFullBackupError is { } e ? L.T($"\nBłąd: {e}") : "");
    public IReadOnlyList<FullBackupRow> BackupFiles => Db.Settings.FullBackupFolder is { } f
        ? RacklineBackup.List(f).Select(b => new FullBackupRow(b.Name, b.Created.ToString("dd.MM.yyyy HH:mm"), $"{b.Size / 1024.0 / 1024:0.0} MB",
            L.T($"wersja {b.Version} · {b.Devices} urządzeń · {(b.Encrypted ? L.T("zaszyfrowana hasłem") : L.T("bez hasła"))}"), b.Path)).ToList()
        : new List<FullBackupRow>();

    private RelayCommand? _pickFolder, _backupNow, _setPassword, _restore, _restoreFile, _keep;
    public RelayCommand PickBackupFolderCommand => _pickFolder ??= new RelayCommand(PickBackupFolder, () => Shell.IsAdmin);
    public RelayCommand BackupNowCommand => _backupNow ??= new RelayCommand(async () => await BackupNow(), () => Shell.IsAdmin && Db.Settings.FullBackupFolder != null);
    public RelayCommand BackupPasswordCommand => _setPassword ??= new RelayCommand(SetBackupPassword, () => Shell.IsAdmin);
    public RelayCommand BackupKeepCommand => _keep ??= new RelayCommand(EditKeep, () => Shell.IsAdmin);
    public RelayCommand RestoreBackupCommand => _restore ??= new RelayCommand(p => { if (p is FullBackupRow r) Restore(r.Path); }, _ => Shell.IsAdmin);
    public RelayCommand RestoreFromFileCommand => _restoreFile ??= new RelayCommand(() =>
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = L.T("Przywróć kopię Rackline"), Filter = L.T("Kopia Rackline (*.zip)|*.zip") };
        if (dlg.ShowDialog() == true) Restore(dlg.FileName);
    }, () => Shell.IsAdmin);

    private void RaiseBackup()
    {
        foreach (var p in new[] { nameof(BackupFolderText), nameof(BackupDaily), nameof(HasBackupPassword), nameof(BackupPasswordText), nameof(BackupStatus), nameof(BackupFiles) })
            OnPropertyChanged(p);
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    private void PickBackupFolder()
    {
        using var dlg = new System.Windows.Forms.FolderBrowserDialog { Description = L.T("Folder na kopie Rackline (lokalny, USB albo udział sieciowy)"), UseDescriptionForTitle = true, ShowNewFolderButton = true };
        if (Db.Settings.FullBackupFolder is { } f && Directory.Exists(f)) dlg.SelectedPath = f;
        if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
        if (dlg.SelectedPath.StartsWith(Store.Directory, StringComparison.OrdinalIgnoreCase))
        { Shell.ShowToast(L.T("Wybierz folder poza danymi Rackline — najlepiej inny dysk lub NAS."), true); return; }
        Db.Settings.FullBackupFolder = dlg.SelectedPath;
        Store.Save();
        RaiseBackup();
    }

    private async Task BackupNow()
    {
        Shell.ShowToast(L.T("Tworzenie kopii Rackline…"));
        try
        {
            var path = await Hub.FullBackupIfDueAsync(force: true);
            Shell.ShowToast(L.T($"Zapisano kopię: {Path.GetFileName(path)}"));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Microsoft.Data.Sqlite.SqliteException)
        { Shell.ShowToast(L.T($"Kopia nieudana: {ex.Message}"), true); }
        RaiseBackup();
    }

    private void SetBackupPassword() => Shell.ShowDialog(new FormDialogViewModel(Shell, L.T("Hasło kopii"),
        L.T("Szyfruje hasła urządzeń, tokeny i community w kopii (AES-256). Zapamiętaj je — bez niego zaszyfrowanej kopii nie da się przywrócić."), L.T("Zapisz"),
        new[]
        {
            new FormField { Key = "p1", Label = L.T("Hasło kopii (min. 10 znaków, puste = bez hasła)"), IsSecret = true },
            new FormField { Key = "p2", Label = L.T("Powtórz hasło"), IsSecret = true },
        },
        v =>
        {
            if (v["p1"] != v["p2"]) return L.T("Hasła nie są identyczne.");
            if (v["p1"].Length is > 0 and < 10) return L.T("Hasło kopii musi mieć co najmniej 10 znaków.");
            Db.Settings.FullBackupPasswordEnc = v["p1"].Length > 0 ? Secrets.Protect(v["p1"]) : null;
            Store.Save(); RaiseBackup();
            return null;
        }));

    private void EditKeep() => Shell.ShowDialog(new FormDialogViewModel(Shell, L.T("Przechowywanie kopii"), L.T("Starsze kopie tego komputera w folderze są usuwane automatycznie."), L.T("Zapisz"),
        new[] { new FormField { Key = "keep", Label = L.T("Liczba przechowywanych kopii"), Value = Db.Settings.FullBackupKeep.ToString() } },
        v =>
        {
            if (!int.TryParse(v["keep"], out var n) || n is < 1 or > 365) return L.T("Podaj liczbę od 1 do 365.");
            Db.Settings.FullBackupKeep = n; Store.Save(); RaiseBackup();
            return null;
        }));

    private void Restore(string path)
    {
        RacklineBackup.Manifest m;
        try { m = RacklineBackup.ReadManifest(path); }
        catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException) { Shell.ShowToast(ex.Message, true); return; }
        var fields = new List<FormField>();
        if (m.Encrypted) fields.Add(new FormField { Key = "pass", Label = L.T("Hasło kopii"), IsSecret = true });
        fields.Add(new FormField { Key = "ok", Label = L.T("Potwierdzenie"), Options = new[] { "Rozumiem — obecne dane zostaną zastąpione (zostaną zachowane w folderze kopii)" } });
        Shell.ShowDialog(new FormDialogViewModel(Shell, L.T("Przywróć kopię Rackline"),
            L.T($"{Path.GetFileName(path)} · {m.Created:dd.MM.yyyy HH:mm} · komputer {m.Machine} · wersja {m.Version} · {m.Devices} urządzeń, {m.Users} kont. ") +
            L.T("Rackline uruchomi się ponownie i wczyta kopię. Obecne dane trafią do folderu „przed-przywroceniem-…”.") +
            (!m.Encrypted && !m.Machine.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase) ? L.T(" Kopia bez hasła z innego komputera: hasła urządzeń trzeba będzie wpisać ponownie.") : ""),
            L.T("Przywróć i uruchom ponownie"), fields,
            v =>
            {
                string warning;
                try
                {
                    // Safety copy of the current state before replacing it.
                    if (Db.Settings.FullBackupFolder is { } folder) { try { RacklineBackup.Create(Store, Hub.History, folder, Secrets.Unprotect(Db.Settings.FullBackupPasswordEnc) is { Length: > 0 } pw ? pw : null); } catch (IOException) { } }
                    warning = RacklineBackup.Stage(path, v.GetValueOrDefault("pass"), Store.Directory);
                }
                catch (UnauthorizedAccessException ex) { return ex.Message; }
                catch (Exception ex) when (ex is IOException or InvalidDataException or System.Text.Json.JsonException) { return L.T($"Nie udało się odczytać kopii: {ex.Message}"); }
                Hub.History.AddEvent("Rackline", "", "action", StatusKind.Warn, L.T("Przywracanie kopii Rackline"), L.T($"{Path.GetFileName(path)} · użytkownik {Shell.User.Name}"));
                if (warning.Length > 0) Shell.ShowToast(warning, true);
                // Restart: the staged restore is applied before the databases open.
                if (Environment.ProcessPath is { } exe)
                {
                    var args = Environment.GetCommandLineArgs().Skip(1).Where(a => a != "--tray").Select(a => a.Contains(' ') ? $"\"{a}\"" : a);
                    System.Windows.Application.Current.Dispatcher.BeginInvoke(async () =>
                    {
                        await Task.Delay(warning.Length > 0 ? 4000 : 300);
                        ((App)System.Windows.Application.Current).ExitApplication();
                        Process.Start(new ProcessStartInfo(exe, string.Join(' ', args)) { UseShellExecute = false });
                    });
                }
                return null;
            }));
    }
}
