using System.Diagnostics;
using System.Runtime.InteropServices;
using SideWidget.Remote;
using Windows.Globalization;
using Windows.Graphics.Imaging;
using Windows.Media.Control;
using Windows.Media.Ocr;
using Windows.Security.Cryptography;

namespace SideWidget.App;

static class YandexDesktopPlayer
{
    const string PlayButtonMissing = "Не удалось нажать «Слушать» в приложении Яндекс Музыки.";
    const string PlaybackNotConfirmed = "Яндекс Музыка не подтвердила запуск выбранного трека.";

    public static async Task Play(string application, Uri trackAddress, Func<Uri, bool> open, Func<bool> allowed, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var deadline = timeout.Token;
        var clicked = false;
        try
        {
            var ocr = OcrEngine.TryCreateFromLanguage(new Language("ru")) ?? OcrEngine.TryCreateFromUserProfileLanguages();
            if (ocr is null) throw new RemoteFault(PlayButtonMissing);
            // Close any previously opened track sheet before requesting a fresh one.
            if (!open(new Uri("yandexmusic://home/main")))
                throw new RemoteFault(PlayButtonMissing);
            await Task.Delay(400, deadline);
            await FindSheet(expectTrack: false);
            if (!open(trackAddress)) throw new RemoteFault(PlayButtonMissing);
            await Task.Delay(250, deadline);
            var (window, caption, button) = await FindSheet(expectTrack: true);
            var player = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(deadline);
            if (await IsPlaying(player, caption, deadline)) return;
            CheckAllowed(allowed);
            if (GetAppTitle(window, application) != caption || !Click(window, button))
                throw new RemoteFault(PlayButtonMissing);
            clicked = true;
            while (!await IsPlaying(player, caption, deadline))
            {
                CheckAllowed(allowed);
                await Task.Delay(200, deadline);
            }

            async Task<(nint Window, string Caption, Native.Point Button)> FindSheet(bool expectTrack)
            {
                while (true)
                {
                    CheckAllowed(allowed);
                    var target = FindAppWindow(application);
                    if (GetAppTitle(target, application) is { Length: > 0 } title &&
                        GetClientRect(target, out var bounds))
                    {
                        int width = bounds.Right, height = bounds.Bottom;
                        if (width > 0 && height > 0 && width <= OcrEngine.MaxImageDimension && height <= OcrEngine.MaxImageDimension)
                        {
                            using var bitmap = Capture(target, width, height);
                            if (bitmap is not null)
                            {
                                var result = await ocr.RecognizeAsync(bitmap).AsTask(deadline);
                                if (GetAppTitle(target, application) == title && GetClientRect(target, out var latest) && latest.Equals(bounds))
                                {
                                    var action = FindTrackButton(result, title, width, height);
                                    if (expectTrack && action is { } point) return (target, title, point);
                                    if (!expectTrack && action is null && result.Lines.Count >= 3) return (target, title, default);
                                }
                            }
                        }
                    }
                    await Task.Delay(250, deadline);
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new RemoteFault(clicked ? PlaybackNotConfirmed : PlayButtonMissing);
        }
        catch (COMException)
        {
            throw new RemoteFault(PlaybackNotConfirmed);
        }
    }

    static void CheckAllowed(Func<bool> allowed)
    {
        if (!allowed()) throw new RemoteFault("Доступ к пульту отозван или пульт выключен.");
    }

    static nint FindAppWindow(string application)
    {
        var foreground = Native.GetForegroundWindow();
        if (GetAppTitle(foreground, application) is not null) return foreground;
        var candidates = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(application));
        try
        {
            foreach (var candidate in candidates)
            {
                var window = candidate.MainWindowHandle;
                if (GetAppTitle(window, application) is not null) return window;
            }
            return 0;
        }
        finally { foreach (var candidate in candidates) candidate.Dispose(); }
    }

    static string? GetAppTitle(nint window, string application)
    {
        if (window == 0 || Native.IsIconic(window)) return null;
        Native.GetWindowThreadProcessId(window, out var pid);
        try
        {
            using var process = Process.GetProcessById((int)pid);
            if (process.MainWindowHandle != window || !string.Equals(process.MainModule?.FileName, application, StringComparison.OrdinalIgnoreCase))
                return null;
            return process.MainWindowTitle;
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    static Native.Point? FindTrackButton(OcrResult result, string title, int width, int height)
    {
        var actions = result.Lines.SelectMany(line => line.Words)
            .Where(word => (word.Text is "Слушать" or "Listen" or "Play") &&
                word.BoundingRect.X >= width / 2 && word.BoundingRect.Y <= height / 2);
        Native.Point? match = null;
        foreach (var action in actions)
        {
            var box = action.BoundingRect;
            var heading = result.Lines.Any(line =>
                line.Words[0].BoundingRect.X >= width / 2 &&
                box.X - line.Words[0].BoundingRect.X is >= 0 and <= 100 &&
                box.Y - line.Words[0].BoundingRect.Bottom is >= 30 and <= 180 &&
                MatchesHeading(title, line.Text, result.Lines
                    .Where(artist => Math.Abs(artist.Words[0].BoundingRect.X - line.Words[0].BoundingRect.X) <= 16 &&
                        artist.Words[0].BoundingRect.Y > line.Words[0].BoundingRect.Y &&
                        artist.Words[0].BoundingRect.Bottom < box.Y)
                    .OrderByDescending(artist => artist.Words[0].BoundingRect.Bottom)
                    .FirstOrDefault()?.Text));
            if (!heading) continue;
            if (match is not null) return null;
            match = new Native.Point { X = (int)(box.X + box.Width / 2), Y = (int)(box.Y + box.Height / 2) };
        }
        return match;
    }

    static bool MatchesHeading(string caption, string heading, string? artist)
    {
        if (caption.StartsWith(heading + " ", StringComparison.OrdinalIgnoreCase)) return true;

        // The card can show the remix/featured credits after the base title. The window caption omits them.
        const string suffix = " слушать онлайн на Яндекс Музыке";
        if (string.IsNullOrWhiteSpace(artist) || !caption.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            return false;
        var identity = LettersAndDigits(caption[..^suffix.Length]);
        var artistKey = LettersAndDigits(artist);
        if (artistKey.Length == 0 || identity.Length <= artistKey.Length ||
            !identity.EndsWith(artistKey, StringComparison.OrdinalIgnoreCase))
            return false;
        var titleKey = identity[..^artistKey.Length];
        for (var index = heading.IndexOf(' '); index >= 0; index = heading.IndexOf(' ', index + 1))
        {
            var prefix = LettersAndDigits(heading[..index]);
            if (string.Equals(prefix, titleKey, StringComparison.OrdinalIgnoreCase)) return true;
            if (prefix.Length >= titleKey.Length) break;
        }
        return string.Equals(LettersAndDigits(heading), titleKey, StringComparison.OrdinalIgnoreCase);
    }

    static string LettersAndDigits(string value) => string.Concat(value.Where(char.IsLetterOrDigit));

    static async Task<bool> IsPlaying(GlobalSystemMediaTransportControlsSessionManager manager, string caption, CancellationToken token)
    {
        foreach (var session in manager.GetSessions())
        {
            if (!string.Equals(session.SourceAppUserModelId, YandexMusicBridge.DesktopSource, StringComparison.OrdinalIgnoreCase) ||
                session.GetPlaybackInfo().PlaybackStatus != GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing) continue;
            var track = await session.TryGetMediaPropertiesAsync().AsTask(token);
            if (!string.IsNullOrWhiteSpace(track.Title) && !string.IsNullOrWhiteSpace(track.Artist) &&
                caption.StartsWith(track.Title + " " + track.Artist + " ", StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    static bool Click(nint window, Native.Point point)
    {
        if (Native.GetForegroundWindow() != window && !Native.SetForegroundWindow(window))
        {
            nint position = (point.Y << 16) | (point.X & 0xffff);
            return PostMessage(window, 0x0200, 0, position) && PostMessage(window, 0x0201, 1, position) &&
                PostMessage(window, 0x0202, 0, position);
        }
        if (Native.GetForegroundWindow() != window || !ClientToScreen(window, ref point) ||
            GetAncestor(WindowFromPoint(point), 2) != window || !Native.GetCursorPos(out var cursor)) return false;
        int left = Native.GetSystemMetrics(76), top = Native.GetSystemMetrics(77);
        int width = Native.GetSystemMetrics(78), height = Native.GetSystemMetrics(79);
        if (width <= 0 || height <= 0) return false;
        MouseInput At(Native.Point position, uint button) => new()
        {
            X = (int)Math.Clamp(((long)(position.X - left) * 65536 + width - 1) / width, 0, 65535),
            Y = (int)Math.Clamp(((long)(position.Y - top) * 65536 + height - 1) / height, 0, 65535),
            Flags = 0xC001u | button
        };
        return SendInput(3, [At(point, 2), At(point, 4), At(cursor, 0)], Marshal.SizeOf<MouseInput>()) == 3;
    }

    static SoftwareBitmap? Capture(nint window, int width, int height)
    {
        var screen = GetDC(0);
        if (screen == 0) return null;
        var memory = CreateCompatibleDC(screen);
        nint bitmap = 0, previous = 0;
        try
        {
            if (memory == 0) return null;
            var info = new BitmapInfo { Size = 40, Width = width, Height = -height, Planes = 1, Bits = 32 };
            bitmap = CreateDIBSection(memory, ref info, 0, out var pixels, 0, 0);
            if (bitmap == 0 || pixels == 0) return null;
            previous = SelectObject(memory, bitmap);
            if (previous == 0 || !PrintWindow(window, memory, 3)) return null;
            var bytes = new byte[width * height * 4];
            Marshal.Copy(pixels, bytes, 0, bytes.Length);
            return SoftwareBitmap.CreateCopyFromBuffer(CryptographicBuffer.CreateFromByteArray(bytes),
                BitmapPixelFormat.Bgra8, width, height, BitmapAlphaMode.Ignore);
        }
        finally
        {
            if (previous != 0) SelectObject(memory, previous);
            if (bitmap != 0) DeleteObject(bitmap);
            if (memory != 0) DeleteDC(memory);
            ReleaseDC(0, screen);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct BitmapInfo
    {
        public int Size, Width, Height;
        public ushort Planes, Bits;
        public int Compression, ImageSize, XPixelsPerMeter, YPixelsPerMeter, ColorsUsed, ImportantColors;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct MouseInput
    {
        public uint Type;
        public int X, Y;
        public uint Data, Flags, Time;
        public nuint Extra;
    }

    [DllImport("user32.dll")] static extern nint GetDC(nint window);
    [DllImport("user32.dll")] static extern int ReleaseDC(nint window, nint dc);
    [DllImport("user32.dll")] static extern bool GetClientRect(nint window, out Native.Rect rect);
    [DllImport("user32.dll")] static extern bool PrintWindow(nint window, nint dc, uint flags);
    [DllImport("user32.dll")] static extern bool ClientToScreen(nint window, ref Native.Point point);
    [DllImport("user32.dll")] static extern nint WindowFromPoint(Native.Point point);
    [DllImport("user32.dll")] static extern nint GetAncestor(nint window, uint flags);
    [DllImport("user32.dll", EntryPoint = "PostMessageW")] static extern bool PostMessage(nint window, uint message, nuint wParam, nint lParam);
    [DllImport("user32.dll")] static extern uint SendInput(uint count, [In] MouseInput[] inputs, int size);
    [DllImport("gdi32.dll")] static extern nint CreateCompatibleDC(nint dc);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(nint dc);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(nint handle);
    [DllImport("gdi32.dll")] static extern nint SelectObject(nint dc, nint handle);
    [DllImport("gdi32.dll")] static extern nint CreateDIBSection(nint dc, ref BitmapInfo info, uint usage, out nint pixels, nint section, uint offset);
}
