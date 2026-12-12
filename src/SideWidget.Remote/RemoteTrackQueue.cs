using System.Text.Json;

namespace SideWidget.Remote;

public sealed record RemotePlayback(string Id, string Source, string Title, string Artist, bool Playing,
    double Position, double Duration, double Rate, long Timestamp, bool Stopped = false)
{
    public string? Album { get; init; }
    public bool Idle => !Playing && (Stopped || Duration > 0 && Position >= Duration);

    // Independent player reports are a fallback when Windows has no media clock.
    // Unknown timing still indicates a non-empty player and must never trigger idle start.
    public static RemotePlayback? FromPlayer(string source, string title, string artist, JsonElement state)
    {
        if (state.ValueKind != JsonValueKind.Object || !state.TryGetProperty("playing", out var flag) ||
            flag.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return null;
        static double? Number(JsonElement data, string key) =>
            data.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
            value.TryGetDouble(out var number) && double.IsFinite(number) ? number : null;
        var duration = Number(state, "duration");
        var position = Number(state, "position");
        var timed = duration is > 0 and <= 86400 && position is >= 0 && position <= duration + 1;
        var rate = Number(state, "rate") is > 0 and <= 16 and { } speed ? speed : 1;
        var stopped = state.TryGetProperty("stopped", out var stop) && stop.ValueKind == JsonValueKind.True;
        return new(source, source, title, artist, flag.GetBoolean(), timed ? Math.Min(position!.Value, duration!.Value) : 0,
            timed ? duration!.Value : 0, rate, Environment.TickCount64, stopped);
    }
}

public sealed record MusicQueueTrack(string Id, string Url, string? Title);
public sealed record MusicQueueState(MusicQueueTrack[] Tracks, string? StartingId, string? Error, string? ErrorId);

sealed class RemoteTrackQueue
{
    sealed record Entry(string Id, string Url, string Owner, string? Title = null);

    readonly object gate = new();
    readonly List<Entry> tracks = [];
    Entry? starting;
    RemotePlayback? previous;
    RemotePlayback? consumedEnd;
    long ignoreEndUntil;
    string? playerId;
    string? playerSource;
    string? error, errorId;
    long playbackRevision;
    long? idleSince;

    public (int Count, string? Error) Summary(Func<string, bool> allowed)
    {
        lock (gate) { Prune(allowed); return (tracks.Count, error); }
    }

    public void Move(string id, string? beforeId, Func<string, bool> allowed)
    {
        lock (gate)
        {
            Prune(allowed);
            if (id == starting?.Id) throw new RemoteFault("Трек уже запускается.");
            var from = tracks.FindIndex(entry => entry.Id == id);
            var to = beforeId is null ? tracks.Count : tracks.FindIndex(entry => entry.Id == beforeId);
            if (from < 0 || to < 0) throw new RemoteFault("Очередь уже изменилась. Выберите трек ещё раз.");
            if (from == to) return;
            var item = tracks[from];
            tracks.RemoveAt(from);
            tracks.Insert(to > from ? to - 1 : to, item);
        }
    }

    public void Remove(string id, Func<string, bool> allowed)
    {
        lock (gate)
        {
            if (id == starting?.Id) throw new RemoteFault("Трек уже запускается.");
            if (tracks.RemoveAll(entry => entry.Id == id) == 0) throw new RemoteFault("Трека больше нет в очереди.");
            Prune(allowed);
        }
    }

    public (string? Player, long Revision, bool CheckIdle, bool WasPlaying)? WatchPlayer(Func<string, bool> allowed)
    {
        lock (gate)
        {
            Prune(allowed);
            if (idleSince is { } time && Environment.TickCount64 - time > 6000) idleSince = null;
            return tracks.Count > 0 && starting is null
                ? (playerId, playbackRevision, idleSince is { } added && Environment.TickCount64 - added >= 1200, previous?.Playing == true) : null;
        }
    }

    public MusicQueueState State(Func<string, bool> allowed)
    {
        lock (gate)
        {
            Prune(allowed);
            return new(tracks.Select(track => new MusicQueueTrack(track.Id, track.Url, track.Title)).ToArray(),
                starting?.Id, error, errorId);
        }
    }

    public string Add(string url, string owner, string? selected, Func<string, bool> allowed)
    {
        lock (gate)
        {
            Prune(allowed);
            if (tracks.Count >= 50) throw new RemoteFault("В очереди уже 50 треков.");
            if (tracks.Count == 0)
            {
                playerId = selected;
                idleSince = Environment.TickCount64;
                playbackRevision++;
            }
            var entry = new Entry(Guid.NewGuid().ToString("N"), url, owner);
            tracks.Add(entry);
            return entry.Id;
        }
    }

    public void SetTitle(string id, string title)
    {
        lock (gate)
        {
            var index = tracks.FindIndex(entry => entry.Id == id);
            if (index >= 0) tracks[index] = tracks[index] with { Title = title };
        }
    }

    public void Follow(string? id)
    {
        lock (gate)
        {
            if (tracks.Count == 0 || starting is not null) return;
            playerId = id;
            idleSince = null;
            playerSource = null;
            previous = null;
            playbackRevision++;
        }
    }

    public void ResetPlayback(bool keepIdleCheck = false)
    {
        lock (gate)
        {
            if (!keepIdleCheck) idleSince = null;
            previous = null;
            playbackRevision++;
        }
    }

    public RemoteCommand? Observe(RemotePlayback? sample, long revision, Func<string, bool> allowed, bool idle = false, bool unavailable = false)
    {
        lock (gate)
        {
            Prune(allowed);
            if (revision != playbackRevision || tracks.Count == 0 || starting is not null) return null;
            if (unavailable || sample is { Playing: true, Duration: <= 0 })
            {
                // A missing clock or an ambiguous tab is not an end-of-track event.
                previous = null;
                idleSince = null;
                return null;
            }
            if (idle && idleSince is not null && (sample is null || sample.Idle))
                return Start(tracks[0], sample?.Id ?? playerId, sample?.Source ?? playerSource, allowed);
            // A successful launch can race GSMTC. Some players briefly publish the old song
            // as playing at its final position again before the new metadata arrives.
            if (consumedEnd is { } ended && sample is not null)
            {
                if (Environment.TickCount64 < ignoreEndUntil && sample.Id == ended.Id &&
                    sample.Title == ended.Title && sample.Artist == ended.Artist &&
                    sample.Duration > 0 && sample.Position >= sample.Duration - 3) return null;
                consumedEnd = null;
            }
            var prior = previous;
            previous = sample;
            if (sample is not null)
            {
                if (!sample.Idle) idleSince = null;
                playerId = sample.Id;
                playerSource = sample.Source;
            }
            if (prior is null || !Ended(prior, sample)) return null;
            consumedEnd = prior;
            ignoreEndUntil = Environment.TickCount64 + 4000;
            return Start(tracks[0], null, prior.Source, allowed);
        }
    }

    public RemoteCommand Play(string id, string? selected, Func<string, bool> allowed)
    {
        lock (gate)
        {
            Prune(allowed);
            if (starting is not null) throw new RemoteFault("Трек из очереди уже запускается.");
            var entry = tracks.Find(entry => entry.Id == id) ?? throw new RemoteFault("Трека больше нет в очереди.");
            return Start(entry, selected ?? playerId, selected is null || selected == playerId ? playerSource : null, allowed);
        }
    }

    RemoteCommand Start(Entry entry, string? selected, string? source, Func<string, bool> allowed)
    {
        starting = entry;
        idleSince = null;
        errorId = error = null;
        previous = null;
        if (selected is not null) playerId = selected;
        playerSource = source;
        playbackRevision++;
        return new(entry.Id, "track", selected, TrackUrl: entry.Url)
        {
            QueueId = entry.Id,
            PlaybackSource = source,
            StillAuthorized = () => entry.Owner.Length == 0 || allowed(entry.Owner)
        };
    }

    public void Finish(string id, string? failure)
    {
        lock (gate)
        {
            if (starting?.Id != id) return;
            if (failure is null) tracks.RemoveAll(entry => entry.Id == id);
            error = failure;
            errorId = failure is null ? null : id;
            starting = null;
            previous = null;
        }
    }

    void Prune(Func<string, bool> allowed)
    {
        tracks.RemoveAll(track => track.Id != starting?.Id && track.Owner.Length != 0 && !allowed(track.Owner));
        if (errorId is not null && !tracks.Any(t => t.Id == errorId)) errorId = error = null;
        if (tracks.Count != 0) return;
        idleSince = null;
        if (playerId is not null || previous is not null) playbackRevision++;
        error = null;
        playerId = null;
        consumedEnd = null;
        playerSource = null;
        previous = null;
    }

    static bool SamePlayer(string current, string prior)
    {
        if (string.Equals(current, prior, StringComparison.OrdinalIgnoreCase)) return true;
        if (MusicRoom.IsNextMusic(current) && MusicRoom.IsNextMusic(prior)) return true;
        // A plug-in ID and a Windows app ID can describe the same player.
        return (current.StartsWith("browser:", StringComparison.Ordinal) || prior.StartsWith("browser:", StringComparison.Ordinal)) &&
            MusicRoom.BrowserForSource(current) is { } browser && MusicRoom.BrowserForSource(prior) == browser;
    }

    static bool Ended(RemotePlayback prior, RemotePlayback? sample)
    {
        if (!prior.Playing || prior.Duration <= 0 || prior.Position <= 0 || prior.Rate <= 0) return false;
        if (sample is not null && !SamePlayer(sample.Source, prior.Source)) return false;
        var sameTrack = sample is not null && sample.Title == prior.Title && sample.Artist == prior.Artist;
        var elapsed = (sample?.Timestamp ?? Environment.TickCount64) - prior.Timestamp;
        // GSMTC often rounds the final position, resets it to zero or swaps the metadata
        // before reporting the exact end. An ordinary pause or a mid-song skip is not an end.
        var nearEnd = elapsed is >= 0 and <= 3000 &&
            (prior.Duration - prior.Position) / prior.Rate <= elapsed / 1000d + .75;
        if (!sameTrack) return nearEnd;
        if (!nearEnd) return false;
        if (sample!.Idle) return true;
        if (sample.Position < 1 && prior.Position > 2) return true;
        return !sample.Playing && sample.Duration > 0 && sample.Duration - sample.Position <= .5;
    }
}
