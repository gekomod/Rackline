using Microsoft.AspNetCore.Server.Kestrel.Https;
using Rackline.Infrastructure;
using Rackline.Server;
using Rackline.Services;

if (args.Length > 0 && Cli.IsCommand(args[0]))
    return Cli.Run(args);

var builder = WebApplication.CreateBuilder(args);
builder.Host.UseWindowsService(o => o.ServiceName = "RacklineServer");
builder.Host.UseSystemd();

// The engine opens the keys before anything listens: a server whose keys do not open its data stops here.
var engineLog = LoggerFactory.Create(l => l.AddConsole().AddConfiguration(builder.Configuration.GetSection("Logging")));
Engine engine;
try { engine = new Engine(builder.Configuration, engineLog.CreateLogger<Engine>()); }
catch (KeyStoreException ex) { return ServerStart.Refuse(ex, Console.Error); }
builder.Services.AddSingleton(engine);
builder.Services.AddHostedService<EngineService>();
builder.Services.AddSignalR();

var port = builder.Configuration.GetValue("Rackline:Port", ServerPaths.DefaultPort);
builder.WebHost.ConfigureKestrel((ctx, k) =>
{
    var engine = k.ApplicationServices.GetRequiredService<Engine>();
    k.ListenAnyIP(port, o => o.UseHttps(new HttpsConnectionAdapterOptions { ServerCertificate = engine.Certificate }));
});

var app = builder.Build();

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
