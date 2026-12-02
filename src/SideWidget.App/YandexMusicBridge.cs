using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using SideWidget.Remote;

namespace SideWidget.App;

sealed class YandexMusicBridge : IDisposable
{
    const string PipeName = "SideWidget.YandexMusic.v1";
    readonly CancellationTokenSource lifetime = new();
    readonly SemaphoreSlim gate = new(1, 1);
    readonly object pipeGate = new();
    NamedPipeServerStream? listener;
    NamedPipeServerStream? connected;
    TaskCompletionSource<JsonElement>? pending;
    bool disposed;

    public void Listen()
    {
        lock (pipeGate)
        {
            if (disposed || listener is not null) return;
            var pipe = listener = new NamedPipeServerStream(PipeName, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            _ = Receive(pipe, lifetime.Token);
        }
    }

    public async Task Play(string url, Func<bool> allowed)
    {
        if (!await gate.WaitAsync(0)) throw new RemoteFault("Предыдущий трек ещё запускается.");
        try
        {
            try { Listen(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { throw new RemoteFault("Канал подключения расширения недоступен. Перезапустите SideWidget."); }
            NamedPipeServerStream pipe;
            var result = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (pipeGate)
            {
                if (connected is null || disposed)
                    throw new RemoteFault("Подключите расширение Яндекс Музыки в Chrome или Edge на ПК-хосте.");
                pipe = connected;
                pending = result;
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            JsonElement answer;
            try
            {
                if (!allowed()) throw new RemoteFault("Доступ к пульту отозван или пульт выключен.");
                // Give the browser time to report its local deadline before closing the pipe.
                var playBefore = DateTimeOffset.UtcNow.AddSeconds(14).ToUnixTimeMilliseconds();
                await Write(pipe, new { trackUrl = YandexTrack.Normalize(url), playBefore }, deadline.Token);
                answer = await result.Task.WaitAsync(deadline.Token);
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException or JsonException)
            {
                Reset(pipe);
                throw new RemoteFault("Расширение не подтвердило запуск. Проверьте вкладку на ПК-хосте перед повтором.");
            }
            if (!answer.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True)
            {
                var message = answer.TryGetProperty("message", out var field) && field.ValueKind == JsonValueKind.String
                    ? field.GetString() : null;
                throw new RemoteFault(message is { Length: > 0 and <= 300 } ? message : "Яндекс Музыка не подтвердила запуск.");
            }
        }
        finally { lock (pipeGate) pending = null; gate.Release(); }
    }

    async Task Receive(NamedPipeServerStream pipe, CancellationToken token)
    {
        try
        {
            await pipe.WaitForConnectionAsync(token);
            lock (pipeGate)
            {
                if (!ReferenceEquals(listener, pipe)) return;
                connected = pipe;
            }
            while (!token.IsCancellationRequested)
            {
                var response = await Read(pipe, token);
                lock (pipeGate)
                    if (ReferenceEquals(connected, pipe)) pending?.TrySetResult(response);
            }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException or JsonException) { }
        finally { Reset(pipe); }
    }

    void Reset(NamedPipeServerStream? expected)
    {
        lock (pipeGate)
        {
            if (!ReferenceEquals(listener, expected)) return;
            listener?.Dispose();
            listener = null;
            connected = null;
            pending?.TrySetCanceled();
            if (!disposed)
            {
                try { Listen(); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    // Refresh only manifests previously installed by the bundled registration script.
    internal static void RefreshRegistration(string directory, string? executable)
    {
        const string origin = "chrome-extension://bjnhdfdpjlncmlahjkkhififlacfleic/";
        if (!string.Equals(Path.GetFileName(executable), "SideWidget.App.exe", StringComparison.OrdinalIgnoreCase) ||
            !Directory.Exists(directory)) return;
        foreach (var browser in new[] { "chrome", "edge" })
        {
            var path = Path.Combine(directory, $"com.sidewidget.music.{browser}.json");
            string? temporary = null;
            try
            {
                var info = new FileInfo(path);
                if (!info.Exists || info.Length is < 2 or > 4096 ||
                    (info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                if (JsonNode.Parse(File.ReadAllText(path)) is not JsonObject definition ||
                    (string?)definition["name"] != "com.sidewidget.music" ||
                    (string?)definition["type"] != "stdio" ||
                    definition["allowed_origins"] is not JsonArray { Count: 1 } origins ||
                    (string?)origins[0] != origin) continue;
                var previous = (string?)definition["path"];
                if (!string.Equals(Path.GetFileName(previous), "SideWidget.App.exe", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(previous, executable, StringComparison.OrdinalIgnoreCase)) continue;
                definition["path"] = executable;
                temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                File.WriteAllText(temporary, definition.ToJsonString());
                File.Move(temporary, path, overwrite: true);
                temporary = null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or FormatException) { }
            finally
            {
                if (temporary is not null)
                {
                    try { File.Delete(temporary); }
                    catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
                }
            }
        }
    }

    public static bool TryRun(string[] args)
    {
        if (args.Length == 0 || !Uri.TryCreate(args[0], UriKind.Absolute, out var caller) ||
            caller.Scheme != "chrome-extension" || caller.Host.Length != 32 ||
            caller.Host.Any(c => c is < 'a' or > 'p')) return false;
        try { Relay().GetAwaiter().GetResult(); }
        catch (Exception error) when (error is IOException or OperationCanceledException or JsonException) { }
        return true;
    }

    static async Task Relay()
    {
        using var pipe = new NamedPipeClientStream(".", PipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await pipe.ConnectAsync(timeout.Token);
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        await Write(output, new { ready = true }, CancellationToken.None);
        await Task.WhenAny(Pump(pipe, output), Pump(input, pipe));
    }

    static async Task Pump(Stream input, Stream output)
    {
        try
        {
            while (true) await Write(output, await Read(input, CancellationToken.None), CancellationToken.None);
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException or JsonException) { }
    }

    static async Task<JsonElement> Read(Stream stream, CancellationToken token)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, token);
        var size = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (size is < 1 or > 4096) throw new IOException("Invalid native message length.");
        var payload = new byte[size];
        await stream.ReadExactlyAsync(payload, token);
        var result = JsonSerializer.Deserialize<JsonElement>(payload);
        if (result.ValueKind != JsonValueKind.Object) throw new JsonException();
        return result;
    }

    static async Task Write(Stream stream, object message, CancellationToken token)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(message);
        if (payload.Length > 4096) throw new IOException("Invalid native message length.");
        var frame = new byte[4 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame, payload.Length);
        payload.CopyTo(frame, 4);
        await stream.WriteAsync(frame, token);
        await stream.FlushAsync(token);
    }

    public void Dispose()
    {
        lock (pipeGate)
        {
            if (disposed) return;
            disposed = true;
            lifetime.Cancel();
            Reset(listener);
            lifetime.Dispose();
        }
    }
}
