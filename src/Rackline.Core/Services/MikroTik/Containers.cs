using System.Text.RegularExpressions;
using Rackline.Services.Ports;
using Rackline.Infrastructure;

namespace Rackline.Services.MikroTik;

/// <summary>/container entry (RouterOS 7.4+, container package). <see cref="Status"/>: running, stopped, extracting, downloading, error or "".</summary>
public sealed record RosContainer(string Id, string Name, string Image, string Interface, string RootDir, string Status, bool StartOnBoot, string Hostname, string Comment)
{
    public bool Running => Status == "running";
    public bool Stopped => Status == "stopped";
}

/// <summary>Containers on the router: start / stop, autostart, remove, add from an image.</summary>
public static class Containers
{
    public const string Menu = "container", Config = "container/config", Veth = "interface/veth";

    private static readonly Regex Image = new(@"^[A-Za-z0-9][A-Za-z0-9._\-]*(:\d+)?(/[A-Za-z0-9][A-Za-z0-9._\-]*)*(:[A-Za-z0-9._\-]{1,128})?(@sha256:[a-f0-9]{64})?$");
    private static readonly Regex Dir = new(@"^[A-Za-z0-9_][A-Za-z0-9_./\-]{0,127}$");

    private static string G(Dictionary<string, string> d, string k) => d.TryGetValue(k, out var v) ? v : "";
    private static bool B(Dictionary<string, string> d, string k) => G(d, k) is "true" or "yes";

    public static RosContainer Parse(Dictionary<string, string> d)
    {
        var flags = G(d, "flags");
        var status = G(d, "status").ToLowerInvariant() is { Length: > 0 } s ? s
            : B(d, "running") || flags.Contains('R') ? "running"
            : B(d, "stopped") || flags.Contains('S') ? "stopped"
            : B(d, "extracting") || flags.Contains('E') ? "extracting"
            : "";
        return new RosContainer(G(d, ".id"), G(d, "name"), G(d, "tag") is { Length: > 0 } t ? t : G(d, "remote-image"), G(d, "interface"), G(d, "root-dir"),
            status, B(d, "start-on-boot"), G(d, "hostname"), G(d, "comment"));
    }

    public static string StatusText(string status) => status switch
    {
        "running" => L.T("działa"), "stopped" => L.T("zatrzymany"), "extracting" => L.T("rozpakowywanie"), "downloading" => L.T("pobieranie"), "error" => L.T("błąd"), "" => "—", _ => status,
    };

    public static RosOp Start(string id) => new($"{Menu}/start", new Dictionary<string, string> { [".id"] = id });
    public static RosOp Stop(string id) => new($"{Menu}/stop", new Dictionary<string, string> { [".id"] = id });
    public static RosOp SetStartOnBoot(string id, bool on) => new($"{Menu}/set", new Dictionary<string, string> { [".id"] = id, ["start-on-boot"] = on ? "yes" : "no" });
    public static RosOp Remove(string id) => Firewall.Remove(Menu, id);

    public static RosOp Add(string image, string iface, string rootDir, bool startOnBoot, string comment, IReadOnlyCollection<string> veth, IEnumerable<RosContainer> existing)
    {
        image = image.Trim();
        if (!Image.IsMatch(image)) throw new ArgumentException(L.T($"Nieprawidłowy obraz: „{image}” — podaj np. pihole/pihole:latest albo ghcr.io/home-assistant/home-assistant:stable."));
        iface = iface.Trim();
        if (veth.Count == 0) throw new ArgumentException(L.T("Router nie ma interfejsu veth — dodaj go w /interface veth (adres i brama kontenera) i spróbuj ponownie."));
        if (!veth.Contains(iface)) throw new ArgumentException(L.T("Wybierz interfejs veth kontenera."));
        rootDir = rootDir.Trim().Trim('/');
        if (!Dir.IsMatch(rootDir) || rootDir.Split('/').Any(p => p is ".." or "." or ""))
            throw new ArgumentException(L.T($"Nieprawidłowy katalog: „{rootDir}” — podaj np. usb1/pihole (dysk na routerze i podkatalog)."));
        if (existing.Any(c => c.RootDir.Trim('/') == rootDir)) throw new ArgumentException(L.T($"Katalog {rootDir} zajmuje już inny kontener."));
        return new RosOp($"{Menu}/add", RosValidate.Args(("remote-image", image), ("interface", iface), ("root-dir", rootDir),
            ("start-on-boot", startOnBoot ? "yes" : ""), ("logging", "yes"), ("comment", RosValidate.Comment(comment))));
    }

    /// <summary>Docker Hub images ("pihole/pihole") need registry-url in /container config; images with a registry host do not.</summary>
    public static string? RegistryWarning(string image, string registryUrl)
    {
        if (registryUrl.Trim().Length > 0) return null;
        var first = image.Trim().Split('/')[0];
        var hasHost = image.Contains('/') && (first.Contains('.') || first.Contains(':') || first == "localhost");
        return hasHost ? null
            : L.T("Na routerze nie ustawiono rejestru — obraz z Docker Hub wymaga: /container config set registry-url=https://registry-1.docker.io tmpdir=<dysk>/pull");
    }
}
