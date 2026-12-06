using System.IO;
using System.Windows;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.ViewModels;

public sealed record LicensePlanCard(string Name, string Price, string Tagline, IReadOnlyList<string> Features, bool IsCurrent);

/// <summary>Ustawienia → Licencja: current plan, usage against limits, key activation, Pro trial, plan comparison.</summary>
public sealed partial class SettingsViewModel
{
    public bool IsLicense => Tab == "Licencja";
    private LicenseState Lic => Licensing.Current(Db.Settings);

    public string LicenseTierName => Lic.TierName + (Lic.IsTrial ? L.T(" (wersja próbna)") : "");
    public string LicenseStatus => Lic.Status;
    public StatusKind LicenseKind => Lic.Kind;
    public string? LicenseProblem => Lic.Problem;
    public string LicenseOwner => Lic.Data is { } d ? d.Licensee + (d.Email is { Length: > 0 } ? $" · {d.Email}" : "") : Lic.IsTrial ? L.T("Wersja próbna na tym komputerze") : L.T("Bez klucza licencji");
    public string LicenseNumber => Lic.Data is { } d ? L.T($"{d.Id} · wydana {d.Issued:dd.MM.yyyy}") + (d.Machine != null ? L.T(" · przypisana do tej instalacji") : "") : "—";
    public string LicenseDevices => Usage(Licensing.CountDevices(Db), Lic.MaxDevices);
    public string LicenseUsers => Usage(Licensing.CountUsers(Db), Lic.MaxUsers);
    public string LicenseRetention => L.T($"do {Lic.Limits.RetentionDays} dni (ustawione: {Db.Settings.RetentionDays})");
    public string LicenseModules => Lic.Limits.Reports ? L.T("Raporty PDF / e-mail, szablony MikroTik") : L.T("bez raportów i szablonów MikroTik");
    public string LicenseSupport => L.T(Lic.Limits.Support);
    public string MachineId => Shell.Remote?.LicenseMachineId ?? Licensing.MachineId;   // on Rackline Server: the server's installation
    public bool HasLicenseKey => Shell.Remote?.LicenseHasKey ?? Db.Settings.LicenseKey != null;
    public bool CanStartTrial => Shell.Remote?.LicenseCanStartTrial ?? (Lic.Tier == Services.LicenseTier.Customer && !Licensing.TrialUsed(Db.Settings));

