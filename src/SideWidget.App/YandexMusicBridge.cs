using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Win32;
using SideWidget.Remote;

namespace SideWidget.App;

sealed class YandexMusicBridge : IDisposable
{
    internal const string DesktopSource = MediaAudioProcess.YandexDesktopSource;
    const string PipeName = "SideWidget.YandexMusic.v1";
    const string VivaldiPipeName = PipeName + ".Vivaldi";
    const string EdgePipeName = PipeName + ".Edge";
    readonly CancellationTokenSource lifetime = new();
    readonly SemaphoreSlim gate = new(1, 1);
    readonly object pipeGate = new();
    readonly BrowserChannel chromium = new(PipeName);
    readonly BrowserChannel vivaldi = new(VivaldiPipeName);
    readonly BrowserChannel edge = new(EdgePipeName);
    bool disposed;

    sealed class BrowserChannel(string name)
    {
        public readonly string Name = name;
        public NamedPipeServerStream? Listener, Connected;
        public TaskCompletionSource<JsonElement>? Pending;
        public bool SupportsPlayingTab;
        public BrowserTab? Tab;
    }

    sealed record BrowserTab(string Title, string Artist, string TabTitle, long Seen);

    public void Listen()
    {
        Listen(chromium);
        Listen(vivaldi);
        Listen(edge);
    }

