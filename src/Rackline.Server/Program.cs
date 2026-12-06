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
builder.Services.AddSingleton(sp => new Engine(builder.Configuration, sp.GetRequiredService<ILogger<Engine>>(),
    sp.GetRequiredService<ILoggerFactory>().CreateLogger(Engine.SecretsLogCategory)));
builder.Services.AddHostedService<EngineService>();
builder.Services.AddSignalR();

var port = builder.Configuration.GetValue("Rackline:Port", ServerPaths.DefaultPort);
builder.WebHost.ConfigureKestrel((ctx, k) =>
{
    var engine = k.ApplicationServices.GetRequiredService<Engine>();
    k.ListenAnyIP(port, o => o.UseHttps(new HttpsConnectionAdapterOptions { ServerCertificate = engine.Certificate }));
});

var app = builder.Build();

// The engine opens the keys before anything listens: a server whose keys do not open its data stops here.
try { app.Services.GetRequiredService<Engine>(); }
catch (KeyStoreException ex)
{
    app.Logger.LogCritical("Rackline Server did not start: {Reason}", ex.Message);
    return ServerStart.Refuse(ex, Console.Error);
}

app.Services.GetRequiredService<Engine>().AttachClients(app.Services.GetRequiredService<Microsoft.AspNetCore.SignalR.IHubContext<RacklineHub>>());
Auth.Map(app);
SyncApi.Map(app);
DataApi.Map(app);
Migration.Map(app);
app.MapGet("/api/health", (Engine e) => Results.Ok(new { version = AppInfo.Version, installId = e.InstallId, fingerprint = e.Fingerprint }));

app.Lifetime.ApplicationStopped.Register(() => app.Services.GetRequiredService<Engine>().Dispose());
app.Run();
return 0;

public partial class Program { }
