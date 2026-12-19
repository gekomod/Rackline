using Rackline.Mobile.Client;
using Rackline.Mobile.Services;

namespace Rackline.Mobile.Controls;

/// <summary>CPU and memory 0–100 % over time, drawn in a GraphicsView; an empty history shows "No data".</summary>
public sealed class MetricChart : IDrawable
{
    public static readonly Color CpuColor = Color.FromArgb("#4F46E5");
    public static readonly Color MemColor = Color.FromArgb("#12B76A");

    public IReadOnlyList<MetricSample> Samples { get; set; } = [];
    public bool Dark { get; set; }

    public void Draw(ICanvas canvas, RectF rect)
    {
        var grid = Dark ? Color.FromArgb("#344054") : Color.FromArgb("#EAECF0");
        var text = Color.FromArgb(Dark ? "#98A2B3" : "#667085");
        const float left = 34, bottom = 18, top = 6, right = 6;
        var plot = new RectF(rect.X + left, rect.Y + top, rect.Width - left - right, rect.Height - top - bottom);

        canvas.FontSize = 10;
        canvas.FontColor = text;
        canvas.StrokeColor = grid;
        canvas.StrokeSize = 1;
        foreach (var v in new[] { 0, 50, 100 })
        {
            var y = plot.Bottom - plot.Height * v / 100f;
            canvas.DrawLine(plot.Left, y, plot.Right, y);
            canvas.DrawString($"{v}%", rect.X, y - 6, left - 4, 12, HorizontalAlignment.Right, VerticalAlignment.Center);
        }

        var points = Samples.Where(s => s.Cpu != null || s.Mem != null).OrderBy(s => s.T).ToList();
        if (points.Count == 0)
        {
            canvas.FontSize = 14;
            canvas.DrawString(Strings.Get("NoData"), plot, HorizontalAlignment.Center, VerticalAlignment.Center);
            return;
        }

        long t0 = points[0].T, t1 = Math.Max(points[^1].T, t0 + 1);
        float X(long t) => plot.Left + plot.Width * (t - t0) / (t1 - t0);
        float Y(double v) => plot.Bottom - plot.Height * (float)Math.Clamp(v, 0, 100) / 100f;

        canvas.DrawString(points[0].Time.ToString("HH:mm"), plot.Left, plot.Bottom + 2, 60, 14, HorizontalAlignment.Left, VerticalAlignment.Top);
        canvas.DrawString(points[^1].Time.ToString("HH:mm"), plot.Right - 60, plot.Bottom + 2, 60, 14, HorizontalAlignment.Right, VerticalAlignment.Top);

        Line(canvas, points, s => s.Mem, MemColor, X, Y);
        Line(canvas, points, s => s.Cpu, CpuColor, X, Y);
    }

    /// <summary>A gap in the data (device down) breaks the line instead of joining across it.</summary>
    private static void Line(ICanvas canvas, List<MetricSample> points, Func<MetricSample, double?> value, Color color, Func<long, float> x, Func<double, float> y)
    {
        canvas.StrokeColor = color;
        canvas.StrokeSize = 2;
        PathF? path = null;
        foreach (var p in points)
        {
            if (value(p) is not { } v) { Flush(); continue; }
            if (path == null) { path = new PathF(); path.MoveTo(x(p.T), y(v)); }
            else path.LineTo(x(p.T), y(v));
        }
        Flush();

        void Flush()
        {
            if (path is { Count: > 1 }) canvas.DrawPath(path);
            else if (path != null) canvas.DrawCircle(path.FirstPoint, 1.5f);
            path = null;
        }
    }
}
