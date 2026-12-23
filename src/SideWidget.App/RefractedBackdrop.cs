using System.Runtime.InteropServices;
using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Effects;
using Microsoft.Graphics.Canvas.Geometry;
using SideWidget.Core;
using Windows.Foundation;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using WinRT;

namespace SideWidget.App;

internal sealed class RefractedBackdrop : IDisposable
{
    public const int ContrastColumns = 28;
    public const int ContrastRows = 24;
    const DirectXPixelFormat Format = DirectXPixelFormat.B8G8R8A8UIntNormalized;
    readonly nint hwnd;
    const int Padding = 96;
    readonly BackdropThumbnailSource source;
    readonly CanvasDevice device = CanvasDevice.GetSharedDevice();
    readonly Microsoft.Graphics.Canvas.UI.Xaml.CanvasSwapChainPanel panel;
    readonly ColorMatrixEffect red = new() { ColorMatrix = new Matrix5x4 { M11 = 1, M44 = 1 } };
    readonly ColorMatrixEffect green = new() { ColorMatrix = new Matrix5x4 { M22 = 1, M44 = 1 } };
    readonly ColorMatrixEffect blue = new() { ColorMatrix = new Matrix5x4 { M33 = 1, M44 = 1 } };
    readonly GaussianBlurEffect blur = new() { BorderMode = EffectBorderMode.Hard };
    readonly Transform2DEffect offset = new() {
        BorderMode = EffectBorderMode.Hard,
        TransformMatrix = Matrix3x2.CreateTranslation(-Padding, -Padding)
    };
    readonly DisplacementMapEffect bezel = CreateBezel();
    readonly DisplacementMapEffect redDispersion = CreateBezel();
    readonly DisplacementMapEffect blueDispersion = new() {
        XChannelSelect = EffectChannelSelect.Blue,
        YChannelSelect = EffectChannelSelect.Green
    };
    readonly Transform2DEffect scaleBezelMap = new() { BorderMode = EffectBorderMode.Hard };
    readonly Transform2DEffect scaleDispersionMap = new() { BorderMode = EffectBorderMode.Hard };
    Direct3D11CaptureFramePool? frames;
    GraphicsCaptureSession? session;
    Direct3D11CaptureFrame? lastFrame;
    CanvasSwapChain? swapChain;
    CanvasBitmap? bezelMap;
    CanvasBitmap? dispersionMap;
    CanvasRenderTarget? contrastTarget;
    Windows.UI.Color[]? contrastColors;
    (int X, int Y, int Width, int Height) contrastBounds;
    long nextContrastRead;
    (int Width, int Height, float Scale, int Refraction, int FishEye) bezelSettings;
    (int Width, int Height, float Scale) dispersionSettings;
    CanvasGeometry? clip;
    int width, height;
    bool disposed;
    (int X, int Y, int Width, int Height, float Scale, GlassAppearance Appearance) lastRender;
    Windows.Graphics.SizeInt32 captureSize;

    public RefractedBackdrop(nint hwnd,Microsoft.Graphics.Canvas.UI.Xaml.CanvasSwapChainPanel panel)
    {
        this.hwnd=hwnd;
        this.panel=panel;
        if(!IsSupported)
            throw new NotSupportedException();
        source = new BackdropThumbnailSource();
    }

