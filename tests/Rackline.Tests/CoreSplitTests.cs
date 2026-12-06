using System.IO;
using System.Reflection;
using System.Runtime.Versioning;
using Rackline.Infrastructure;

namespace Rackline.Tests;

/// <summary>3.18: the engine lives in Rackline.Core (net8.0, no WPF) so Rackline Server can run it on Linux.</summary>
[Collection("Language")]
public class CoreSplitTests : IDisposable
{
    private static Assembly Core => typeof(Rackline.Data.LocalStore).Assembly;

    public void Dispose() => L.SetLanguage(L.Polish);

    [Fact]
    public void Core_has_no_wpf_reference()
    {
        Assert.Equal("Rackline.Core", Core.GetName().Name);
        var refs = Core.GetReferencedAssemblies().Select(a => a.Name).ToList();
        foreach (var wpf in new[] { "PresentationFramework", "PresentationCore", "WindowsBase", "System.Windows.Forms" })
            Assert.DoesNotContain(wpf, refs);
    }

    [Fact]
    public void Core_targets_portable_net8()
    {
        var tfm = Core.GetCustomAttribute<TargetFrameworkAttribute>()!.FrameworkName;
        Assert.Equal(".NETCoreApp,Version=v8.0", tfm);
        // net8.0-windows stamps the assembly as Windows-only; the portable target does not.
        Assert.Null(Core.GetCustomAttribute<SupportedOSPlatformAttribute>());
    }

    [Fact]
    public void English_dictionary_loads_from_core()
    {
        Assert.Same(Core, typeof(L).Assembly);
        L.SetLanguage("en");
        Assert.Equal("Devices", L.T("Urządzenia"));
    }
}

/// <summary>3.18: Core uses the portable PDFsharp build — fonts come from Windows or, elsewhere, from the embedded Plus Jakarta Sans.</summary>
public class CorePortabilityTests
{
    private static Services.ReportGenerator.ReportData Sample() => new("Klient", DateTime.Today.AddDays(-30), DateTime.Today,
        new(), new(), new(), new() { ("sw-01", 3, 1, 1, DateTime.Today) });

    [Fact]
    public void Pdf_renders_with_portable_build()
    {
        var path = Path.Combine(Path.GetTempPath(), $"rl-pdf-{Guid.NewGuid():N}.pdf");
        try
        {
            Services.ReportGenerator.WritePdf(Sample(), path);
            var head = File.ReadAllBytes(path)[..5];
            Assert.Equal("%PDF-", System.Text.Encoding.ASCII.GetString(head));
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public void Pdf_fonts_outside_windows_come_from_embedded_files()
    {
        var r = new Services.PdfFonts { ForceEmbedded = true };
        foreach (var bold in new[] { false, true })
        {
            var face = r.ResolveTypeface("Segoe UI", bold, false)!;
            Assert.StartsWith("emb:", face.FaceName);
            var ttf = r.GetFont(face.FaceName)!;
            Assert.True(ttf.Length > 10_000);
            Assert.Equal(new byte[] { 0, 1, 0, 0 }, ttf[..4]);   // TrueType header
        }
    }

    [Fact]
    public void HyperV_outside_windows_reports_clear_error()
    {
        Services.HypervisorProbe.IsWindows = () => false;
        try
        {
            var d = new Models.Device { Host = "hv", Ip = "10.0.0.5", HvKind = "hyperv" };
            var ex = Assert.ThrowsAsync<Services.RestException>(() => Services.HypervisorProbe.CollectAsync(d, null, _ => { }, 1000)).Result;
            Assert.Equal("Monitoring Hyper-V wymaga serwera Rackline na Windows", ex.Message);
        }
        finally { Services.HypervisorProbe.IsWindows = OperatingSystem.IsWindows; }
    }
}
