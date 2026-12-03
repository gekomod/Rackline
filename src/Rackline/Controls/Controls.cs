using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using Rackline.Models;

namespace Rackline.Controls;

/// <summary>Stroke icon drawn from 24×24 Lucide-style geometry; colour inherits from Foreground.</summary>
public sealed class Icon : FrameworkElement
{
    public static readonly DependencyProperty DataProperty = DependencyProperty.Register(nameof(Data), typeof(Geometry), typeof(Icon),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty SizeProperty = DependencyProperty.Register(nameof(Size), typeof(double), typeof(Icon),
        new FrameworkPropertyMetadata(18.0, FrameworkPropertyMetadataOptions.AffectsMeasure | FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty StrokeThicknessProperty = DependencyProperty.Register(nameof(StrokeThickness), typeof(double), typeof(Icon),
        new FrameworkPropertyMetadata(1.75, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ForegroundProperty = TextElement.ForegroundProperty.AddOwner(typeof(Icon),
        new FrameworkPropertyMetadata(Brushes.Black, FrameworkPropertyMetadataOptions.Inherits | FrameworkPropertyMetadataOptions.AffectsRender));

    public Geometry? Data { get => (Geometry?)GetValue(DataProperty); set => SetValue(DataProperty, value); }
    public double Size { get => (double)GetValue(SizeProperty); set => SetValue(SizeProperty, value); }
    public double StrokeThickness { get => (double)GetValue(StrokeThicknessProperty); set => SetValue(StrokeThicknessProperty, value); }
    public Brush Foreground { get => (Brush)GetValue(ForegroundProperty); set => SetValue(ForegroundProperty, value); }

    protected override Size MeasureOverride(Size availableSize) => new(Size, Size);

    protected override void OnRender(DrawingContext dc)
    {
        if (Data is null) return;
        var pen = new Pen(Foreground, StrokeThickness)
        {
            StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round
        };
        dc.PushTransform(new ScaleTransform(Size / 24.0, Size / 24.0));
        dc.DrawGeometry(null, pen, Data);
        dc.Pop();
    }
}

/// <summary>Rounded status badge ("Online", "Krytyczny", …) coloured by <see cref="StatusKind"/>.</summary>
public sealed class StatusPill : Control
{
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(nameof(Kind), typeof(StatusKind), typeof(StatusPill), new(StatusKind.Ok));
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(nameof(Text), typeof(string), typeof(StatusPill), new(""));
    public static readonly DependencyProperty ShowDotProperty = DependencyProperty.Register(nameof(ShowDot), typeof(bool), typeof(StatusPill), new(true));

    public StatusKind Kind { get => (StatusKind)GetValue(KindProperty); set => SetValue(KindProperty, value); }
    public string Text { get => (string)GetValue(TextProperty); set => SetValue(TextProperty, value); }
    public bool ShowDot { get => (bool)GetValue(ShowDotProperty); set => SetValue(ShowDotProperty, value); }
}

/// <summary>Thin rounded progress meter (0–100).</summary>
public sealed class Meter : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value), typeof(double), typeof(Meter),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty FillProperty = DependencyProperty.Register(nameof(Fill), typeof(Brush), typeof(Meter),
        new FrameworkPropertyMetadata(Brushes.SlateBlue, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty TrackProperty = DependencyProperty.Register(nameof(Track), typeof(Brush), typeof(Meter),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromRgb(0xf2, 0xf4, 0xf7)), FrameworkPropertyMetadataOptions.AffectsRender));

    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public Brush Fill { get => (Brush)GetValue(FillProperty); set => SetValue(FillProperty, value); }
    public Brush Track { get => (Brush)GetValue(TrackProperty); set => SetValue(TrackProperty, value); }

    public Meter() => Height = 6;

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight, r = h / 2;
        dc.DrawRoundedRectangle(Track, null, new Rect(0, 0, w, h), r, r);
        var fw = Math.Clamp(Value, 0, 100) / 100.0 * w;
        if (fw > 0) dc.DrawRoundedRectangle(Fill, null, new Rect(0, 0, Math.Max(fw, h), h), r, r);
    }
}

/// <summary>Simple line chart: up to two series in 0..1 range, optional grid and area fill.</summary>
public sealed class LineChart : FrameworkElement
{
    public static readonly DependencyProperty SeriesProperty = DependencyProperty.Register(nameof(Series), typeof(IList<double>), typeof(LineChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty Series2Property = DependencyProperty.Register(nameof(Series2), typeof(IList<double>), typeof(LineChart),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty StrokeProperty = DependencyProperty.Register(nameof(Stroke), typeof(Brush), typeof(LineChart),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromRgb(0x4f, 0x46, 0xe5)), FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty Stroke2Property = DependencyProperty.Register(nameof(Stroke2), typeof(Brush), typeof(LineChart),
        new FrameworkPropertyMetadata(new SolidColorBrush(Color.FromRgb(0x2d, 0xd4, 0xbf)), FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty StrokeThicknessProperty = DependencyProperty.Register(nameof(StrokeThickness), typeof(double), typeof(LineChart),
        new FrameworkPropertyMetadata(2.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ShowGridProperty = DependencyProperty.Register(nameof(ShowGrid), typeof(bool), typeof(LineChart),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty FillAreaProperty = DependencyProperty.Register(nameof(FillArea), typeof(bool), typeof(LineChart),
        new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

    public IList<double>? Series { get => (IList<double>?)GetValue(SeriesProperty); set => SetValue(SeriesProperty, value); }
    public IList<double>? Series2 { get => (IList<double>?)GetValue(Series2Property); set => SetValue(Series2Property, value); }
    public Brush Stroke { get => (Brush)GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }
    public Brush Stroke2 { get => (Brush)GetValue(Stroke2Property); set => SetValue(Stroke2Property, value); }
    public double StrokeThickness { get => (double)GetValue(StrokeThicknessProperty); set => SetValue(StrokeThicknessProperty, value); }
    public bool ShowGrid { get => (bool)GetValue(ShowGridProperty); set => SetValue(ShowGridProperty, value); }
    public bool FillArea { get => (bool)GetValue(FillAreaProperty); set => SetValue(FillAreaProperty, value); }

    private static readonly Pen GridPen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0xf2, 0xf4, 0xf7)), 1));
    private static readonly Pen BasePen = Freeze(new Pen(new SolidColorBrush(Color.FromRgb(0xea, 0xec, 0xf0)), 1));

    private static Pen Freeze(Pen p) { p.Freeze(); return p; }

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        double top = ShowGrid ? 6 : 1, bottom = ShowGrid ? h - 6 : h - 1;

        if (ShowGrid)
        {
            for (int i = 0; i < 3; i++)
            {
                var y = Math.Round(top + (bottom - top) * i / 3) + 0.5;
                dc.DrawLine(GridPen, new Point(0, y), new Point(w, y));
            }
            dc.DrawLine(BasePen, new Point(0, Math.Round(bottom) + 0.5), new Point(w, Math.Round(bottom) + 0.5));
        }

        Point P(IList<double> s, int i) => new(i / (double)(s.Count - 1) * w, bottom - Math.Clamp(s[i], 0, 1) * (bottom - top));

        if (Series is { Count: > 1 } s1)
        {
            if (FillArea)
            {
                var area = new StreamGeometry();
                using (var ctx = area.Open())
                {
                    ctx.BeginFigure(new Point(0, bottom), true, true);
                    for (int i = 0; i < s1.Count; i++) ctx.LineTo(P(s1, i), false, false);
                    ctx.LineTo(new Point(w, bottom), false, false);
                }
                var c = (Stroke as SolidColorBrush)?.Color ?? Colors.SlateBlue;
                var fill = new LinearGradientBrush(Color.FromArgb(56, c.R, c.G, c.B), Color.FromArgb(0, c.R, c.G, c.B), 90);
                dc.DrawGeometry(fill, null, area);
            }
            DrawLine(dc, s1, Stroke, P);
        }
        if (Series2 is { Count: > 1 } s2) DrawLine(dc, s2, Stroke2, P);
    }

    private void DrawLine(DrawingContext dc, IList<double> s, Brush brush, Func<IList<double>, int, Point> p)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(p(s, 0), false, false);
            for (int i = 1; i < s.Count; i++) ctx.LineTo(p(s, i), true, true);
        }
        dc.DrawGeometry(null, new Pen(brush, StrokeThickness) { LineJoin = PenLineJoin.Round, StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, g);
    }
}
