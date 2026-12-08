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

sealed class NextMusicBridge(string? keyPath = null, int port = 47832) : IDisposable
{
    const string Origin = "https://music.yandex.ru";
    const string KeyHeader = "X-SideWidget-Next-Music";
    static readonly string DefaultKeyPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "SideWidget", "NextMusic", "bridge.key");

    readonly object gate = new();
    readonly CancellationTokenSource lifetime = new();
    Task<WebApplication>? server;
    Playback? pending;
    bool disposed;

    sealed record Playback(string RequestId, string TrackId, Func<bool> Allowed)
    {
        public readonly TaskCompletionSource<string> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Taken;
    }

    public static bool Installed => File.Exists(DefaultKeyPath);

    public static bool IsSource(string? source)
    {
        if (string.IsNullOrEmpty(source)) return false;
        int delimiter = source.LastIndexOf(':');
        if (delimiter > 0 && Guid.TryParseExact(source.AsSpan(delimiter + 1), "N", out _))
            source = source[..delimiter];

        return source.Equals("com.nextmusic.client", StringComparison.OrdinalIgnoreCase) ||
            source.Equals("Next Music.exe", StringComparison.OrdinalIgnoreCase) ||
            source.Equals("Next Music", StringComparison.OrdinalIgnoreCase) ||
            source.Equals("next-music", StringComparison.OrdinalIgnoreCase);
    }

    public async Task Play(string normalizedUrl, Func<bool> allowed)
    {
        if (!File.Exists(keyPath ?? DefaultKeyPath))
            throw new RemoteFault("Подключите дополнение SideWidget к Next Music на ПК-хосте.");

        var request = new Playback(Guid.NewGuid().ToString("N"), normalizedUrl[(normalizedUrl.LastIndexOf('/') + 1)..], allowed);
        Task<WebApplication> starting;
        CancellationToken token;
        lock (gate)
        {
            if (disposed || !allowed()) throw new RemoteFault("Доступ к пульту отозван или пульт выключен.");
            if (pending is not null) throw new RemoteFault("Предыдущий трек ещё запускается.");
            pending = request;
            token = lifetime.Token;
            if (server is not { IsFaulted: false, IsCanceled: false }) server = Start(token);
            starting = server;
        }

        try
        {
            await starting;
            var outcome = await request.Result.Task.WaitAsync(TimeSpan.FromSeconds(15), token);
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
            throw new RemoteFault(taken ? "Next Music не подтвердил воспроизведение выбранного трека."
                : "Дополнение SideWidget не ответило. Проверьте, что Next Music запущен и дополнение загружено.");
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
        var key = (await File.ReadAllTextAsync(keyPath ?? DefaultKeyPath, token)).Trim();
        if (key.Length != 64 || !key.All(Uri.IsHexDigit)) throw new IOException("Invalid Next Music bridge key.");
        var expected = Encoding.ASCII.GetBytes(key);
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { Args = [] });
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options =>
        {
            options.AddServerHeader = false;
            options.Limits.MaxRequestBodySize = 512;
            options.Limits.MaxConcurrentConnections = 8;
            options.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
            options.Listen(IPAddress.Loopback, port);
        });
        var host = builder.Build();
        host.Run(context => Handle(context, expected));
        try { await host.StartAsync(token); return host; }
        catch { await host.DisposeAsync(); throw; }
    }

    async Task Handle(HttpContext context, byte[] expected)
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
        if (supplied.Length != expected.Length || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(supplied), expected))
        {
            response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        if (HttpMethods.IsGet(request.Method) && request.Path == "/next")
        {
            Playback? work;
            lock (gate)
            {
                work = pending is { Taken: false } candidate && candidate.Allowed() ? candidate : null;
                if (work is not null) work.Taken = true;
            }
            if (work is null) response.StatusCode = StatusCodes.Status204NoContent;
            else await response.WriteAsJsonAsync(new { work.RequestId, work.TrackId }, context.RequestAborted);
            return;
        }

        if (HttpMethods.IsPost(request.Method) && request.Path == "/result" && request.HasJsonContentType())
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                using var data = await JsonDocument.ParseAsync(request.Body, new JsonDocumentOptions { MaxDepth = 2 }, timeout.Token);
                var result = data.RootElement;
                if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("requestId", out var id) ||
                    id.ValueKind != JsonValueKind.String || !result.TryGetProperty("outcome", out var outcomeElement) ||
                    outcomeElement.ValueKind != JsonValueKind.String ||
                    outcomeElement.GetString() is not ("playing" or "not-ready" or "not-confirmed"))
                {
                    response.StatusCode = StatusCodes.Status400BadRequest;
                    return;
                }

                bool matched;
                lock (gate)
                    matched = pending is { Taken: true } work && work.RequestId == id.GetString() &&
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
