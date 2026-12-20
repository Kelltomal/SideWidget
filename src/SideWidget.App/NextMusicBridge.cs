using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using SideWidget.Remote;

namespace SideWidget.App;

sealed partial class NextMusicBridge(string? keyPath = null, int port = 47832, MusicHistory? history = null, Action? playing = null) : IDisposable
{
    const string Origin = "https://music.yandex.ru";
    const string KeyHeader = "X-SideWidget-Next-Music";
    static string DefaultKeyPath => NextMusicSetup.Default.KeyPath;

    readonly object gate = new();
    readonly CancellationTokenSource lifetime = new();
    Task<WebApplication>? server;
    volatile byte[] expectedKey = [];
    long lastPoll, lastRejected;
    Playback? pending;
    volatile RemotePlayback? observed;
    long observeUntil, lastFastPoll;
    TaskCompletionSource changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    Func<string, Func<bool>, Task<bool>>? nativeControl = null;
    partial void StartWindowsPlayer();
    partial void NotifyWindowsPlayer();

    void Wake()
    {
        NotifyWindowsPlayer();
        if (!changed.Task.IsCompleted) changed.TrySetResult();
    }

    public RemotePlayback? ReadPlayback()
    {
        var now = Environment.TickCount64;
        if (Interlocked.Exchange(ref observeUntil, now + 2500) <= now) lock (gate) Wake();
        return observed is { } sample && now - sample.Timestamp < 2500 ? sample : null;
    }
    bool disposed;

    sealed record Playback(string RequestId, string? TrackId, Func<bool> Allowed, string? Command = null)
    {
        public readonly TaskCompletionSource<string> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Taken;
    }

    public static bool Installed => NextMusicSetup.Default.Installed;

    public static bool IsSource(string? source) => MusicRoom.IsNextMusic(source);

