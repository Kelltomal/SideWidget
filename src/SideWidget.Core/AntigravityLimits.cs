using System.Globalization;
using System.Text.Json;

namespace SideWidget.Core;

public sealed record AntigravityWindow(double? RemainingPercent, DateTimeOffset? ResetsAt = null);

public sealed record AntigravityGroupLimits(
    string Name,
    AntigravityWindow? Weekly = null,
    AntigravityWindow? FiveHour = null);

public sealed record AntigravityManualLimits(
    AntigravityWindow? Weekly = null,
    AntigravityWindow? FiveHour = null,
    DateTimeOffset? UpdatedAt = null,
    IReadOnlyList<AntigravityGroupLimits>? Groups = null);

public sealed record AntigravityConfig(
    string? StatusFilePath = null,
    AntigravityManualLimits? Manual = null);

public sealed record AntigravityLimitsSnapshot(
    bool Available,
    DateTimeOffset CheckedAt,
    string Source,
    string? StatusFilePath,
    string? FileError,
    DateTimeOffset? FileUpdatedAt,
    AntigravityWindow? Weekly,
    AntigravityWindow? FiveHour,
    IReadOnlyList<AntigravityGroupLimits>? Groups = null);

public sealed record AntigravityQuotaIndicator(double? WeeklyRemaining, double? FiveHourRemaining)
{
    public string WeeklyText => WeeklyRemaining is not { } value
        ? "—"
        : value is > 0 and < 1
            ? "<1"
            : Math.Floor(value).ToString(CultureInfo.InvariantCulture);

    public static AntigravityQuotaIndicator? Create(bool enabled, bool running, AntigravityLimitsSnapshot limits)
    {
        if (!enabled || (!running && !limits.Available && limits.Source == "none")) return null;
        double? Clean(double? value) =>
            value is { } number && double.IsFinite(number) && number is >= 0 and <= 100
                ? Math.Round(number, 1)
                : null;
        return new(Clean(limits.Weekly?.RemainingPercent), Clean(limits.FiveHour?.RemainingPercent));
    }
}

public static class AntigravityLimitsParser
{
    public const int MaxFileBytes = 256 * 1024;
    public const int MaxPathLength = 512;

