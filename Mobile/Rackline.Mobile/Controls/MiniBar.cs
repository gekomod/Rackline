namespace Rackline.Mobile.Controls;

/// <summary>The desktop app's CPU / RAM bar: a rounded track with an indigo fill, orange from 75 %.</summary>
public sealed class MiniBar : GraphicsView, IDrawable
{
    public static readonly BindableProperty ValueProperty =
        BindableProperty.Create(nameof(Value), typeof(double?), typeof(MiniBar), null, propertyChanged: (b, _, _) => ((MiniBar)b).Invalidate());

    public double? Value
    {
        get => (double?)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public MiniBar()
    {
        Drawable = this;
        HeightRequest = 5;
        BackgroundColor = Colors.Transparent;
        if (Application.Current != null) Application.Current.RequestedThemeChanged += (_, _) => Invalidate();
    }

    public void Draw(ICanvas canvas, RectF rect)
    {
        var dark = Application.Current?.RequestedTheme == AppTheme.Dark;
        var r = rect.Height / 2;
        canvas.FillColor = Color.FromArgb(dark ? "#2B313C" : "#EEF0F4");
        canvas.FillRoundedRectangle(rect, r);
        if (Value is not { } v) return;
        var w = (float)(rect.Width * Math.Clamp(v, 0, 100) / 100);
        if (w <= 0) return;
        canvas.FillColor = Color.FromArgb(v >= 75 ? "#F79009" : dark ? "#818CF8" : "#6366F1");
        canvas.FillRoundedRectangle(new RectF(rect.X, rect.Y, Math.Max(w, rect.Height), rect.Height), r);
    }
}
