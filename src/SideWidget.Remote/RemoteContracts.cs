namespace SideWidget.Remote;

public sealed record RemoteCommand(string RequestId, string Command, string? Id = null,
    double? PositionSeconds = null, double? Volume = null, bool? Muted = null, string? TrackUrl = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public Func<bool>? StillAuthorized { get; init; }
    public string? QueueId { get; init; }
    public string? BeforeId { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public string? PlaybackSource { get; init; }
}

public sealed record RemotePermissions(bool Playback, bool Volume, bool Tracks, bool Library = false)
{
    public static RemotePermissions Legacy { get; } = new(true, true, false);
    public bool Allows(string command) => command switch
    {
        "volume" or "mute" => Volume,
        "track" or "queue.add" or "queue.play" => Tracks,
        "queue.move" or "queue.remove" => Tracks && Library,
        "play" or "pause" or "previous" or "next" or "select" or "seek" => Playback,
        _ => false
    };
}

public enum MusicBrowser { Chrome, Edge, Vivaldi }

public sealed record MusicRoom(Guid Id, string Name, string SourceId, string OutputId, double VolumeLimit,
    string? DnsName = null)
{
    public static bool IsDnsName(string value) => value.Length <= 251 && value.Contains('.') &&
        !value.EndsWith('.') && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-') &&
        Uri.CheckHostName(value) == UriHostNameType.Dns;

    public static bool IsNextMusic(string? source)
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

    public static MusicBrowser? BrowserForSource(string? source)
    {
        if (source is "browser:Chrome" or "browser:Edge" or "browser:Vivaldi")
            return Enum.Parse<MusicBrowser>(source[8..]);
        var application = source?.Split('.', ':')[0];
        if (string.Equals(application, "Chrome", StringComparison.OrdinalIgnoreCase)) return MusicBrowser.Chrome;
        if (string.Equals(application, "Vivaldi", StringComparison.OrdinalIgnoreCase)) return MusicBrowser.Vivaldi;
        if (string.Equals(application, "MSEdge", StringComparison.OrdinalIgnoreCase) ||
            source?.StartsWith("Microsoft.MicrosoftEdge", StringComparison.OrdinalIgnoreCase) == true) return MusicBrowser.Edge;
        return null;
    }

    public string? ResolveSource(IEnumerable<string> activeIds)
    {
        var ids = activeIds.ToArray();
        if (ids.Contains(SourceId, StringComparer.Ordinal)) return SourceId;
        if (IsNextMusic(SourceId))
        {
            var next = ids.Where(IsNextMusic).Take(2).ToArray();
            return next.Length == 1 ? next[0] : null;
        }
        if (SourceId.StartsWith("browser:", StringComparison.Ordinal) && BrowserForSource(SourceId) is { } browser)
        {
            var tabs = ids.Where(id => BrowserForSource(id) == browser).Take(2).ToArray();
            return tabs.Length == 1 ? tabs[0] : null;
        }
        var app = ApplicationId(SourceId);
        if (app is null) return null;
        var matches = ids.Where(id => string.Equals(ApplicationId(id), app, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;

        static string? ApplicationId(string id)
        {
            var separator = id.LastIndexOf(':');
            return separator > 0 && Guid.TryParseExact(id.AsSpan(separator + 1), "N", out _) ? id[..separator] : null;
        }
    }

    public void Validate()
    {
        if (Id == Guid.Empty || string.IsNullOrWhiteSpace(Name) || Name.Length > 60 || Name.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(SourceId) || SourceId.Length > 256 ||
            string.IsNullOrWhiteSpace(OutputId) || OutputId.Length > 4096 ||
            !double.IsFinite(VolumeLimit) || VolumeLimit is < 0.01 or > 1)
            throw new RemoteFault("Проверьте имя комнаты, источник, устройство вывода и предел громкости.");
        if (DnsName is not null && !IsDnsName(DnsName))
            throw new RemoteFault("Проверьте внутреннее DNS-имя комнаты.");
    }
}

public sealed record RemoteConfiguration(int Version = 2, bool Enabled = false, string? AdapterId = null, int Port = 47831, MusicRoom? Room = null)
{
    public string Origin(System.Net.IPAddress address) => $"http://{Room?.DnsName?.ToLowerInvariant() ?? address.ToString()}:{Port}";
    public void Validate()
    {
        Room?.Validate();
        if (Version != 2 || Port is < 1024 or > 65535 || AdapterId?.Length > 256)
            throw new RemoteFault("Проверьте сетевой адаптер и порт от 1024 до 65535.");
    }
}