    public void Render(uint panelBrowserProcessId, int x,int y,int panelWidth,int panelHeight,GlassAppearance appearance,float scale = 1,bool drawPanel = true)
    {
        if(disposed||panelWidth<=0||panelHeight<=0)return;
        var captureWidth = panelWidth + Padding * 2;
        var captureHeight = panelHeight + Padding * 2;
        var changed = source.Update(hwnd, panelBrowserProcessId, x - Padding, y - Padding, captureWidth, captureHeight);
        if (changed) UpdateClip(panelWidth, panelHeight);
        if (clip is null)
        {
            panel.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
            contrastColors = null;
            lastRender = default;
            return;
        }

        if (frames is null || captureSize.Width != captureWidth || captureSize.Height != captureHeight)
            StartCapture(captureWidth, captureHeight);

        var latest = frames?.TryGetNextFrame();
        if (latest is not null)
        {
            lastFrame?.Dispose();
            lastFrame = latest;
        }
        if (lastFrame is not { } frame ||
            frame.ContentSize.Width < captureWidth || frame.ContentSize.Height < captureHeight) return;
        var render=(x,y,panelWidth,panelHeight,scale,appearance);
        var bounds = (x, y, panelWidth, panelHeight);
        var now = Environment.TickCount64;
        var readContrast = appearance.Transparency >= 45 &&
            (contrastColors is null || contrastBounds != bounds || now >= nextContrastRead);
        var draw = drawPanel && (latest is not null || changed || render != lastRender ||
            panel.Visibility != Microsoft.UI.Xaml.Visibility.Visible);
        if (!drawPanel) panel.Visibility = Microsoft.UI.Xaml.Visibility.Collapsed;
        if (!draw && !readContrast) return;

        if (draw && (swapChain is null || panelWidth != width || panelHeight != height))
            CreateOutput(panelWidth, panelHeight);
        using var bitmap=CanvasBitmap.CreateFromDirect3D11Surface(device,frame.Surface,96);
        var softness=appearance.Blur*.28f;
        blur.Source=bitmap;
        blur.BlurAmount=softness;
        offset.Source = softness > 0 ? blur : bitmap;
        ICanvasImage image = offset;
        var spread = appearance.DistortImage ? appearance.Dispersion * .12f * scale : 0;
        var refraction = appearance.DistortImage ? appearance.Refraction : 0;
        var fishEye = appearance.DistortImage ? appearance.FishEye : 0;
        var bend = refraction > 0 || fishEye > 0 ? GlisseBezel.MaximumDisplacement : 0;
        var mapSettings = (panelWidth, panelHeight, scale, refraction, fishEye);
        if (bend > 0 && (bezelMap is null || bezelSettings != mapSettings))
        {
            var map = GlisseBezel.CreateMap(device, panelWidth, panelHeight, scale, refraction, fishEye);
            scaleBezelMap.Source = map;
            scaleBezelMap.TransformMatrix = Matrix3x2.CreateScale(panelWidth / (float)map.Size.Width, panelHeight / (float)map.Size.Height);
            bezelMap?.Dispose();
            bezelMap = map;
            bezelSettings = mapSettings;
        }
        if (bend > 0)
        {
            bezel.Source = offset;
            bezel.Displacement = scaleBezelMap;
            bezel.Amount = bend * 2;
            image = bezel;
        }
        if (spread > 0)
        {
            var settings = (panelWidth, panelHeight, scale);
            if (dispersionMap is null || dispersionSettings != settings)
            {
                var map = GlisseBezel.CreateDispersionMap(device, panelWidth, panelHeight, scale);
                scaleDispersionMap.Source = map;
                scaleDispersionMap.TransformMatrix = Matrix3x2.CreateScale(panelWidth / (float)map.Size.Width, panelHeight / (float)map.Size.Height);
                dispersionMap?.Dispose();
                dispersionMap = map;
                dispersionSettings = settings;
            }
            redDispersion.Source = blueDispersion.Source = image;
            redDispersion.Displacement = blueDispersion.Displacement = scaleDispersionMap;
            redDispersion.Amount = blueDispersion.Amount = spread * 2;
            red.Source = redDispersion;
            green.Source = image;
            blue.Source = blueDispersion;
        }
        var visible = new Rect(0, 0, panelWidth, panelHeight);
        if (draw)
        {
            using (var drawing = swapChain!.CreateDrawingSession(Microsoft.UI.Colors.Transparent))
                DrawBackdrop(drawing);
            swapChain.Present(0);
            lastRender = render;
            if (panel.SwapChain is null) panel.SwapChain = swapChain;
            panel.Visibility = Microsoft.UI.Xaml.Visibility.Visible;
        }
        if (readContrast)
        {
            contrastTarget ??= new CanvasRenderTarget(device, ContrastColumns, ContrastRows, 96);
            using (var drawing = contrastTarget.CreateDrawingSession())
            {
                drawing.Clear(Microsoft.UI.Colors.Transparent);
                drawing.Transform = Matrix3x2.CreateScale((float)ContrastColumns / panelWidth, (float)ContrastRows / panelHeight);
                DrawBackdrop(drawing);
            }
            contrastColors = contrastTarget.GetPixelColors();
            contrastBounds = bounds;
            nextContrastRead = now + 350;
        }

        void DrawBackdrop(CanvasDrawingSession drawing)
        {
            using var clipped = drawing.CreateLayer(1f, clip!);
            if(spread == 0)
                drawing.DrawImage(image, visible, visible, 1, CanvasImageInterpolation.Linear);
            else
            {
                drawing.Blend=CanvasBlend.Add;
                drawing.DrawImage(red, visible, visible, 1, CanvasImageInterpolation.Linear);
                drawing.DrawImage(green, visible, visible, 1, CanvasImageInterpolation.Linear);
                drawing.DrawImage(blue, visible, visible, 1, CanvasImageInterpolation.Linear);
            }
        }

    }

