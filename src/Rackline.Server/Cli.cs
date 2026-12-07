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
/// </summary>
public static class Cli
{
    private static readonly string[] Commands = { "version", "--version", "id", "health", "init-admin", "recover", "help", "--help" };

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
