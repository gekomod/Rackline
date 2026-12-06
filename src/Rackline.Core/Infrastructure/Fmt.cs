using Rackline.Infrastructure;

namespace Rackline.ViewModels;

public static class Fmt
{
    /// <summary>Polish plural form: 1 → one, 2–4 (not 12–14) → few, otherwise many. Other languages: the translation of one or many.</summary>
    public static string Pl(int n, string one, string few, string many)
    {
        if (!L.IsPolish) return L.T(n == 1 ? one : many);
        if (n == 1) return one;
        int d = n % 10, t = n % 100;
        return d is >= 2 and <= 4 && t is not (>= 12 and <= 14) ? few : many;
    }

    public static string Now => DateTime.Now.ToString("HH:mm");
    public static string Today => L.T("dziś") + " " + Now;

    public static string Initials(string name)
    {
        var parts = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length switch
        {
            0 => "?",
            1 => parts[0][..Math.Min(2, parts[0].Length)].ToUpperInvariant(),
            _ => $"{parts[0][0]}{parts[^1][0]}".ToUpperInvariant()
        };
    }

    public static string ShortName(string name)
    {
        var parts = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 ? $"{parts[0][0]}. {parts[^1]}" : name;
    }
}