    public Windows.UI.Color[]? ContrastAt(int x, int y, int width, int height) =>
        contrastBounds == (x, y, width, height) ? contrastColors : null;

    static DisplacementMapEffect CreateBezel() => new()
    {
        XChannelSelect = EffectChannelSelect.Red,
        YChannelSelect = EffectChannelSelect.Green
    };

    public static bool IsSupported => OperatingSystem.IsWindowsVersionAtLeast(10,0,19041) && GraphicsCaptureSession.IsSupported();

    void UpdateClip(int panelWidth, int panelHeight)
    {
        clip?.Dispose();
        clip = null;
        var geometry = new List<CanvasGeometry>();
        try
        {
            foreach (var rect in source.Coverage)
            {
                var inPanel = new Rect(rect.X - Padding, rect.Y - Padding, rect.Width, rect.Height);
                inPanel.Intersect(new Rect(0, 0, panelWidth, panelHeight));
                if (!inPanel.IsEmpty && inPanel.Width > 0 && inPanel.Height > 0)
                    geometry.Add(CanvasGeometry.CreateRectangle(device, inPanel));
            }
            if (geometry.Count > 0)
                clip = CanvasGeometry.CreateGroup(device, geometry.ToArray(), CanvasFilledRegionDetermination.Winding);
        }
        finally
        {
            foreach (var shape in geometry) shape.Dispose();
        }
    }

    void StartCapture(int captureWidth, int captureHeight)
    {
        lastFrame?.Dispose();
        lastFrame = null;
        session?.Dispose();
        session = null;
        frames?.Dispose();
        frames = null;
        contrastColors = null;
        var factory=ActivationFactory.Get("Windows.Graphics.Capture.GraphicsCaptureItem");
        var interop=factory.AsInterface<ICaptureItemInterop>();
        var itemId=new Guid("79C3F95B-31F7-4EC2-A464-632EF5D30760");
        Marshal.ThrowExceptionForHR(interop.CreateForWindow(source.Handle,ref itemId,out var pointer));
        GraphicsCaptureItem item;
        try { item=MarshalInspectable<GraphicsCaptureItem>.FromAbi(pointer); }
        finally { Marshal.Release(pointer); }
        captureSize = new Windows.Graphics.SizeInt32(captureWidth, captureHeight);
        lastRender=default;
        panel.Visibility=Microsoft.UI.Xaml.Visibility.Collapsed;
        frames=Direct3D11CaptureFramePool.CreateFreeThreaded(device,Format,3,captureSize);
        session=frames.CreateCaptureSession(item);
        if (OperatingSystem.IsWindowsVersionAtLeast(10,0,19041)) session.IsCursorCaptureEnabled=false;
        session.StartCapture();

    }

    void CreateOutput(int panelWidth,int panelHeight)
    {
        panel.SwapChain=null;
        swapChain?.Dispose();
        width=panelWidth;height=panelHeight;
        swapChain=new CanvasSwapChain(device,width,height,96,Format,2,CanvasAlphaMode.Premultiplied);
    }

    public void Dispose()
    {
        if(disposed)return;
        disposed=true;
        try
        {
            panel.Visibility=Microsoft.UI.Xaml.Visibility.Collapsed;
            panel.SwapChain=null;
            lastFrame?.Dispose();session?.Dispose();frames?.Dispose();swapChain?.Dispose();
            red.Dispose();green.Dispose();blue.Dispose();blur.Dispose();clip?.Dispose();
            bezel.Dispose();scaleBezelMap.Dispose();bezelMap?.Dispose();
            redDispersion.Dispose();blueDispersion.Dispose();scaleDispersionMap.Dispose();dispersionMap?.Dispose();
            offset.Dispose();
            contrastTarget?.Dispose();
        }
        finally { source.Dispose(); }
    }

    [ComImport,Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356"),InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface ICaptureItemInterop
    {
        [PreserveSig] int CreateForWindow(nint window,ref Guid iid,out nint item);
    }
}
