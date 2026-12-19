namespace Rackline.Mobile;

public partial class App : Application
{
	private readonly AppShell _shell;

	public App(AppShell shell)
	{
		InitializeComponent();
		_shell = shell;
		RequestedThemeChanged += (_, e) => Converters.StatusColorConverter.Theme = e.RequestedTheme;
	}

	protected override Window CreateWindow(IActivationState? activationState) => new(_shell);
}
