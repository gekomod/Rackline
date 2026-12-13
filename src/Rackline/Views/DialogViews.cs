using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace Rackline.Views;

public partial class ConfirmDialog : UserControl
{
    public ConfirmDialog()
    {
        InitializeComponent();
        Loaded += (_, _) => Ok.Focus();
    }
}

public partial class TextDialog : UserControl
{
    public TextDialog() => InitializeComponent();
}

/// <summary>Internet link quality and its alerts (3.20).</summary>
public partial class InternetPage : UserControl
{
    public InternetPage() => InitializeComponent();
}

/// <summary>"Klienci" tab of a router: traffic per client, live (3.19.3).</summary>
public partial class FlowsView : UserControl
{
    public FlowsView() => InitializeComponent();
}

public partial class ClientTrafficView : UserControl
{
    public ClientTrafficView() => InitializeComponent();
}

/// <summary>MikroTik firewall / NAT, DHCP and WireGuard tabs of the device page (3.13).</summary>
public partial class MikroTikNetworkView : UserControl
{
    public MikroTikNetworkView() => InitializeComponent();
}

/// <summary>MikroTik routing, queues and diagnostic tools tabs of the device page (3.15).</summary>
public partial class MikroTikToolsView : UserControl
{
    public MikroTikToolsView() => InitializeComponent();
}

/// <summary>MikroTik scripts / scheduler, CAPsMAN and containers tabs of the device page (3.16).</summary>
public partial class MikroTikSystemView : UserControl
{
    public MikroTikSystemView() => InitializeComponent();
}

/// <summary>Server firmware tab of the device page (3.14).</summary>
public partial class ServerFirmwareView : UserControl
{
    public ServerFirmwareView() => InitializeComponent();
}

public partial class FormDialog : UserControl
{
    private bool _focused;

    public FormDialog() => InitializeComponent();

    // Focus the first text field when the dialog opens.
    private void Field_Loaded(object sender, RoutedEventArgs e)
    {
        if (_focused || sender is not TextBox { IsVisible: true } box) return;
        _focused = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () => Keyboard.Focus(box));
    }

    private void Secret_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (sender is PasswordBox { DataContext: ViewModels.FormField field } box) field.Value = box.Password;
    }
}

public partial class ScanDialog : UserControl
{
    public ScanDialog() => InitializeComponent();
}

public partial class DeviceDialog : UserControl
{
    public DeviceDialog()
    {
        InitializeComponent();
        Loaded += (_, _) => Dispatcher.BeginInvoke(DispatcherPriority.Input, () => Keyboard.Focus(AddressBox));
    }

    private void Password_Changed(object sender, RoutedEventArgs e)
    {
        if (DataContext is ViewModels.DeviceDialogViewModel vm) vm.Password = ((PasswordBox)sender).Password;
    }

    private void Community_Changed(object sender, RoutedEventArgs e)
    {
        if (DataContext is ViewModels.DeviceDialogViewModel vm) vm.Community = ((PasswordBox)sender).Password;
    }

    private void WriteCommunity_Changed(object sender, RoutedEventArgs e)
    {
        if (DataContext is ViewModels.DeviceDialogViewModel vm) vm.WriteCommunity = ((PasswordBox)sender).Password;
    }

    private void Enable_Changed(object sender, RoutedEventArgs e)
    {
        if (DataContext is ViewModels.DeviceDialogViewModel vm) vm.EnablePassword = ((PasswordBox)sender).Password;
    }

    private void Auth_Changed(object sender, RoutedEventArgs e)
    {
        if (DataContext is ViewModels.DeviceDialogViewModel vm) vm.AuthPassword = ((PasswordBox)sender).Password;
    }

    private void Priv_Changed(object sender, RoutedEventArgs e)
    {
        if (DataContext is ViewModels.DeviceDialogViewModel vm) vm.PrivPassword = ((PasswordBox)sender).Password;
    }
}

public partial class EventsPage : UserControl
{
    public EventsPage() => InitializeComponent();
}

public partial class TemplatesPage : UserControl
{
    public TemplatesPage() => InitializeComponent();
}

public partial class ReportsPage : UserControl
{
    public ReportsPage() => InitializeComponent();
}

public partial class FinderPage : UserControl
{
    public FinderPage() { InitializeComponent(); Loaded += (_, _) => QueryBox.Focus(); }
}

public partial class AuditPage : UserControl
{
    public AuditPage() => InitializeComponent();
}

public partial class InventoryPage : UserControl
{
    public InventoryPage() => InitializeComponent();
}
