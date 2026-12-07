using System.Text.RegularExpressions;
using System.Globalization;
using System.Net;
using System.Text.Json;

namespace SideWidget.Remote;

public static partial class YandexTrack
{
    static readonly HttpClient Metadata = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(4) };
    static readonly HttpClient Catalog = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(4), MaxResponseContentBufferSize = 2 * 1024 * 1024 };

    [GeneratedRegex(@"^/album/([0-9]{1,20})/?$", RegexOptions.CultureInvariant)]
    private static partial Regex AlbumPath();

    [GeneratedRegex(@"^/(?:album/[0-9]{1,20}/)?track/[0-9]{1,20}/?$", RegexOptions.CultureInvariant)]
    private static partial Regex TrackPath();
    [GeneratedRegex(@"<title\b[^>]*>([^<]{1,320})</title>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PageTitle();

    public static string Normalize(string value) => Normalize(value, allowAlbum: false);

    internal static string NormalizeLink(string value) => Normalize(value, allowAlbum: true);

    static string Normalize(string value, bool allowAlbum)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.IdnHost != "music.yandex.ru" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            !(TrackPath().IsMatch(uri.AbsolutePath) || allowAlbum && AlbumPath().IsMatch(uri.AbsolutePath)))
            throw new RemoteFault("Укажите ссылку на трек Яндекс Музыки.");
        return "https://music.yandex.ru" + uri.AbsolutePath.TrimEnd('/');
    }

    internal static string? AlbumId(string normalizedLink)
    {
        var match = AlbumPath().Match(new Uri(normalizedLink).AbsolutePath);
        return match.Success ? match.Groups[1].Value : null;
    }

    internal static async Task<string> ResolveAlbum(string albumUrl, string albumId, RemotePlayback active, CancellationToken token)
    {
        try
        {
            using var response = await Catalog.GetAsync($"https://api.music.yandex.net/albums/{albumId}/with-tracks", token);
            response.EnsureSuccessStatusCode();
            using var catalog = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(token));
            return FindAlbumTrack(albumUrl, active, catalog.RootElement)
                ?? throw new RemoteFault("Текущий трек не найден в этом альбоме. Вставьте ссылку на трек.");
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or JsonException or IOException or OperationCanceledException)
        {
            throw new RemoteFault("Не удалось получить список треков альбома. Вставьте ссылку на трек.");
        }
    }

    public static string? FindAlbumTrack(string albumUrl, RemotePlayback active, JsonElement catalog)
    {
        var albumId = AlbumId(NormalizeLink(albumUrl));
        if (albumId is null || !active.Playing || string.IsNullOrWhiteSpace(active.Title) ||
            string.IsNullOrWhiteSpace(active.Artist) || catalog.ValueKind != JsonValueKind.Object ||
            !catalog.TryGetProperty("result", out var album) || album.ValueKind != JsonValueKind.Object ||
            Field(album, "id") != albumId ||
            !string.IsNullOrWhiteSpace(active.Album) && !EqualsText(active.Album, Field(album, "title")) ||
            !album.TryGetProperty("volumes", out var volumes) || volumes.ValueKind != JsonValueKind.Array)
            return null;

        var candidates = volumes.EnumerateArray().Where(volume => volume.ValueKind == JsonValueKind.Array)
            .SelectMany(volume => volume.EnumerateArray())
            .Where(track => MatchesTrack(track, active))
            .Select(track => (Id: Field(track, "id"), Duration: Field(track, "durationMs")))
            .Where(track => track.Id is { Length: > 0 and <= 20 } && track.Id.All(char.IsAsciiDigit))
            .ToArray();
        var ids = candidates.Select(track => track.Id).Distinct().Take(2).ToArray();
        if (ids.Length > 1 && active.Duration > 0)
        {
            // Different versions often share the title and artist in Windows media metadata.
            ids = candidates.Where(track =>
                    long.TryParse(track.Duration, NumberStyles.None, CultureInfo.InvariantCulture, out var milliseconds) &&
                    Math.Abs(milliseconds / 1000d - active.Duration) <= 2)
                .Select(track => track.Id).Distinct().Take(2).ToArray();
        }
        return ids.Length == 1 ? $"https://music.yandex.ru/album/{albumId}/track/{ids[0]}" : null;
    }

    static bool MatchesTrack(JsonElement track, RemotePlayback active)
    {
        if (track.ValueKind != JsonValueKind.Object || Field(track, "title") is not { Length: > 0 } title ||
            !track.TryGetProperty("artists", out var artists) || artists.ValueKind != JsonValueKind.Array)
            return false;
        var version = Field(track, "version");
        if (!EqualsText(active.Title, title) &&
            (string.IsNullOrWhiteSpace(version) || !EqualsText(active.Title, title + " " + version) &&
                !EqualsText(active.Title, title + " (" + version + ")")))
            return false;
        var names = artists.EnumerateArray().Where(artist => artist.ValueKind == JsonValueKind.Object)
            .Select(artist => Field(artist, "name")).Where(name => !string.IsNullOrWhiteSpace(name)).ToArray();
        return names.Any(name => EqualsText(active.Artist, name)) || EqualsText(active.Artist, string.Join(", ", names));
    }

    static string? Field(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value.ValueKind switch
        {
            JsonValueKind.String => value.GetString(),
            JsonValueKind.Number => value.GetRawText(),
            _ => null
        } : null;

    static bool EqualsText(string left, string? right) =>
        string.Equals(left.Trim(), right?.Trim(), StringComparison.OrdinalIgnoreCase);

    public static Uri? DesktopUri(string value)
    {
        var path = new Uri(Normalize(value)).AbsolutePath;
        return path.StartsWith("/album/", StringComparison.Ordinal) ? new Uri("yandexmusic:/" + path) : null;
    }

    public static async Task<string?> ReadTitle(string value, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(TimeSpan.FromSeconds(4));
        using var response = await Metadata.GetAsync(Normalize(value), HttpCompletionOption.ResponseHeadersRead, limit.Token);
        if (!response.IsSuccessStatusCode) return null;
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(limit.Token));
        var buffer = new char[64 * 1024];
        var length = 0;
        while (length < buffer.Length)
        {
            var read = await reader.ReadAsync(buffer.AsMemory(length, Math.Min(4096, buffer.Length - length)), limit.Token);
            if (read == 0) break;
            length += read;
            var match = PageTitle().Match(new string(buffer, 0, length));
            if (!match.Success) continue;
            var title = WebUtility.HtmlDecode(match.Groups[1].Value).Trim();
            const string suffix = " слушать онлайн на Яндекс Музыке";
            return title.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) ? title[..^suffix.Length].Trim() : null;
        }
        return null;
    }
}
