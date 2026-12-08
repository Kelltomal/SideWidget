using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SideWidget.Infrastructure;

[JsonConverter(typeof(JsonStringEnumConverter<GitHubUpdateStatus>))]
public enum GitHubUpdateStatus
{
    [JsonStringEnumMemberName("available")]
    Available,
    [JsonStringEnumMemberName("current")]
    Current,
    [JsonStringEnumMemberName("unpublished")]
    Unpublished,
    [JsonStringEnumMemberName("unavailable")]
    Unavailable,
    [JsonStringEnumMemberName("rate_limited")]
    RateLimited,
    [JsonStringEnumMemberName("forbidden")]
    Forbidden,
    [JsonStringEnumMemberName("auth_required")]
    AuthRequired,
}

public sealed record GitHubUpdateResult(
    GitHubUpdateStatus Status,
    string CurrentVersion,
    string? LatestVersion = null,
    string? ReleaseUrl = null,
    bool HasPortableAsset = false,
    GitHubPortableAsset? PortableAsset = null,
    DateTimeOffset? RetryAt = null)
{
    public GitHubPortableAsset? PortableDeltaAsset { get; init; }
}

public sealed record GitHubPortableAsset(string Tag, string Name, long Size, string Sha256)
{
    public Uri DownloadUrl => new($"https://github.com/Kelltomal/SideWidget/releases/download/{Tag}/{Name}");

    [JsonIgnore]
    public bool IsLite => Name.EndsWith("-lite-win-x64.zip", StringComparison.Ordinal);

    internal static string ArchiveName(Version version, bool lite) =>
        $"SideWidget-{version}-{(lite ? "lite" : "portable")}-win-x64.zip";

    internal static string PortableDeltaName(Version version) => $"SideWidget-{version}-portable-update-win-x64.zip";

    internal static string LegacyArchiveName(Version version) => $"SideWidget-{version}-win-x64.zip";
}

public sealed record GitHubMusicExtension(Version Version)
{
    public Uri DownloadUrl => new($"https://github.com/Kelltomal/SideWidget/releases/download/music-extension-v{Version}/SideWidget-Music-Extension-{Version}.zip");
}

