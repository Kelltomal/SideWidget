using System.Diagnostics;
using System.Text;
using System.Text.Json;
using SideWidget.Core;

namespace SideWidget.Infrastructure;

public sealed class AntigravityLimitsService
{
    const string StoreKey = "personal.antigravityLimits.v1";
    const string MissingCliMessage = "Для автоопределения установите Antigravity CLI (agy) или укажите JSON-файл.";
    static readonly TimeSpan CliRefreshInterval = TimeSpan.FromSeconds(60);
    static readonly TimeSpan CliFreshness = TimeSpan.FromMinutes(5);

    readonly Store store;
    readonly object gate = new();
    AntigravityConfig config;
    AntigravityManualLimits? cliLimits;
    DateTimeOffset? cliCheckedAt;
    bool cliAvailable;
    string? cliMessage;
    int refreshing;

    public AntigravityLimitsService(Store store)
    {
        this.store = store;
        config = store.Read(StoreKey, new AntigravityConfig());
    }

    public AntigravityLimitsSnapshot Get()
    {
        var now = DateTimeOffset.UtcNow;
        bool shouldRefresh;
        lock (gate)
        {
            shouldRefresh = cliCheckedAt is null || (now - cliCheckedAt.Value) >= CliRefreshInterval;
        }
        if (shouldRefresh && Interlocked.CompareExchange(ref refreshing, 1, 0) == 0)
        {
            _ = Task.Run(async () =>
            {
                try { await RefreshCoreAsync(CancellationToken.None).ConfigureAwait(false); }
                finally { Interlocked.Exchange(ref refreshing, 0); }
            });
        }
        return BuildSnapshot(now);
    }

    public async Task<AntigravityLimitsSnapshot> RefreshAsync(CancellationToken cancellation = default)
    {
        if (Interlocked.CompareExchange(ref refreshing, 1, 0) == 0)
        {
            try { await RefreshCoreAsync(cancellation).ConfigureAwait(false); }
            finally { Interlocked.Exchange(ref refreshing, 0); }
        }
        return BuildSnapshot(DateTimeOffset.UtcNow);
    }

