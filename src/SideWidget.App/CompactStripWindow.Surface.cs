using System.ComponentModel;
using System.Runtime.InteropServices;
using SideWidget.Core;

namespace SideWidget.App;

internal sealed partial class CompactStripWindow
{
    CompactSurface? compactSurface;
    bool useLegacyPaint;

    sealed class CompactSurface : IDisposable
    {
        const int InkScale = 2;
        readonly Dib background;
        readonly Dib ink;
        readonly Dib spectrum;
        readonly int[] pixels;
        readonly int[] mask;
        readonly int[] spectrumPixels;

        public int Width { get; }
        public int Height { get; }
        public nint Background => background.Dc;
        public nint Ink => ink.Dc;
        public nint Spectrum => spectrum.Dc;

        public CompactSurface(int width, int height)
        {
            Width = width;
            Height = height;
            pixels = new int[width * height];
            mask = new int[width * height * InkScale * InkScale];
            spectrumPixels = new int[width * height];
            background = new Dib(width, height);
            try
            {
                ink = new Dib(width * InkScale, height * InkScale);
                spectrum = new Dib(width, height);
                SetMapMode(ink.Dc, 8); // MM_ANISOTROPIC
                SetWindowExtEx(ink.Dc, width, height, 0);
                SetViewportExtEx(ink.Dc, width * InkScale, height * InkScale, 0);
            }
            catch
            {
                ink?.Dispose();
                background.Dispose();
                throw;
            }
        }

        public void ClearInk() => PatBlt(Ink, 0, 0, Width, Height, 0x00000042); // BLACKNESS
        public void ClearSpectrum() => PatBlt(Spectrum, 0, 0, Width, Height, 0x00000042);

        public bool Present(nint window, uint foreground, byte backgroundAlpha, byte spectrumOpacity)
        {
            GdiFlush();
            Marshal.Copy(background.Bits, pixels, 0, pixels.Length);
            Marshal.Copy(ink.Bits, mask, 0, mask.Length);
            if (spectrumOpacity > 0) Marshal.Copy(spectrum.Bits, spectrumPixels, 0, spectrumPixels.Length);
            var stride = Width * InkScale;
            for (int y = 0, index = 0; y < Height; y++)
            {
                for (var x = 0; x < Width; x++, index++)
                {
                    var offset = y * InkScale * stride + x * InkScale;
                    var coverage = ((mask[offset] & 255) + (mask[offset + 1] & 255)
                        + (mask[offset + stride] & 255) + (mask[offset + stride + 1] & 255) + 2) / 4;
                    var spectrumPixel = spectrumOpacity > 0 ? spectrumPixels[index] & 0xFFFFFF : 0;
                    // The spectrum gradient never paints black, so zero marks pixels outside its shape.
                    var spectrumCoverage = spectrumPixel == 0 ? 0 : spectrumOpacity;
                    var spectrumOver = spectrumCoverage * (255 - coverage) / 255;
                    var under = backgroundAlpha * (255 - coverage - spectrumOver) / 255;
                    var basePixel = pixels[index];
                    var blue = ((basePixel & 255) * under + (spectrumPixel & 255) * spectrumOver + (int)(foreground >> 16 & 255) * coverage + 127) / 255;
                    var green = ((basePixel >> 8 & 255) * under + (spectrumPixel >> 8 & 255) * spectrumOver + (int)(foreground >> 8 & 255) * coverage + 127) / 255;
                    var red = ((basePixel >> 16 & 255) * under + (spectrumPixel >> 16 & 255) * spectrumOver + (int)(foreground & 255) * coverage + 127) / 255;
                    pixels[index] = (coverage + spectrumOver + under) << 24 | red << 16 | green << 8 | blue;
                }
            }
            Marshal.Copy(pixels, 0, background.Bits, pixels.Length);
            var origin = new Native.Point();
            var size = new Native.Point { X = Width, Y = Height };
            var blend = new BlendFunction { ConstantAlpha = 255, AlphaFormat = 1 };
            return UpdateLayeredWindow(window, 0, 0, ref size, Background, ref origin, 0, ref blend, 2);
        }

        public void Dispose()
        {
            spectrum.Dispose();
            ink.Dispose();
            background.Dispose();
        }

        sealed class Dib : IDisposable
        {
            public nint Dc { get; }
            public nint Bits { get; }
            readonly nint bitmap;
            readonly nint original;

            public Dib(int width, int height)
            {
                Dc = CreateCompatibleDC(0);
                if (Dc == 0) throw new Win32Exception();
                var info = new BitmapInfo
                {
                    Size = (uint)Marshal.SizeOf<BitmapInfo>(), Width = width, Height = -height,
                    Planes = 1, BitCount = 32
                };
                bitmap = CreateDIBSection(Dc, ref info, 0, out var bits, 0, 0);
                if (bitmap == 0)
                {
                    DeleteDC(Dc);
                    throw new Win32Exception();
                }
                Bits = bits;
                original = SelectObject(Dc, bitmap);
            }

            public void Dispose()
            {
                SelectObject(Dc, original);
                DeleteObject(bitmap);
                DeleteDC(Dc);
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        struct BitmapInfo
        {
            public uint Size;
            public int Width, Height;
            public ushort Planes, BitCount;
            public uint Compression, SizeImage;
            public int XPixelsPerMeter, YPixelsPerMeter;
            public uint ColorsUsed, ColorsImportant;
        }

        [StructLayout(LayoutKind.Sequential)]
        struct BlendFunction { public byte Operation, Flags, ConstantAlpha, AlphaFormat; }

        [DllImport("gdi32.dll")] static extern nint CreateCompatibleDC(nint dc);
        [DllImport("gdi32.dll")] static extern bool DeleteDC(nint dc);
        [DllImport("gdi32.dll")] static extern bool GdiFlush();
        [DllImport("gdi32.dll")] static extern nint CreateDIBSection(nint dc, ref BitmapInfo info, uint usage, out nint bits, nint section, uint offset);
        [DllImport("gdi32.dll")] static extern bool PatBlt(nint dc, int x, int y, int width, int height, uint operation);
        [DllImport("gdi32.dll")] static extern int SetMapMode(nint dc, int mode);
        [DllImport("gdi32.dll")] static extern bool SetWindowExtEx(nint dc, int x, int y, nint previous);
        [DllImport("gdi32.dll")] static extern bool SetViewportExtEx(nint dc, int x, int y, nint previous);
        [DllImport("user32.dll")] static extern bool UpdateLayeredWindow(nint hwnd, nint screen, nint destination, ref Native.Point size,
            nint source, ref Native.Point origin, uint colorKey, ref BlendFunction blend, uint flags);
    }
}
