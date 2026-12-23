using System.Runtime.InteropServices;
using Windows.Foundation;

namespace SideWidget.App;

internal sealed class BackdropThumbnailSource : IDisposable
{
    const uint Popup = 0x80000000;
    const uint ToolWindowNoActivate = 0x08000080;
    readonly List<Thumbnail> thumbnails = [];
    readonly List<Rect> coverage = [];
    (int X, int Y, int Width, int Height, uint BrowserPid) lastBounds;
    long nextScan;

    public BackdropThumbnailSource()
    {
        // The proxy has its own DWM surface and stays outside the desktop.
        Handle = CreateWindowEx(ToolWindowNoActivate, "Static", "", Popup, -16000, -16000, 1, 1, 0, 0, 0, 0);
        if (Handle == 0) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
    }

    public nint Handle { get; }
    public IReadOnlyList<Rect> Coverage => coverage;

    public bool Update(nint widget, uint panelBrowserProcessId, int x, int y, int width, int height)
    {
        var bounds = (x, y, width, height, panelBrowserProcessId);
        var now = Environment.TickCount64;
        if (bounds == lastBounds && now < nextScan) return false;
        nextScan = now + 120;
        if (lastBounds.Width != width || lastBounds.Height != height)
        {
            if (!Native.SetWindowPos(Handle, 1, -16000, -16000, width, height, 0x0050))
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        }
        bool changed = bounds != lastBounds;
        lastBounds = bounds;
        var capture = new Rect(x, y, width, height);
        var remaining = new List<Rect> { capture };
        var targets = new List<(nint Window, Rect Bounds)>();
        var shell = Native.GetShellWindow();
        for (var window = GetWindow(widget, 2); window != 0 && remaining.Count != 0; window = GetWindow(window, 2))
        {
            if (window == Handle || window == shell || !Native.IsWindowVisible(window) || Native.IsIconic(window) ||
                (Native.DwmGetWindowAttribute(window, 14, out uint cloaked, sizeof(uint)) >= 0 && cloaked != 0))
                continue;
            if (Native.DwmGetWindowAttribute(window, 9, out Native.Rect native, Marshal.SizeOf<Native.Rect>()) < 0 &&
                !Native.GetWindowRect(window, out native)) continue;
            var rectangle = new Rect(native.Left, native.Top, Math.Max(0, native.Right - native.Left),
                Math.Max(0, native.Bottom - native.Top));
            if (!remaining.Any(area => Intersect(area, rectangle).Width > 0)) continue;
            // WebView2 exposes the panel content as a separate, unowned top-level window.
            // Skip it before occlusion so real windows underneath remain in the blur.
            Native.GetWindowThreadProcessId(window, out var processId);
            if (processId == Environment.ProcessId || (panelBrowserProcessId != 0 && processId == panelBrowserProcessId))
                continue;
            targets.Add((window, rectangle));
            if ((Native.GetWindowLong(window, -20) & 0x80000) == 0)
                remaining = remaining.SelectMany(area => Subtract(area, rectangle)).ToList();
        }
        targets.Reverse();

        if (!targets.Select(target => target.Window).SequenceEqual(thumbnails.Select(thumb => thumb.Window)))
        {
            ReleaseThumbnails();
            foreach (var target in targets)
                if (DwmRegisterThumbnail(Handle, target.Window, out var thumbnail) >= 0)
                    thumbnails.Add(new Thumbnail(target.Window, thumbnail));
            changed = true;
        }

        coverage.Clear();
        foreach (var thumb in thumbnails)
        {
            var target = targets.Find(target => target.Window == thumb.Window);
            var frame = target.Bounds;
            // Some windows include their invisible resize frame in the thumbnail bitmap.
            if (DwmQueryThumbnailSourceSize(thumb.Handle, out var size) >= 0 &&
                (size.X != frame.Width || size.Y != frame.Height) &&
                Native.GetWindowRect(thumb.Window, out var full) &&
                full.Right - full.Left == size.X && full.Bottom - full.Top == size.Y)
                frame = new Rect(full.Left, full.Top, size.X, size.Y);

            var visible = Intersect(capture, target.Bounds);
            if (visible.Width <= 0) continue;
            var destination = ToNative(visible, x, y);
            var source = ToNative(visible, frame.X, frame.Y);
            if (!thumb.Source.Equals(source) || !thumb.Destination.Equals(destination) || !thumb.Visible)
            {
                var properties = new ThumbnailProperties
                {
                    Flags = 1 | 2 | 4 | 8 | 16,
                    Source = source,
                    Destination = destination,
                    Opacity = 255,
                    Visible = true
                };
                thumb.Visible = DwmUpdateThumbnailProperties(thumb.Handle, ref properties) >= 0;
                thumb.Source = source;
                thumb.Destination = destination;
                changed = true;
            }
            if (thumb.Visible)
                coverage.Add(new Rect(destination.Left, destination.Top, destination.Right - destination.Left, destination.Bottom - destination.Top));
        }
        return changed;
    }