    async Task RefreshCoreAsync(CancellationToken cancellation)
    {
        var now = DateTimeOffset.UtcNow;
        var executable = FindAgyExecutable();
        if (executable is null)
        {
            lock (gate)
            {
                cliAvailable = false;
                cliCheckedAt = now;
                cliMessage = MissingCliMessage;
            }
            return;
        }

        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
            timeout.CancelAfter(TimeSpan.FromSeconds(10));
            var isCmd = executable.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase);
            var startInfo = isCmd
                ? new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe"))
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                }
                : new ProcessStartInfo(executable)
                {
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8,
                };
            if (isCmd)
            {
                startInfo.ArgumentList.Add("/c");
                startInfo.ArgumentList.Add(executable);
            }
            startInfo.ArgumentList.Add("usage");
            startInfo.ArgumentList.Add("--json");

            using var process = new Process { StartInfo = startInfo };
            if (!process.Start())
            {
                lock (gate) { cliAvailable = true; cliCheckedAt = now; cliMessage = "Не удалось запустить agy CLI."; }
                return;
            }

            var outputTask = process.StandardOutput.ReadToEndAsync(timeout.Token);
            var errorTask = process.StandardError.ReadToEndAsync(timeout.Token);
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { } catch (System.ComponentModel.Win32Exception) { }
                throw;
            }

            var stdout = await outputTask.ConfigureAwait(false);
            _ = await errorTask.ConfigureAwait(false);
            if (process.ExitCode != 0 || string.IsNullOrWhiteSpace(stdout))
            {
                lock (gate)
                {
                    cliAvailable = true;
                    cliCheckedAt = now;
                    cliMessage = "agy CLI не вернул лимиты. Выполните вход в agy.";
                }
                return;
            }

            var parsed = AntigravityLimitsParser.ParseAgyUsageJson(stdout, DateTimeOffset.UtcNow);
            lock (gate)
            {
                cliAvailable = true;
                cliCheckedAt = DateTimeOffset.UtcNow;
                if (parsed is not null)
                {
                    cliLimits = parsed;
                    cliMessage = null;
                }
                else
                {
                    cliMessage = "Не удалось разобрать ответ agy usage --json.";
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception or OperationCanceledException or JsonException)
        {
            if (cancellation.IsCancellationRequested) return;
            lock (gate)
            {
                cliAvailable = true;
                cliCheckedAt = DateTimeOffset.UtcNow;
                cliMessage = "Не удалось получить лимиты из agy CLI.";
            }
        }
    }

    static string? FindAgyExecutable()
    {
        var configured = Environment.GetEnvironmentVariable("ANTIGRAVITY_EXECUTABLE");
        if (!string.IsNullOrWhiteSpace(configured) && File.Exists(configured)) return configured;

        foreach (var part in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            var dir = part.Trim('"');
            if (string.IsNullOrWhiteSpace(dir)) continue;
            foreach (var name in new[] { "agy.exe", "agy.cmd" })
            {
                var path = Path.Combine(dir, name);
                if (File.Exists(path)) return path;
            }
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string[] candidates =
        [
            Path.Combine(localAppData, "agy", "bin", "agy.exe"),
            Path.Combine(userProfile, ".local", "bin", "agy.exe"),
            Path.Combine(userProfile, ".local", "bin", "agy.cmd"),
            Path.Combine(localAppData, "Programs", "antigravity", "agy.exe"),
            Path.Combine(localAppData, "Programs", "antigravity", "resources", "bin", "agy.exe"),
            Path.Combine(appData, "npm", "agy.cmd"),
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    AntigravityLimitsSnapshot BuildSnapshot(DateTimeOffset now)
    {
        lock (gate)
        {
            if (cliLimits is not null && cliCheckedAt is { } checkedAt && (now - checkedAt) <= CliFreshness)
            {
                return new AntigravityLimitsSnapshot(
                    true, checkedAt, "cli", config.StatusFilePath, null, checkedAt,
                    cliLimits.Weekly, cliLimits.FiveHour, cliLimits.Groups);
            }

            var effectivePath = config.StatusFilePath;
            if (string.IsNullOrWhiteSpace(effectivePath))
            {
                var envPath = Environment.GetEnvironmentVariable("ANTIGRAVITY_LIMITS_FILE");
                if (!string.IsNullOrWhiteSpace(envPath)) effectivePath = envPath.Trim();
            }

            var (fromFile, fileError, fileUpdatedAt) = ReadStatusFile(effectivePath);
            if (fromFile is not null)
            {
                return new AntigravityLimitsSnapshot(
                    true, now, "file", config.StatusFilePath, null, fileUpdatedAt,
                    fromFile.Weekly, fromFile.FiveHour);
            }
            if (config.Manual is not null)
            {
                return new AntigravityLimitsSnapshot(
                    true, now, "manual", config.StatusFilePath, fileError, fileUpdatedAt,
                    config.Manual.Weekly, config.Manual.FiveHour);
            }

            var error = fileError ?? (cliAvailable ? cliMessage : MissingCliMessage);
            return new AntigravityLimitsSnapshot(
                false, now, "none", config.StatusFilePath, error, fileUpdatedAt,
                null, null);
        }
    }

    public AntigravityLimitsSnapshot SetStatusFilePath(string? path)
    {
        var normalized = AntigravityLimitsParser.NormalizePath(path);
        lock (gate)
        {
            config = config with { StatusFilePath = normalized };
            store.Save(StoreKey, config);
        }
        return BuildSnapshot(DateTimeOffset.UtcNow);
    }

    public AntigravityLimitsSnapshot SaveManual(double? weeklyPercent, string? weeklyResetsAt,
        double? fiveHourPercent, string? fiveHourResetsAt)
    {
        var weekly = BuildWindow(weeklyPercent, weeklyResetsAt, "weeklyPercent");
        var fiveHour = BuildWindow(fiveHourPercent, fiveHourResetsAt, "fiveHourPercent");
        var manual = weekly is null && fiveHour is null ? null : new AntigravityManualLimits(weekly, fiveHour, DateTimeOffset.UtcNow);
        lock (gate)
        {
            config = config with { Manual = manual };
            store.Save(StoreKey, config);
        }
        return BuildSnapshot(DateTimeOffset.UtcNow);
    }

    public AntigravityLimitsSnapshot ClearManual()
    {
        lock (gate)
        {
            config = config with { Manual = null };
            store.Save(StoreKey, config);
        }
        return BuildSnapshot(DateTimeOffset.UtcNow);
    }

    static AntigravityWindow? BuildWindow(double? percent, string? resetsAt, string fieldName)
    {
        var validated = AntigravityLimitsParser.ValidatePercent(percent, fieldName);
        var reset = AntigravityLimitsParser.ParseResetTime(resetsAt);
        return validated is null && reset is null ? null : new AntigravityWindow(validated, reset);
    }

    static (AntigravityManualLimits? Limits, string? Error, DateTimeOffset? UpdatedAt) ReadStatusFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return (null, null, null);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                return (null, "Файл статуса не найден.", null);
            if (info.Length > AntigravityLimitsParser.MaxFileBytes)
                return (null, "Файл статуса слишком большой.", null);
            var json = File.ReadAllText(info.FullName);
            var parsed = AntigravityLimitsParser.ParseStatusJson(json);
            if (parsed is null)
                return (null, "Файл не содержит полей weekly или fiveHour.", info.LastWriteTimeUtc);
            return (parsed, null, info.LastWriteTimeUtc);
        }
        catch (JsonException)
        {
            return (null, "Не удалось разобрать JSON файла статуса.", null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return (null, "Не удалось прочитать файл статуса.", null);
        }
    }
}
