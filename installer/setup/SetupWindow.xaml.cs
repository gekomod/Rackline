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

#if !SERVER
        private readonly bool _update;
#endif

        /// <param name="update">Silent upgrade started by Rackline ("/update"): no wizard, the current shortcuts and autostart are kept, Rackline starts again afterwards.</param>
        public SetupWindow(bool uninstall, bool update = false)
        {
            _uninstall = uninstall;
#if !SERVER
            _update = update && !uninstall && Engine.ExistingInstallFolder != null;   // the server has no in-app update path
#endif
            InitializeComponent();
#if SERVER
            SampleData.IsChecked = false;   // here: "move the app's database instead of creating an account"
#endif
            DataContext = this;
            SourceInitialized += (_, __) => RoundCorners();

            Steps = new ObservableCollection<StepItem>(StepNames().Select((n, i) => new StepItem { Number = (i + 1).ToString(), Label = n }));
            _panels = uninstall
                ? new FrameworkElement[] { PUninstall, PInstall, PDone }
                : new FrameworkElement[] { PWelcome, PLicense, PLocation, PAccount, PInstall, PDone };

            if (uninstall)
            {
                var here = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
                _folder = File.Exists(Path.Combine(here, Engine.ExeName)) ? here : Engine.ExistingInstallFolder ?? here;
            }
            else
            {
                Components = BuildComponents(null);
#if !SERVER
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
#endif
            }
            ApplyTexts();
            Show(0);
        }

        // ── Language ─────────────────────────────────────────────

        public Strings S => Strings.Current;
        public bool ShowLanguage => !_busy && !_finished;

        private string[] StepNames() => (_uninstall
            ? new[] { "step_confirm", "step_uninstall", "step_done" }
            : new[] { "step_welcome", "step_license", "step_location", "step_account", "step_install", "step_done" }).Select(Strings.T).ToArray();

        private ObservableCollection<ComponentItem> BuildComponents(ObservableCollection<ComponentItem> previous)
        {
            bool Was(string key, bool dflt) => previous?.FirstOrDefault(c => c.Key == key)?.IsChecked ?? dflt;
#if SERVER
            return new ObservableCollection<ComponentItem>
            {
                new ComponentItem { Key = "app", Name = Strings.T("comp_app"), Desc = Strings.T("comp_app_desc"), Size = Engine.Size(Engine.PayloadBytes), IsOptional = false },
                new ComponentItem { Key = "firewall", Name = Strings.T("comp_firewall"), Desc = Strings.T("comp_firewall_desc"), Size = "", IsChecked = Was("firewall", true) },
            };
#else
            return new ObservableCollection<ComponentItem>
            {
                new ComponentItem { Key = "app", Name = Strings.T("comp_app"), Desc = Strings.T("comp_app_desc"), Size = Engine.Size(Engine.PayloadBytes), IsOptional = false },
                new ComponentItem { Key = "start", Name = Strings.T("comp_start"), Desc = Strings.T("comp_start_desc"), Size = "", IsChecked = Was("start", true) },
                new ComponentItem { Key = "desktop", Name = Strings.T("comp_desktop"), Desc = Strings.T("comp_desktop_desc"), Size = "", IsChecked = Was("desktop", true) },
                new ComponentItem { Key = "autostart", Name = Strings.T("comp_autostart"), Desc = Strings.T("comp_autostart_desc"), Size = "", IsChecked = Was("autostart", false) },
            };
#endif
        }

        /// <summary>Texts built in code (steps, components, requirements, licence, title); XAML texts follow <see cref="S"/> by themselves.</summary>
        private void ApplyTexts()
        {
            Title = WindowTitle;
            var names = StepNames();
            for (int i = 0; i < Steps.Count; i++) Steps[i] = new StepItem { Number = Steps[i].Number, Label = names[i], State = Steps[i].State };
            if (!_uninstall)
            {
                LicenseText.Text = Engine.LicenseText.Replace("## ", "").Replace("# ", "");
                Requirements.Clear();
                BuildRequirements();
                Components = BuildComponents(Components);
                Raise(nameof(Components));
            }
            var primary = (Brush)FindResource("PrimaryHover");
            var muted = (Brush)FindResource("Muted");
            foreach (var b in new[] { LangPl, LangEn })
            {
                var active = (string)b.Tag == S.Language;
                b.Foreground = active ? primary : muted;
                b.Background = active ? InfoBg : Brushes.Transparent;
                b.FontWeight = active ? FontWeights.Bold : FontWeights.SemiBold;
            }
            foreach (var p in new[] { nameof(S), nameof(WindowTitle), nameof(RequiredText), nameof(DataInfo), nameof(ProgressTitle), nameof(ProgressLead), nameof(UninstallLead), nameof(UserDataText), nameof(ShowLanguage) })
                Raise(p);
            Validate(null, null);
            RaiseAll();
        }

        private void Language_Click(object sender, RoutedEventArgs e)
        {
            if (_busy || _finished) return;
            S.Language = (string)((FrameworkElement)sender).Tag;
            ApplyTexts();
        }

        // ── Bindable state ───────────────────────────────────────

        public string WindowTitle => Strings.Tf(_uninstall ? "title_uninstall" : "title_install", Engine.Version);
        public ObservableCollection<StepItem> Steps { get; }
        public ObservableCollection<ReqItem> Requirements { get; } = new ObservableCollection<ReqItem>();
        public ObservableCollection<ComponentItem> Components { get; private set; }
        public ObservableCollection<LogItem> Log { get; } = new ObservableCollection<LogItem>();

        public string Folder { get => _folder; set { _folder = value; Raise(); Raise(nameof(FreeText)); } }
        public string RequiredText => Strings.Tf("required", Engine.Size(Engine.PayloadBytes));
        public string FreeText
        {
            get
            {
                var free = Engine.FreeBytes(Folder);
                string drive;
                try { drive = Path.GetPathRoot(Path.GetFullPath(Folder)).TrimEnd('\\'); } catch (Exception) { drive = "?"; }
                return free < 0 ? Strings.T("folder_invalid") : Strings.Tf("free_on", drive, Engine.Size(free));
            }
        }

        public bool NeedsAccount => !Engine.UserDataExists;
