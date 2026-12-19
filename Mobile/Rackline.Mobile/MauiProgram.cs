using Rackline.Mobile.Client;
using Rackline.Mobile.Pages;
using Rackline.Mobile.Services;
using Rackline.Mobile.ViewModels;

namespace Rackline.Mobile;

public static class MauiProgram
{
	public static MauiApp CreateMauiApp()
	{
		var builder = MauiApp.CreateBuilder();
		builder
			.UseMauiApp<App>()
			.ConfigureFonts(fonts =>
			{
				fonts.AddFont("OpenSans-Regular.ttf", "OpenSansRegular");
				fonts.AddFont("OpenSans-Semibold.ttf", "OpenSansSemibold");
			});

		var s = builder.Services;
		// TLS: a chain the phone trusts, or the certificate fingerprint the user confirmed for this server (like the desktop app).
		RacklineApi? api = null;
		var handler = CertificateCheck.CreateHandler(() => api, () => api == null ? null : Session.PinFor(api.BaseAddress));
		api = new RacklineApi(new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) });
		s.AddSingleton(api);
		s.AddSingleton<Session>();
		s.AddSingleton<AppShell>();
		s.AddTransient<LoginViewModel>().AddTransient<LoginPage>();
		s.AddTransient<DashboardViewModel>().AddTransient<DashboardPage>();
		s.AddTransient<DeviceViewModel>().AddTransient<DevicePage>();
		s.AddTransient<AlertsViewModel>().AddTransient<AlertsPage>();

		return builder.Build();
	}
}