    string? ReadKey()
    {
        try { return NextMusicSetup.ReadKey(keyPath ?? DefaultKeyPath); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    // Called under gate. Keep the same identity across Play calls so an
    // authenticated poll in flight is still valid when the command arrives.
    void SetKey(string key)
    {
        var bytes = Encoding.ASCII.GetBytes(key);
        if (expectedKey.AsSpan().SequenceEqual(bytes)) return;
        expectedKey = bytes;
        lastFastPoll = lastPoll = lastRejected = 0;
        observed = null;
    }

    string ConnectionState()
    {
        lock (gate)
        {
            var now = Environment.TickCount64;
            if (lastPoll != 0 && now - lastPoll < 6000) return "connected";
            if (lastRejected != 0 && now - lastRejected < 12000) return "key-rejected";
            return lastPoll == 0 ? "waiting" : "disconnected";
        }
    }

    // Receive tracks started directly in Next Music as soon as the add-on is connected.
    public void Listen()
    {
        if (history is null || keyPath is null && !Installed || ReadKey() is not { } key) return;
        lock (gate)
        {
            if (disposed || pending is not null) return;
            SetKey(key);
            if (server is not { IsFaulted: false, IsCanceled: false }) server = Start(lifetime.Token);
        }
    }

    public bool CanControl
    {
        get { lock (gate) return !disposed && lastFastPoll != 0 && Environment.TickCount64 - lastFastPoll < 6000; }
    }

    public async Task<bool> Control(string command, Func<bool> allowed)
    {
        if (command is not ("play" or "pause" or "previous" or "next")) return false;
        if (nativeControl is { } control && await control(command, allowed)) return true;
        var request = new Playback(Guid.NewGuid().ToString("N"), null, allowed, command);
        lock (gate)
        {
            if (!CanControl) return false;
            if (!allowed()) throw new InvalidOperationException("Playback access revoked.");
            if (pending != null) throw new InvalidOperationException("Next Music is busy.");
            pending = request;
            Wake();
        }
        try
        {
            var outcome = await request.Result.Task.WaitAsync(TimeSpan.FromSeconds(4));
            if (outcome != "accepted") throw new InvalidOperationException("Next Music rejected the command.");
            return true;
        }
        catch (TimeoutException)
        {
            // Windows may only retry if no player claimed this command.
            lock (gate)
            {
                if (request.Taken) throw new InvalidOperationException("Next Music did not confirm the command.");
                pending = null;
                return false;
            }
        }
        finally { lock (gate) if (pending == request) pending = null; }
    }

    public async Task Play(string normalizedUrl, Func<bool> allowed)
    {
        // The user can repair the add-on while the loopback server is running.
        var key = ReadKey();
        if (key is null || keyPath is null && NextMusicSetup.Default.StandardInstall && !Installed)
            throw new RemoteFault("Подключите дополнение SideWidget к Next Music на ПК-хосте.");

        var request = new Playback(Guid.NewGuid().ToString("N"), normalizedUrl[(normalizedUrl.LastIndexOf('/') + 1)..], allowed);
        Task<WebApplication> starting;
        CancellationToken token;
        lock (gate)
        {
            if (disposed || !allowed()) throw new RemoteFault("Доступ к пульту отозван или пульт выключен.");
            if (pending is not null) throw new RemoteFault("Предыдущий трек ещё запускается.");
            SetKey(key);
            pending = request;
            Wake();
            token = lifetime.Token;
            if (server is not { IsFaulted: false, IsCanceled: false }) server = Start(token);
            starting = server;
        }

        try
        {
            await starting;
            if (keyPath is null) NextMusicSetup.Default.StartIfNeeded(allowed);
            var deadline = Environment.TickCount64 + 30000;
            while (!request.Result.Task.IsCompleted)
            {
                if (!allowed()) throw new RemoteFault("Доступ к пульту отозван или пульт выключен.");
                if (Environment.TickCount64 >= deadline) throw new TimeoutException();
                await Task.WhenAny(request.Result.Task, Task.Delay(250, token));
                token.ThrowIfCancellationRequested();
            }
            var outcome = await request.Result.Task;
            switch (outcome)
            {
                case "playing": return;
                case "revoked": throw new RemoteFault("Доступ к пульту отозван или пульт выключен.");
                case "not-ready": throw new RemoteFault("Next Music ещё не подготовил очередь. Включите любой трек в Next Music и повторите.");
                default: throw new RemoteFault("Next Music не подтвердил воспроизведение выбранного трека.");
            }
        }
        catch (TimeoutException)
        {
            bool taken;
            lock (gate) taken = request.Taken;
            if (taken) throw new RemoteFault("Next Music не подтвердил воспроизведение выбранного трека.");
            throw new RemoteFault(ConnectionState() switch
            {
                "key-rejected" => "Ключ дополнения Next Music не подходит. На ПК с музыкой обновите дополнение в SideWidget и перезапустите Next Music через выход из трея.",
                "disconnected" => "Дополнение Next Music перестало запрашивать треки. На ПК с музыкой выйдите из Next Music через трей и откройте его снова.",
                _ => "Next Music не запрашивает треки. На ПК с музыкой включите дополнения, подключите Next Music в SideWidget и перезапустите плеер через выход из трея."
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw new RemoteFault("Доступ к пульту отозван или пульт выключен.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new RemoteFault("Локальный канал Next Music недоступен. Проверьте подключение дополнения и порт 47832.");
        }
        finally
        {
            lock (gate) if (ReferenceEquals(pending, request)) pending = null;
        }
    }

    async Task<WebApplication> Start(CancellationToken token)
    {
        if (keyPath is null) StartWindowsPlayer();
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 4096;
            options.Limits.MaxConcurrentConnections = 8;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
            options.Listen(IPAddress.Loopback, port);
        });
        var host = builder.Build();
        host.Run(Handle);
        try { await host.StartAsync(token); return host; }
        catch { await host.DisposeAsync(); throw; }
    }

    async Task Handle(HttpContext context)
    {
        var request = context.Request;
        var response = context.Response;
        var origin = request.Headers.Origin.ToString();
        if (request.Host.Host != "127.0.0.1" || request.Host.Port != port ||
            origin.Length != 0 && origin != Origin)
        {
            response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        if (origin == Origin) response.Headers.AccessControlAllowOrigin = Origin;
        response.Headers.CacheControl = "no-store";
        if (HttpMethods.IsOptions(request.Method))
        {
            if (origin != Origin)
            {
                response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }

            response.Headers.AccessControlAllowHeaders = KeyHeader + ", Content-Type";
            response.Headers.AccessControlAllowMethods = "GET, POST";
            response.Headers["Access-Control-Allow-Private-Network"] = "true";
            response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        var supplied = request.Headers[KeyHeader].ToString();
        var expected = expectedKey;
        var poll = HttpMethods.IsGet(request.Method) && request.Path == "/next";
        if (supplied.Length != 64 || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(supplied), expected))
        {
            if (poll && supplied.Length == 64 && supplied.All(Uri.IsHexDigit))
                lock (gate) if (ReferenceEquals(expected, expectedKey)) lastRejected = Environment.TickCount64;
            response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        if (HttpMethods.IsGet(request.Method) && request.Path == "/status")
        {
            await response.WriteAsJsonAsync(new { state = ConnectionState() }, context.RequestAborted);
            return;
        }

        if (poll)
        {
            var fast = request.Headers.Accept.ToString() == "application/vnd.sidewidget.next-v2+json";
            if (fast)
            {
                Task signal;
                lock (gate)
                {
                    if (!ReferenceEquals(expected, expectedKey) || disposed) { response.StatusCode = 403; return; }
                    lastFastPoll = lastPoll = Environment.TickCount64;
                    if (changed.Task.IsCompleted) changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    signal = pending is { Taken: false } ? Task.CompletedTask : changed.Task;
                }
                var wait = Interlocked.Read(ref observeUntil) > Environment.TickCount64 ? 500 : 4000;
                try { await signal.WaitAsync(TimeSpan.FromMilliseconds(wait), context.RequestAborted); }
                catch (TimeoutException) { }
                context.RequestAborted.ThrowIfCancellationRequested();
            }
            Playback? work;
            lock (gate)
            {
                if (!ReferenceEquals(expected, expectedKey)) { response.StatusCode = StatusCodes.Status403Forbidden; return; }
                lastPoll = Environment.TickCount64;
                lastRejected = 0;
                work = pending is { Taken: false } candidate &&
                    (fast || candidate.Command is null) && candidate.Allowed() ? candidate : null;
                if (work is not null) work.Taken = true;
            }
            if (work?.Command is not null) await response.WriteAsJsonAsync(new { work.RequestId, work.Command, fast }, context.RequestAborted);
            else if (work is not null) await response.WriteAsJsonAsync(new { work.RequestId, work.TrackId, fast }, context.RequestAborted);
            else if (Interlocked.Read(ref observeUntil) > Environment.TickCount64)
                await response.WriteAsJsonAsync(new { observe = true, fast }, context.RequestAborted);
            else if (fast) await response.WriteAsJsonAsync(new { idle = true }, context.RequestAborted);
            else response.StatusCode = StatusCodes.Status204NoContent;
            return;
        }

        if (HttpMethods.IsPost(request.Method) && (request.Path == "/result" || request.Path == "/playing") && request.HasJsonContentType())
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                using var data = await JsonDocument.ParseAsync(request.Body, new JsonDocumentOptions { MaxDepth = 2 }, timeout.Token);
                var result = data.RootElement;
                if (request.Path == "/playing")
                {
                    string? Field(string name) => result.ValueKind == JsonValueKind.Object && result.TryGetProperty(name, out var value)
                        && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
                    var track = Field("trackId");
                    var title = Field("title");
                    var artist = Field("artist") ?? "";
                    if (track is not { Length: > 0 and <= 20 } || !track.All(char.IsAsciiDigit) ||
                        string.IsNullOrWhiteSpace(title) || title.Length > 240 || artist.Length > 240)
                    {
                        response.StatusCode = StatusCodes.Status400BadRequest;
                        return;
                    }
                    if (!ReferenceEquals(expected, expectedKey)) { response.StatusCode = StatusCodes.Status403Forbidden; return; }
                    var sample = RemotePlayback.FromPlayer(LastMusicPlayer.Next, title, artist, result);
                    if (sample is not null) observed = sample;
                    if (sample?.Playing != false)
                    {
                        playing?.Invoke();
                        history?.Observe(LastMusicPlayer.Next, title, artist, Origin + "/track/" + track);
                    }
                    response.StatusCode = StatusCodes.Status204NoContent;
                    return;
                }
                if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("requestId", out var id) ||
                    id.ValueKind != JsonValueKind.String || !result.TryGetProperty("outcome", out var outcomeElement) ||
                    outcomeElement.ValueKind != JsonValueKind.String ||
                    outcomeElement.GetString() is not ("accepted" or "playing" or "not-ready" or "not-confirmed"))
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }

                bool matched;
                lock (gate)
                    matched = ReferenceEquals(expected, expectedKey) && pending is { Taken: true } work && work.RequestId == id.GetString() &&
                        (work.Command is null ? outcomeElement.GetString() != "accepted" : outcomeElement.GetString() != "playing") &&
                        work.Result.TrySetResult(work.Allowed() ? outcomeElement.GetString()! : "revoked");
                response.StatusCode = matched ? StatusCodes.Status204NoContent : StatusCodes.Status404NotFound;
            }
            catch (Exception error) when (error is JsonException or OperationCanceledException or BadHttpRequestException)
            {
                response.StatusCode = StatusCodes.Status400BadRequest;
            }
            return;
        }

        response.StatusCode = StatusCodes.Status404NotFound;
    }

    public void Dispose()
    {
        Task<WebApplication>? stop;
        lock (gate)
        {
            if (disposed) return;
            disposed = true;
            Wake();
            pending?.Result.TrySetResult("revoked");
            lifetime.Cancel();
            stop = server;
        }
        _ = Stop(stop);
    }

    async Task Stop(Task<WebApplication>? stop)
    {
        try
        {
            if (stop is not null) await (await stop).DisposeAsync();
        }
        catch (Exception error) when (error is not OutOfMemoryException) { }
        finally { lifetime.Dispose(); }
    }
}
