using SideWidget.Remote;
using Windows.Media.Control;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace SideWidget.App;

internal sealed record WaveformPlayback(string Id, string Title, string Artist, string? Source, bool Playing,
    double Position, double Duration, double Rate, long Timestamp, bool Stopped = false)
{
    public string? Album { get; init; }
}

public sealed class MediaService(string? rememberedSource = null) : IDisposable
{
    private static readonly TimeSpan OperationLimit = TimeSpan.FromSeconds(2);
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<string, GlobalSystemMediaTransportControlsSession> sessions = new(StringComparer.Ordinal);
    private readonly OrderedDictionary<string, string> recentTrackSources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ArtworkCache> artwork = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> appNames = new(StringComparer.Ordinal);
    private GlobalSystemMediaTransportControlsSessionManager? manager;
    private readonly PlaybackSelection selection = new(rememberedSource);
    internal Func<bool>? CanControlNextMusic { get; set; }
    internal Func<string, Func<bool>, Task<bool>>? NextMusicControl { get; set; }
    internal Action? NextMusicPlaying { get; set; }
    internal MusicHistory? History { get; set; }
    internal Func<string?>? LastMusicSource { get; set; }
    internal Func<string?, RemotePlayback?>? QueueFallback { get; set; }
    private bool disposed;
    private long lastSnapshot;

    private PlaybackSelection.Player[] Players(IEnumerable<GlobalSystemMediaTransportControlsSession> current) =>
        current.Select(session => new PlaybackSelection.Player(SessionId(session), session.SourceAppUserModelId,
            IsPlaying(session.GetPlaybackInfo()))).ToArray();

    internal async Task SelectPlayer(string id, Func<bool> allowed)
    {
        await gate.WaitAsync();
        try
        {
            var players = Players(await ReadSessions());
            if (!allowed()) throw new RemoteFault("Доступ к пульту отозван или пульт выключен.");
            selection.Follow(players, id);
        }
        finally { gate.Release(); }
    }

    internal async Task<bool> QueueIsIdle(string? target, CancellationToken token)
    {
        await gate.WaitAsync(token);
        try
        {
            if (disposed) return false;
            var players = Players(await ReadSessions(token));
            if (target is null && !players.Any(player => player.Playing))
                target = selection.IdleSource(LastMusicSource?.Invoke());
            return !players.Any(player => (target is null || PlaybackSelection.MatchesTarget(player, target)) &&
                !Stopped(sessions[player.Id].GetPlaybackInfo()));
        }
        finally { gate.Release(); }
    }

    internal async Task<WaveformPlayback?> ReadWaveformPlayback(string? preferredId, CancellationToken token, bool requireUnambiguous = false)
    {
        await gate.WaitAsync(token);
        try
        {
            if (disposed) return null;
            var current = await ReadSessions(token);
            var playing = current.Where(session => IsPlaying(session.GetPlaybackInfo())).ToArray();
            if (requireUnambiguous)
            {
                var players = Players(current);
                var target = preferredId;
                preferredId = selection.QueueTarget(players, target, LastMusicSource?.Invoke());
                if (preferredId is null)
                {
                    if (target is null ? playing.Length > 0 : players.Any(player => PlaybackSelection.MatchesTarget(player, target)))
                        return null; // Ambiguous media sessions must still require the owner's choice.
                    return PlayerSample(target);
                }
            }
            else if (playing.Length == 1) selection.Follow(Players(playing));
            var preferred = preferredId is null ? null : sessions.GetValueOrDefault(preferredId);
            var session = preferred ?? playing.FirstOrDefault() ?? current.FirstOrDefault();
            if (session is null) return null;
            var properties = await AwaitWindows(cancel => session.TryGetMediaPropertiesAsync().AsTask(cancel),
                TimeSpan.FromMilliseconds(850), token);
            var playback = session.GetPlaybackInfo();
            var (position, duration, rate) = Position(session.GetTimelineProperties(), playback);
            ObserveMusic(session, properties, IsPlaying(playback));
            var source = session.SourceAppUserModelId;
            if (duration <= 0)
            {
                if (!requireUnambiguous) return null;
                if (PlayerSample(source) is { } sample) return sample;
                // The album resolver can still use the current title without a media clock.
            }
            var sourceIsUnique = !string.IsNullOrWhiteSpace(source) &&
                playing.Count(other => string.Equals(other.SourceAppUserModelId, source, StringComparison.OrdinalIgnoreCase)) <= 1;
            return new(SessionId(session), properties.Title, properties.Artist, sourceIsUnique ? source : null,
                IsPlaying(playback), position, duration, rate, Environment.TickCount64, Stopped(playback)) { Album = properties.AlbumTitle };
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidOperationException or UnauthorizedAccessException)
        { return null; }
        finally { gate.Release(); }
    }