#if SERVER
        /// <summary>Server: an account is required unless the person moves the app's database (setup code) instead.</summary>
        private bool AccountRequired => NeedsAccount && SampleData.IsChecked != true;
#else
        private bool AccountRequired => NeedsAccount;
#endif
        public string DataInfo => Engine.UserDataExists
            ? Strings.Tf("account_data_existing", Engine.UserDataFolder)
            : Strings.Tf("account_data_new", Engine.UserDataFolder);
        public string AccountError { get; private set; } = "";

        public string ProgressTitle => Strings.T(_uninstall ? "progress_uninstall" : "progress_install");
        public string ProgressLead => Strings.T(_uninstall ? "progress_uninstall_lead" : "progress_install_lead");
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
#if SERVER
        public bool ShowLaunchOptions => false;
#else
        public bool ShowLaunchOptions => !_uninstall && !_failed;
#endif
        /// <summary>Server: certificate fingerprint, recovery key and setup code to copy (selectable box on the last screen).</summary>
        public string DoneDetails { get; private set; } = "";
        public bool ShowDoneDetails => DoneDetails.Length > 0;

        public string UninstallLead => Strings.Tf("uninstall_lead", Engine.ExistingVersion ?? Engine.Version, _folder);
        public string UserDataText => Strings.Tf("uninstall_data_text", Engine.UserDataFolder);

        public bool ShowCancel => !_finished;
        public bool CanCancel => !_busy;
        public bool CanBack => !_busy && !_finished && _index > 0 && _panels[_index] != PInstall;
        public bool CanNext { get; private set; }
        public string NextText
        {
            get
            {
                var p = _panels[_index];
                if (p == PDone) return Strings.T("btn_finish");
                if (p == PUninstall) return Strings.T("btn_uninstall");
                if (p == PAccount) return Strings.T("btn_install");
                return Strings.T("btn_next");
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
                         nameof(DoneIcon), nameof(DoneIconHeight), nameof(ShowLaunchOptions), nameof(AccountError), nameof(FreeText), nameof(ShowLanguage),
                         nameof(DoneDetails), nameof(ShowDoneDetails) })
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
                var problem = AccountRequired ? AccountProblem(out show) : null;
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
                if (!Path.IsPathRooted(Folder) || full.Length < 4) return Strings.T("folder_full_path");
                var free = Engine.FreeBytes(full);
                if (free >= 0 && free < Engine.PayloadBytes) return Strings.T("folder_no_space");
                return null;
            }
            catch (Exception) { return Strings.T("folder_bad_path"); }
        }

        /// <summary>Validation message for the account form, or null when complete. Shown only once fields are filled in.</summary>
        private string AccountProblem(out bool show)
        {
            show = AdminName.Text.Length > 0 || AdminEmail.Text.Length > 0 || Pass1.Password.Length > 0;
            if (AdminName.Text.Trim().Length < 3) return Strings.T("err_name");
            if (!AdminEmail.Text.Contains("@") || AdminEmail.Text.Trim().Contains(" ")) return Strings.T("err_email");
            if (Pass1.Password.Length < 8) return Strings.T("err_pass_short");
            if (Pass1.Password != Pass2.Password) { show = Pass2.Password.Length > 0; return Strings.T("err_pass_mismatch"); }
            return null;
        }

        private void Back_Click(object sender, RoutedEventArgs e)
        {
            if (CanBack) Show(_index - 1);
        }

        private async void Next_Click(object sender, RoutedEventArgs e)
        {
            var p = _panels[_index];
            if (p == PAccount && AccountRequired)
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
            var r = MessageBox.Show(this, Strings.T(_uninstall ? "confirm_cancel_uninstall" : "confirm_cancel_install"), WindowTitle, MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (r == MessageBoxResult.Yes) Close();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (_busy) e.Cancel = true;
            base.OnClosing(e);
        }

        private void Browse_Click(object sender, RoutedEventArgs e)
        {
            using (var dlg = new System.Windows.Forms.FolderBrowserDialog { Description = Strings.T("browse_title"), SelectedPath = Folder, ShowNewFolderButton = true })
            {
                if (dlg.ShowDialog() != System.Windows.Forms.DialogResult.OK) return;
                var chosen = dlg.SelectedPath;
                if (!chosen.TrimEnd('\\').EndsWith(Engine.FolderName, StringComparison.OrdinalIgnoreCase)) chosen = Path.Combine(chosen, Engine.FolderName);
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

            Requirements.Add(Engine.IsSupportedWindows ? Ok("Windows 10 / 11, 64-bit", Engine.WindowsName) : Bad("Windows 10 / 11, 64-bit", Strings.Tf("req_windows_unsupported", Engine.WindowsName)));
            Requirements.Add(Engine.IsAdmin ? Ok(Strings.T("req_admin"), Strings.T("yes")) : Bad(Strings.T("req_admin"), Strings.T("no_admin")));
            var free = Engine.FreeBytes(Folder);
            var need = Engine.PayloadBytes;
            var space = Strings.Tf("req_space", Engine.Size(need));
            Requirements.Add(free < 0 || free >= need ? Ok(space, Strings.Tf("req_space_free", Engine.Size(free))) : Bad(space, Strings.Tf("req_space_only", Engine.Size(free))));
            Requirements.Add(Ok(Strings.T("req_dotnet"), Strings.T("req_dotnet_meta")));
            if (Engine.ExistingVersion != null)
                Requirements.Add(Info("↑", Strings.Tf("req_existing", Engine.ExistingVersion), Strings.T("req_existing_meta")));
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
#if SERVER
            var o = new Engine.Options { Folder = Folder, Firewall = Components.First(c => c.Key == "firewall").IsChecked };
            if (AccountRequired)
            {
                o.AdminName = AdminName.Text.Trim();
                o.AdminEmail = AdminEmail.Text.Trim();
                o.AdminPassword = Pass1.Password;
            }
#else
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
#endif

            Log.Clear();
            foreach (var s in Engine.PlanSteps(o)) Log.Add(new LogItem { Label = s });
            SetBusy(true);
            SetProgress(0, Strings.T("preparing"), "");
            try
            {
                await Task.Run(() => Engine.Install(o,
                    (i, state, meta) => Dispatcher.Invoke(() => { Log[i].State = state; if (meta.Length > 0) Log[i].Meta = meta; }),
                    (pct, action, file) => Dispatcher.BeginInvoke(new Action(() => SetProgress(pct, action, file))),
                    CancellationToken.None));
#if SERVER
                var details = new System.Text.StringBuilder();
                if (Engine.RecoveryKey != null) details.AppendLine(Strings.T("done_details_recovery")).AppendLine(Engine.RecoveryKey).AppendLine();
                if (Engine.SetupCode != null) details.AppendLine(Strings.T("done_details_setup")).AppendLine(Engine.SetupCode).AppendLine();
                if (Engine.CertificateFingerprint != null) details.AppendLine(Strings.T("done_details_cert")).AppendLine(Engine.CertificateFingerprint).AppendLine();
                details.Append(Strings.T("done_details_hint"));
                DoneDetails = details.ToString();
                Done(false, Strings.T("done_ready"),
                    Strings.Tf("done_installed", o.Folder) + (o.AdminEmail != null ? Strings.Tf("done_sign_in", o.AdminEmail) : Engine.SetupCode != null ? Strings.T("done_migrate") : Strings.T("done_kept")));
#else
                Done(false, Strings.T("done_ready"),
                    Strings.Tf("done_installed", o.Folder) + (o.AdminEmail != null ? Strings.Tf("done_sign_in", o.AdminEmail) : Strings.T("done_kept")));
#endif
            }
            catch (Exception ex)
            {
                Done(true, Strings.T("done_install_failed"), ex.Message);
            }
        }

        private async Task RunUninstall()
        {
            var removeData = RemoveData.IsChecked == true;
            Log.Clear();
            var steps = Engine.UninstallSteps(removeData);
            foreach (var s in steps) Log.Add(new LogItem { Label = s });
            SetBusy(true);
            SetProgress(0, Strings.T("preparing"), _folder);
            try
            {
                await Task.Run(() => Engine.Uninstall(_folder, removeData, (i, state, meta) => Dispatcher.Invoke(() =>
                {
                    Log[i].State = state;
                    if (meta.Length > 0) Log[i].Meta = meta;
                    SetProgress((i + (state == 2 ? 1 : 0.5)) * 100.0 / steps.Count, steps[i], _folder);
                })));
                Done(false, Strings.T("done_uninstalled"), removeData ? Strings.T("done_removed_data") : Strings.Tf("done_data_left", Engine.UserDataFolder));
            }
            catch (Exception ex)
            {
                Done(true, Strings.T("done_uninstall_failed"), ex.Message);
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
                    try { Process.Start("notepad.exe", $"\"{Path.Combine(Folder, Strings.T("notes_file"))}\""); } catch (Exception) { }
#if !SERVER
                if (LaunchNow.IsChecked == true) Engine.LaunchUnelevated(Path.Combine(Folder, "Rackline.exe"));
#endif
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
