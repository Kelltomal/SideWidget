using System.Runtime.InteropServices;
using Microsoft.UI.Composition;
using WinRT;

namespace SideWidget.App;

internal sealed class ClearGlassMaterial : IDisposable
{
    readonly nint hwnd;
    readonly ICompositionSupportsSystemBackdrop target;
    readonly Windows.UI.Composition.Compositor compositor;
    readonly Windows.UI.Composition.CompositionColorBrush brush;

    public ClearGlassMaterial(Microsoft.UI.Xaml.Window window, nint hwnd)
    {
        this.hwnd = hwnd;
        target = window.As<ICompositionSupportsSystemBackdrop>();
        // Windows.UI.Composition uses the system queue, distinct from WinUI's queue.
        window.DispatcherQueue.EnsureSystemDispatcherQueue();
        compositor = new Windows.UI.Composition.Compositor();
        brush = compositor.CreateColorBrush(Microsoft.UI.Colors.Transparent);
        try
        {
            // An off-window region enables per-pixel DWM composition without sampling a blurred backdrop.
            var region = CreateRectRgn(-2, -2, -1, -1);
            if (region == 0) throw new InvalidOperationException();
            try
            {
                var policy = new BlurBehind { Flags = 3, Enabled = 1, Region = region };
                Marshal.ThrowExceptionForHR(DwmEnableBlurBehindWindow(hwnd, ref policy));
            }
            finally { DeleteObject(region); }
            target.SystemBackdrop = brush;
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public Windows.UI.Composition.Compositor Compositor => compositor;

    public void SetBackdrop(Windows.UI.Composition.CompositionBrush backdrop) => target.SystemBackdrop = backdrop;

    public void Dispose()
    {
        try { target.SystemBackdrop = null; }
        catch (COMException) { }
        var policy = new BlurBehind { Flags = 1 };
        DwmEnableBlurBehindWindow(hwnd, ref policy);
        brush.Dispose();
        compositor.Dispose();
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BlurBehind { public uint Flags; public int Enabled; public nint Region; public int TransitionOnMaximized; }

    [DllImport("dwmapi.dll")] static extern int DwmEnableBlurBehindWindow(nint hwnd, ref BlurBehind settings);
    [DllImport("gdi32.dll")] static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint handle);
}