    WaveformPlayback? PlayerSample(string? target)
    {
        if (QueueFallback?.Invoke(target) is not { } sample) return null;
        return new(sample.Id, sample.Title, sample.Artist, sample.Source, sample.Playing, sample.Position,
            sample.Duration, sample.Rate, sample.Timestamp, sample.Stopped) { Album = sample.Album };
    }

    // Home polling can stop on another tool or a hidden WebView. Keep observing
    // music even with the spectrum disabled, without reading covers or changing selection.
    internal async Task WatchHistory(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(4));
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                if (!await gate.WaitAsync(0, token)) continue;
                try
                {
                    if (disposed) return;
                    if (Environment.TickCount64 - lastSnapshot < 3500) continue;
                    foreach (var session in await ReadSessions(token))
                    {
                        if (!IsPlaying(session.GetPlaybackInfo())) continue;
                        var properties = await AwaitWindows(cancel => session.TryGetMediaPropertiesAsync().AsTask(cancel),
                            TimeSpan.FromMilliseconds(850), token);
                        if (!token.IsCancellationRequested) ObserveMusic(session, properties, IsPlaying(session.GetPlaybackInfo()));
                    }
                }
                catch (Exception error) when (error is System.Runtime.InteropServices.COMException or InvalidOperationException
                    or UnauthorizedAccessException or OperationCanceledException) { }
                finally { gate.Release(); }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public async Task<object> Get(int? queueCount = null, string? queueError = null)
    {
        await gate.WaitAsync();
        try { return await Snapshot(queueCount, queueError); }
        finally { gate.Release(); }
    }

    internal async Task<string?> ResolveRoomSource(MusicRoom room)
    {
        await gate.WaitAsync();
        try { return PlaybackSelection.MatchingPlayer(Players(await ReadSessions()), room.SourceId); }
        finally { gate.Release(); }
    }

    internal async Task<(bool Found, string? Source)> TrackSource(string? id)
    {
        await gate.WaitAsync();
        try
        {
            var current = await ReadSessions();
            if (id is not null)
                return sessions.TryGetValue(id, out var selected) ? (true, selected.SourceAppUserModelId) : (false, null);
            var playing = current.Where(session => IsPlaying(session.GetPlaybackInfo())).Take(2).ToArray();
            return (true, playing.Length == 1 ? playing[0].SourceAppUserModelId : null);
        }
        finally { gate.Release(); }
    }

    internal async Task<(string? Source, bool Playing)> LaunchTarget(string? id)
    {
        await gate.WaitAsync();
        try
        {
            var players = Players(await ReadSessions());
            if (id is null)
            {
                id = selection.Follow(players);
                if (id is null && players.Count(player => player.Playing) > 1)
                    throw new RemoteFault("Выберите играющий источник.");
                if (!players.Any(player => player.Playing) && selection.IdleSource(LastMusicSource?.Invoke()) is { } idle)
                    return (idle, false);
                if (id is null) return (selection.LastSource, false);
            }
            if (sessions.TryGetValue(id, out var session))
                return (session.SourceAppUserModelId, IsPlaying(session.GetPlaybackInfo()));
            if (recentTrackSources.TryGetValue(id, out var source)) return (source, false);
            if (!players.Any(player => player.Playing) && selection.IdleSource(LastMusicSource?.Invoke()) is { } previous)
                return (previous, false);
            throw new RemoteFault("Проигрыватель изменился. Обновите состояние пульта и повторите.");
        }
        finally { gate.Release(); }
    }

