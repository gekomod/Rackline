using Microsoft.AspNetCore.Server.Kestrel.Https;
using Rackline.Infrastructure;
using Rackline.Server;
using Rackline.Services;

if (args.Length > 0 && Cli.IsCommand(args[0]))
    return Cli.Run(args);

var builder = WebApplication.CreateBuilder(args);
builder.Host.UseWindowsService(o => o.ServiceName = "RacklineServer");
builder.Host.UseSystemd();

// The engine logs through the host: Windows event log under the service, journald under systemd. The recovery key and the
// setup code stay out of the event log (any user of the machine can read the Application log).
if (OperatingSystem.IsWindows())
{
    builder.Services.Configure<Microsoft.Extensions.Logging.EventLog.EventLogSettings>(s => s.SourceName = ServerStart.EventSource);
    builder.Logging.AddFilter<Microsoft.Extensions.Logging.EventLog.EventLogLoggerProvider>(Engine.SecretsLogCategory, LogLevel.None);
}
// Request lines carry the SignalR session token in the address (/hub?access_token=…): ASP.NET Core logs warnings and errors only.
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.Services.AddSingleton(sp => new ServerHost(builder.Configuration, sp.GetRequiredService<ILogger<Engine>>(),   // 3.18 log category, kept for log filters
    sp.GetRequiredService<ILoggerFactory>().CreateLogger(Engine.SecretsLogCategory), sp.GetRequiredService<ILoggerFactory>()));
builder.Services.AddHostedService<HostService>();
// Rackline cloud (Rackline:Cloud:Enabled): sign-up codes by the cloud's SMTP, or only to the console log (Rackline:Cloud:Mailer=log);
// Mailer=none — no SMTP and no codes: a sign-up is confirmed at once (CloudSignups).
builder.Services.AddSingleton<Rackline.Server.Cloud.ICloudMailer>(sp => builder.Configuration["Rackline:Cloud:Mailer"] == "log"
    ? new Rackline.Server.Cloud.LogCloudMailer(sp.GetRequiredService<ILoggerFactory>().CreateLogger(Engine.SecretsLogCategory))
    : new Rackline.Server.Cloud.SmtpCloudMailer(builder.Configuration));
builder.Services.AddSingleton<Rackline.Server.Cloud.CloudSignups>();
builder.Services.AddSignalR();

var port = builder.Configuration.GetValue("Rackline:Port", ServerPaths.DefaultPort);
builder.WebHost.ConfigureKestrel((ctx, k) =>
{
    var engine = k.ApplicationServices.GetRequiredService<ServerHost>();
    k.ListenAnyIP(port, o => o.UseHttps(new HttpsConnectionAdapterOptions { ServerCertificate = engine.Certificate }));
});

var app = builder.Build();

// The engine opens the keys before anything listens: a server whose keys do not open its data stops here.
try { app.Services.GetRequiredService<ServerHost>(); }
catch (KeyStoreException ex)
{
    app.Logger.LogCritical("Rackline Server did not start: {Reason}", ex.Message);
    return ServerStart.Refuse(ex, Console.Error);
}

app.Services.GetRequiredService<ServerHost>().AttachClients(app.Services.GetRequiredService<Microsoft.AspNetCore.SignalR.IHubContext<RacklineHub>>());
Auth.UseTenants(app);
Auth.Map(app);
SyncApi.Map(app);
DataApi.Map(app);
Migration.Map(app);
ExportApi.Map(app);
CollectorApi.Map(app);
MetricsApi.Map(app);
StatusPageApi.Map(app);
WebPanel.Map(app);
if (app.Services.GetRequiredService<ServerHost>().Cloud)
{
    Rackline.Server.Cloud.SignupApi.Map(app);
    Rackline.Server.Cloud.OwnerApi.Map(app);
}
app.MapGet("/api/health", (ServerHost h) => Results.Ok(new { version = AppInfo.Version, installId = h.InstallId, fingerprint = h.Fingerprint }));

app.Lifetime.ApplicationStopped.Register(() => app.Services.GetRequiredService<ServerHost>().Dispose());
app.Run();
return 0;

public partial class Program { }
