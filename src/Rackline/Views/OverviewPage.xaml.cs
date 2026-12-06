using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Rackline.Views;

public partial class OverviewPage : UserControl
{
    public OverviewPage() => InitializeComponent();

    /// <summary>Prints the overview; choose "Microsoft Print to PDF" to save it as a PDF report.</summary>
    private void Report_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new PrintDialog();
        if (dlg.ShowDialog() != true) return;

        var w = PageRoot.ActualWidth;
        var h = PageRoot.ActualHeight;
        var scale = Math.Min(dlg.PrintableAreaWidth / (w + 64), dlg.PrintableAreaHeight / (h + 56));
        var old = PageRoot.LayoutTransform;
        PageRoot.LayoutTransform = new ScaleTransform(scale, scale);
        PageRoot.Measure(new Size(dlg.PrintableAreaWidth, dlg.PrintableAreaHeight));
        PageRoot.Arrange(new Rect(new Point(24, 24), PageRoot.DesiredSize));
        try { dlg.PrintVisual(PageRoot, Rackline.Infrastructure.L.T("Rackline — raport przeglądu")); }
        finally
        {
            PageRoot.LayoutTransform = old;
            PageRoot.InvalidateMeasure();
        }
    }
}