public sealed class GitHubUpdates(HttpClient? transport = null)
{
    const string Repository = "Kelltomal/SideWidget";
    public const string ReleasesPage = $"https://github.com/{Repository}/releases/latest";
    const int ResponseLimit = 1024 * 1024;
    static readonly Uri LatestRelease = new($"https://api.github.com/repos/{Repository}/releases/latest");
    static readonly HttpClient PublicClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
    });

    public Task<GitHubUpdateResult> CheckAsync(Version currentVersion, CancellationToken cancellationToken = default) =>
        CheckAsync(currentVersion, lite: false, cancellationToken);

    public async Task<GitHubMusicExtension?> GetMusicExtensionAsync(CancellationToken cancellationToken = default)
    {
        const string prefix = "music-extension-v";
        const int pageSize = 30;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        GitHubMusicExtension? latest = null;
        for (var page = 1; page <= 10; page++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"https://api.github.com/repos/{Repository}/releases?per_page={pageSize}&page={page}");
            request.Headers.UserAgent.ParseAdd("SideWidget");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.Add("X-GitHub-Api-Version", "2026-03-10");
            using var response = await (transport ?? PublicClient)
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await response.Content.LoadIntoBufferAsync(ResponseLimit, deadline.Token).ConfigureAwait(false);
            using var document = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(deadline.Token).ConfigureAwait(false));
            if (document.RootElement.ValueKind != JsonValueKind.Array) throw new JsonException();
            foreach (var release in document.RootElement.EnumerateArray())
            {
                if (release.ValueKind != JsonValueKind.Object ||
                    !release.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False ||
                    !release.TryGetProperty("prerelease", out var preview) || preview.ValueKind != JsonValueKind.False ||
                    ReadString(release, "tag_name") is not { Length: > 0 and <= 48 } tag ||
                    !tag.StartsWith(prefix, StringComparison.Ordinal)) continue;
                var name = tag[prefix.Length..];
                if (!Version.TryParse(name, out var version) || version.Build < 0 || version.Revision >= 0 ||
                    name != version.ToString() || latest is not null && version <= latest.Version ||
                    !release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) continue;
                if (assets.EnumerateArray().Any(asset => IsUploadedZip(asset, $"SideWidget-Music-Extension-{version}.zip")))
                    latest = new(version);
            }
            if (document.RootElement.GetArrayLength() < pageSize) break;
        }
        return latest;
    }

    public async Task<GitHubUpdateResult> CheckAsync(Version currentVersion, bool lite, CancellationToken cancellationToken = default,
        bool preferLite = false, string? accessToken = null)
    {
        // Assembly versions generally add a fourth, zero revision component.
        var current = currentVersion.Revision > 0
            ? currentVersion
            : new Version(currentVersion.Major, currentVersion.Minor, Math.Max(0, currentVersion.Build));
        var unavailable = new GitHubUpdateResult(GitHubUpdateStatus.Unavailable, current.ToString());
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));

        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, LatestRelease);
            request.Headers.UserAgent.ParseAdd("SideWidget");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.Add("X-GitHub-Api-Version", "2026-03-10");
            if (accessToken is not null)
                request.Headers.Authorization = new("Bearer", accessToken);
            using var response = await (transport ?? PublicClient)
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token).ConfigureAwait(false);

            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                var depleted = response.Headers.TryGetValues("X-RateLimit-Remaining", out var values) &&
                    values.Contains("0", StringComparer.Ordinal);
                var limited = response.StatusCode == HttpStatusCode.TooManyRequests ||
                    depleted || response.Headers.RetryAfter is not null;
                return unavailable with
                {
                    Status = limited ? GitHubUpdateStatus.RateLimited : GitHubUpdateStatus.Forbidden,
                    ReleaseUrl = ReleasesPage,
                    RetryAt = limited ? ReadRetryTime(response, depleted) : null,
                };
            }
            if (response.StatusCode == HttpStatusCode.Unauthorized && accessToken is not null)
                return unavailable with { Status = GitHubUpdateStatus.AuthRequired, ReleaseUrl = ReleasesPage };
            if (response.StatusCode == HttpStatusCode.NotFound)
                return unavailable with { Status = GitHubUpdateStatus.Unpublished };
            if (response.StatusCode != HttpStatusCode.OK)
                return unavailable;

            await response.Content.LoadIntoBufferAsync(ResponseLimit, deadline.Token).ConfigureAwait(false);
            var bytes = await response.Content.ReadAsByteArrayAsync(deadline.Token).ConfigureAwait(false);
            using var document = JsonDocument.Parse(bytes);
            var release = document.RootElement;

            if (release.ValueKind != JsonValueKind.Object ||
                !release.TryGetProperty("draft", out var draft) || draft.ValueKind != JsonValueKind.False ||
                !release.TryGetProperty("prerelease", out var prerelease) || prerelease.ValueKind != JsonValueKind.False ||
                ReadString(release, "tag_name") is not { Length: > 0 and <= 33 } tag)
                return unavailable;

            var versionText = tag[0] is 'v' or 'V' ? tag[1..] : tag;
            // Canonical three-part versions make the original tag safe as a single URL segment.
            if (!Version.TryParse(versionText, out var latest) || latest.Build < 0 || latest.Revision >= 0 ||
                versionText != latest.ToString())
                return unavailable;

            if (latest <= current)
                return new(GitHubUpdateStatus.Current, unavailable.CurrentVersion, versionText);

            var (hasPortableAsset, verified) = lite || preferLite
                ? FindPortable(release, tag, GitHubPortableAsset.ArchiveName(latest, lite: true)) : default;
            if (!lite && verified is null)
            {
                (hasPortableAsset, verified) = FindPortable(release, tag, GitHubPortableAsset.ArchiveName(latest, lite: false));
                if (!hasPortableAsset)
                    (hasPortableAsset, verified) = FindPortable(release, tag, GitHubPortableAsset.LegacyArchiveName(latest));
            }
            var delta = lite || verified is null ? null : FindPortable(release, tag, GitHubPortableAsset.PortableDeltaName(latest)).Verified;
            return new(GitHubUpdateStatus.Available, unavailable.CurrentVersion, versionText,
                $"https://github.com/{Repository}/releases/tag/{tag}", hasPortableAsset, verified)
            {
                PortableDeltaAsset = delta
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return unavailable;
        }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException)
        {
            return unavailable;
        }
    }

    static DateTimeOffset? ReadRetryTime(HttpResponseMessage response, bool depleted)
    {
        var now = DateTimeOffset.UtcNow;
        var retryAfter = response.Headers.RetryAfter;
        var retryAt = retryAfter?.Date;
        if (retryAfter?.Delta is { } delta && delta > TimeSpan.Zero && delta <= TimeSpan.FromDays(1))
            retryAt = now + delta;
        if (depleted && response.Headers.TryGetValues("X-RateLimit-Reset", out var values) &&
            long.TryParse(values.FirstOrDefault(), System.Globalization.NumberStyles.None,
                System.Globalization.CultureInfo.InvariantCulture, out var unix) &&
            unix > now.ToUnixTimeSeconds() && unix <= now.AddDays(1).ToUnixTimeSeconds())
        {
            var reset = DateTimeOffset.FromUnixTimeSeconds(unix);
            if (retryAt is null || reset > retryAt) retryAt = reset;
        }
        return retryAt > now ? retryAt : null;
    }

    static (bool Uploaded, GitHubPortableAsset? Verified) FindPortable(JsonElement release, string tag, string name)
    {
        if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            return (false, null);
        var portable = assets.EnumerateArray().FirstOrDefault(asset => IsUploadedZip(asset, name));
        if (portable.ValueKind != JsonValueKind.Object)
            return (false, null);
        var digest = ReadString(portable, "digest");
        var verified = digest is { Length: 71 } && digest.StartsWith("sha256:", StringComparison.Ordinal) &&
            digest[7..].All(Uri.IsHexDigit)
            ? new GitHubPortableAsset(tag, name, portable.GetProperty("size").GetInt64(), digest[7..]) : null;
        return (true, verified);
    }

    static bool IsUploadedZip(JsonElement asset, string expectedName) =>
        asset.ValueKind == JsonValueKind.Object &&
        ReadString(asset, "name") == expectedName && ReadString(asset, "state") == "uploaded" &&
        asset.TryGetProperty("size", out var size) && size.ValueKind == JsonValueKind.Number && size.TryGetInt64(out var bytes) && bytes > 0;

    static string? ReadString(JsonElement obj, string key)
    {
        if (!obj.TryGetProperty(key, out var property) || property.ValueKind != JsonValueKind.String)
            return null;
        try
        {
            return property.GetString();
        }
        catch (InvalidOperationException)
        {
            // A syntactically valid JSON string can still contain an invalid Unicode escape.
            return null;
        }
    }
}
