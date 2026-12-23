using System.Runtime.InteropServices;
using System.Text.Json;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using SideWidget.Core;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Xaml.Media;
using Windows.UI.ViewManagement;

namespace SideWidget.App;

public sealed partial class MainWindow
{
    uint panelBrowserProcessId;
    bool glassActive, glassBlurAvailable;
    LiveGlassMaterial? glassMaterial;
    RefractedBackdrop? refractedBackdrop;
    DispatcherQueueTimer? opticsTimer;
    DispatcherQueueTimer? glassPreviewTimer;
    GlassAppearance? glassPreview;
    CanvasSwapChainPanel? opticsSurface;
    Border? opticsTint;
    bool opticalFailed;
    readonly SolidColorBrush glassHeaderEdge = new();
    readonly LinearGradientBrush glassHeaderGloss = CreateGlassGloss();

    static LinearGradientBrush CreateGlassGloss()
    {
        var gradient = new LinearGradientBrush { StartPoint = new(0,0), EndPoint = new(0,1) };
        gradient.GradientStops.Add(new GradientStop { Offset = 0 });
        gradient.GradientStops.Add(new GradientStop { Offset = 1, Color = Microsoft.UI.Colors.Transparent });
        return gradient;
    }

    void InitializeGlassResources()
    {
        // The WebView2 visual bridge reads its own theme color behind transparent page pixels.
        web.Resources["SolidBackgroundFillColorBase"] = Microsoft.UI.Colors.Transparent;
        web.Resources["BrushForThemeBackgroundColor"] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }

    void InitializeGlass()
    {
        try
        {
            themeSettings.AdvancedEffectsEnabledChanged += GlassEffectsChanged;
            Closed += (_, _) =>
            {
                try { themeSettings.AdvancedEffectsEnabledChanged -= GlassEffectsChanged; }
                catch (COMException) { }
            };
        }
        catch (COMException) { }
        header.BorderBrush = glassHeaderEdge;
        header.BorderThickness = new Microsoft.UI.Xaml.Thickness(1,1,1,0);
        header.Background = glassHeaderGloss;
        Closed += (_, _) =>
        {
            glassPreviewTimer?.Stop();
            ReleaseGlass();
        };
        ApplyGlass();
    }

    void GlassEffectsChanged(UISettings _, object args) => DispatcherQueue.TryEnqueue(ApplyGlass);

    GlassAppearance CurrentGlass => glassPreview ?? controller.Settings.Glass ?? GlassAppearance.Default;

    void PreviewGlass(JsonElement properties)
    {
        if (!properties.EnumerateObject().Any())
        {
            ClearGlassPreview();
            return;
        }
        if (!controller.Settings.GlassEnabled) return;
        var appearance = (controller.Settings.Glass ?? GlassAppearance.Default).Apply(properties);
        appearance.Validate();
        glassPreview = appearance;
        if (glassPreviewTimer is null)
        {
            glassPreviewTimer = DispatcherQueue.CreateTimer();
            glassPreviewTimer.Interval = TimeSpan.FromSeconds(12);
            glassPreviewTimer.IsRepeating = false;
            glassPreviewTimer.Tick += (_, _) => ClearGlassPreview();
        }
        glassPreviewTimer.Stop();
        glassPreviewTimer.Start();
        ApplyGlass();
    }

    void ClearGlassPreview(bool redraw = true)
    {
        glassPreviewTimer?.Stop();
        if (glassPreview is null) return;
        glassPreview = null;
        if (redraw) ApplyGlass();
    }

