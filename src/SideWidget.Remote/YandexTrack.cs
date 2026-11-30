using System.Text.RegularExpressions;

namespace SideWidget.Remote;

public static partial class YandexTrack
{
    [GeneratedRegex(@"^/(?:album/[0-9]{1,20}/)?track/[0-9]{1,20}/?$", RegexOptions.CultureInvariant)]
    private static partial Regex TrackPath();

    public static string Normalize(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.IdnHost != "music.yandex.ru" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            !TrackPath().IsMatch(uri.AbsolutePath))
            throw new RemoteFault("Укажите ссылку на трек Яндекс Музыки.");
        return "https://music.yandex.ru" + uri.AbsolutePath.TrimEnd('/');
    }
}
