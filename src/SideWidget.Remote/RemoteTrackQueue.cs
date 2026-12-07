namespace SideWidget.Remote;

public sealed record RemotePlayback(string Id, string Source, string Title, string Artist, bool Playing,
    double Position, double Duration, double Rate, long Timestamp)
{
    public string? Album { get; init; }
}

sealed class RemoteTrackQueue
{
    sealed record Entry(string Id, string Url, string Owner, string? Title = null);

    readonly object gate = new();
    readonly List<Entry> tracks = [];
    Entry? starting;
    RemotePlayback? previous;
    string? playerId;
    string? playerSource;
    string? error;
    long playbackRevision;

    public (string? Player, long Revision)? WatchPlayer(Func<string, bool> allowed)
    {
        lock (gate)
        {
            Prune(allowed);
            return tracks.Count > 0 && starting is null ? (playerId, playbackRevision) : null;
        }
    }

    public object State(Func<string, bool> allowed)
    {
        lock (gate)
        {
            Prune(allowed);
            return new
            {
                tracks = tracks.Select(track => new { track.Id, track.Url, track.Title }).ToArray(),
                startingId = starting?.Id,
                error
            };
        }
    }

    public string Add(string url, string owner, string? selected, Func<string, bool> allowed)
    {
        lock (gate)
        {
            Prune(allowed);
            if (tracks.Count >= 50) throw new RemoteFault("В очереди уже 50 треков.");
            if (tracks.Count == 0) playerId = selected;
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

    public void ResetPlayback()
    {
        lock (gate)
        {
            previous = null;
            playbackRevision++;
        }
    }

    public RemoteCommand? Observe(RemotePlayback? sample, long revision, Func<string, bool> allowed)
    {
        lock (gate)
        {
            Prune(allowed);
            if (revision != playbackRevision || tracks.Count == 0 || starting is not null) return null;
            var prior = previous;
            previous = sample;
            if (sample is not null)
            {
                playerId = sample.Id;
                playerSource = sample.Source;
            }
            if (prior is null || !Ended(prior, sample)) return null;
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
        error = null;
        previous = null;
        if (selected is not null) playerId = selected;
        playerSource = source;
        playbackRevision++;
        return new(entry.Id, "track", selected, TrackUrl: entry.Url)
        {
            QueueId = entry.Id,
            PlaybackSource = source,
            StillAuthorized = () => allowed(entry.Owner)
        };
    }

    public void Finish(string id, string? failure)
    {
        lock (gate)
        {
            if (starting?.Id != id) return;
            if (failure is null) tracks.RemoveAll(entry => entry.Id == id);
            error = failure;
            starting = null;
            previous = null;
        }
    }

    void Prune(Func<string, bool> allowed)
    {
        tracks.RemoveAll(track => track.Id != starting?.Id && !allowed(track.Owner));
        if (tracks.Count != 0) return;
        if (playerId is not null || previous is not null) playbackRevision++;
        error = null;
        playerId = null;
        playerSource = null;
        previous = null;
    }

    static bool Ended(RemotePlayback prior, RemotePlayback? sample)
    {
        if (!prior.Playing || prior.Duration <= 0 || prior.Position <= 0 || prior.Rate <= 0) return false;
        var sameTrack = sample is not null && sample.Source == prior.Source && sample.Title == prior.Title &&
            sample.Artist == prior.Artist && (sample.Id == prior.Id || sample.Position >= prior.Position - 1);
        if (sameTrack) return !sample!.Playing && sample.Duration > 0 && sample.Position >= sample.Duration;
        var elapsed = (sample?.Timestamp ?? Environment.TickCount64) - prior.Timestamp;
        return elapsed is > 0 and <= 1500 &&
            (prior.Duration - prior.Position) / prior.Rate <= elapsed / 1000d + .15;
    }
}
