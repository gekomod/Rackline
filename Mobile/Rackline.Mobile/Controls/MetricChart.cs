using Rackline.Mobile.Client;
using Rackline.Mobile.Services;

namespace Rackline.Mobile.Controls;

/// <summary>
/// CPU (indigo, with a soft fill) and memory (teal) 0–100 % over time, in the style of the desktop app's "Ruch WAN" chart;
/// an empty history shows "No data". A gap in the data (device down) breaks the line.
/// </summary>
public sealed class MetricChart : IDrawable
{
    public static readonly Color CpuColor = Color.FromArgb("#6366F1");
    public static readonly Color MemColor = Color.FromArgb("#2DD4BF");

    public IReadOnlyList<MetricSample> Samples { get; set; } = [];
    public bool Dark { get; set; }

    public void Draw(ICanvas canvas, RectF rect)
    {
        var grid = Color.FromArgb(Dark ? "#2B313C" : "#F2F4F7");
        var text = Color.FromArgb(Dark ? "#7A8494" : "#98A2B3");
        const float left = 4, bottom = 20, top = 8, right = 34;
        var plot = new RectF(rect.X + left, rect.Y + top, rect.Width - left - right, rect.Height - top - bottom);

        canvas.Font = new Microsoft.Maui.Graphics.Font("Jakarta");
        canvas.FontSize = 10;
        canvas.FontColor = text;
        canvas.StrokeColor = grid;
        canvas.StrokeSize = 1;
        foreach (var v in new[] { 0, 50, 100 })
        {
            var y = plot.Bottom - plot.Height * v / 100f;
            canvas.DrawLine(plot.Left, y, plot.Right, y);
            canvas.DrawString($"{v}%", plot.Right + 4, y - 6, right - 4, 12, HorizontalAlignment.Left, VerticalAlignment.Center);
        }

        var points = Samples.Where(s => s.Cpu != null || s.Mem != null).OrderBy(s => s.T).ToList();
        if (points.Count == 0)
        {
            canvas.FontSize = 13;
            canvas.DrawString(Strings.Get("NoData"), plot, HorizontalAlignment.Center, VerticalAlignment.Center);
            return;
        }

        long t0 = points[0].T, t1 = Math.Max(points[^1].T, t0 + 1);
        float X(long t) => plot.Left + plot.Width * (t - t0) / (t1 - t0);
        float Y(double v) => plot.Bottom - plot.Height * (float)Math.Clamp(v, 0, 100) / 100f;

        // Time axis: start, middle, end.
        foreach (var (t, align) in new[] { (t0, HorizontalAlignment.Left), ((t0 + t1) / 2, HorizontalAlignment.Center), (t1, HorizontalAlignment.Right) })
        {
            var x = X(t);
            var label = DateTimeOffset.FromUnixTimeSeconds(t).LocalDateTime.ToString("HH:mm");
            var bx = align switch { HorizontalAlignment.Left => x, HorizontalAlignment.Right => x - 50, _ => x - 25 };
            canvas.DrawString(label, bx, plot.Bottom + 5, 50, 14, align, VerticalAlignment.Top);
        }

        Series(canvas, points, s => s.Mem, MemColor, X, Y, plot, fill: false);
        Series(canvas, points, s => s.Cpu, CpuColor, X, Y, plot, fill: true);
    }

    private static void Series(ICanvas canvas, List<MetricSample> points, Func<MetricSample, double?> value, Color color,
        Func<long, float> x, Func<double, float> y, RectF plot, bool fill)
    {
        var runs = new List<List<PointF>>();
        List<PointF>? run = null;
        foreach (var p in points)
        {
            if (value(p) is not { } v) { run = null; continue; }
            if (run == null) runs.Add(run = new());
            run.Add(new PointF(x(p.T), y(v)));
        }

        foreach (var r in runs)
        {
            if (r.Count == 1) { canvas.FillColor = color; canvas.FillCircle(r[0], 2); continue; }
            var line = new PathF(r[0]);
            foreach (var pt in r.Skip(1)) line.LineTo(pt);
            if (fill)
            {
                var area = new PathF(r[0].X, plot.Bottom);
                foreach (var pt in r) area.LineTo(pt);
                area.LineTo(r[^1].X, plot.Bottom);
                area.Close();
                canvas.SetFillPaint(new LinearGradientPaint([new PaintGradientStop(0, color.WithAlpha(0.28f)), new PaintGradientStop(1, color.WithAlpha(0.02f))],
                    new Point(0, 0), new Point(0, 1)), new RectF(plot.X, plot.Y, plot.Width, plot.Height));
                canvas.FillPath(area);
            }
            canvas.StrokeColor = color;
            canvas.StrokeSize = 2;
            canvas.StrokeLineJoin = LineJoin.Round;
            canvas.DrawPath(line);
        }
    }
}
