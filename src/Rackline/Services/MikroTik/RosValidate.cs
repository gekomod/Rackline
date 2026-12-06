using System.Net;
using System.Net.Sockets;
using Rackline.Infrastructure;

namespace Rackline.Services.MikroTik;

/// <summary>Checks values typed into RouterOS forms before anything is sent to the router.</summary>
internal static class RosValidate
{
    public static bool IsIPv4(string s) => IPAddress.TryParse(s, out var a) && a.AddressFamily == AddressFamily.InterNetwork && s.Count(c => c == '.') == 3;

    /// <summary>"" (any), "1.2.3.4", "10.0.0.0/8" or "10.0.0.1-10.0.0.20".</summary>
    public static string Address(string s, string what)
    {
        s = s.Trim();
        if (s.Length == 0) return s;
        var ok = s.Split('-') is { Length: 2 } r ? IsIPv4(r[0]) && IsIPv4(r[1])
            : s.Split('/') is { Length: 2 } c ? IsIPv4(c[0]) && int.TryParse(c[1], out var len) && len is >= 0 and <= 32
            : IsIPv4(s);
        if (!ok) throw new ArgumentException(L.T($"Nieprawidłowy adres ({L.T(what)}): „{s}” — podaj np. 192.168.1.10, 10.0.0.0/8 albo 10.0.0.1-10.0.0.20."));
        return s;
    }

    /// <summary>"" or ports / ranges separated by commas: "22", "80,443", "8000-8100".</summary>
    public static string Ports(string s, string what)
    {
        s = s.Replace(" ", "");
        if (s.Length == 0) return s;
        foreach (var part in s.Split(','))
        {
            var r = part.Split('-');
            if (r.Length is < 1 or > 2 || r.Any(p => !int.TryParse(p, out var n) || n is < 1 or > 65535) || r.Length == 2 && int.Parse(r[0]) > int.Parse(r[1]))
                throw new ArgumentException(L.T($"Nieprawidłowy port ({L.T(what)}): „{s}” — podaj liczby 1–65535, np. 80, 80,443 albo 8000-8100."));
        }
        return s;
    }

    public static string Interface(string s)
    {
        s = s.Trim();
        // RouterOS allows almost any name ("ether1 - WAN"); only quotes, backslashes and control characters would break the CLI quoting.
        if (s.Length > 64 || s.Any(c => char.IsControl(c) || c is '"' or '\\')) throw new ArgumentException(L.T($"Nieprawidłowa nazwa interfejsu: „{s}”."));
        return s;
    }

    public static string Comment(string s)
    {
        s = s.Trim();
        if (s.Any(char.IsControl)) throw new ArgumentException(L.T("Komentarz nie może zawierać znaków nowej linii ani tabulacji."));
        if (s.Length > 200) throw new ArgumentException(L.T("Komentarz może mieć najwyżej 200 znaków."));
        return s;
    }

    public static string Choice(string s, string[] allowed, string what)
    {
        s = s.Trim().ToLowerInvariant();
        if (!allowed.Contains(s))
        {
            var list = string.Join(", ", allowed.Where(a => a.Length > 0));
            throw new ArgumentException(what.EndsWith('a') ? L.T($"Nieprawidłowa {L.T(what)}: „{s}” — dozwolone: {list}.") : L.T($"Nieprawidłowy {L.T(what)}: „{s}” — dozwolone: {list}."));
        }
        return s;
    }

    public static Dictionary<string, string> Args(params (string Key, string Value)[] kv) =>
        kv.Where(x => x.Value.Length > 0).ToDictionary(x => x.Key, x => x.Value);
}
