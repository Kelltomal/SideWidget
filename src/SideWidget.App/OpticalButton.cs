using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace SideWidget.App;

sealed class OpticalButton : Button
{
    Thickness originalPadding;
    bool loaded;
    bool applying;

    public OpticalButton()
    {
        CornerRadius = new CornerRadius(10);
        Loaded += (_, _) =>
        {
            if (loaded) return;
            originalPadding = Padding;
            loaded = true;
            UpdatePadding();
        };
        SizeChanged += (_, _) => UpdatePadding();
        RegisterPropertyChangedCallback(PaddingProperty, (_, _) =>
        {
            if (applying || !loaded) return;
            originalPadding = Padding;
            UpdatePadding();
        });
        foreach (var property in new[] { CornerRadiusProperty, BorderThicknessProperty })
            RegisterPropertyChangedCallback(property, (_, _) => UpdatePadding());
    }

    void UpdatePadding()
    {
        var height = ActualHeight - BorderThickness.Top - BorderThickness.Bottom;
        if (!loaded || height <= 0 || ActualWidth <= 0) return;

        var corners = CornerRadius;
        var scale = Math.Min(1, Math.Min(
            ActualWidth / Math.Max(corners.TopLeft + corners.TopRight, corners.BottomLeft + corners.BottomRight),
            ActualHeight / Math.Max(corners.TopLeft + corners.BottomLeft, corners.TopRight + corners.BottomRight)));
        var factor = (1 - Math.PI / 4) * scale * scale / height;
        double Edge(double first, double second) => factor * (first * first + second * second);
        // XAML mirrors the control, including its padding, under RightToLeft.
        var corrected = new Thickness(
            originalPadding.Left + Edge(corners.TopLeft, corners.BottomLeft),
            originalPadding.Top,
            originalPadding.Right + Edge(corners.TopRight, corners.BottomRight),
            originalPadding.Bottom);
        if (Padding.Equals(corrected)) return;
        applying = true;
        try { Padding = corrected; }
        finally { applying = false; }
    }
}
