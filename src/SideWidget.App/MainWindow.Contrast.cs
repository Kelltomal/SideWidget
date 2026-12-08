using Microsoft.UI.Xaml.Media;
using SideWidget.Core;
using Windows.UI;

namespace SideWidget.App;

public sealed partial class MainWindow
{
    const int ContrastColumns = RefractedBackdrop.ContrastColumns;
    const int ContrastRows = RefractedBackdrop.ContrastRows;
    long nextContrastRead;
    bool headerContrast, webContrast;
    readonly Dictionary<Microsoft.UI.Xaml.Controls.TextBlock,bool> pendingHeaderInk = new();

    void RefreshBackdropContrast(long now)
    {
        if (!glassActive || !Visible || closing || compactHidden ||
            CurrentGlass.Transparency < 45)
        {
            ClearBackdropContrast();
            return;
        }
        if (now < nextContrastRead || motion.State is PanelState.Opening or PanelState.Closing) return;
        nextContrastRead = now + 350;

        var height = (int)Math.Round(motion.Height * scale);
        var headerHeight = Math.Min(height, (int)Math.Round(header.ActualHeight * scale));
        if (width < 20 || height < 20 || headerHeight <= 0 ||
            refractedBackdrop?.ContrastAt(x, y, width, height) is not { } pixels)
        {
            ClearBackdropContrast();
            return;
        }

        // These pixels come from the same GPU pass as the visible glass, before UI and text.
        var tint = (SolidColorBrush)root.Background;
        var opacity = tint.Opacity * tint.Color.A / 255;
        byte Mix(byte source, byte overlay) => (byte)Math.Round(source + (overlay - source) * opacity);
        var rgba = new byte[pixels.Length * 4];
        bool hasBackground = false;
        for (var index = 0; index < pixels.Length; index++)
        {
            var sample = pixels[index];
            if (sample.A < 240) continue;
            var channel = index * 4;
            rgba[channel] = Mix(sample.R, tint.Color.R);
            rgba[channel + 1] = Mix(sample.G, tint.Color.G);
            rgba[channel + 2] = Mix(sample.B, tint.Color.B);
            rgba[channel + 3] = 255;
            hasBackground = true;
        }
        if (!hasBackground)
        {
            ClearBackdropContrast();
            return;
        }

        var row = Math.Min(ContrastRows - 1, (int)((long)headerHeight * ContrastRows / (height * 2L)));
        HeaderInk(day, 2);
        HeaderInk(clock, ContrastColumns / 2);
        HeaderInk(date, ContrastColumns - 3);

        if (!controller.Ready || height <= headerHeight) return;
        webContrast = true;
        SendEvent("shell.contrast", new
        {
            active = true,
            rgba = Convert.ToBase64String(rgba),
            columns = ContrastColumns,
            rows = ContrastRows,
            left = (x-hostX) / scale,
            width = width / scale,
            height = height / scale,
            header = headerHeight / scale
        });

        void HeaderInk(Microsoft.UI.Xaml.Controls.TextBlock text, int column)
        {
            var samples = new List<double>(3);
            for (var offset = -1; offset <= 1; offset++)
            {
                var index = (row * ContrastColumns + column + offset) * 4;
                if (rgba[index + 3] != 0)
                    samples.Add(.2126 * Linear[rgba[index]] + .7152 * Linear[rgba[index + 1]] + .0722 * Linear[rgba[index + 2]]);
            }
            if (samples.Count < 2)
            {
                AdaptHeaderInk(text, currentLightTheme == true ? 1 : 0);
                return;
            }
            samples.Sort();
            AdaptHeaderInk(text, samples[samples.Count / 2]);
            headerContrast = true;
        }
    }

    static readonly double[] Linear = Enumerable.Range(0, 256).Select(value =>
    {
        var channel = value / 255d;
        return channel <= .04045 ? channel / 12.92 : Math.Pow((channel + .055) / 1.055, 2.4);
    }).ToArray();

    void ClearBackdropContrast()
    {
        if (headerContrast)
        {
            headerContrast = false;
            pendingHeaderInk.Clear();
            currentPalette = null;
            ApplyTheme(false);
        }
        if (webContrast)
        {
            webContrast = false;
            if (controller.Ready) SendEvent("shell.contrast", new { active = false });
        }
    }

    void AdaptHeaderInk(Microsoft.UI.Xaml.Controls.TextBlock text, double luminance)
    {
        if (text.Foreground is not SolidColorBrush brush) return;
        var dark = brush.Color.R < 110;
        var useDark = luminance >= (dark ? .18 : .23);
        if (dark != useDark && (!pendingHeaderInk.TryGetValue(text, out var previous) || previous != useDark))
        {
            pendingHeaderInk[text] = useDark;
            return;
        }
        pendingHeaderInk.Remove(text);
        var color = useDark ? Color.FromArgb(255, 7, 10, 13) : Microsoft.UI.Colors.White;
        if (brush.Color != color) brush.Color = color;
    }
}
