using System.Collections.ObjectModel;
using System.Windows.Input;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;

namespace Rackline.ViewModels;

public sealed class TargetRow : ObservableObject
{
    private bool _selected;
    private string _result = "";
    private StatusKind _kind = StatusKind.Muted;
    public TargetRow(Device d, string via) { Device = d; Via = via; }
    public Device Device { get; }
    public string Host => Device.Host;
    public string Detail => $"{Device.Ip} · {Device.Client} · {Via}";
    public string Via { get; }
    public bool Selected { get => _selected; set => Set(ref _selected, value); }
    public string Result { get => _result; set { if (Set(ref _result, value)) OnPropertyChanged(nameof(HasResult)); } }
    public bool HasResult => Result.Length > 0;
    public StatusKind Kind { get => _kind; set => Set(ref _kind, value); }
}

public sealed class VariableField : ObservableObject
{
    private string _value;
    public VariableField(string name, string value) { Name = name; _value = value; }
    public string Name { get; }
    public string Value { get => _value; set => Set(ref _value, value); }
}

/// <summary>Szablony MikroTik: script library, variables, preview, bulk run with per-device results.</summary>
public sealed class TemplatesViewModel : PageViewModel
{
    private ScriptTemplate? _selected;
    private string _name = "", _description = "", _script = "", _preview = "";
    private bool _busy, _backupFirst = true;

    public TemplatesViewModel(ShellViewModel shell) : base(shell)
    {
        if (!Db.Settings.TemplatesSeeded)
        {
            Db.Templates.AddRange(TemplateEngine.Defaults());
            Db.Settings.TemplatesSeeded = true;
            Store.Save();
        }
        Templates = new ObservableCollection<ScriptTemplate>(Db.Templates);
        Targets = Db.Devices.Where(d => MikroTikUpdates.Supported(d) && shell.InScope(d.Client))
            .Select(d => new TargetRow(d, d.Access == "rest" ? "REST API" : "SSH")).ToList();
        NewCommand = new RelayCommand(New, () => !Busy);
        SaveCommand = new RelayCommand(Save, () => !Busy && Name.Trim().Length > 0);
        DeleteCommand = new RelayCommand(Delete, () => !Busy && _selected != null);
        PreviewCommand = new RelayCommand(Preview);
        RunCommand = new RelayCommand(Run, () => !Busy && Script.Trim().Length > 0 && Targets.Any(t => t.Selected));
        SelectAllCommand = new RelayCommand(() => { var all = !Targets.All(t => t.Selected); foreach (var t in Targets) t.Selected = all; CommandManager.InvalidateRequerySuggested(); });
        Selected = Templates.FirstOrDefault();
    }

    public override string Title => L.T("Szablony MikroTik");
    public override string NavKey => "templates";
    public ObservableCollection<ScriptTemplate> Templates { get; }
    public IReadOnlyList<TargetRow> Targets { get; }
    public bool HasTargets => Targets.Count > 0;
    public ObservableCollection<VariableField> Variables { get; } = new();
    public bool HasVariables => Variables.Count > 0;

    public ScriptTemplate? Selected
    {
        get => _selected;
        set
        {
            if (!Set(ref _selected, value) || value == null) return;
            _name = value.Name; _description = value.Description; _script = value.Script;
            OnPropertyChanged(nameof(Name)); OnPropertyChanged(nameof(Description)); OnPropertyChanged(nameof(Script));
            RefreshVariables();
        }
    }
    public string Name { get => _name; set => Set(ref _name, value); }
    public string Description { get => _description; set => Set(ref _description, value); }
    public string Script { get => _script; set { if (Set(ref _script, value)) RefreshVariables(); } }
    public string PreviewText { get => _preview; private set => Set(ref _preview, value); }
    public bool BackupFirst { get => _backupFirst; set => Set(ref _backupFirst, value); }
    public bool Busy { get => _busy; private set { if (Set(ref _busy, value)) CommandManager.InvalidateRequerySuggested(); } }
    public string BuiltInsText => L.T("Zmienne wbudowane: {{host}} {{ip}} {{client}} {{rackline_ip}} — własne wpisz jako {{nazwa}}.");

    public RelayCommand NewCommand { get; }
    public RelayCommand SaveCommand { get; }
    public RelayCommand DeleteCommand { get; }
    public RelayCommand PreviewCommand { get; }
    public RelayCommand RunCommand { get; }
    public RelayCommand SelectAllCommand { get; }

    private void RefreshVariables()
    {
        var names = TemplateEngine.Variables(Script);
        var old = Variables.ToDictionary(v => v.Name, v => v.Value, StringComparer.OrdinalIgnoreCase);
        Variables.Clear();
        foreach (var n in names)
            Variables.Add(new VariableField(n, old.TryGetValue(n, out var v) ? v : _selected?.Defaults.GetValueOrDefault(n) ?? ""));
        OnPropertyChanged(nameof(HasVariables));
        PreviewText = "";
    }

