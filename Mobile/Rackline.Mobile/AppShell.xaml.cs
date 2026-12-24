using Rackline.Mobile.Pages;

namespace Rackline.Mobile;

public partial class AppShell : Shell
{
	public AppShell()
	{
		InitializeComponent();
		Routing.RegisterRoute("device", typeof(DevicePage));
		Routing.RegisterRoute("edit", typeof(EditDevicePage));
	}
}
