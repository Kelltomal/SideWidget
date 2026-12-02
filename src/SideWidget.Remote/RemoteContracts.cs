namespace SideWidget.Remote;

public sealed record RemoteCommand(string RequestId, string Command, string? Id = null,
    double? PositionSeconds = null, double? Volume = null, bool? Muted = null, string? TrackUrl = null)
{
    [System.Text.Json.Serialization.JsonIgnore]
    public Func<bool>? StillAuthorized { get; init; }
}

public sealed record RemotePermissions(bool Playback, bool Volume, bool Tracks)
{
    public static RemotePermissions Legacy { get; } = new(true, true, false);
    public bool Allows(string command) => command switch
    {
        "volume" or "mute" => Volume,
        "track" => Tracks,
        _ => Playback
    };
}

public sealed record MusicRoom(Guid Id, string Name, string SourceId, string OutputId, double VolumeLimit,
    string? DnsName = null, string? CertificateThumbprint = null)
{
    public static bool IsDnsName(string value) => value.Length <= 251 && value.Contains('.') &&
        !value.EndsWith('.') && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-') &&
        Uri.CheckHostName(value) == UriHostNameType.Dns;

    public string? ResolveSource(IEnumerable<string> activeIds)
    {
        var ids = activeIds.ToArray();
        if (ids.Contains(SourceId, StringComparer.Ordinal)) return SourceId;

        // MediaService builds IDs from the Windows source identity and a transient GUID.
        var app = ApplicationId(SourceId);
        if (app is null) return null;
        var matches = ids.Where(id => ApplicationId(id) == app).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private static string? ApplicationId(string id)
    {
        var separator = id.LastIndexOf(':');
        return separator > 0 && Guid.TryParseExact(id.AsSpan(separator + 1), "N", out _)
            ? id[..separator] : null;
    }

    public void Validate()
    {
        if (Id == Guid.Empty || string.IsNullOrWhiteSpace(Name) || Name.Length > 60 || Name.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(SourceId) || SourceId.Length > 256 ||
            string.IsNullOrWhiteSpace(OutputId) || OutputId.Length > 4096 ||
            !double.IsFinite(VolumeLimit) || VolumeLimit is < 0.01 or > 1)
            throw new RemoteFault("Проверьте имя комнаты, источник, устройство вывода и предел громкости.");
        if ((DnsName is null) != (CertificateThumbprint is null) ||
            DnsName is not null && (!IsDnsName(DnsName) || CertificateThumbprint is not { Length: 40 } || !CertificateThumbprint.All(Uri.IsHexDigit)))
            throw new RemoteFault("Укажите DNS-имя комнаты и отпечаток сертификата Windows из 40 шестнадцатеричных символов.");
    }
}

public sealed record RemoteConfiguration(int Version = 1, bool Enabled = false, string? AdapterId = null, int Port = 47831, int SetupPort = 47830, MusicRoom? Room = null, bool LanAccess = true)
{
    public string SecureOrigin(System.Net.IPAddress address) => $"https://{Room?.DnsName?.ToLowerInvariant() ?? address.ToString()}:{Port}";
    public void Validate()
    {
        Room?.Validate();
        if (Version != 1 || Port is < 1024 or > 65535 || SetupPort is < 1024 or > 65535 || Port == SetupPort || AdapterId?.Length > 256)
            throw new RemoteFault("Проверьте сетевой адаптер и разные порты от 1024 до 65535.");
    }
}