    private Dictionary<string, string> Values() => Variables.ToDictionary(v => v.Name, v => v.Value.Trim(), StringComparer.OrdinalIgnoreCase);

    private void New()
    {
        _selected = null; OnPropertyChanged(nameof(Selected));
        Name = L.T("Nowy szablon"); Description = ""; Script = L.T("# polecenia RouterOS, np.\n/ip dns set servers={{dns}}");
    }

    private void Save()
    {
        var t = _selected ?? new ScriptTemplate();
        t.Name = Name.Trim(); t.Description = Description.Trim(); t.Script = Script;
        t.Defaults = Values().Where(kv => kv.Value.Length > 0).ToDictionary(kv => kv.Key, kv => kv.Value);
        if (_selected == null) { Db.Templates.Add(t); Templates.Add(t); _selected = t; OnPropertyChanged(nameof(Selected)); }
        Store.Save();
        var i = Templates.IndexOf(t); Templates.RemoveAt(i); Templates.Insert(i, t); _selected = t; OnPropertyChanged(nameof(Selected));
        Shell.ShowToast(L.T($"Zapisano szablon „{t.Name}”"));
    }

    private void Delete()
    {
        var t = _selected!;
        Shell.Confirm(L.T($"Usunąć szablon „{t.Name}”?"), L.T("Szablon zostanie usunięty z biblioteki."), L.T("Usuń"), true, () =>
        {
            Db.Templates.Remove(t); Templates.Remove(t); Store.Save();
            Selected = Templates.FirstOrDefault();
        });
    }

    private void Preview()
    {
        var d = Targets.FirstOrDefault(t => t.Selected)?.Device ?? Targets.FirstOrDefault()?.Device;
        PreviewText = d == null ? L.T("Brak urządzeń MikroTik w inwentarzu.") : $"# {d.Host} ({d.Ip})\n" + TemplateEngine.Render(Script, d, Values());
    }

    private void Run()
    {
        var missing = Variables.Where(v => v.Value.Trim().Length == 0).Select(v => v.Name).ToList();
        if (missing.Count > 0) { Shell.ShowToast(L.T($"Uzupełnij zmienne: {string.Join(", ", missing)}"), true); return; }
        var targets = Targets.Where(t => t.Selected).ToList();
        var values = Values();
        Shell.Confirm(L.T($"Uruchomić „{Name}” na {targets.Count} {Fmt.Pl(targets.Count, "urządzeniu", "urządzeniach", "urządzeniach")}?"),
            L.T($"Skrypt zostanie wykonany po kolei na: {string.Join(", ", targets.Take(8).Select(t => t.Host))}{(targets.Count > 8 ? "…" : "")}. ") +
            (BackupFirst ? L.T("Przed zmianą zostanie pobrana kopia konfiguracji każdego urządzenia (o ile ma SSH). ") : "") + L.T("Sprawdź podgląd przed uruchomieniem."),
            L.T("Uruchom"), true, async () =>
            {
                Busy = true;
                int ok = 0, failed = 0;
                foreach (var t in targets)
                {
                    t.Kind = StatusKind.Info; t.Result = L.T("wykonywanie…");
                    var d = t.Device;
                    var cred = Hub.CredentialFor(d);
                    if (cred is not { Username.Length: > 0 }) { t.Kind = StatusKind.Down; t.Result = L.T("brak loginu i hasła"); failed++; continue; }
                    try
                    {
                        if (BackupFirst && Hub.Backups.CanBackup(d))
                        {
                            var b = await Hub.Backups.RunAsync(d);
                            if (b.Error != null) { t.Kind = StatusKind.Down; t.Result = L.T($"kopia przed zmianą nieudana — pominięto: {b.Error}"); failed++; continue; }
                        }
                        var script = TemplateEngine.Render(Script, d, values);
                        var output = await TemplateEngine.RunAsync(d, cred, script,
                            tp => System.Windows.Application.Current.Dispatcher.Invoke(() => d.CertThumbprint = tp),
                            fp => System.Windows.Application.Current.Dispatcher.Invoke(() => d.HostKey = fp));
                        t.Kind = StatusKind.Ok; t.Result = output.Length > 0 ? output : L.T("wykonano");
                        Hub.Event(d, "template", StatusKind.Info, L.T($"Szablon „{Name}” wykonany"), (output.Length > 0 ? output + " · " : "") + L.T($"użytkownik Rackline: {Shell.User.Name}"));
                        ok++;
                    }
                    catch (Exception ex)
                    {
                        var msg = ex is Renci.SshNet.Common.SshException or System.Net.Sockets.SocketException ? SshConnector.Describe(ex) : ex.Message;
                        t.Kind = StatusKind.Down; t.Result = msg; failed++;
                        Hub.Event(d, "template", StatusKind.Warn, L.T($"Szablon „{Name}” — błąd"), msg);
                    }
                }
                Busy = false;
                Store.Save();
                Shell.ShowToast(L.T($"„{Name}”: wykonano {ok}, błędy {failed}"), failed > 0);
            });
    }
}
