using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Rackline.ViewModels;

namespace Rackline.Views;

/// <summary>
/// Terminal view: renders the active session's buffer into a read-only TextBox (so text can be selected and copied)
/// and forwards keystrokes straight to the SSH shell — the device does the echoing, completion and line editing.
/// </summary>
public partial class ConsolePage : UserControl
{
    private readonly DispatcherTimer _render = new() { Interval = TimeSpan.FromMilliseconds(40) };
    private ConsoleViewModel? _vm;
    private SessionVm? _shown, _splitShown;
    private long _shownVersion = -1, _splitVersion = -1;

    public ConsolePage()
    {
        InitializeComponent();
        _render.Tick += (_, _) => Render();
        DataContextChanged += (_, _) => Attach(DataContext as ConsoleViewModel);
        Loaded += (_, _) => { _render.Start(); FocusTerminal(); };
        Unloaded += (_, _) => { _render.Stop(); Attach(null); };
    }

    private void Attach(ConsoleViewModel? vm)
    {
        if (_vm != null) _vm.PropertyChanged -= OnVmChanged;
        _vm = vm;
        if (_vm != null) { _vm.PropertyChanged += OnVmChanged; UpdateSplit(); }
        _shownVersion = _splitVersion = -1;
    }

    private void OnVmChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ConsoleViewModel.Active)) { _shownVersion = -1; FocusTerminal(); }
        if (e.PropertyName is nameof(ConsoleViewModel.IsSplit) or nameof(ConsoleViewModel.Split)) { _splitVersion = -1; UpdateSplit(); }
    }

    private void UpdateSplit()
    {
        var split = _vm?.IsSplit == true;
        SplitGap.Width = new GridLength(split ? 18 : 0);
        SplitCol.Width = split ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
    }

    private void Render()
    {
        if (_vm == null) return;
        Show(Term, _vm.Active, ref _shown, ref _shownVersion, caret: true);
        Show(SplitTerm, _vm.Split, ref _splitShown, ref _splitVersion, caret: false);
    }

    private static void Show(TextBox box, SessionVm? session, ref SessionVm? shown, ref long version, bool caret)
    {
        if (session == null)
        {
            if (shown != null) { box.Clear(); shown = null; }
            return;
        }
        if (session == shown && session.Buffer.Version == version) return;
        // Don't yank the text away while the user is selecting with the mouse.
        if (box.SelectionLength > 0 && Mouse.LeftButton == MouseButtonState.Pressed && session == shown) return;

        var atBottom = box.VerticalOffset + box.ViewportHeight >= box.ExtentHeight - 24 || session != shown;
        var (text, caretIndex) = session.Buffer.Snapshot();
        box.Text = text;
        if (caret) box.CaretIndex = Math.Min(caretIndex, text.Length);
        if (atBottom) { box.ScrollToEnd(); box.ScrollToHorizontalOffset(0); }
        shown = session;
        version = session.Buffer.Version;
    }

    private void FocusTerminal() => Dispatcher.BeginInvoke(DispatcherPriority.Input, () => { if (Term.IsVisible) Term.Focus(); });

    // ── Keyboard → SSH ─────────────────────────────────────────

    private void Term_PreviewTextInput(object sender, TextCompositionEventArgs e)
    {
        if (_vm == null) return;
        // Space is sent from PreviewKeyDown (a read-only TextBox does not raise TextInput for it reliably).
        if (e.Text.Length > 0 && e.Text != "\r" && e.Text != " ") _vm.SendInput(e.Text);
        e.Handled = true;
    }

    private void Term_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_vm == null) return;
        var ctrl = Keyboard.Modifiers.HasFlag(ModifierKeys.Control);
        var shift = Keyboard.Modifiers.HasFlag(ModifierKeys.Shift);
        var key = e.Key == Key.System ? e.SystemKey : e.Key;

        // Copy / paste
        if (ctrl && key == Key.C && (shift || Term.SelectionLength > 0)) { if (Term.SelectionLength > 0) Clipboard.SetText(Term.SelectedText); e.Handled = true; return; }
        if ((ctrl && key == Key.V) || (shift && key == Key.Insert))
        {
            if (Clipboard.ContainsText()) _vm.SendInput(Clipboard.GetText().Replace("\r\n", "\r").Replace('\n', '\r'));
            e.Handled = true;
            return;
        }
        if (ctrl && key == Key.A && shift) { Term.SelectAll(); e.Handled = true; return; }

        string? seq = key switch
        {
            Key.Enter => "\r",
            Key.Space when !ctrl => " ",
            Key.Back => "\x7f",
            Key.Tab => "\t",
            Key.Escape => "\x1b",
            Key.Up => "\x1b[A",
            Key.Down => "\x1b[B",
            Key.Right => "\x1b[C",
            Key.Left => "\x1b[D",
            Key.Home => "\x1b[H",
            Key.End => "\x1b[F",
            Key.Delete => "\x1b[3~",
            Key.PageUp => "\x1b[5~",
            Key.PageDown => "\x1b[6~",
            _ => null,
        };
        if (seq == null && ctrl && key is >= Key.A and <= Key.Z)
            seq = ((char)(key - Key.A + 1)).ToString(); // Ctrl+C → 0x03, Ctrl+Z → 0x1a, …
        if (seq == null && ctrl && key == Key.OemOpenBrackets) seq = "\x1b";

        if (seq != null)
        {
            _vm.SendInput(seq);
            e.Handled = true;
        }
    }

    // Mouse wheel scrolls the session tab strip sideways when tabs overflow.
    private void Tabs_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var sv = (ScrollViewer)sender;
        sv.ScrollToHorizontalOffset(sv.HorizontalOffset - e.Delta / 2.0);
        e.Handled = true;
    }

    private void Snippet_Click(object sender, RoutedEventArgs e) => FocusTerminal();
}
