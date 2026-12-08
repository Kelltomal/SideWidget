using System.Runtime.InteropServices;
using Microsoft.Graphics.Canvas.Effects;
using Windows.UI.Composition;

namespace SideWidget.App;

internal sealed class LiveGlassMaterial : IDisposable
{
    const int UseHostBackdropBrush = 17;
    const string BlurAmount = "LiveBlur.BlurAmount";
    const string BlendOpacity = "BlurBlend.Opacity";
    readonly ClearGlassMaterial surface;
    readonly nint hwnd;
    CompositionBackdropBrush? host;
    CompositionEffectBrush? effect;
    bool hostEnabled;

    public LiveGlassMaterial(Microsoft.UI.Xaml.Window window, nint hwnd)
    {
        this.hwnd = hwnd;
        surface = new ClearGlassMaterial(window, hwnd);
        EnableVariableBlur();
    }

    public bool CanChangeBlur => effect is not null;

    void EnableVariableBlur()
    {
        var enabled = 1;
        if (Native.DwmSetWindowAttribute(hwnd, UseHostBackdropBrush, ref enabled, sizeof(int)) < 0) return;
        hostEnabled = true;
        try
        {
            host = surface.Compositor.CreateHostBackdropBrush();
            using var factory = surface.Compositor.CreateEffectFactory(new OpacityEffect
            {
                Name = "BlurBlend",
                Opacity = 0,
                Source = new GaussianBlurEffect
                {
                    Name = "LiveBlur",
                    BorderMode = EffectBorderMode.Hard,
                    Source = new CompositionEffectSourceParameter("LiveWindows")
                }
            }, [BlendOpacity, BlurAmount]);
            effect = factory.CreateBrush();
            effect.SetSourceParameter("LiveWindows", host);
            surface.SetBackdrop(effect);
        }
        catch (Exception error) when (error is COMException or ArgumentException or InvalidOperationException or UnauthorizedAccessException)
        {
            ReleaseHost();
        }
    }

    public void SetBlur(int value)
    {
        if (effect is null) return;
        // The host brush already softens the desktop before our Gaussian blur.
        // Fade that layer over the clear desktop near the beginning of the range.
        var ratio = Math.Clamp(value / 42f, 0, 1);
        effect.Properties.InsertScalar(BlendOpacity, ratio * ratio * ratio * (10 + ratio * (-15 + ratio * 6)));
        effect.Properties.InsertScalar(BlurAmount, value * .48f);
    }

    public void Dispose()
    {
        surface.Dispose();
        ReleaseHost();
    }

    void ReleaseHost()
    {
        effect?.Dispose();effect=null;
        host?.Dispose();host=null;
        if (!hostEnabled) return;
        var disabled = 0;
        Native.DwmSetWindowAttribute(hwnd, UseHostBackdropBrush, ref disabled, sizeof(int));
        hostEnabled = false;
    }
}
