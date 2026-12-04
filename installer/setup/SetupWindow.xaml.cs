using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace RacklineSetup
{
    public class Observable : INotifyPropertyChanged
    {
        public event PropertyChangedEventHandler PropertyChanged;
        protected void Raise([CallerMemberName] string name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    public sealed class StepItem : Observable
    {
        private int _state;
        public string Number { get; set; }
        public string Label { get; set; }
        /// <summary>0 upcoming · 1 current · 2 done</summary>
        public int State { get => _state; set { _state = value; Raise(); } }
    }

    public sealed class LogItem : Observable
    {
        private int _state;
        private string _meta = "";
        public string Label { get; set; }
        public int State { get => _state; set { _state = value; Raise(); } }
        public string Meta { get => _meta; set { _meta = value; Raise(); } }
    }

    public sealed class ReqItem
    {
        public string Mark { get; set; }
        public Brush Bg { get; set; }
        public Brush Fg { get; set; }
        public string Label { get; set; }
        public string Meta { get; set; }
        public Brush MetaColor { get; set; }
    }

    public sealed class ComponentItem : Observable
    {
        private bool _checked = true;
        public string Key { get; set; }
        public string Name { get; set; }
        public string Desc { get; set; }
        public string Size { get; set; }
        public bool IsOptional { get; set; } = true;
        public bool IsChecked { get => _checked; set { _checked = value; Raise(); } }
    }

    public partial class SetupWindow : Window, INotifyPropertyChanged
    {
        private static readonly Brush GreenBg = B("#12b76a"), GreenText = B("#027a48"), InfoBg = B("#eef2ff"), InfoFg = B("#4338ca"), RedBg = B("#f04438"), RedText = B("#b42318");
        private readonly bool _uninstall;
        private readonly FrameworkElement[] _panels;
        private int _index;
        private bool _busy;
        private bool _finished;
        private bool _failed;
        private string _folder = Engine.DefaultFolder;

        public event PropertyChangedEventHandler PropertyChanged;
        private void Raise([CallerMemberName] string name = null) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
        private static SolidColorBrush B(string hex) { var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex); b.Freeze(); return b; }

        private readonly bool _update;

        /// <param name="update">Silent upgrade started by Rackline ("/update"): no wizard, the current shortcuts and autostart are kept, Rackline starts again afterwards.</param>
        public SetupWindow(bool uninstall, bool update = false)
        {
            _uninstall = uninstall;
            _update = update && !uninstall && Engine.ExistingInstallFolder != null;
            InitializeComponent();
            Title = WindowTitle;
            DataContext = this;
            SourceInitialized += (_, __) => RoundCorners();

            var names = uninstall
                ? new[] { "Potwierdzenie", "Odinstalowanie", "Zakończenie" }
                : new[] { "Witamy", "Licencja", "Lokalizacja i składniki", "Konto administratora", "Instalacja", "Zakończenie" };
            Steps = new ObservableCollection<StepItem>(names.Select((n, i) => new StepItem { Number = (i + 1).ToString(), Label = n }));
            _panels = uninstall
                ? new FrameworkElement[] { PUninstall, PInstall, PDone }
                : new FrameworkElement[] { PWelcome, PLicense, PLocation, PAccount, PInstall, PDone };

            if (uninstall)
            {
                var here = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
                _folder = File.Exists(Path.Combine(here, "Rackline.exe")) ? here : Engine.ExistingInstallFolder ?? here;
            }
            else
            {
                LicenseText.Text = Engine.ResourceText("License.txt").Replace("## ", "").Replace("# ", "");
                BuildRequirements();
                Components = new ObservableCollection<ComponentItem>
                {
                    new ComponentItem { Key = "app", Name = "Konsola Rackline", Desc = "Wymagane · monitoring SNMP, konsola SSH, kopie konfiguracji, topologia", Size = Engine.Size(Engine.PayloadBytes), IsOptional = false },
                    new ComponentItem { Key = "start", Name = "Skrót w menu Start", Desc = "Dla wszystkich użytkowników tego komputera", Size = "" },
                    new ComponentItem { Key = "desktop", Name = "Skrót na pulpicie", Desc = "Dla wszystkich użytkowników", Size = "" },
                    new ComponentItem { Key = "autostart", Name = "Uruchamiaj przy logowaniu do Windows", Desc = "Monitoring i zaplanowane kopie działają tylko, gdy aplikacja jest uruchomiona", Size = "", IsChecked = false },
                };
                if (_update)
                {
                    Components.First(c => c.Key == "start").IsChecked = File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonPrograms), "Rackline.lnk"));
                    Components.First(c => c.Key == "desktop").IsChecked = File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonDesktopDirectory), "Rackline.lnk"));
                    Components.First(c => c.Key == "autostart").IsChecked = Engine.AutostartEnabled;
                    Loaded += async (_, __) =>
                    {
                        Show(Array.IndexOf(_panels, PInstall));
                        await RunInstall();
                        if (!_failed)
                        {
                            Engine.LaunchUnelevated(Path.Combine(Folder, "Rackline.exe"));
                            Close();
                        }
                    };
                }
            }
            Show(0);
        }

        // ── Bindable state ───────────────────────────────────────

        public string WindowTitle => _uninstall ? "Dezinstalator Rackline " + Engine.Version : "Instalator Rackline " + Engine.Version;
        public ObservableCollection<StepItem> Steps { get; }
        public ObservableCollection<ReqItem> Requirements { get; } = new ObservableCollection<ReqItem>();
        public ObservableCollection<ComponentItem> Components { get; }
        public ObservableCollection<LogItem> Log { get; } = new ObservableCollection<LogItem>();

        public string Folder { get => _folder; set { _folder = value; Raise(); Raise(nameof(FreeText)); } }
        public string RequiredText => "Wymagane: " + Engine.Size(Engine.PayloadBytes);
        public string FreeText
        {
            get
            {
                var free = Engine.FreeBytes(Folder);
                string drive;
                try { drive = Path.GetPathRoot(Path.GetFullPath(Folder)).TrimEnd('\\'); } catch (Exception) { drive = "?"; }
                return free < 0 ? "Nieprawidłowy folder" : $"Dostępne na {drive} {Engine.Size(free)}";
            }
        }

        public bool NeedsAccount => !Engine.UserDataExists;
        public string DataInfo => Engine.UserDataExists
            ? $"Wykryto istniejące dane w {Engine.UserDataFolder} — Twoje konto i dane zostaną zachowane."
            : $"Dane: {Engine.UserDataFolder} · hasła urządzeń szyfrowane Windows DPAPI";
        public string AccountError { get; private set; } = "";

        public string ProgressTitle => _uninstall ? "Odinstalowywanie…" : "Instalowanie…";
        public string ProgressLead => _uninstall ? "To potrwa kilka sekund." : "To potrwa około minuty.";
        public double Percent { get; private set; }
        public string PercentText => $"{Math.Round(Percent)}%";
        public string CurrentAction { get; private set; } = "";
        public string CurrentFile { get; private set; } = "";

        public string DoneTitle { get; private set; } = "";
        public string DoneText { get; private set; } = "";
        public Brush DoneRing => B(_failed ? "#fffbfa" : "#f6fef9");
        public Brush DoneSoft => B(_failed ? "#fef3f2" : "#ecfdf3");
        public Brush DoneSolid => _failed ? RedBg : GreenBg;
        public Geometry DoneIcon => Geometry.Parse(_failed ? "M0,0 L10,10 M10,0 L0,10" : "M20,6 L9,17 L4,12");
        public double DoneIconHeight => _failed ? 18 : 13;
        public bool ShowLaunchOptions => !_uninstall && !_failed;

        public string UninstallLead => $"Rackline {Engine.ExistingVersion ?? Engine.Version} zostanie usunięty z folderu {_folder}.";
        public string UserDataText => $"Baza, historia metryk, kopie konfiguracji i nagrania sesji z {Engine.UserDataFolder}. Bez zaznaczenia dane zostaną zachowane na wypadek ponownej instalacji.";

        public bool ShowCancel => !_finished;
        public bool CanCancel => !_busy;
        public bool CanBack => !_busy && !_finished && _index > 0 && _panels[_index] != PInstall;
        public bool CanNext { get; private set; }
        public string NextText
        {
            get
            {
                var p = _panels[_index];
                if (p == PDone) return "Zakończ";
                if (p == PUninstall) return "Odinstaluj";
                if (p == PAccount) return "Zainstaluj";
                return "Dalej";
            }
        }

        // ── Navigation ───────────────────────────────────────────

        private void Show(int index)
        {
            _index = index;
            foreach (var panel in new FrameworkElement[] { PWelcome, PLicense, PLocation, PAccount, PInstall, PDone, PUninstall })
                panel.Visibility = panel == _panels[index] ? Visibility.Visible : Visibility.Collapsed;
            for (int i = 0; i < Steps.Count; i++) Steps[i].State = i < index ? 2 : i == index ? 1 : 0;
            if (_panels[index] == PDone) Steps[index].State = 2;
            Validate(null, null);
            RaiseAll();
            if (_panels[index] == PAccount && NeedsAccount) Dispatcher.BeginInvoke(new Action(() => AdminName.Focus()));
        }

        private void RaiseAll()
        {
            foreach (var p in new[] { nameof(CanBack), nameof(CanNext), nameof(NextText), nameof(ShowCancel), nameof(CanCancel), nameof(Percent), nameof(PercentText),
                         nameof(CurrentAction), nameof(CurrentFile), nameof(DoneTitle), nameof(DoneText), nameof(DoneRing), nameof(DoneSoft), nameof(DoneSolid),
                         nameof(DoneIcon), nameof(DoneIconHeight), nameof(ShowLaunchOptions), nameof(AccountError), nameof(FreeText) })
                Raise(p);
        }

        private void Validate(object sender, RoutedEventArgs e)
        {
            if (_panels == null) return;
            var p = _panels[_index];
            AccountError = "";
            if (_busy) CanNext = false;
            else if (p == PWelcome) CanNext = Engine.IsSupportedWindows;
            else if (p == PLicense) CanNext = Accept.IsChecked == true;
            else if (p == PLocation) CanNext = FolderError() == null;
            else if (p == PAccount)
            {
                var show = false;
                var problem = NeedsAccount ? AccountProblem(out show) : null;
                CanNext = problem == null;
                if (problem != null && Pass1.Password.Length > 0 && show) AccountError = problem;
            }
            else CanNext = true;
            if (p == PLocation) Raise(nameof(FreeText));
            Raise(nameof(CanNext));
            Raise(nameof(AccountError));
        }

        private string FolderError()
        {
            try
            {
                var full = Path.GetFullPath(Folder);
                if (!Path.IsPathRooted(Folder) || full.Length < 4) return "Podaj pełną ścieżkę folderu.";
                var free = Engine.FreeBytes(full);
                if (free >= 0 && free < Engine.PayloadBytes) return "Za mało miejsca na dysku.";
                return null;
            }
            catch (Exception) { return "Nieprawidłowa ścieżka."; }
        }

        /// <summary>Validation message for the account form, or null when complete. Shown only once fields are filled in.</summary>
        private string AccountProblem(out bool show)
        {
            show = AdminName.Text.Length > 0 || AdminEmail.Text.Length > 0 || Pass1.Password.Length > 0;
            if (AdminName.Text.Trim().Length < 3) return "Podaj imię i nazwisko.";
            if (!AdminEmail.Text.Contains("@") || AdminEmail.Text.Trim().Contains(" ")) return "Podaj prawidłowy adres e-mail.";
            if (Pass1.Password.Length < 8) return "Hasło musi mieć co najmniej 8 znaków.";
            if (Pass1.Password != Pass2.Password) { show = Pass2.Password.Length > 0; return "Hasła nie są identyczne."; }
            return null;
        }

        private void Back_Click(object sender, RoutedEventArgs e)
        {
            if (CanBack) Show(_index - 1);
        }

        private async void Next_Click(object sender, RoutedEventArgs e)
        {
            var p = _panels[_index];
            if (p == PAccount && NeedsAccount)
            {
                var problem = AccountProblem(out _);
                if (problem != null) { AccountError = problem; Raise(nameof(AccountError)); return; }
            }
            if (p == PDone) { Finish(); return; }
            if (p == PAccount) { Show(_index + 1); await RunInstall(); return; }
            if (p == PUninstall) { Show(_index + 1); await RunUninstall(); return; }
            Show(_index + 1);
        }

        private void Cancel_Click(object sender, RoutedEventArgs e)
        {
            if (_busy) return;
            if (_finished) { Finish(); return; }
            var r = MessageBox.Show(this, _uninstall ? "Przerwać odinstalowanie?" : "Przerwać instalację Rackline?", WindowTitle, MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r == MessageBoxResult.Yes) Close();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (_busy) e.Cancel = true;
            base.OnClosing(e);
        }

        private void Browse_Click(object sender, RoutedEventArgs e)
        {
            using (var dlg = new System.Windows.Forms.FolderBrowserDialog { Description = "Wybierz folder instalacji Rackline", SelectedPath = Folder, ShowNewFolderButton = true })
            {
                if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
                var chosen = dlg.SelectedPath;
                if (!chosen.TrimEnd('\\').EndsWith("Rackline", StringComparison.OrdinalIgnoreCase)) chosen = Path.Combine(chosen, "Rackline");
                Folder = chosen;
                Validate(null, null);
            }
        }

        // ── Requirements ─────────────────────────────────────────

        private void BuildRequirements()
        {
            ReqItem Ok(string label, string meta) => new ReqItem { Mark = "✓", Bg = GreenBg, Fg = Brushes.White, Label = label, Meta = meta, MetaColor = GreenText };
            ReqItem Bad(string label, string meta) => new ReqItem { Mark = "!", Bg = RedBg, Fg = Brushes.White, Label = label, Meta = meta, MetaColor = RedText };
            ReqItem Info(string mark, string label, string meta) => new ReqItem { Mark = mark, Bg = InfoBg, Fg = InfoFg, Label = label, Meta = meta, MetaColor = InfoFg };

            Requirements.Add(Engine.IsSupportedWindows ? Ok("Windows 10 / 11, 64-bit", Engine.WindowsName) : Bad("Windows 10 / 11, 64-bit", Engine.WindowsName + " — nieobsługiwany"));
            Requirements.Add(Engine.IsAdmin ? Ok("Uprawnienia administratora", "Tak") : Bad("Uprawnienia administratora", "Brak"));
            var free = Engine.FreeBytes(Folder);
            var need = Engine.PayloadBytes;
            Requirements.Add(free < 0 || free >= need ? Ok("Wolne miejsce: " + Engine.Size(need), Engine.Size(free) + " dostępne") : Bad("Wolne miejsce: " + Engine.Size(need), "tylko " + Engine.Size(free)));
            Requirements.Add(Ok("Środowisko .NET 8", "wbudowane w aplikację"));
            if (Engine.ExistingVersion != null)
                Requirements.Add(Info("↑", $"Zainstalowana wersja {Engine.ExistingVersion}", "zostanie zaktualizowana"));
        }

        // ── Install / uninstall ──────────────────────────────────

        private void SetProgress(double percent, string action, string file)
        {
            Percent = percent; CurrentAction = action; CurrentFile = file;
            Raise(nameof(Percent)); Raise(nameof(PercentText)); Raise(nameof(CurrentAction)); Raise(nameof(CurrentFile));
        }

        private void SetBusy(bool busy)
        {
            _busy = busy;
            Validate(null, null);
            RaiseAll();
        }

        private async Task RunInstall()
        {
            var o = new Engine.Options
            {
                Folder = Folder,
                StartMenu = Components.First(c => c.Key == "start").IsChecked,
                Desktop = Components.First(c => c.Key == "desktop").IsChecked,
                Autostart = Components.First(c => c.Key == "autostart").IsChecked,
            };
            if (NeedsAccount && !_update)
            {
                o.AdminName = AdminName.Text.Trim();
                o.AdminEmail = AdminEmail.Text.Trim();
                o.AdminPassword = Pass1.Password;
                o.KeepSampleData = SampleData.IsChecked == true;
            }

            Log.Clear();
            foreach (var s in Engine.PlanSteps(o)) Log.Add(new LogItem { Label = s });
            SetBusy(true);
            SetProgress(0, "Przygotowanie", "");
            try
            {
                await Task.Run(() => Engine.Install(o,
                    (i, state, meta) => Dispatcher.Invoke(() => { Log[i].State = state; if (meta.Length > 0) Log[i].Meta = meta; }),
                    (pct, action, file) => Dispatcher.BeginInvoke(new Action(() => SetProgress(pct, action, file))),
                    CancellationToken.None));
                Done(false, "Rackline jest gotowy",
                    $"Zainstalowano aplikację w {o.Folder}." + (o.AdminEmail != null ? $" Zaloguj się jako {o.AdminEmail}." : " Twoje dane i konto zostały zachowane."));
            }
            catch (Exception ex)
            {
                Done(true, "Instalacja nie powiodła się", ex.Message);
            }
        }

        private async Task RunUninstall()
        {
            var removeData = RemoveData.IsChecked == true;
            Log.Clear();
            var steps = Engine.UninstallSteps(removeData);
            foreach (var s in steps) Log.Add(new LogItem { Label = s });
            SetBusy(true);
            SetProgress(0, "Przygotowanie", _folder);
            try
            {
                await Task.Run(() => Engine.Uninstall(_folder, removeData, (i, state, meta) => Dispatcher.Invoke(() =>
                {
                    Log[i].State = state;
                    if (meta.Length > 0) Log[i].Meta = meta;
                    SetProgress((i + (state == 2 ? 1 : 0.5)) * 100.0 / steps.Count, steps[i], _folder);
                })));
                Done(false, "Rackline został odinstalowany", removeData ? "Usunięto program i Twoje dane." : $"Twoje dane pozostały w {Engine.UserDataFolder}.");
            }
            catch (Exception ex)
            {
                Done(true, "Odinstalowanie nie powiodło się", ex.Message);
            }
        }

        private void Done(bool failed, string title, string text)
        {
            _failed = failed;
            _finished = true;
            DoneTitle = title;
            DoneText = text;
            _busy = false;
            Show(_panels.Length - 1);
            if (failed) Steps[_index].State = 1;
            NextButton.Focus();
        }

        private void Finish()
        {
            if (!_uninstall && !_failed)
            {
                if (ShowInfo.IsChecked == true)
                    try { Process.Start("notepad.exe", $"\"{Path.Combine(Folder, "Informacje o wersji.txt")}\""); } catch (Exception) { }
                if (LaunchNow.IsChecked == true) Engine.LaunchUnelevated(Path.Combine(Folder, "Rackline.exe"));
            }
            if (_uninstall && !_failed && string.Equals(AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\'), _folder, StringComparison.OrdinalIgnoreCase))
                Engine.ScheduleFolderRemoval(_folder);
            Close();
        }

        // Windows 11 rounded corners for the borderless window.
        private void RoundCorners()
        {
            try { int pref = 2; DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, 33, ref pref, sizeof(int)); }
            catch (Exception) { }
        }

        [DllImport("dwmapi.dll")]
        private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
    }
}
