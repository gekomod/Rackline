using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Rackline.ViewModels;

namespace Rackline.Views;

public partial class TopologyPage : UserControl
{
    private NodeVm? _drag;
    private Point _start;
    private double _x0, _y0;
    private bool _moved;

    public TopologyPage()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => { if (DataContext is TopologyViewModel vm) vm.RenderPng = SavePng; };
    }

    private TopologyViewModel? Vm => DataContext as TopologyViewModel;

    // Fit the map into the card until the user zooms manually.
    private void MapArea_SizeChanged(object sender, SizeChangedEventArgs e) => Vm?.FitTo(e.NewSize.Width, e.NewSize.Height);

    // ── Drag & drop of nodes (positions in canvas units, independent of zoom) ──

    private void Node_MouseDown(object sender, MouseButtonEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is not NodeVm node || Vm?.IsDemo == true) return;
        _drag = node;
        _start = e.GetPosition(MapCanvas);
        _x0 = node.Left; _y0 = node.Top;
        _moved = false;
    }

    private void Node_MouseMove(object sender, MouseEventArgs e)
    {
        if (_drag == null || e.LeftButton != MouseButtonState.Pressed) return;
        var p = e.GetPosition(MapCanvas);
        var (dx, dy) = (p.X - _start.X, p.Y - _start.Y);
        if (!_moved && Math.Abs(dx) < 4 && Math.Abs(dy) < 4) return;
        if (!_moved) { _moved = true; NodesHost.CaptureMouse(); Cursor = Cursors.SizeAll; }
        Vm?.MoveNode(_drag, _x0 + dx, _y0 + dy);
        e.Handled = true;
    }

    private void Node_MouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_drag != null && _moved)
        {
            NodesHost.ReleaseMouseCapture();
            Cursor = null;
            Vm?.SaveNodePosition(_drag);
            e.Handled = true;   // a drag is not a click (selection stays)
        }
        _drag = null;
    }

    // ── PNG export: the whole map at 2× resolution, independent of the current zoom and scroll ──

    private bool SavePng(string path)
    {
        if (Vm is not { } vm || vm.MapWidth <= 0) return false;
        const double scale = 2;
        var w = vm.MapWidth + 40; var h = vm.MapHeight + 40;
        // Render at 100 %: the zoom (LayoutTransform) would otherwise shrink the picture.
        var zoom = MapCanvas.LayoutTransform;
        MapCanvas.LayoutTransform = Transform.Identity;
        MapCanvas.UpdateLayout();
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, w, h));
            var brush = new VisualBrush(MapCanvas) { Stretch = Stretch.None, AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top,
                ViewboxUnits = BrushMappingMode.Absolute, Viewbox = new Rect(0, 0, vm.MapWidth, vm.MapHeight) };
            dc.DrawRectangle(brush, null, new Rect(20, 20, vm.MapWidth, vm.MapHeight));
        }
        var bmp = new RenderTargetBitmap((int)(w * scale), (int)(h * scale), 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        bmp.Render(visual);
        MapCanvas.LayoutTransform = zoom;
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var f = File.Create(path);
        enc.Save(f);
        return true;
    }
}