    public async Task<object> Command(string id, string command, double? position, Func<bool>? isAuthorized = null)
    {
        if (command is not ("play" or "pause" or "previous" or "next" or "seek")) throw new ArgumentException("Неизвестная команда медиаплеера.");
        if (command == "seek" && (position is null || !double.IsFinite(position.Value) || position < 0))
            throw new ArgumentOutOfRangeException(nameof(position));
        await gate.WaitAsync();
        try
        {
            await Snapshot(); // Drop closed sessions before accepting commands.
            if (isAuthorized is not null && !isAuthorized()) throw new InvalidOperationException("Доступ к пульту отозван или пульт выключен.");
            if (!sessions.TryGetValue(id, out var session)) throw new InvalidOperationException("Медиасессия завершена. Обновите список источников.");
            if (MusicRoom.IsNextMusic(session.SourceAppUserModelId) && NextMusicControl is not null &&
                await NextMusicControl(command, isAuthorized ?? (() => true))) return await Snapshot();
            if (isAuthorized is not null && !isAuthorized()) throw new InvalidOperationException("Playback access revoked.");
            var controls = session.GetPlaybackInfo().Controls;
            var operation = command switch
            {
                "play" when controls.IsPlayEnabled => session.TryPlayAsync(),
                "pause" when controls.IsPauseEnabled => session.TryPauseAsync(),
                "previous" when controls.IsPreviousEnabled => session.TrySkipPreviousAsync(),
                "next" when controls.IsNextEnabled => session.TrySkipNextAsync(),
                "seek" when controls.IsPlaybackPositionEnabled => session.TryChangePlaybackPositionAsync(SeekTicks(session, position!.Value)),
                _ => null
            };
            if (operation is null || !await AwaitWindows(token => operation.AsTask(token), OperationLimit))
                throw new InvalidOperationException("Источник не поддерживает или отклонил команду.");
            return await Snapshot();
        }
        catch (OperationCanceledException)
        { throw new InvalidOperationException("Windows не подтвердила команду. Проверьте проигрыватель перед повтором."); }
        finally { gate.Release(); }
    }

    private static long SeekTicks(GlobalSystemMediaTransportControlsSession session, double position)
    {
        var timeline = session.GetTimelineProperties();
        var requested = timeline.StartTime.TotalSeconds + position;
        var min = Math.Max(timeline.StartTime.TotalSeconds, timeline.MinSeekTime.TotalSeconds);
        var max = Math.Min(timeline.EndTime.TotalSeconds, timeline.MaxSeekTime.TotalSeconds);
        if (max <= min) throw new InvalidOperationException("Источник не передал диапазон перемотки.");
        return TimeSpan.FromSeconds(Math.Clamp(requested, min, max)).Ticks;
    }

    void ObserveMusic(GlobalSystemMediaTransportControlsSession session, GlobalSystemMediaTransportControlsSessionMediaProperties properties, bool playing)
    {
        if (!playing) return;
        var source = session.SourceAppUserModelId;
        if (MusicRoom.IsNextMusic(source)) NextMusicPlaying?.Invoke();
        if (properties.PlaybackType != Windows.Media.MediaPlaybackType.Video &&
            (properties.PlaybackType == Windows.Media.MediaPlaybackType.Music || !string.IsNullOrWhiteSpace(properties.Artist) ||
             MusicRoom.IsNextMusic(source) || source == MediaAudioProcess.YandexDesktopSource))
            History?.Observe(SessionId(session), properties.Title, properties.Artist);
    }

