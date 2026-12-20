using System.Diagnostics;
using Windows.Media.Control;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using SideWidget.Remote;

namespace SideWidget.App;

sealed partial class NextMusicBridge
{
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    static extern bool IsIconic(nint handle);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    static extern int GetWindowText(nint handle, StringBuilder text, int size);

    nint playerWindow;
    GlobalSystemMediaTransportControlsSessionManager? manager;
    async Task<GlobalSystemMediaTransportControlsSession?> PlayerSession()
    {
        manager ??= await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        var sessions = manager.GetSessions().Where(s => IsSource(s.SourceAppUserModelId)).Take(2).ToArray();
        return sessions.Length == 1 ? sessions[0] : null;
    }

    async Task<bool> NativeControl(string command, Func<bool> allowed)
    {
        if (!IsIconic(playerWindow) || await PlayerSession() is not { } session) return false;
        if (!allowed()) throw new RemoteFault("Доступ к пульту отозван.");
        var operation = command switch
        {
            "play" => session.TryPlayAsync(),
            "pause" => session.TryPauseAsync(),
            "previous" => session.TrySkipPreviousAsync(),
            "next" => session.TrySkipNextAsync(),
            _ => null
        };
        if (operation is null) return false;
        if (!await operation.AsTask().WaitAsync(TimeSpan.FromSeconds(3)))
            throw new RemoteFault("Next Music отклонил команду.");
        NotifyWindowsPlayer();
        return true;
    }

    async Task UpdateNativeSample(CancellationToken token)
    {
        if (await PlayerSession() is not { } session) return;
        var meta = await session.TryGetMediaPropertiesAsync().AsTask(token).WaitAsync(TimeSpan.FromSeconds(1), token);
        var status = session.GetPlaybackInfo();
        var timeline = session.GetTimelineProperties();
        var duration = Math.Max(0, (timeline.EndTime - timeline.StartTime).TotalSeconds);
        var position = (timeline.Position - timeline.StartTime).TotalSeconds;
        var active = status.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        var rate = status.PlaybackRate ?? 1;
        if (active && timeline.LastUpdatedTime > DateTimeOffset.MinValue)
            position += Math.Max(0, (DateTimeOffset.UtcNow - timeline.LastUpdatedTime).TotalSeconds) * rate;
        observed = new RemotePlayback(LastMusicPlayer.Next, LastMusicPlayer.Next, meta.Title, meta.Artist,
            active, Math.Clamp(position, 0, duration), duration, rate, Environment.TickCount64,
            status.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Stopped);
    }

    void CheckReceipt(string nonce, byte[] key)
    {
        Playback? work;
        lock (gate) work = pending;
        if (work is not { Taken: true } || work.Result.Task.IsCompleted) return;
        var text = new StringBuilder(100);
        GetWindowText(playerWindow, text, text.Capacity);
        if (!text.ToString().StartsWith("Next Music · ", StringComparison.Ordinal)) return;
        foreach (var outcome in new[] { work.Command is null ? "playing" : "accepted", "not-ready", "not-confirmed" })
        {
            var body = Encoding.UTF8.GetBytes($"receipt:{nonce}:{work.RequestId}:{outcome}");
            var expected = "Next Music · " + Convert.ToBase64String(HMACSHA256.HashData(key, body), 0, 12);
            if (text.ToString() != expected) continue;
            lock (gate)
                if (pending == work && ReferenceEquals(expectedKey, key))
                    work.Result.TrySetResult(work.Allowed() ? outcome : "revoked");
            break;
        }
    }

    readonly SemaphoreSlim windowsSignal = new(0, 1);
    Task? windowsLoop;
    partial void NotifyWindowsPlayer()
    {
        if (windowsSignal.CurrentCount == 0) windowsSignal.Release();
    }

    partial void StartWindowsPlayer()
    {
        nativeControl = NativeControl;
        var token = lifetime.Token;
        windowsLoop ??= Task.Run(() => RunWindowsPlayer(token), token);
    }

