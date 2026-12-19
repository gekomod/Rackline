using Microsoft.Maui.Controls.Shapes;
using Rackline.Mobile.Converters;

namespace Rackline.Mobile.Controls;

/// <summary>
/// The desktop app's status pill (c:StatusPill): a soft background, a dot and the label (Online / Ostrzeżenie / Offline).
/// <see cref="DotOnly"/> draws the round soft badge with a dot used in the alert list. Colors follow the theme live.
/// </summary>
public sealed class StatusPill : Border
{
    public static readonly BindableProperty StatusProperty =
        BindableProperty.Create(nameof(Status), typeof(string), typeof(StatusPill), "", propertyChanged: (b, _, _) => ((StatusPill)b).Update());
    public static readonly BindableProperty DotOnlyProperty =
        BindableProperty.Create(nameof(DotOnly), typeof(bool), typeof(StatusPill), false, propertyChanged: (b, _, _) => ((StatusPill)b).BuildContent());

    public string Status { get => (string)GetValue(StatusProperty); set => SetValue(StatusProperty, value); }
    public bool DotOnly { get => (bool)GetValue(DotOnlyProperty); set => SetValue(DotOnlyProperty, value); }

    private static readonly StatusTextConverter Text = new();
    private readonly Ellipse _dot = new() { WidthRequest = 6, HeightRequest = 6, VerticalOptions = LayoutOptions.Center, HorizontalOptions = LayoutOptions.Center };
    private readonly Label _label = new() { FontFamily = "JakartaSemiBold", FontSize = 12, VerticalOptions = LayoutOptions.Center };

    public StatusPill()
    {
        StrokeThickness = 0;
        VerticalOptions = LayoutOptions.Center;
        HorizontalOptions = LayoutOptions.Start;
        BuildContent();
        if (Application.Current != null) Application.Current.RequestedThemeChanged += (_, _) => Dispatcher.Dispatch(Update);
    }

    private void BuildContent()
    {
        if (DotOnly)
        {
            StrokeShape = new RoundRectangle { CornerRadius = 15 };
            WidthRequest = HeightRequest = 30;
            Padding = 0;
            _dot.WidthRequest = _dot.HeightRequest = 8;
            Content = _dot;
        }
        else
        {
            StrokeShape = new RoundRectangle { CornerRadius = 11 };
            Padding = new Thickness(9, 3);
            Content = new HorizontalStackLayout { Spacing = 6, Children = { _dot, _label } };
        }
        Update();
    }

    private void Update()
    {
        BackgroundColor = StatusColorConverter.Of(Status, "bg");
        _dot.Fill = StatusColorConverter.Of(Status, "dot");
        _label.TextColor = StatusColorConverter.Of(Status, "text");
        _label.Text = (string)Text.Convert(Status, typeof(string), null, System.Globalization.CultureInfo.CurrentCulture);
    }
}