    static Rect Intersect(Rect first, Rect second)
    {
        first.Intersect(second);
        return first.IsEmpty || first.Width == 0 || first.Height == 0 ? new Rect(0, 0, 0, 0) : first;
    }

    static IEnumerable<Rect> Subtract(Rect area, Rect obstacle)
    {
        var overlap = Intersect(area, obstacle);
        if (overlap.Width <= 0) { yield return area; yield break; }
        if (area.Top < overlap.Top) yield return new Rect(area.Left, area.Top, area.Width, overlap.Top - area.Top);
        if (overlap.Bottom < area.Bottom) yield return new Rect(area.Left, overlap.Bottom, area.Width, area.Bottom - overlap.Bottom);
        if (area.Left < overlap.Left) yield return new Rect(area.Left, overlap.Top, overlap.Left - area.Left, overlap.Height);
        if (overlap.Right < area.Right) yield return new Rect(overlap.Right, overlap.Top, area.Right - overlap.Right, overlap.Height);
    }

    static Native.Rect ToNative(Rect rect, double x, double y) => new()
    {
        Left = (int)(rect.Left - x), Top = (int)(rect.Top - y), Right = (int)(rect.Right - x), Bottom = (int)(rect.Bottom - y)
    };

    void ReleaseThumbnails()
    {
        foreach (var thumb in thumbnails) DwmUnregisterThumbnail(thumb.Handle);
        thumbnails.Clear();
    }

    public void Dispose()
    {
        ReleaseThumbnails();
        DestroyWindow(Handle);
    }

    sealed class Thumbnail(nint window, nint handle)
    {
        public nint Window { get; } = window;
        public nint Handle { get; } = handle;
        public Native.Rect Source, Destination;
        public bool Visible;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct ThumbnailProperties
    {
        public uint Flags;
        public Native.Rect Destination, Source;
        public byte Opacity;
        [MarshalAs(UnmanagedType.Bool)] public bool Visible, SourceClientAreaOnly;
    }

    [DllImport("dwmapi.dll")] static extern int DwmRegisterThumbnail(nint destination, nint source, out nint thumbnail);
    [DllImport("dwmapi.dll")] static extern int DwmUpdateThumbnailProperties(nint thumbnail, ref ThumbnailProperties properties);
    [DllImport("dwmapi.dll")] static extern int DwmQueryThumbnailSourceSize(nint thumbnail, out Native.Point size);
    [DllImport("dwmapi.dll")] static extern int DwmUnregisterThumbnail(nint thumbnail);
    [DllImport("user32.dll")] static extern nint GetWindow(nint hwnd, uint command);
    [DllImport("user32.dll", EntryPoint = "CreateWindowExW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern nint CreateWindowEx(uint extendedStyle, string windowClass, string title, uint style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint parameter);
    [DllImport("user32.dll")] static extern bool DestroyWindow(nint window);
}
