using System.Reflection;
using PdfSharp.Fonts;

namespace Rackline.Services;

/// <summary>
/// Fonts for PDF reports with the portable PDFsharp build (3.18): on Windows Segoe UI from the Windows font folder
/// (reports look as before), elsewhere — Rackline Server on Linux — the embedded Plus Jakarta Sans.
/// </summary>
public sealed class PdfFonts : IFontResolver
{
    private static readonly object Gate = new();
    private static bool _installed;

    /// <summary>For tests: behave as outside Windows.</summary>
    public bool ForceEmbedded { get; init; }

    /// <summary>Installs the resolver once (PDFsharp allows setting it only before the first document).</summary>
    public static void Install()
    {
        lock (Gate)
        {
            if (_installed) return;
            GlobalFontSettings.FontResolver = new PdfFonts();
            _installed = true;
        }
    }

    private static string? WindowsFont(string file)
    {
        var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Fonts), file);
        return File.Exists(path) ? path : null;
    }

    public FontResolverInfo? ResolveTypeface(string familyName, bool isBold, bool isItalic)
    {
        if (!ForceEmbedded && OperatingSystem.IsWindows())
        {
            var file = (isBold, isItalic) switch { (true, true) => "segoeuiz.ttf", (true, false) => "segoeuib.ttf", (false, true) => "segoeuii.ttf", _ => "segoeui.ttf" };
            if (WindowsFont(file) != null) return new FontResolverInfo("win:" + file);
            if (WindowsFont("segoeui.ttf") != null) return new FontResolverInfo("win:segoeui.ttf", isBold, isItalic);
        }
        return new FontResolverInfo(isBold ? "emb:Bold" : "emb:Regular", false, isItalic);
    }

    public byte[]? GetFont(string faceName)
    {
        if (faceName.StartsWith("win:", StringComparison.Ordinal) && WindowsFont(faceName[4..]) is { } path) return File.ReadAllBytes(path);
        var name = faceName == "emb:Bold" ? "Rackline.Fonts.Bold.ttf" : "Rackline.Fonts.Regular.ttf";
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)!;
        using var m = new MemoryStream();
        s.CopyTo(m);
        return m.ToArray();
    }
}
