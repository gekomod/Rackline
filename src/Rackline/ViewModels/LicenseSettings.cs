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

    public string LicenseTierName => Lic.TierName + (Lic.IsTrial ? " (wersja próbna)" : "");
    public string LicenseStatus => Lic.Status;
    public StatusKind LicenseKind => Lic.Kind;
    public string? LicenseProblem => Lic.Problem;
    public string LicenseOwner => Lic.Data is { } d ? d.Licensee + (d.Email is { Length: > 0 } ? $" · {d.Email}" : "") : Lic.IsTrial ? "Wersja próbna na tym komputerze" : "Bez klucza licencji";
    public string LicenseNumber => Lic.Data is { } d ? $"{d.Id} · wydana {d.Issued:dd.MM.yyyy}" + (d.Machine != null ? " · przypisana do tej instalacji" : "") : "—";
    public string LicenseDevices => Usage(Licensing.CountDevices(Db), Lic.MaxDevices);
    public string LicenseUsers => Usage(Licensing.CountUsers(Db), Lic.MaxUsers);
    public string LicenseRetention => $"do {Lic.Limits.RetentionDays} dni (ustawione: {Db.Settings.RetentionDays})";
    public string LicenseModules => Lic.Limits.Reports ? "Raporty PDF / e-mail, szablony MikroTik" : "bez raportów i szablonów MikroTik";
    public string LicenseSupport => Lic.Limits.Support;
    public string MachineId => Licensing.MachineId;
    public bool HasLicenseKey => Db.Settings.LicenseKey != null;
    public bool CanStartTrial => Lic.Tier == Services.LicenseTier.Customer && !Licensing.TrialUsed(Db.Settings);

    private string _licenseInput = "";
    public string LicenseInput { get => _licenseInput; set => Set(ref _licenseInput, value); }

    public IReadOnlyList<LicensePlanCard> LicensePlans => new[]
    {
        new LicensePlanCard("Customer", "0 zł", "Małe sieci, nauka, jeden administrator.",
            new[] { "Do 50 urządzeń", "1 użytkownik", "Monitoring, alerty, konsola SSH", "Kopie konfiguracji do 7 dni", "Wsparcie społeczności" }, Lic.Tier == Services.LicenseTier.Customer),
        new LicensePlanCard("Pro", "4 zł / urządzenie / mies.", "Firmy MSP obsługujące wielu klientów.",
            new[] { "Urządzenia wg licencji", "Do 25 użytkowników", "Raporty PDF i e-mail", "Szablony MikroTik", "Kopie do 365 dni", "Wsparcie e-mail" }, Lic.Tier == Services.LicenseTier.Pro),
        new LicensePlanCard("Master", "Wycena", "Duże sieci, wiele zespołów, compliance.",
            new[] { "Bez limitu urządzeń", "Bez limitu użytkowników", "Wszystko z planu Pro", "Kopie do 10 lat", "Wsparcie priorytetowe, SLA" }, Lic.Tier == Services.LicenseTier.Master),
    };

    private RelayCommand? _activate, _loadLic, _removeLic, _trial, _copyMachine;
    public RelayCommand ActivateLicenseCommand => _activate ??= new RelayCommand(() => ActivateLicense(LicenseInput), () => Shell.IsAdmin);
    public RelayCommand LoadLicenseFileCommand => _loadLic ??= new RelayCommand(() =>
    {
        var dlg = new Microsoft.Win32.OpenFileDialog { Title = "Wczytaj licencję Rackline", Filter = "Licencja Rackline (*.lic;*.txt)|*.lic;*.txt|Wszystkie pliki|*.*" };
        if (dlg.ShowDialog() != true) return;
        try { ActivateLicense(File.ReadAllText(dlg.FileName)); }
        catch (IOException e) { Shell.ShowToast("Nie można odczytać pliku: " + e.Message, true); }
    }, () => Shell.IsAdmin);
    public RelayCommand RemoveLicenseCommand => _removeLic ??= new RelayCommand(() => Shell.Confirm("Usunąć licencję?",
        "Rackline wróci do planu Customer (lub trwającej wersji próbnej). Dane i monitoring zostają, ale nie dodasz urządzeń ani użytkowników ponad limity planu. Zachowaj klucz, aby móc go wprowadzić ponownie.",
        "Usuń licencję", true, () =>
        {
            Licensing.Remove(Db.Settings);
            Store.Save();
            RaiseLicense();
            Shell.ShowToast("Usunięto licencję");
        }), () => Shell.IsAdmin && Db.Settings.LicenseKey != null);
    public RelayCommand StartTrialCommand => _trial ??= new RelayCommand(() =>
    {
        if (Licensing.StartTrial(Db.Settings) is { } err) { Shell.ShowToast(err, true); return; }
        Store.Save();
        RaiseLicense();
        Shell.ShowToast($"Włączono wersję próbną Pro na {Licensing.TrialDays} dni");
    }, () => Shell.IsAdmin && CanStartTrial);
    public RelayCommand CopyMachineIdCommand => _copyMachine ??= new RelayCommand(() =>
    {
        try { Clipboard.SetText(MachineId); Shell.ShowToast("Skopiowano identyfikator instalacji"); }
        catch (System.Runtime.InteropServices.ExternalException) { Shell.ShowToast("Schowek jest zajęty — spróbuj ponownie", true); }
    });

    private void ActivateLicense(string text)
    {
        if (text.Trim().Length == 0) { Shell.ShowToast("Wklej klucz licencji albo wczytaj plik .lic", true); return; }
        if (Licensing.Activate(Db.Settings, text) is { } err) { Shell.ShowToast(err, true); return; }
        Store.Save();
        LicenseInput = "";
        RaiseLicense();
        Shell.ShowToast($"Aktywowano licencję {Lic.TierName} · {Lic.Data?.Licensee}");
    }

    private void RaiseLicense()
    {
        foreach (var p in new[] { nameof(LicenseTierName), nameof(LicenseStatus), nameof(LicenseKind), nameof(LicenseProblem), nameof(LicenseOwner), nameof(LicenseNumber),
                     nameof(LicenseDevices), nameof(LicenseUsers), nameof(LicenseRetention), nameof(LicenseModules), nameof(LicenseSupport), nameof(HasLicenseKey),
                     nameof(CanStartTrial), nameof(LicensePlans) })
            OnPropertyChanged(p);
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }

    private static string Usage(int have, int max) => max == TierLimits.Unlimited ? $"{have} · bez limitu" : $"{have} z {max}" + (have > max ? " — ponad limit, nie dodasz kolejnych" : "");
}
