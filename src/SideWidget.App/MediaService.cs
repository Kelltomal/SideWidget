using Windows.Media.Control;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace SideWidget.App;

internal sealed record WaveformPlayback(string Id, string Title, string Artist, string? Source, bool Playing,
    double Position, double Duration, double Rate, long Timestamp)
{
    public string? Album { get; init; }
}

public sealed class MediaService : IDisposable
{
    private static readonly TimeSpan OperationLimit = TimeSpan.FromSeconds(2);
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly Dictionary<string, GlobalSystemMediaTransportControlsSession> sessions = new(StringComparer.Ordinal);
    private readonly OrderedDictionary<string, string> recentTrackSources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ArtworkCache> artwork = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> appNames = new(StringComparer.Ordinal);
    private GlobalSystemMediaTransportControlsSessionManager? manager;
    private bool disposed;

    internal async Task<WaveformPlayback?> ReadWaveformPlayback(string? preferredId, CancellationToken token, bool requireUnambiguous = false)
    {
        await gate.WaitAsync(token);
        try
        {
            if (disposed) return null;
            var current = await ReadSessions(token);
            var playing = current.Where(session => IsPlaying(session.GetPlaybackInfo())).ToArray();
            var preferred = preferredId is null ? null : sessions.GetValueOrDefault(preferredId);
            if (requireUnambiguous && preferred is null && preferredId is not null)
            {
                var separator = preferredId.LastIndexOf(':');
                if (separator <= 0) return null;
                var sourceId = preferredId[..separator];
                var replacements = current.Where(session => string.Equals(session.SourceAppUserModelId, sourceId, StringComparison.OrdinalIgnoreCase)).ToArray();
                if (replacements.Length != 1) return null;
                preferred = replacements[0];
            }
            if (requireUnambiguous && preferred is null && playing.Length > 1) return null;
            var session = preferred ?? playing.FirstOrDefault() ?? current.FirstOrDefault();
            if (session is null) return null;
            var properties = await AwaitWindows(cancel => session.TryGetMediaPropertiesAsync().AsTask(cancel),
                TimeSpan.FromMilliseconds(850), token);
            var playback = session.GetPlaybackInfo();
            var (position, duration, rate) = Position(session.GetTimelineProperties(), playback);
            if (duration <= 0 && !requireUnambiguous) return null;
            var source = session.SourceAppUserModelId;
            var sourceIsUnique = !string.IsNullOrWhiteSpace(source) &&
                playing.Count(other => string.Equals(other.SourceAppUserModelId, source, StringComparison.OrdinalIgnoreCase)) <= 1;
            return new(SessionId(session), properties.Title, properties.Artist, sourceIsUnique ? source : null,
                IsPlaying(playback), position, duration, rate, Environment.TickCount64) { Album = properties.AlbumTitle };
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidOperationException or UnauthorizedAccessException)
        { return null; }
        finally { gate.Release(); }
    }

    public async Task<object> Get()
    {
        await gate.WaitAsync();
        try { return await Snapshot(); }
        finally { gate.Release(); }
    }

    internal async Task<string?> ResolveRoomSource(Func<IEnumerable<string>, string?> resolve)
    {
        await gate.WaitAsync();
        try { return resolve((await ReadSessions()).Select(SessionId)); }
        finally { gate.Release(); }
    }

    internal async Task<(bool Found, string? Source)> TrackSource(string? id, bool forLaunch = false)
    {
        await gate.WaitAsync();
        try
        {
            var current = await ReadSessions();
            if (id is not null)
            {
                if (sessions.TryGetValue(id, out var selected)) return (true, selected.SourceAppUserModelId);
                if (forLaunch && recentTrackSources.TryGetValue(id, out var source)) return (true, source);
                return (false, null);
            }
            var playing = current.Where(session => IsPlaying(session.GetPlaybackInfo())).Take(2).ToArray();
            if (forLaunch && playing.Length == 0 && current.Length == 1) return (true, current[0].SourceAppUserModelId);
            return (true, playing.Length == 1 ? playing[0].SourceAppUserModelId : null);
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

    private async Task<object> Snapshot()
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        try
        {
            var current = await ReadSessions();
            var result = new List<object>();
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
                    result.Add(new { id, title = properties.Title, artist = properties.Artist, source, appName,
                        playing, positionSeconds = duration > 0 ? position : (double?)null,
                        durationSeconds = duration > 0 ? (double?)duration : null,
                        canPlay = controls.IsPlayEnabled, canPause = controls.IsPauseEnabled,
                        canPrevious = controls.IsPreviousEnabled, canNext = controls.IsNextEnabled,
                        canSeek = controls.IsPlaybackPositionEnabled && duration > 0 && timeline.MaxSeekTime > timeline.MinSeekTime,
                        artwork = cover });
                }
                catch (OperationCanceledException) { }
                catch (Exception e) when (e is System.Runtime.InteropServices.COMException or InvalidOperationException) { RemoveSession(id); }
            }
            return new { available = true, sessions = result };
        }
        catch (Exception e) when (e is System.Runtime.InteropServices.COMException or UnauthorizedAccessException or OperationCanceledException)
        {
            sessions.Clear(); artwork.Clear(); appNames.Clear(); manager = null;
            return new { available = false, sessions = Array.Empty<object>(), message = "Системные медиасессии недоступны: " + e.Message };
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