    /// <summary>Rackline Server: the license is the server's; the app asks the server to change it and reads it back.</summary>
    private async Task<bool> RemoteLicenseAsync(Func<Data.RemoteBackend, Task<string?>> call, string done)
    {
        if (Shell.Remote is not { } r) return false;
        var err = await call(r);
        if (err == null) { try { await r.RefreshLicenseAsync(); } catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException) { } }
        RaiseLicense();
        Shell.ShowToast(err ?? done, err != null);
        return true;
    }

    private string _licenseInput = "";
    public string LicenseInput { get => _licenseInput; set => Set(ref _licenseInput, value); }

    public IReadOnlyList<LicensePlanCard> LicensePlans => new[]
    {
        new LicensePlanCard("Customer", L.T("0 zł"), L.T("Małe sieci, nauka, jeden administrator."),
            new[] { L.T("Do 50 urządzeń"), L.T("1 użytkownik"), L.T("Monitoring, alerty, konsola SSH"), L.T("Kopie konfiguracji do 7 dni"), L.T("Wsparcie społeczności") }, Lic.Tier == Services.LicenseTier.Customer),
        new LicensePlanCard("Pro", L.T("4 zł / urządzenie / mies."), L.T("Firmy MSP obsługujące wielu klientów."),
            new[] { L.T("Urządzenia wg licencji"), L.T("Do 25 użytkowników"), L.T("Raporty PDF i e-mail"), L.T("Szablony MikroTik"), L.T("Kopie do 365 dni"), L.T("Wsparcie e-mail") }, Lic.Tier == Services.LicenseTier.Pro),
        new LicensePlanCard("Master", L.T("Wycena"), L.T("Duże sieci, wiele zespołów, compliance."),
            new[] { L.T("Bez limitu urządzeń"), L.T("Bez limitu użytkowników"), L.T("Wszystko z planu Pro"), L.T("Kopie do 10 lat"), L.T("Wsparcie priorytetowe, SLA") }, Lic.Tier == Services.LicenseTier.Master),
    };

    private RelayCommand? _activate, _loadLic, _removeLic, _trial, _copyMachine;
    public RelayCommand ActivateLicenseCommand => _activate ??= new RelayCommand(() => ActivateLicense(LicenseInput), () => Shell.IsAdmin);
    public RelayCommand LoadLicenseFileCommand => _loadLic ??= new RelayCommand(() =>
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = L.T("Wczytaj licencję Rackline"), Filter = L.T("Licencja Rackline (*.lic;*.txt)|*.lic;*.txt|Wszystkie pliki|*.*") };
        if (dlg.ShowDialog() != true) return;
        try { ActivateLicense(File.ReadAllText(dlg.FileName)); }
        catch (IOException e) { Shell.ShowToast(L.T($"Nie można odczytać pliku: {e.Message}"), true); }
    }, () => Shell.IsAdmin);
    public RelayCommand RemoveLicenseCommand => _removeLic ??= new RelayCommand(() => Shell.Confirm(L.T("Usunąć licencję?"),
        L.T("Rackline wróci do planu Customer (lub trwającej wersji próbnej). Dane i monitoring zostają, ale nie dodasz urządzeń ani użytkowników ponad limity planu. Zachowaj klucz, aby móc go wprowadzić ponownie."),
        L.T("Usuń licencję"), true, async () =>
        {
            if (await RemoteLicenseAsync(r => r.DeleteAsync("/api/license"), L.T("Usunięto licencję"))) return;
            Licensing.Remove(Db.Settings);
            Store.Save();
            RaiseLicense();
            Shell.ShowToast(L.T("Usunięto licencję"));
        }), () => Shell.IsAdmin && HasLicenseKey);
    public RelayCommand StartTrialCommand => _trial ??= new RelayCommand(async () =>
    {
        if (await RemoteLicenseAsync(r => r.PostAsync("/api/license/trial"), L.T($"Włączono wersję próbną Pro na {Licensing.TrialDays} dni"))) return;
        if (Licensing.StartTrial(Db.Settings) is { } err) { Shell.ShowToast(err, true); return; }
        Store.Save();
        RaiseLicense();
        Shell.ShowToast(L.T($"Włączono wersję próbną Pro na {Licensing.TrialDays} dni"));
    }, () => Shell.IsAdmin && CanStartTrial);
    public RelayCommand CopyMachineIdCommand => _copyMachine ??= new RelayCommand(() =>
    {
        try { Clipboard.SetText(MachineId); Shell.ShowToast(L.T("Skopiowano identyfikator instalacji")); }
        catch (System.Runtime.InteropServices.ExternalException) { Shell.ShowToast(L.T("Schowek jest zajęty — spróbuj ponownie"), true); }
    });

    private void ActivateLicense(string text)
    {
        if (text.Trim().Length == 0) { Shell.ShowToast(L.T("Wklej klucz licencji albo wczytaj plik .lic"), true); return; }
        if (Shell.Remote != null)
        {
            var key = text;
            _ = RemoteLicenseAsync(r => r.PostAsync("/api/license", new { key }), L.T("Aktywowano licencję na serwerze Rackline")).ContinueWith(_ => LicenseInput = "", TaskScheduler.FromCurrentSynchronizationContext());
            return;
        }
        if (Licensing.Activate(Db.Settings, text) is { } err) { Shell.ShowToast(err, true); return; }
        Store.Save();
        LicenseInput = "";
        RaiseLicense();
        Shell.ShowToast(L.T($"Aktywowano licencję {Lic.TierName} · {Lic.Data?.Licensee}"));
    }

    private void RaiseLicense()
    {
        foreach (var p in new[] { nameof(LicenseTierName), nameof(LicenseStatus), nameof(LicenseKind), nameof(LicenseProblem), nameof(LicenseOwner), nameof(LicenseNumber),
                     nameof(LicenseDevices), nameof(LicenseUsers), nameof(LicenseRetention), nameof(LicenseModules), nameof(LicenseSupport), nameof(HasLicenseKey),
                     nameof(CanStartTrial), nameof(LicensePlans) })
            OnPropertyChanged(p);
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    private static string Usage(int have, int max) => max == TierLimits.Unlimited ? L.T($"{have} · bez limitu") : L.T($"{have} z {max}") + (have > max ? L.T(" — ponad limit, nie dodasz kolejnych") : "");
}
