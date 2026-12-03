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
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public Brush Fill { get => (Brush)GetValue(FillProperty); set => SetValue(FillProperty, value); }
    public Brush Track { get => (Brush)GetValue(TrackProperty); set => SetValue(TrackProperty, value); }

    public Meter() => Height = 6;

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight, r = h / 2;
        dc.DrawRoundedRectangle(Track ?? ThemeBrush.Get(this, "Track"), null, new Rect(0, 0, w, h), r, r);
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


    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        double top = ShowGrid ? 6 : 1, bottom = ShowGrid ? h - 6 : h - 1;

        if (ShowGrid)
        {
            var GridPen = new Pen(ThemeBrush.Get(this, "Divider"), 1);
            var BasePen = new Pen(ThemeBrush.Get(this, "Line"), 1);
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

/// <summary>Theme brush lookup for code-drawn controls (falls back to a neutral grey).</summary>
public static class ThemeBrush
{
    public static Brush Get(FrameworkElement e, string key) => e.TryFindResource(key) as Brush ?? Brushes.LightGray;
}

/// <summary>
/// Semicircle gauge (240° arc): track, value arc coloured by <see cref="Kind"/> (ok / warn / critical) and an optional
/// marker at <see cref="Mark"/> (e.g. the average or a threshold). Value and Mark are fractions 0..1.
/// </summary>
public sealed class Gauge : FrameworkElement
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(nameof(Value), typeof(double), typeof(Gauge),
        new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty MarkProperty = DependencyProperty.Register(nameof(Mark), typeof(double), typeof(Gauge),
        new FrameworkPropertyMetadata(-1.0, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(nameof(Kind), typeof(StatusKind), typeof(Gauge),
        new FrameworkPropertyMetadata(StatusKind.Ok, FrameworkPropertyMetadataOptions.AffectsRender));
    public static readonly DependencyProperty ThicknessProperty = DependencyProperty.Register(nameof(Thickness), typeof(double), typeof(Gauge),
        new FrameworkPropertyMetadata(9.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public double Value { get => (double)GetValue(ValueProperty); set => SetValue(ValueProperty, value); }
    public double Mark { get => (double)GetValue(MarkProperty); set => SetValue(MarkProperty, value); }
    public StatusKind Kind { get => (StatusKind)GetValue(KindProperty); set => SetValue(KindProperty, value); }
    public double Thickness { get => (double)GetValue(ThicknessProperty); set => SetValue(ThicknessProperty, value); }

    private const double Sweep = 240, Start = 150;   // degrees, clockwise from the positive x axis (screen coordinates)

    protected override void OnRender(DrawingContext dc)
    {
        double w = ActualWidth, h = ActualHeight;
        if (w <= 0 || h <= 0) return;
        var t = Thickness;
        var r = Math.Min(w / 2, h / (1 + Math.Sin(Math.PI / 6))) - t / 2 - 1;   // arc spans below the centre by sin(30°)
        if (r <= 4) return;
        var c = new Point(w / 2, t / 2 + 1 + r);

        Point At(double frac)
        {
            var a = (Start + Sweep * Math.Clamp(frac, 0, 1)) * Math.PI / 180;
            return new Point(c.X + r * Math.Cos(a), c.Y + r * Math.Sin(a));
        }
        void Arc(double from, double to, Brush brush)
        {
            if (to - from <= 0.0005) return;
            var g = new StreamGeometry();
            using (var ctx = g.Open())
            {
                ctx.BeginFigure(At(from), false, false);
                ctx.ArcTo(At(to), new Size(r, r), 0, (to - from) * Sweep > 180, SweepDirection.Clockwise, true, false);
            }
            dc.DrawGeometry(null, new Pen(brush, t) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, g);
        }

        Arc(0, 1, ThemeBrush.Get(this, "Track"));
        var color = Infrastructure.Palette.Status[Kind == StatusKind.Muted ? StatusKind.Info : Kind].Dot;
        Arc(0, Math.Clamp(Value, 0, 1), color);
        if (Mark is >= 0 and <= 1)
        {
            var a = (Start + Sweep * Mark) * Math.PI / 180;
            var p1 = new Point(c.X + (r - t / 2 - 2) * Math.Cos(a), c.Y + (r - t / 2 - 2) * Math.Sin(a));
            var p2 = new Point(c.X + (r + t / 2 + 2) * Math.Cos(a), c.Y + (r + t / 2 + 2) * Math.Sin(a));
            dc.DrawLine(new Pen(ThemeBrush.Get(this, "Text3"), 2) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round }, p1, p2);
        }
    }
}
