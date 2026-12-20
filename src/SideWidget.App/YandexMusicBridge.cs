using System.Buffers.Binary;
using System.IO.Pipes;
using System.Text.Json;
using System.Text.Json.Nodes;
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
    readonly BrowserChannel chromium, vivaldi, edge;
    readonly NextMusicBridge nextMusic;
    internal NextMusicBridge NextPlayer => nextMusic;
    readonly MusicHistory? history;
    readonly LastMusicPlayer lastPlayer;
    public Func<JsonElement, Task<object>>? Library { private get; set; }
    // Chromium limits a native response to 1 MiB. Keep requests and player reports small.
    const int LibraryFrame = 1000000;
    static readonly JsonSerializerOptions LibraryJson = new(JsonSerializerDefaults.Web);

    public YandexMusicBridge(string directory, MusicHistory? history = null, string pipeName = PipeName)
    {
        chromium = new(pipeName, MusicBrowser.Chrome);
        vivaldi = new(pipeName + ".Vivaldi", MusicBrowser.Vivaldi);
        edge = new(pipeName + ".Edge", MusicBrowser.Edge);
        this.history = history;
        nextMusic = new(history: history, playing: RememberNextMusic);
        lastPlayer = new(directory);
    }
    bool disposed;

    sealed class BrowserChannel(string name, MusicBrowser browser)
    {
        public readonly string Name = name;
        public readonly MusicBrowser Browser = browser;
        public NamedPipeServerStream? Listener, Connected;
        public TaskCompletionSource<JsonElement>? Pending;
        public bool SupportsPlayingTab, SupportsBackgroundPlayback, ReportsPlayback;
        public long NextProbe;
        public readonly SemaphoreSlim LibraryRequests = new(2, 2);
        public readonly SemaphoreSlim Writes = new(1, 1);
        public BrowserTab? Tab;
    }

    sealed record BrowserTab(string Title, string Artist, string TabTitle, string? TrackUrl, long Seen, RemotePlayback? Sample);

    public string? LastSource => lastPlayer.Source;
    public void RememberNextMusic() => lastPlayer.Remember(LastMusicPlayer.Next);

    public string[] ConnectedBrowsers()
    {
        lock (pipeGate)
            return new[] { chromium, edge, vivaldi }.Where(channel => channel.SupportsBackgroundPlayback)
                .Select(channel => channel.Browser.ToString()).ToArray();
    }

    public bool CanControlNextMusic => nextMusic.CanControl;
    public Task<bool> ControlNextMusic(string command, Func<bool> allowed) => nextMusic.Control(command, allowed);
    public void ListenNextMusic() => nextMusic.Listen();

    public void Listen()
    {
        ListenNextMusic();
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

    public RemotePlayback? ReadPlayback(string? source)
    {
        source ??= lastPlayer.Source;
        if (NextMusicBridge.IsSource(source)) return nextMusic.ReadPlayback();
        lock (pipeGate)
        {
            if (disposed) return null;
            var channel = Channel(source);
            if (source is null)
            {
                var ready = new[] { chromium, edge, vivaldi }.Where(item => item.ReportsPlayback).ToArray();
                if (ready.Length == 0) return nextMusic.ReadPlayback();
                if (ready.Length == 1) channel = ready[0];
            }
            if (channel is not { Connected: { } pipe, ReportsPlayback: true }) return null;
            var now = Environment.TickCount64;
            if (now >= channel.NextProbe && channel.Pending is null)
            {
                channel.NextProbe = now + 550;
                _ = Probe(channel, pipe, lifetime.Token);
            }
            return channel.Tab?.Sample is { } sample && now - sample.Timestamp < 2500 ? sample : null;
        }
    }

    static async Task Probe(BrowserChannel channel, NamedPipeServerStream pipe, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(1));
        try { await Send(channel, pipe, new { type = "read-player" }, limit.Token); }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    static async Task Send(BrowserChannel channel, NamedPipeServerStream pipe, object message, CancellationToken token,
        int maxSize = 4096)
    {
        await channel.Writes.WaitAsync(token);
        try { await Write(pipe, message, token, maxSize); }
        finally { channel.Writes.Release(); }
    }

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

    public async Task Play(string url, Func<bool> allowed, string? source, bool playingOnly)
    {
        if (!await gate.WaitAsync(0)) throw new RemoteFault("Предыдущий трек ещё запускается.");
        if (string.IsNullOrEmpty(source)) source = lastPlayer.Source;
        var channel = Channel(source);
        try
        {
            var track = YandexTrack.Normalize(url);
            if (string.IsNullOrEmpty(source) && nextMusic.CanControl) source = LastMusicPlayer.Next;
            if (channel is null && !NextMusicBridge.IsSource(source))
            {
                lock (pipeGate)
                {
                    channel = Channel(lastPlayer.Source) is { Connected: not null } previous ? previous :
                        new[] { chromium, edge, vivaldi }.FirstOrDefault(candidate => candidate.SupportsBackgroundPlayback);
                }
            }
            if (NextMusicBridge.IsSource(source) || string.IsNullOrEmpty(source) && channel is null && NextMusicBridge.Installed)
            {
                await nextMusic.Play(track, allowed);
                lastPlayer.Remember(LastMusicPlayer.Next);
                return;
            }
            if (string.Equals(source, DesktopSource, StringComparison.OrdinalIgnoreCase) ||
                source?.StartsWith(DesktopSource + ":", StringComparison.OrdinalIgnoreCase) == true)
                throw new RemoteFault("Для фонового запуска ссылки выберите браузер с расширением SideWidget на ПК-хосте.");
            try { Listen(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { throw new RemoteFault("Канал подключения расширения недоступен. Перезапустите SideWidget."); }
            // A native connection is visible before the extension finishes its handshake.
            // Wait before writing. Retrying an already delivered command could start it twice.
            var until = Environment.TickCount64 + 3000;
            while (Environment.TickCount64 < until)
            {
                lock (pipeGate)
                {
                    if (disposed || channel?.SupportsBackgroundPlayback == true ||
                        channel is null && new[] { chromium, edge, vivaldi }.Any(candidate => candidate.SupportsBackgroundPlayback)) break;
                }
                if (!allowed()) throw new RemoteFault("Доступ к пульту отозван или пульт выключен.");
                await Task.Delay(150, lifetime.Token);
            }
            NamedPipeServerStream pipe;
            var result = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (pipeGate)
            {
                channel ??= new[] { chromium, edge, vivaldi }.FirstOrDefault(candidate => candidate.SupportsBackgroundPlayback)
                    ?? new[] { chromium, edge, vivaldi }.FirstOrDefault(candidate => candidate.Connected is not null) ?? chromium;
                if (channel.Connected is null || disposed)
                {
                    if (MediaAudioProcess.BrowserForSource(source) is not null)
                        throw new RemoteFault("Подключите расширение SideWidget в выбранном браузере на ПК-хосте.", retryBeforeDispatch: true);
                    throw new RemoteFault("Подключите расширение SideWidget в браузере на ПК-хосте.", retryBeforeDispatch: true);
                }
                if (!channel.SupportsBackgroundPlayback)
                    throw new RemoteFault("Для фонового запуска обновите расширение SideWidget на ПК-хосте до версии 1.2.9 или новее.");
                if (playingOnly && !channel.SupportsPlayingTab)
                    throw new RemoteFault("Обновите расширение SideWidget в браузере, в котором играет Яндекс Музыка.");
                pipe = channel.Connected;
                channel.Pending = result;
            }
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token);
            deadline.CancelAfter(TimeSpan.FromSeconds(22));
            JsonElement answer;
            try
            {
                if (!allowed()) throw new RemoteFault("Доступ к пульту отозван или пульт выключен.");
                await Send(channel, pipe, new { trackUrl = track, playingOnly, backgroundOnly = true }, deadline.Token);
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
            lastPlayer.Remember("browser:" + channel.Browser);
        }
        finally { lock (pipeGate) if (channel is not null) channel.Pending = null; gate.Release(); }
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
                if (IsLibraryRequest(response))
                {
                    // A forced start can call back into this same extension. Keep reading player acknowledgements.
                    _ = RespondToLibrary(channel, pipe, response, token);
                    continue;
                }
                BrowserTab? active = null;
                lock (pipeGate)
                {
                    if (!ReferenceEquals(channel.Connected, pipe)) continue;
                    if (response.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "player-tab")
                    {
                        channel.Tab = ReadTab(response, "browser:" + channel.Browser);
                        if (channel.Tab is not null && response.TryGetProperty("playing", out var playing) &&
                            playing.ValueKind == JsonValueKind.True) active = channel.Tab;
                    }
                    else if (response.TryGetProperty("supportsPlayingTab", out var capability) && capability.ValueKind == JsonValueKind.True)
                    {
                        channel.SupportsPlayingTab = true;
                        channel.ReportsPlayback = response.TryGetProperty("reportsPlayback", out var reports) &&
                            reports.ValueKind == JsonValueKind.True;
                        channel.SupportsBackgroundPlayback = response.TryGetProperty("backgroundPlayback", out var background) &&
                            background.ValueKind == JsonValueKind.True;
                    }
                    else channel.Pending?.TrySetResult(response);
                }
                if (active is not null)
                {
                    var source = "browser:" + channel.Browser;
                    lastPlayer.Remember(source);
                    history?.Observe(source, active.Title, active.Artist, active.TrackUrl);
                }
            }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException or JsonException) { }
        finally { Reset(channel, pipe); }
    }

    static bool IsLibraryRequest(JsonElement data) => data.TryGetProperty("type", out var type) &&
        type.ValueKind == JsonValueKind.String && type.GetString() == "library-request";

    async Task RespondToLibrary(BrowserChannel channel, NamedPipeServerStream pipe, JsonElement message, CancellationToken token)
    {
        if (!message.TryGetProperty("requestId", out var field) || field.ValueKind != JsonValueKind.String ||
            field.GetString() is not { Length: 36 } requestId || !Guid.TryParseExact(requestId, "D", out _)) return;
        const string type = "library-result";
        var entered = channel.LibraryRequests.Wait(0);
        try
        {
            object response;
            try
            {
                if (!entered || Library is not { } execute) throw new RemoteFault("Очередь временно недоступна.");
                var result = await execute(message);
                response = new { type, requestId, ok = true, state = JsonSerializer.SerializeToElement(result, LibraryJson) };
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                response = new { type, requestId, ok = false, message = error is RemoteFault ? error.Message : "SideWidget не подтвердил действие. Проверьте очередь." };
            }
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            await Send(channel, pipe, response, timeout.Token, LibraryFrame);
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException or JsonException)
        { Reset(channel, pipe); }
        finally { if (entered) channel.LibraryRequests.Release(); }
    }

    static BrowserTab? ReadTab(JsonElement response, string source)
    {
        if (!response.TryGetProperty("tab", out var tab) || tab.ValueKind != JsonValueKind.Object) return null;
        string Field(string name) => tab.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String &&
            value.GetString() is { Length: <= 240 } text ? text.Trim() : "";
        var track = Field("title");
        var page = Field("tabTitle");
        var artist = Field("artist");
        return track.Length == 0 || page.Length == 0 ? null : new(track, artist, page,
            Field("trackUrl") is { Length: > 0 } url ? url : null, Environment.TickCount64,
            RemotePlayback.FromPlayer(source, track, artist, response));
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
            channel.SupportsBackgroundPlayback = false;
            channel.ReportsPlayback = false;
            channel.NextProbe = 0;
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
        const string origin = "chrome-extension://" + MusicExtensionHost.ExtensionId + "/";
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
        try { Relay(caller.Host == MusicExtensionHost.ExtensionId).GetAwaiter().GetResult(); }
        catch (Exception error) when (error is IOException or OperationCanceledException or JsonException) { }
        return true;
    }

    static async Task Relay(bool library)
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
        await Relay(pipe, input, output, library);
    }

    internal static async Task Relay(Stream pipe, Stream input, Stream output, bool library)
    {
        await Write(output, new { ready = true, reportsTabTitles = true, library }, CancellationToken.None);
        await Task.WhenAny(Pump(pipe, output, library ? LibraryFrame : 4096, false), Pump(input, pipe, 4096, library));
    }

    static async Task Pump(Stream input, Stream output, int limit, bool allowLibrary)
    {
        try
        {
            while (true)
            {
                var data = await Read(input, CancellationToken.None, limit);
                if (IsLibraryRequest(data) && !allowLibrary) continue;
                await Write(output, data, CancellationToken.None, limit);
            }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException or JsonException) { }
    }

    static async Task<JsonElement> Read(Stream stream, CancellationToken token, int limit = 4096)
    {
        var header = new byte[4];
        await stream.ReadExactlyAsync(header, token);
        var size = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (size < 1 || size > limit) throw new IOException("Invalid native message length.");
        var payload = new byte[size];
        await stream.ReadExactlyAsync(payload, token);
        var result = JsonSerializer.Deserialize<JsonElement>(payload);
        if (result.ValueKind != JsonValueKind.Object) throw new JsonException();
        return result;
    }

    static async Task Write(Stream stream, object message, CancellationToken token, int limit = 4096)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(message);
        if (payload.Length > limit) throw new IOException("Invalid native message length.");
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
            nextMusic.Dispose();
            lifetime.Cancel();
            Reset(chromium, chromium.Listener);
            Reset(vivaldi, vivaldi.Listener);
            Reset(edge, edge.Listener);
            lifetime.Dispose();
        }
    }
}
