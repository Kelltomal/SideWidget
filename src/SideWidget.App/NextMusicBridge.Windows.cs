using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Automation;
using SideWidget.Remote;

namespace SideWidget.App;

sealed partial class NextMusicBridge
{
    readonly SemaphoreSlim windowsSignal = new(0, 1);
    Task? windowsLoop;
    partial void NotifyWindowsPlayer()
    {
        if (windowsSignal.CurrentCount == 0) windowsSignal.Release();
    }

    partial void StartWindowsPlayer()
    {
        var token = lifetime.Token;
        windowsLoop ??= Task.Run(() => RunWindowsPlayer(token), token);
    }

    static ValuePattern? FindPlayer()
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
                    field.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern)) return (ValuePattern)pattern;
            }
            return null;
        }
        finally { foreach (var process in all) process.Dispose(); }
    }

    async Task RunWindowsPlayer(CancellationToken token)
    {
        ValuePattern? field = null;
        string? previous = null;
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
                            if (data.TryGetProperty("nonce", out var nonce) &&
                                Math.Abs(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - data.GetProperty("time").GetInt64()) < 6000)
                            {
                                AcceptPlayer(field, data, nonce.GetString()!, key, ref previous);
                            }
                            else if (data.TryGetProperty("nonce", out _)) field = null;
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

    void AcceptPlayer(ValuePattern field, JsonElement data, string nonce, byte[] key, ref string? previous)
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
            var json = JsonSerializer.Serialize(new { requestId = send.RequestId, command = send.Command ?? send.TrackId,
                target = nonce, time = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() });
            var mac = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(json));
            if (send.Allowed()) field.SetValue(Convert.ToBase64String(mac) + json);
            else send.Result.TrySetResult("revoked");
        }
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