    void Listen(BrowserChannel channel)
    {
        lock (pipeGate)
        {
            if (disposed || channel.Listener is not null) return;
            var pipe = channel.Listener = new NamedPipeServerStream(channel.Name, PipeDirection.InOut, 1,
                PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            _ = Receive(channel, pipe, lifetime.Token);
        }
    }

    BrowserChannel? Channel(string? source) => MediaAudioProcess.BrowserForSource(source) switch
    {
        MusicBrowser.Chrome => chromium,
        MusicBrowser.Edge => edge,
        MusicBrowser.Vivaldi => vivaldi,
        _ => null
    };

    public string? TabTitle(string source, string track, string artist)
    {
        lock (pipeGate)
        {
            if (Channel(source)?.Tab is not { } tab || Environment.TickCount64 - tab.Seen > 45000 ||
                !string.Equals(tab.Title, track.Trim(), StringComparison.OrdinalIgnoreCase) ||
                (artist.Length > 0 && tab.Artist.Length > 0 && !string.Equals(tab.Artist, artist.Trim(), StringComparison.OrdinalIgnoreCase)))
                return null;
            return tab.TabTitle;
        }
    }

    public async Task Play(string url, Func<bool> allowed, bool preferDesktop, bool playingOnly = false, string? source = null)
    {
        if (!await gate.WaitAsync(0)) throw new RemoteFault("Предыдущий трек ещё запускается.");
        var channel = Channel(source);
        try
        {
            var track = YandexTrack.Normalize(url);
            if (preferDesktop && YandexTrack.DesktopUri(track) is { } address && DesktopApplication() is { } application)
            {
                bool available = true;
                try
                {
                    await YandexDesktopPlayer.Play(application, address, uri =>
                    {
                        available = OpenDesktopUri(uri, allowed);
                        return available;
                    }, allowed, lifetime.Token);
                    return;
                }
                catch (RemoteFault) when (!available) { }
            }
            try { Listen(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { throw new RemoteFault("Канал подключения расширения недоступен. Перезапустите SideWidget."); }
            NamedPipeServerStream pipe;
            var result = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (pipeGate)
            {
                channel ??= new[] { chromium, edge, vivaldi }.FirstOrDefault(candidate => candidate.Connected is not null) ?? chromium;
                if (channel.Connected is null || disposed)
                {
                    if (MediaAudioProcess.BrowserForSource(source) is not null)
                        throw new RemoteFault("Подключите расширение SideWidget в выбранном браузере на ПК-хосте.");
                    throw new RemoteFault("Для приложения Яндекс Музыки нужна полная ссылка с альбомом. Для браузера подключите расширение SideWidget на ПК-хосте.");
                }
                if (playingOnly && !channel.SupportsPlayingTab)
                    throw new RemoteFault("Обновите расширение SideWidget в браузере, в котором играет Яндекс Музыка.");
                pipe = channel.Connected;
                channel.Pending = result;
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(15));
            JsonElement answer;
            try
            {
                if (!allowed()) throw new RemoteFault("Доступ к пульту отозван или пульт выключен.");
                await Write(pipe, new { trackUrl = track, playingOnly }, deadline.Token);
                answer = await result.Task.WaitAsync(deadline.Token);
            }
            catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException or JsonException)
            {
                Reset(channel, pipe);
                throw new RemoteFault("Расширение не подтвердило запуск. Проверьте вкладку на ПК-хосте перед повтором.");
            }
            if (!answer.TryGetProperty("ok", out var ok) || ok.ValueKind != JsonValueKind.True)
            {
                var message = answer.TryGetProperty("message", out var field) && field.ValueKind == JsonValueKind.String
                    ? field.GetString() : null;
                throw new RemoteFault(message is { Length: > 0 and <= 300 } ? message : "Яндекс Музыка не подтвердила запуск.");
            }
        }
        finally { lock (pipeGate) if (channel is not null) channel.Pending = null; gate.Release(); }
    }

    static string? DesktopApplication()
    {
        using var handler = Registry.ClassesRoot.OpenSubKey(@"yandexmusic\shell\open\command");
        if (handler?.GetValue(null) is not string command) return null;
        var application = command.StartsWith('"') ? command.Split('"', 3)[1] : command.Split(' ', 2)[0];
        return Path.IsPathFullyQualified(application) && File.Exists(application) ? application : null;
    }

    static bool OpenDesktopUri(Uri address, Func<bool> allowed)
    {
        if (!allowed()) throw new RemoteFault("Доступ к пульту отозван или пульт выключен.");
        try
        {
            using var launched = Process.Start(new ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true });
            return true;
        }
        catch (Win32Exception error) when (error.NativeErrorCode is 2 or 3 or 1155) { return false; }
        catch (Win32Exception) { throw new RemoteFault("Windows не смогла открыть трек в приложении Яндекс Музыки."); }
    }

    async Task Receive(BrowserChannel channel, NamedPipeServerStream pipe, CancellationToken token)
    {
        try
        {
            await pipe.WaitForConnectionAsync(token);
            lock (pipeGate)
            {
                if (!ReferenceEquals(channel.Listener, pipe)) return;
                channel.Connected = pipe;
            }
            while (!token.IsCancellationRequested)
            {
                var response = await Read(pipe, token);
                lock (pipeGate)
                {
                    if (!ReferenceEquals(channel.Connected, pipe)) continue;
                    if (response.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "player-tab")
                        channel.Tab = ReadTab(response);
                    else if (response.TryGetProperty("supportsPlayingTab", out var capability) && capability.ValueKind == JsonValueKind.True)
                        channel.SupportsPlayingTab = true;
                    else channel.Pending?.TrySetResult(response);
                }
            }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException or JsonException) { }
        finally { Reset(channel, pipe); }
    }

    static BrowserTab? ReadTab(JsonElement response)
    {
        if (!response.TryGetProperty("tab", out var tab) || tab.ValueKind != JsonValueKind.Object) return null;
        string Field(string name) => tab.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
            value.GetString() is { Length: <= 240 } text ? text.Trim() : "";
        var track = Field("title");
        var page = Field("tabTitle");
        return track.Length == 0 || page.Length == 0 ? null : new(track, Field("artist"), page, Environment.TickCount64);
    }

    void Reset(BrowserChannel channel, NamedPipeServerStream? expected)
    {
        lock (pipeGate)
        {
            if (!ReferenceEquals(channel.Listener, expected)) return;
            channel.Listener?.Dispose();
            channel.Listener = null;
            channel.Connected = null;
            channel.SupportsPlayingTab = false;
            channel.Tab = null;
            channel.Pending?.TrySetCanceled();
            if (!disposed)
            {
                try { Listen(channel); }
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
        foreach (var browser in new[] { "chrome", "edge", "vivaldi" })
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
        var name = MediaAudioProcess.NativeBrowser() switch
        {
            MusicBrowser.Edge => EdgePipeName,
            MusicBrowser.Vivaldi => VivaldiPipeName,
            _ => PipeName
        };
        using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        await pipe.ConnectAsync(timeout.Token);
        using var input = Console.OpenStandardInput();
        using var output = Console.OpenStandardOutput();
        await Write(output, new { ready = true, reportsTabTitles = true }, CancellationToken.None);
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
            Reset(chromium, chromium.Listener);
            Reset(vivaldi, vivaldi.Listener);
            Reset(edge, edge.Listener);
            lifetime.Dispose();
        }
    }
}