    public static string? NormalizePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var trimmed = path.Trim();
        if (trimmed.Length > MaxPathLength)
            throw new CommandFault("settings", "Путь к файлу слишком длинный.");
        return trimmed;
    }

    public static double? ValidatePercent(double? value, string fieldName)
    {
        if (value is null) return null;
        if (!double.IsFinite(value.Value) || value.Value is < 0 or > 100)
            throw new CommandFault("schema", $"Поле «{fieldName}» должно быть от 0 до 100.");
        return Math.Round(value.Value, 1);
    }

    public static DateTimeOffset? ParseResetTime(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        if (!DateTimeOffset.TryParse(text.Trim(), CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces,
                out var parsed))
            throw new CommandFault("schema", "Некорректная дата сброса. Используйте формат ISO 8601.");
        return parsed.ToUniversalTime();
    }

    public static AntigravityManualLimits? ParseAgyUsageJson(string json, DateTimeOffset now)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            MaxDepth = 16,
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException("Root element must be a JSON object.");

        var parsedGroups = new List<AntigravityGroupLimits>();
        CollectAgyGroups(root, now, parsedGroups);
        if (parsedGroups.Count > 0)
        {
            var primary = parsedGroups.FirstOrDefault(g => g.Name.Contains("gemini", StringComparison.OrdinalIgnoreCase))
                ?? parsedGroups[0];
            return new AntigravityManualLimits(primary.Weekly, primary.FiveHour, now.ToUniversalTime(), parsedGroups);
        }

        var buckets = new List<JsonElement>();
        CollectAgyBuckets(root, buckets);
        if (buckets.Count == 0)
            return ParseStatusJson(json);

        AntigravityWindow? weekly = null;
        AntigravityWindow? fiveHour = null;
        foreach (var bucket in buckets)
        {
            if (bucket.ValueKind != JsonValueKind.Object) continue;
            var remaining = ReadAgyRemainingPercent(bucket);
            var resetsAt = ReadDate(bucket, ["reset_time", "resetTime", "resets_at", "resetsAt"]);
            if (remaining is null && resetsAt is null) continue;

            var window = new AntigravityWindow(remaining, resetsAt);
            var kind = ClassifyAgyWindow(bucket, resetsAt, now);
            if (kind == "weekly")
            {
                if (weekly is null || (window.RemainingPercent is { } w && (weekly.RemainingPercent is null || w < weekly.RemainingPercent)))
                    weekly = window;
            }
            else if (kind == "fiveHour")
            {
                if (fiveHour is null || (window.RemainingPercent is { } f && (fiveHour.RemainingPercent is null || f < fiveHour.RemainingPercent)))
                    fiveHour = window;
            }
        }

        return weekly is null && fiveHour is null ? null : new AntigravityManualLimits(weekly, fiveHour, now.ToUniversalTime());
    }

    static void CollectAgyGroups(JsonElement root, DateTimeOffset now, List<AntigravityGroupLimits> target)
    {
        JsonElement container = default;
        var hasContainer = TryGetPropertyIgnoreCase(root, "command", out var cmd) && cmd.ValueKind == JsonValueKind.Object &&
            TryGetPropertyIgnoreCase(cmd, "data", out container) && container.ValueKind == JsonValueKind.Object;
        if (!hasContainer)
            hasContainer = TryGetPropertyIgnoreCase(root, "data", out container) && container.ValueKind == JsonValueKind.Object;
        if (!hasContainer)
            container = root;

        if (!TryGetPropertyIgnoreCase(container, "groups", out var groups) || groups.ValueKind != JsonValueKind.Array)
            return;

        foreach (var group in groups.EnumerateArray())
        {
            if (group.ValueKind != JsonValueKind.Object) continue;
            if (!TryGetPropertyIgnoreCase(group, "buckets", out var groupBuckets) || groupBuckets.ValueKind != JsonValueKind.Array)
                continue;
            var name = TryGetPropertyIgnoreCase(group, "name", out var nameNode) && nameNode.ValueKind == JsonValueKind.String
                ? nameNode.GetString() ?? "Antigravity"
                : "Antigravity";
            AntigravityWindow? weekly = null;
            AntigravityWindow? fiveHour = null;
            foreach (var bucket in groupBuckets.EnumerateArray())
            {
                if (bucket.ValueKind != JsonValueKind.Object) continue;
                var remaining = ReadAgyRemainingPercent(bucket);
                var resetsAt = ReadDate(bucket, ["reset_time", "resetTime", "resets_at", "resetsAt"]);
                if (remaining is null && resetsAt is null) continue;
                var window = new AntigravityWindow(remaining, resetsAt);
                var kind = ClassifyAgyWindow(bucket, resetsAt, now);
                if (kind == "weekly" && weekly is null) weekly = window;
                else if (kind == "fiveHour" && fiveHour is null) fiveHour = window;
            }
            if (weekly is not null || fiveHour is not null)
                target.Add(new AntigravityGroupLimits(name, weekly, fiveHour));
        }
    }

    static void CollectAgyBuckets(JsonElement root, List<JsonElement> target)
    {
        if (TryGetPropertyIgnoreCase(root, "command", out var cmd) && cmd.ValueKind == JsonValueKind.Object &&
            TryGetPropertyIgnoreCase(cmd, "data", out var cmdData) && cmdData.ValueKind == JsonValueKind.Object)
            CollectFromGroupsOrBuckets(cmdData, target);
        if (target.Count == 0 && TryGetPropertyIgnoreCase(root, "data", out var data) && data.ValueKind == JsonValueKind.Object)
            CollectFromGroupsOrBuckets(data, target);
        if (target.Count == 0)
            CollectFromGroupsOrBuckets(root, target);
    }

    static void CollectFromGroupsOrBuckets(JsonElement container, List<JsonElement> target)
    {
        if (TryGetPropertyIgnoreCase(container, "groups", out var groups) && groups.ValueKind == JsonValueKind.Array)
        {
            foreach (var group in groups.EnumerateArray())
            {
                if (group.ValueKind != JsonValueKind.Object) continue;
                if (TryGetPropertyIgnoreCase(group, "buckets", out var groupBuckets) && groupBuckets.ValueKind == JsonValueKind.Array)
                {
                    foreach (var bucket in groupBuckets.EnumerateArray())
                        target.Add(bucket);
                }
            }
        }
        if (TryGetPropertyIgnoreCase(container, "buckets", out var directBuckets) && directBuckets.ValueKind == JsonValueKind.Array)
        {
            foreach (var bucket in directBuckets.EnumerateArray())
                target.Add(bucket);
        }
    }

    static double? ReadAgyRemainingPercent(JsonElement bucket)
    {
        if (TryReadNumber(bucket, ["remaining_fraction", "remainingFraction"]) is { } fraction)
            return ClampPercent(fraction <= 1.0 ? fraction * 100.0 : fraction);
        if (TryReadNumber(bucket, ["remaining_percent", "remainingPercent", "remaining"]) is { } remaining)
            return ClampPercent(remaining);
        if (TryReadNumber(bucket, ["used_percent", "usedPercent", "used"]) is { } used)
            return ClampPercent(100.0 - used);
        return null;
    }

    static string? ClassifyAgyWindow(JsonElement bucket, DateTimeOffset? resetsAt, DateTimeOffset now)
    {
        if (TryReadNumber(bucket, ["window_minutes", "windowDurationMins", "windowMinutes"]) is { } minutes)
        {
            if (minutes >= 1440) return "weekly";
            if (minutes <= 600) return "fiveHour";
        }
        foreach (var key in new[] { "id", "name", "label", "window" })
        {
            if (!TryGetPropertyIgnoreCase(bucket, key, out var node) || node.ValueKind != JsonValueKind.String) continue;
            var text = node.GetString()?.ToLowerInvariant() ?? "";
            if (text.Contains("week") || text.Contains("7d")) return "weekly";
            if (text.Contains("5h") || text.Contains("5_hour") || text.Contains("five") || text.Contains("session") || text.Contains("short"))
                return "fiveHour";
        }
        if (resetsAt is { } reset)
            return (reset - now) > TimeSpan.FromHours(12) ? "weekly" : "fiveHour";
        return null;
    }

    static double? TryReadNumber(JsonElement obj, string[] keys)
    {
        foreach (var key in keys)
        {
            if (TryGetPropertyIgnoreCase(obj, key, out var value) &&
                value.ValueKind == JsonValueKind.Number &&
                value.TryGetDouble(out var number) &&
                double.IsFinite(number))
                return number;
        }
        return null;
    }

    public static AntigravityManualLimits? ParseStatusJson(string json)
    {
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            MaxDepth = 8,
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new JsonException("Root element must be a JSON object.");

        var node = TryGetPropertyIgnoreCase(root, "antigravity", out var nested) && nested.ValueKind == JsonValueKind.Object
            ? nested
            : root;

        var weekly = ReadWindow(node, ["weekly", "week", "7d", "primary"],
            ["weeklyPercent", "weekly_percent", "weekPercent"],
            ["weeklyResetsAt", "weekly_resets_at", "weekResetsAt"]);
        var fiveHour = ReadWindow(node, ["fiveHour", "five_hour", "5h", "session", "secondary"],
            ["fiveHourPercent", "five_hour_percent", "5hPercent"],
            ["fiveHourResetsAt", "five_hour_resets_at", "5hResetsAt"]);
        var updatedAt = ReadDate(node, ["updatedAt", "updated_at", "timestamp"]);

        if (weekly is null && fiveHour is null)
            return null;
        return new AntigravityManualLimits(weekly, fiveHour, updatedAt);
    }

    static AntigravityWindow? ReadWindow(JsonElement parent, string[] objectKeys, string[] percentKeys, string[] resetKeys)
    {
        foreach (var key in objectKeys)
        {
            if (!TryGetPropertyIgnoreCase(parent, key, out var node)) continue;
            if (node.ValueKind == JsonValueKind.Number && node.TryGetDouble(out var direct))
                return new AntigravityWindow(ClampPercent(direct), ReadDate(parent, resetKeys));
            if (node.ValueKind == JsonValueKind.Object)
            {
                double? remaining = TryReadPercent(node, ["remainingPercent", "remaining_percent", "remaining", "leftPercent", "left"]);
                if (remaining is null && TryReadPercent(node, ["usedPercent", "used_percent", "used"]) is { } used)
                    remaining = ClampPercent(100 - used);
                var resetsAt = ReadDate(node, ["resetsAt", "resets_at", "resetAt", "reset_at", "resetTime", "reset_time"]);
                if (remaining is not null || resetsAt is not null)
                    return new AntigravityWindow(remaining, resetsAt);
            }
        }

        var flatPercent = TryReadPercent(parent, percentKeys);
        var flatReset = ReadDate(parent, resetKeys);
        if (flatPercent is not null || flatReset is not null)
            return new AntigravityWindow(flatPercent, flatReset);
        return null;
    }

    static double? TryReadPercent(JsonElement obj, string[] keys)
    {
        foreach (var key in keys)
        {
            if (TryGetPropertyIgnoreCase(obj, key, out var value) &&
                value.ValueKind == JsonValueKind.Number &&
                value.TryGetDouble(out var number))
                return ClampPercent(number);
        }
        return null;
    }

    static DateTimeOffset? ReadDate(JsonElement obj, string[] keys)
    {
        foreach (var key in keys)
        {
            if (!TryGetPropertyIgnoreCase(obj, key, out var value)) continue;
            if (value.ValueKind == JsonValueKind.String &&
                DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture,
                    DateTimeStyles.AssumeUniversal, out var parsed))
                return parsed.ToUniversalTime();
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var unix))
            {
                try
                {
                    return unix > 10_000_000_000
                        ? DateTimeOffset.FromUnixTimeMilliseconds(unix)
                        : DateTimeOffset.FromUnixTimeSeconds(unix);
                }
                catch (ArgumentOutOfRangeException) { }
            }
        }
        return null;
    }

    static double? ClampPercent(double value) =>
        double.IsFinite(value) ? Math.Round(Math.Clamp(value, 0, 100), 1) : null;

    static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }
}
