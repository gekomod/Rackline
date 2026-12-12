using Microsoft.Extensions.Logging.Abstractions;
using Rackline.Data;
using Rackline.Infrastructure;
using Rackline.Models;
using Rackline.Services;
using Rackline.ViewModels;

namespace Rackline.Server;

/// <summary>
/// Command line of rackline-server:
///   version · id (installation ID for license keys) · init-admin &lt;e-mail&gt; [name] (password from standard input)
///   · recover &lt;recovery key&gt; (a copied or restored data directory on a new machine)
///   · health (exit code 0 when the local server answers — container health checks).
///   Rackline cloud (3.19): owner-add &lt;e-mail&gt; (password from standard input) · tenants list|block|unblock|delete|restore &lt;id&gt;.
/// </summary>
public static class Cli
{
    private static readonly string[] Commands = { "version", "--version", "id", "health", "init-admin", "recover", "owner-add", "tenants", "collector", "help", "--help" };

    public static bool IsCommand(string arg) => Commands.Contains(arg, StringComparer.OrdinalIgnoreCase);

    public static int Run(string[] args, TextReader? input = null, TextWriter? output = null, IConfiguration? config = null)
    {
        input ??= Console.In;
        output ??= Console.Out;
        config ??= new ConfigurationBuilder().AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: true).AddEnvironmentVariables().Build();
        try
        {
            switch (args[0].ToLowerInvariant())
            {
                case "version": case "--version":
                    output.WriteLine($"Rackline Server {AppInfo.Version}");
                    return 0;
                case "id":
                {
                    using var e = Open(config);
                    output.WriteLine($"Installation ID: {e.InstallId}");
                    output.WriteLine($"License machine ID: {Licensing.MachineId}");
                    output.WriteLine($"Certificate SHA-256: {e.Fingerprint}");
                    return 0;
                }
                case "health":
                    return Health(output, config);
                case "init-admin":
                    return InitAdmin(args, input, output, config);
                case "owner-add":
                    return OwnerAdd(args, input, output, config);
                case "tenants":
                    return Tenants(args, output, config);
                case "collector":
                    return Collector(args, output, config);
                case "recover":
                {
                    if (args.Length < 2) { output.WriteLine("Usage: rackline-server recover <recovery key>"); return 2; }
                    var paths = ServerPaths.From(config);
                    paths.Keys().Recover(string.Join(' ', args.Skip(1)));
                    output.WriteLine($"Keys restored for this machine in {paths.KeyDir}. Start the service again.");
                    return 0;
                }
                default:
                    output.WriteLine("rackline-server [version | id | health | init-admin <e-mail> [name] | recover <recovery key>]");
                    output.WriteLine("Rackline cloud: rackline-server [owner-add <e-mail> | tenants list | tenants block|unblock|delete|restore <id>]");
                    output.WriteLine("Without a command: runs the server (port 8743, see appsettings.json).");
                    return 0;
            }
        }
        catch (KeyStoreException ex)
        {
            output.WriteLine(ex.Message);
            return 3;
        }
        catch (DataInUseException ex)
        {
            output.WriteLine(ex.Message);
            return 4;
        }
    }

    /// <summary>rackline-server collector --url … --key … [--fingerprint …] (or RACKLINE_COLLECTOR_URL / _KEY / _FINGERPRINT).</summary>
    private static int Collector(string[] args, TextWriter output, IConfiguration config)
    {
        string? Arg(string name) { var i = Array.IndexOf(args, "--" + name); return i > 0 && i + 1 < args.Length ? args[i + 1] : null; }
        var url = Arg("url") ?? config["RACKLINE_COLLECTOR_URL"];
        var key = Arg("key") ?? config["RACKLINE_COLLECTOR_KEY"];
        var pin = Arg("fingerprint") ?? config["RACKLINE_COLLECTOR_FINGERPRINT"];
        if (string.IsNullOrWhiteSpace(url) || CollectorKeys.Parse(key) == null)
        {
            output.WriteLine("Usage: rackline-server collector --url https://cloud.rackline.pl --key rlc_… [--fingerprint <SHA-256 of a Rackline Server certificate>]");
            output.WriteLine("The key: Rackline → Settings → Collectors → Add collector.");
            return 2;
        }
        L.SetLanguage("en");
        // The devices' passwords live only in this process's memory, under a key made at start.
        Secrets.Protector = new AesGcmProtector(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
        AppDomain.CurrentDomain.ProcessExit += (_, _) => cts.Cancel();
        return new CollectorClient(url, key!, pin, output).RunAsync(cts.Token).GetAwaiter().GetResult();
    }

    private static int Health(TextWriter output, IConfiguration config)
    {
        var port = config.GetValue("Rackline:Port", ServerPaths.DefaultPort);
        // Local loopback check only: the self-signed certificate is not verified here.
        using var handler = new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(4) };
        try
        {
            using var response = http.GetAsync($"https://127.0.0.1:{port}/api/health").GetAwaiter().GetResult();
            if (response.IsSuccessStatusCode) { output.WriteLine($"OK (port {port})"); return 0; }
            output.WriteLine($"Rackline Server is not responding correctly on port {port}: HTTP {(int)response.StatusCode}");
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            output.WriteLine($"Rackline Server is not responding on port {port}: {ex.Message}");
        }
        return 1;
    }

    private static ServerHost Open(IConfiguration config) => new(config, NullLogger<ServerHost>.Instance);

    private const string CloudOnly = "This command works only in a Rackline cloud (Rackline:Cloud:Enabled=true).";

    private static int OwnerAdd(string[] args, TextReader input, TextWriter output, IConfiguration config)
    {
        if (!config.GetValue("Rackline:Cloud:Enabled", false)) { output.WriteLine(CloudOnly); return 2; }
        if (args.Length < 2 || !args[1].Contains('@')) { output.WriteLine("Usage: rackline-server owner-add <e-mail>  (password from standard input)"); return 2; }
        output.WriteLine("Password (at least 12 characters):");
        var password = input.ReadLine() ?? "";
        if (password.Length < 12) { output.WriteLine("The password is too short."); return 2; }
        using var host = Open(config);
        host.Registry!.SetOwner(args[1].Trim(), password);
        if (host.PendingRecoveryKey is { } key)
        {
            output.WriteLine("New cloud. RECOVERY KEY — write it down, it is shown only now:");
            output.WriteLine("  " + key);
        }
        output.WriteLine($"Cloud owner {args[1].Trim()} saved.");
        return 0;
    }

    /// <summary>The cloud's companies: list, block / unblock (sign-in refused at once), delete (purged after 30 days) / restore.</summary>
    private static int Tenants(string[] args, TextWriter output, IConfiguration config)
    {
        if (!config.GetValue("Rackline:Cloud:Enabled", false)) { output.WriteLine(CloudOnly); return 2; }
        var action = args.Length > 1 ? args[1].ToLowerInvariant() : "list";
        using var host = Open(config);
        var registry = host.Registry!;
        if (action == "list")
        {
            var all = registry.All();
            output.WriteLine($"{all.Count} companies");
            foreach (var t in all)
            {
                var state = t.DeleteAfter is { } d ? $"deleted (purged {d:yyyy-MM-dd})" : t.Blocked != null ? "blocked" : t.Verified == null ? "unconfirmed" : "active";
                var stats = registry.StatsOf(t.Id);
                output.WriteLine($"{t.Id}  {t.Company}  {t.AdminEmail}  {state}  devices {stats?.Devices ?? 0}  users {stats?.Users ?? 0}  {stats?.Plan}  created {t.Created:yyyy-MM-dd}");
            }
            return 0;
        }
        if (args.Length < 3 || action is not ("block" or "unblock" or "delete" or "restore"))
        {
            output.WriteLine("Usage: rackline-server tenants list | tenants block|unblock|delete|restore <id>");
            return 2;
        }
        if (registry.Find(args[2].Trim()) is not { } tenant) { output.WriteLine($"No company {args[2]}."); return 2; }
        registry.Update(action switch
        {
            "block" => tenant with { Blocked = DateTime.UtcNow },
            "unblock" => tenant with { Blocked = null },
            "delete" => tenant with { DeleteAfter = DateTime.UtcNow + Cloud.CloudSignups.DeleteAfter },
            _ => tenant with { DeleteAfter = null },
        });
        output.WriteLine($"{tenant.Company} ({tenant.Id}): {action} done.");
        return 0;
    }

    private static int InitAdmin(string[] args, TextReader input, TextWriter output, IConfiguration config)
    {
        if (args.Length < 2 || !args[1].Contains('@')) { output.WriteLine("Usage: rackline-server init-admin <e-mail> [name]  (password from standard input)"); return 2; }
        var email = args[1].Trim();
        var name = args.Length > 2 ? string.Join(' ', args.Skip(2)) : email;
        output.WriteLine("Password (at least 8 characters):");
        var password = input.ReadLine() ?? "";
        if (password.Length < 8) { output.WriteLine("The password is too short."); return 2; }

        using var host = Open(config);
        if (host.Default is not { } e) { output.WriteLine("This is a Rackline cloud: accounts belong to companies (sign-up in the app); for the cloud owner use owner-add."); return 2; }
        var created = false;
        e.Thread.Invoke(() =>
        {
            var store = e.OpenStore();
            var user = store.Db.Users.FirstOrDefault(u => u.Email.Equals(email, StringComparison.OrdinalIgnoreCase));
            if (user == null)
            {
                user = new User { Email = email, Scope = "Wszyscy klienci", Mfa = "—", LastActive = "nigdy" };
                store.Db.Users.Add(user);
                created = true;
            }
            user.Name = name;
            user.Initials = Fmt.Initials(name);
            user.Role = "Administrator";
            user.State = "Aktywne";
            user.Status = StatusKind.Ok;
            (user.PasswordSalt, user.PasswordHash) = PasswordHasher.Hash(password);
            store.Save();
        });
        if (host.PendingRecoveryKey is { } key)
        {
            output.WriteLine("New encrypted database. RECOVERY KEY — write it down, it is shown only now:");
            output.WriteLine("  " + key);
        }
        output.WriteLine(created ? $"Administrator {email} created." : $"Administrator {email} updated (new password).");
        return 0;
    }
}
