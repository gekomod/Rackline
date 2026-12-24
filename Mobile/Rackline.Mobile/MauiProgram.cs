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
				// The desktop app's fonts (src/Rackline/Assets/Fonts).
				fonts.AddFont("PlusJakartaSans-Regular.ttf", "Jakarta");
				fonts.AddFont("PlusJakartaSans-Medium.ttf", "JakartaMedium");
				fonts.AddFont("PlusJakartaSans-SemiBold.ttf", "JakartaSemiBold");
				fonts.AddFont("PlusJakartaSans-Bold.ttf", "JakartaBold");
				fonts.AddFont("JetBrainsMono-Regular.ttf", "Mono");
			});

		// Inputs sit in bordered boxes (Style "Input"), as in the desktop app: no Android underline.
		Microsoft.Maui.Handlers.EntryHandler.Mapper.AppendToMapping("RacklineNoUnderline", (handler, _) =>
		{
#if ANDROID
			handler.PlatformView.BackgroundTintList = Android.Content.Res.ColorStateList.ValueOf(Android.Graphics.Color.Transparent);
#endif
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
		s.AddTransient<EditDeviceViewModel>().AddTransient<EditDevicePage>();
		s.AddTransient<AlertsViewModel>().AddTransient<AlertsPage>();

		return builder.Build();
	}
}