    ValuePattern? FindPlayer()
    {
        var all = Process.GetProcessesByName("Next Music");
        try
        {
            foreach (var process in all)
            {
                if (process.MainWindowHandle == 0) continue;
                var root = AutomationElement.FromHandle(process.MainWindowHandle);
                var field = root.FindFirst(TreeScope.Descendants,
                    new PropertyCondition(AutomationElement.AutomationIdProperty, "sidewidget-next-transport"));
                if (field?.Current.Name == "SideWidget Next Music" &&
                    field.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern))
                {
                    playerWindow = process.MainWindowHandle;
                    return (ValuePattern)pattern;
                }
            }
            return null;
        }
        finally { foreach (var process in all) process.Dispose(); }
    }

    async Task RunWindowsPlayer(CancellationToken token)
    {
        ValuePattern? field = null;
        string? previous = null;
        long nextProbe = 0;
        while (!token.IsCancellationRequested)
        {
            var delay = 2000;
            try
            {
                field ??= FindPlayer();
                if (field is not null)
                {
                    var raw = field.Current.Value;
                    if (raw is { Length: > 44 and < 8192 })
                    {
                        var key = expectedKey;
                        var body = raw[44..];
                        if (CryptographicOperations.FixedTimeEquals(Convert.FromBase64String(raw[..44]),
                            HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(body))))
                        {
                            using var document = JsonDocument.Parse(body);
                            var data = document.RootElement;
                            if (data.TryGetProperty("nonce", out var nonce))
                            {
                                var age = Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - data.GetProperty("time").GetInt64());
                                var target = nonce.GetString()!;
                                var minimized = IsIconic(playerWindow);
                                if (minimized || age < 6000)
                                    AcceptPlayer(field, data, target, key, ref previous, minimized);
                                if (minimized)
                                {
                                    CheckReceipt(target, key);
                                    bool sample;
                                    lock (gate) sample = pending is null || pending.Result.Task.IsCompleted;
                                    if (sample && Interlocked.Read(ref observeUntil) > Environment.TickCount64)
                                        await UpdateNativeSample(token);
                                }
                                // Electron can suspend JS timers in the tray. Ask for a current sample
                                // via a trusted input event, without replaying a transport command.
                                bool probe;
                                lock (gate) probe = !disposed && (pending is null || age >= 6000 && !pending.Taken);
                                if (!minimized && age >= 3500 && probe && Environment.TickCount64 >= nextProbe)
                                {
                                    nextProbe = Environment.TickCount64 + 4000;
                                    field.SetValue(SignedMessage(key, target, Guid.NewGuid().ToString("N"), "read"));
                                    delay = 150;
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // The Electron document and its automation elements are replaced on navigation.
                field = null;
            }
            lock (gate)
            {
                if (pending is not null) delay = field is null ? 500 : 100;
                else if (Interlocked.Read(ref observeUntil) > Environment.TickCount64) delay = 500;
            }
            await windowsSignal.WaitAsync(delay, token);
        }
    }

    static string SignedMessage(byte[] key, string target, string requestId, string? command, bool minimized = false)
    {
        var json = JsonSerializer.Serialize(new { requestId, command, target, minimized,
            time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
        return Convert.ToBase64String(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(json))) + json;
    }

    void AcceptPlayer(ValuePattern field, JsonElement data, string nonce, byte[] key, ref string? previous, bool minimized)
    {
        string? Text(string name) => data.TryGetProperty(name, out var value) ? value.GetString() : null;
        Playback? send = null;
        lock (gate)
        {
            if (disposed || !ReferenceEquals(key, expectedKey)) return;
            lastPoll = lastFastPoll = Environment.TickCount64;
            if (pending is { Taken: true } work && Text("requestId") == work.RequestId &&
                Text("outcome") is { } outcome && (outcome is "not-ready" or "not-confirmed" ||
                outcome == (work.Command is null ? "playing" : "accepted")))
                work.Result.TrySetResult(work.Allowed() ? outcome : "revoked");
            if (pending is { Taken: false } candidate && candidate.Allowed())
            {
                candidate.Taken = true;
                send = candidate;
            }
        }
        if (send is not null)
        {
            if (send.Allowed()) field.SetValue(SignedMessage(key, nonce, send.RequestId, send.Command ?? send.TrackId, minimized));
            else send.Result.TrySetResult("revoked");
        }
        if (minimized) return;
        if (Text("title") is not { Length: > 0 } title) return;
        var artist = Text("artist") ?? "";
        observed = RemotePlayback.FromPlayer(LastMusicPlayer.Next, title, artist, data);
        if (observed?.Playing == true && Text("trackId") is { Length: > 0 and <= 20 } id &&
            id.All(char.IsAsciiDigit) && previous != id)
        {
            playing?.Invoke();
            history?.Observe(LastMusicPlayer.Next, title, artist, Origin + "/track/" + id);
            previous = id;
        }
    }
}
