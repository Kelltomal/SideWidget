using System.Text.Json;

namespace SideWidget.Remote;

// The file belongs to this PC. Only an explicit library grant can expose an on-demand snapshot.
public sealed record MusicHistorySnapshot(string Version, MusicHistoryEntry[]? Entries);

public sealed record MusicHistoryEntry(string Id, string? Url, string Title, string Artist,
    DateTimeOffset Updated, bool Sent, bool Played);

public sealed class MusicHistory
{
    const int Limit = 200;
    readonly object gate = new();
    readonly string path;
    readonly List<MusicHistoryEntry> items = [];
    string version = Guid.NewGuid().ToString("N");
    readonly Dictionary<string, string> lastBySource = new(StringComparer.OrdinalIgnoreCase);
    public bool SaveFailed { get; private set; }

    public MusicHistory(string directory)
    {
        path = Path.Combine(directory, "music-history.json");
        try
        {
            if (new FileInfo(path) is not { Exists: true, Length: <= 2097152 }) return;
            foreach (var item in JsonSerializer.Deserialize<MusicHistoryEntry?[]>(File.ReadAllText(path)) ?? [])
            {
                if (item is null || !Guid.TryParseExact(item.Id, "N", out _) || items.Any(x => x.Id == item.Id) ||
                    item.Title is not { Length: <= 240 } || item.Artist is not { Length: <= 240 } ||
                    item.Url is null && string.IsNullOrWhiteSpace(item.Title)) continue;
                try { items.Add(item with { Url = item.Url is null ? null : YandexTrack.Normalize(item.Url) }); }
                catch (RemoteFault) { continue; }
                if (items.Count >= Limit) break;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        { SaveFailed = true; }
    }

    public MusicHistoryEntry[] Entries()
    {
        lock (gate) return items.ToArray();
    }

    public MusicHistorySnapshot Snapshot(string knownVersion)
    {
        // A restart must also invalidate clients whose previous history happened to have the same size.
        lock (gate) return new(version, knownVersion == version ? null : items.ToArray());
    }

    public void Clear()
    {
        lock (gate)
        {
            items.Clear();
            // The currently playing track should not immediately come back on the next poll.
            Save();
        }
    }

    static string Clean(string? field)
    {
        var value = (field ?? "").Trim();
        return new string(value.Where(c => !char.IsControl(c)).Take(240).ToArray());
    }

    static string TrackId(string url) => url[(url.LastIndexOf('/') + 1)..];
    static bool SameTrack(MusicHistoryEntry entry, string url) =>
        entry.Url is { } known && TrackId(known) == TrackId(url);

    public MusicHistoryEntry Submitted(string url, bool sent) => Record(YandexTrack.Normalize(url), "", "", sent, false);
    public void Confirmed(string url) => Record(YandexTrack.Normalize(url), "", "", false, true);

    public void SetTitle(string url, string title)
    {
        lock (gate)
        {
            var index = items.FindIndex(entry => SameTrack(entry, url));
            if (index < 0 || items[index].Title.Length > 0) return;
            items[index] = items[index] with { Title = Clean(title) };
            Save();
        }
    }

    public void Observe(string source, string title, string? artist, string? url = null)
    {
        var name = Clean(title);
        if (name.Length == 0) return;
        var author = Clean(artist);
        if (url is not null)
        {
            try { url = YandexTrack.Normalize(url); }
            catch (RemoteFault) { url = null; }
        }
        lock (gate)
        {
            var key = name + "\0" + author + "\0" + (url is null ? "" : TrackId(url));
            if (lastBySource.GetValueOrDefault(source) == key) return;
            if (lastBySource.Count >= 128 && !lastBySource.ContainsKey(source)) lastBySource.Remove(lastBySource.Keys.First());
            lastBySource[source] = key;
            Record(url, name, author, false, true);
        }
    }

    MusicHistoryEntry Record(string? url, string title, string artist, bool sent, bool played)
    {
        lock (gate)
        {
            // Merge Windows metadata with an exact link reported by the player. Never infer a new
            // link from the current browser address or from a nearby, unrelated submission.
            var previous = url is null ? null : items.Find(entry => SameTrack(entry, url));
            bool Matches(MusicHistoryEntry item) => title.Length > 0 &&
                item.Title.Equals(title, StringComparison.OrdinalIgnoreCase) &&
                item.Artist.Equals(artist, StringComparison.OrdinalIgnoreCase);
            var metadata = items.Find(item => item.Url is null && Matches(item));
            if (url is null)
            {
                var links = items.Where(item => item.Url is not null && Matches(item)).Take(2).ToArray();
                if (links.Length == 1) previous = links[0];
            }
            previous ??= metadata;
            if (metadata is not null) items.Remove(metadata);
            if (previous is not null) items.Remove(previous);
            if (previous?.Url is { } album && album.Contains("/album/", StringComparison.Ordinal)) url = album;
            var next = new MusicHistoryEntry(previous?.Id ?? Guid.NewGuid().ToString("N"), url ?? previous?.Url,
                title.Length > 0 ? title : previous?.Title ?? "", artist.Length > 0 ? artist : previous?.Artist ?? "",
                DateTimeOffset.UtcNow, sent || previous?.Sent == true, played || previous?.Played == true);
            items.Insert(0, next);
            if (items.Count > Limit) items.RemoveRange(Limit, items.Count - Limit);
            Save();
            return next;
        }
    }

    void Save()
    {
        version = Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(items));
            File.Move(path + ".tmp", path, true);
            SaveFailed = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { SaveFailed = true; }
    }
}