    private async Task<object> Snapshot(int? queueCount = null, string? queueError = null)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        try
        {
            var current = await ReadSessions();
            var result = new List<object>();
            var players = new List<PlaybackSelection.Player>();
            foreach (var session in current)
            {
                var id = SessionId(session);
                try
                {
                    var properties = await AwaitWindows(token => session.TryGetMediaPropertiesAsync().AsTask(token), TimeSpan.FromMilliseconds(850));
                    var cover = await ReadArtwork(id, properties);
                    var playback = session.GetPlaybackInfo();
                    var controls = playback.Controls;
                    var timeline = session.GetTimelineProperties();
                    var (position, duration, _) = Position(timeline, playback);
                    var playing = IsPlaying(playback);
                    var source = session.SourceAppUserModelId;
                    if (!appNames.TryGetValue(id, out var appName))
                        appNames[id] = appName = MediaAudioProcess.GetDisplayName(source);
                    ObserveMusic(session, properties, playing);
                    players.Add(new(id, source, playing));
                    var direct = MusicRoom.IsNextMusic(source) && CanControlNextMusic?.Invoke() == true;
                    result.Add(new { id, title = properties.Title, artist = properties.Artist, source, appName,
                        playing, positionSeconds = duration > 0 ? position : (double?)null,
                        durationSeconds = duration > 0 ? (double?)duration : null,
                        canPlay = direct || controls.IsPlayEnabled, canPause = direct || controls.IsPauseEnabled,
                        canPrevious = direct || controls.IsPreviousEnabled, canNext = direct || controls.IsNextEnabled,
                        canSeek = controls.IsPlaybackPositionEnabled && duration > 0 && timeline.MaxSeekTime > timeline.MinSeekTime,
                        artwork = cover });
                }
                catch (OperationCanceledException) { }
                catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidOperationException) { RemoveSession(id); }
            }
            lastSnapshot = Environment.TickCount64;
            return new { available = true, sessions = result, selectedId = selection.Follow(players.ToArray()), queueCount, queueError };
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or OperationCanceledException)
        {
            sessions.Clear(); artwork.Clear(); appNames.Clear(); manager = null;
            return new { available = false, sessions = Array.Empty<object>(), queueCount, queueError, message = "Системные медиасессии недоступны: " + e.Message };
        }
    }

    internal static async Task<T> AwaitWindows<T>(Func<CancellationToken, Task<T>> start, TimeSpan limit, CancellationToken budget = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(budget);
        timeout.CancelAfter(limit);
        timeout.Token.ThrowIfCancellationRequested();
        return await start(timeout.Token).WaitAsync(timeout.Token);
    }

    private async Task<GlobalSystemMediaTransportControlsSession[]> ReadSessions(CancellationToken token = default)
    {
        manager ??= await AwaitWindows(cancel => GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask(cancel),
            OperationLimit, token);
        var current = manager.GetSessions().ToArray();
        foreach (var key in sessions.Where(pair => !current.Contains(pair.Value)).Select(pair => pair.Key).ToArray())
            RemoveSession(key);
        return current;
    }

    private string SessionId(GlobalSystemMediaTransportControlsSession session)
    {
        var id = sessions.FirstOrDefault(pair => Equals(pair.Value, session)).Key;
        if (id is not null) return id;
        var source = session.SourceAppUserModelId;
        id = source + ":" + Guid.NewGuid().ToString("N");
        sessions[id] = session;
        recentTrackSources.Add(id, source);
        if (recentTrackSources.Count > 64) recentTrackSources.RemoveAt(0);
        return id;
    }

    private static bool Stopped(GlobalSystemMediaTransportControlsSessionPlaybackInfo playback) =>
        playback.PlaybackStatus is GlobalSystemMediaTransportControlsSessionPlaybackStatus.Stopped or
            GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed;

    private static bool IsPlaying(GlobalSystemMediaTransportControlsSessionPlaybackInfo playback) =>
        playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

    private static (double Position, double Duration, double Rate) Position(
        GlobalSystemMediaTransportControlsSessionTimelineProperties timeline,
        GlobalSystemMediaTransportControlsSessionPlaybackInfo playback)
    {
        var duration = Math.Max(0, (timeline.EndTime - timeline.StartTime).TotalSeconds);
        var position = (timeline.Position - timeline.StartTime).TotalSeconds;
        var reportedRate = playback.PlaybackRate;
        var rate = reportedRate is { } value && double.IsFinite(value) ? Math.Max(0, value) : 1;
        if (IsPlaying(playback) && timeline.LastUpdatedTime > DateTimeOffset.MinValue)
            position += Math.Max(0, (DateTimeOffset.UtcNow - timeline.LastUpdatedTime).TotalSeconds) * rate;
        return (Math.Clamp(position, 0, duration), duration, rate);
    }

    private void RemoveSession(string id)
    {
        sessions.Remove(id);
        artwork.Remove(id);
        appNames.Remove(id);
    }

    private async Task<string?> ReadArtwork(string id, GlobalSystemMediaTransportControlsSessionMediaProperties properties)
    {
        // Cache belongs to a specific live session and track. A new source/track can never reuse its predecessor's cover.
        var key = string.Join('\0', properties.Title, properties.Artist, properties.AlbumTitle, properties.TrackNumber.ToString());
        if (artwork.TryGetValue(id, out var cached) && cached.Key == key && DateTimeOffset.UtcNow < cached.Expires)
            return cached.Data;
        artwork.Remove(id);
        string? data = null;
        try
        {
            if (properties.Thumbnail is not null)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500));
                using var stream = await properties.Thumbnail.OpenReadAsync().AsTask(timeout.Token);
                // Bound encoded bytes, decoded dimensions, and time independently. No files or remote URLs are used.
                if (stream.Size is > 0 and <= 262144)
                {
                    var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(timeout.Token);
                    if (decoder.PixelWidth is > 0 and <= 2048 && decoder.PixelHeight is > 0 and <= 2048)
                    {
                        using var input = stream.GetInputStreamAt(0);
                        using var reader = new DataReader(input);
                        var bytes = new byte[(int)stream.Size];
                        if (await reader.LoadAsync((uint)bytes.Length).AsTask(timeout.Token) == bytes.Length)
                        {
                            reader.ReadBytes(bytes);
                            // Derive MIME from bytes, never trust a source-supplied SVG or arbitrary data URI.
                            var mime = ImageMime(bytes);
                            if (mime is not null) data = "data:" + mime + ";base64," + Convert.ToBase64String(bytes);
                        }
                    }
                }
            }
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or IOException or UnauthorizedAccessException or OperationCanceledException or ArgumentException or InvalidOperationException) { }
        artwork[id] = new(key, data, DateTimeOffset.UtcNow.AddSeconds(data is null ? 10 : 60));
        return data;
    }

    private static string? ImageMime(byte[] bytes)
    {
        if (bytes.Length >= 8 && bytes.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 })) return "image/png";
        if (bytes.Length >= 3 && bytes[0] == 255 && bytes[1] == 216 && bytes[2] == 255) return "image/jpeg";
        if (bytes.Length >= 12 && System.Text.Encoding.ASCII.GetString(bytes, 0, 4) == "RIFF" && System.Text.Encoding.ASCII.GetString(bytes, 8, 4) == "WEBP") return "image/webp";
        return null;
    }

    private sealed record ArtworkCache(string Key, string? Data, DateTimeOffset Expires);

    // No event subscriptions or native handles are retained. Do not mutate the session map
    // here: a final asynchronous read may still be completing when the host closes.
    public void Dispose() { disposed = true; }
}
