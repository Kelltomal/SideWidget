using System.Text.RegularExpressions;
using System.Net;

namespace SideWidget.Remote;

public static partial class YandexTrack
{
    static readonly HttpClient Metadata = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(4) };
    [GeneratedRegex(@"^/(?:album/[0-9]{1,20}/)?track/[0-9]{1,20}/?$", RegexOptions.CultureInvariant)]
    private static partial Regex TrackPath();
    [GeneratedRegex(@"<title\b[^>]*>([^<]{1,320})</title>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PageTitle();

    public static string Normalize(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.IdnHost != "music.yandex.ru" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            !TrackPath().IsMatch(uri.AbsolutePath))
            throw new RemoteFault("Укажите ссылку на трек Яндекс Музыки.");
        return "https://music.yandex.ru" + uri.AbsolutePath.TrimEnd('/');
    }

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