    void ApplyGlass()
    {
        if (closing) return;
        var appearance = CurrentGlass;
        var active = false;
        try
        {
            active = controller.Settings.GlassEnabled && themeSettings.AdvancedEffectsEnabled &&
                DesktopAcrylicController.IsSupported();
            if (active && appearance.Transparency>0)
            {
                glassMaterial ??= new LiveGlassMaterial(this, hwnd);
                glassMaterial.SetBlur(appearance.Blur);
            }
            else ReleaseGlass();
        }
        catch (Exception error) when (error is COMException or ArgumentException or InvalidOperationException or UnauthorizedAccessException)
        {
            ReleaseGlass();
            active = false;
        }
        var opacity = active ? (100 - appearance.Transparency) / 100d : 1;
        root.Background.Opacity = opacity;
        var rimLight = appearance.DistortImage ? 0 : appearance.Refraction;
        var edge = active ? (byte)Math.Round(rimLight * .67) : (byte)0;
        var gloss = active ? (byte)Math.Round(appearance.Gloss * .65 * opacity) : (byte)0;
        glassHeaderEdge.Color = Windows.UI.Color.FromArgb(edge, 227, 238, 255);
        glassHeaderGloss.GradientStops[0].Color = Windows.UI.Color.FromArgb(gloss, 242, 250, 255);
        var previousOpticalFailure = opticalFailed;
        opticalFailed = false;
        if (opticsTint is not null) opticsTint.Background = root.Background;
        UpdateOptics();
        var blurAvailable = glassMaterial?.CanChangeBlur ?? (active && OperatingSystem.IsWindowsVersionAtLeast(10,0,22000));
        var changed = glassActive != active || glassBlurAvailable != blurAvailable;
        glassActive = active;
        glassBlurAvailable = blurAvailable;
        if (controller.Ready && (changed || (previousOpticalFailure && !opticalFailed))) SendGlassStatus();
    }

    void ReleaseGlass()
    {
        StopOptics();
        if (glassMaterial is null) return;
        var material = glassMaterial;
        glassMaterial = null;
        material.Dispose();
    }

    void UpdateOptics()
    {
        var appearance = CurrentGlass;
        var drawOptics = appearance.Blur > 0 ||
            (appearance.DistortImage && (appearance.Refraction > 0 || appearance.Dispersion > 0 || appearance.FishEye > 0));
        if (closing || glassMaterial is null || compactHidden || !Native.IsWindowVisible(hwnd) || Native.IsIconic(hwnd) ||
            (!drawOptics && appearance.Transparency < 45) ||
            opticalFailed)
        {
            StopOptics();
            return;
        }

        try
        {
            if (opticsSurface is null)
            {
                opticsSurface = new CanvasSwapChainPanel
                {
                    Visibility = Visibility.Collapsed,
                    IsHitTestVisible = false,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Top
                };
                opticsTint = new Border
                {
                    IsHitTestVisible = false,
                    Background = root.Background
                };
                opticsSurface.RegisterPropertyChangedCallback(UIElement.VisibilityProperty,
                    (surface, _) => opticsTint.Visibility = ((UIElement)surface).Visibility);
                opticsTint.Visibility = Visibility.Collapsed;
                Grid.SetRowSpan(opticsSurface, 2);
                Grid.SetRowSpan(opticsTint, 2);
                root.Children.Insert(0, opticsTint);
                root.Children.Insert(0, opticsSurface);
            }
            refractedBackdrop ??= new RefractedBackdrop(hwnd, opticsSurface);
            if (opticsTimer is null)
            {
                opticsTimer = DispatcherQueue.CreateTimer();
                opticsTimer.Interval = TimeSpan.FromMilliseconds(33);
                opticsTimer.Tick += (_, _) => UpdateOptics();
            }
            if (!opticsTimer.IsRunning) opticsTimer.Start();
            var height = (int)Math.Round(motion.Height * scale);
            var offset = (x - hostX) / scale;
            var surfaceWidth = width / scale;
            var surfaceHeight = height / scale;
            if (opticsSurface.Width != surfaceWidth || opticsSurface.Height != surfaceHeight || opticsSurface.Margin.Left != offset)
            {
                opticsSurface.Width = surfaceWidth;
                opticsSurface.Height = surfaceHeight;
                opticsSurface.Margin = new Thickness(offset, 0, 0, 0);
            }
            refractedBackdrop.Render(panelBrowserProcessId, x, y, width, height, appearance, (float)scale, drawOptics);
        }
        catch (Exception error) when (error is COMException or ArgumentException or InvalidOperationException or
            UnauthorizedAccessException or NotSupportedException or System.ComponentModel.Win32Exception)
        {
            StopOptics();
            opticalFailed = true;
            if (controller.Ready) SendGlassStatus();
        }
    }

    void StopOptics()
    {
        opticsTimer?.Stop();
        var backdrop = refractedBackdrop;
        refractedBackdrop = null;
        backdrop?.Dispose();
    }

    void SendGlassStatus() => SendEvent("shell.glass", new
    {
        active = glassActive,
        blurAvailable = glassBlurAvailable,
        opticalAvailable = !opticalFailed && RefractedBackdrop.IsSupported
    });
}
