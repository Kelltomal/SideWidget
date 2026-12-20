using System.Diagnostics;
using System.Security.Cryptography;
using SideWidget.Core;
using SideWidget.Remote;

namespace SideWidget.App;

internal sealed class NextMusicSetup(string local, string roaming, string template)
{
    internal static readonly NextMusicSetup Default = new(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Path.Combine(AppContext.BaseDirectory, "Assets", "NextMusic", "sidewidget.js"));

    readonly string executable = Path.Combine(local, "Programs", "next-music", "Next Music.exe");
    readonly string addons = Path.Combine(roaming, "next-music", "Addons");
    internal string KeyPath { get; } = Path.Combine(local, "SideWidget", "NextMusic", "bridge.key");
    internal string AddonPath => Path.Combine(addons, "SideWidget", "sidewidget.js");
    public bool Available => Directory.Exists(addons) && File.Exists(template);
    internal bool StandardInstall => File.Exists(executable);
    public bool Installed
    {
        get
        {
            try
            {
                return ReadKey(KeyPath) is { } key && new FileInfo(AddonPath) is { Exists: true, Length: <= 131072 }
                    && File.ReadAllText(AddonPath).Contains(key, StringComparison.Ordinal);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
        }
    }

    internal static string? ReadKey(string path)
    {
        if (new FileInfo(path) is not { Exists: true, Length: <= 256 }) return null;
        var key = File.ReadAllText(path).Trim();
        return key.Length == 64 && key.All(Uri.IsHexDigit) ? key : null;
    }

    // Upgrade only a previously paired, unmodified SideWidget add-on. Never
    // infer consent from a player profile, an orphan key or a renamed folder.
    internal void RefreshBundledAddon()
    {
        const string marker = "__SIDEWIDGET_KEY__";
        try
        {
            if (!Available || ReadKey(KeyPath) is not { } key ||
                new FileInfo(AddonPath) is not { Exists: true, Length: <= 131072, LinkTarget: null } ||
                new DirectoryInfo(Path.GetDirectoryName(AddonPath)!).LinkTarget is not null) return;
            var current = File.ReadAllText(AddonPath);
            if (!current.Contains(key, StringComparison.Ordinal)) return;
            var original = current.Replace(key, marker, StringComparison.Ordinal).ReplaceLineEndings("\n");
            var hash = Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(original)));
            // Release templates from v0.4.22/v0.4.23 through v0.4.25.
            if (hash is not ("9a97f755e2e17597087a815b4577c2ea5ae63ad513f956e286bcae33bb8d09d3" or
                "1cbe28e26837655c5ace7ae5173fb0d50a5351cd8eca31284e60d72ba00171e2" or
                "25852324b3d102bf725696dde5c4904fc95e37e032df3132fa4255a83451f1a2")) return;
            var script = File.ReadAllText(template);
            if (!script.Contains(marker, StringComparison.Ordinal) || script.ReplaceLineEndings("\n") == original) return;
            var temp = AddonPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, script.Replace(marker, key, StringComparison.Ordinal));
                if (ReadKey(KeyPath) == key && File.ReadAllText(AddonPath) == current)
                    File.Replace(temp, AddonPath, Path.Combine(Path.GetDirectoryName(KeyPath)!, "sidewidget.js.bak"));
            }
            finally { File.Delete(temp); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // A read-only profile can continue using its existing compatible add-on.
        }
    }

    public object Connect()
    {
        if (!Available) throw new CommandFault("remote_extension", "Откройте Next Music и включите дополнения.");
        try
        {
            var script = File.ReadAllText(template);
            const string marker = "__SIDEWIDGET_KEY__";
            if (!script.Contains(marker, StringComparison.Ordinal)) throw new InvalidDataException();
            Directory.CreateDirectory(Path.GetDirectoryName(KeyPath)!);
            var key = ReadKey(KeyPath);
            if (key is null)
            {
                key = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
                File.WriteAllText(KeyPath + ".tmp", key);
                File.Move(KeyPath + ".tmp", KeyPath, true);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(AddonPath)!);
            File.WriteAllText(AddonPath + ".tmp", script.Replace(marker, key, StringComparison.Ordinal));
            File.Move(AddonPath + ".tmp", AddonPath, true);
            return new { installed = true };
        }
        catch (Exception error) when (error is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            throw new CommandFault("remote_extension", "Не удалось подключить дополнение Next Music.");
        }
    }

    public void StartIfNeeded(Func<bool> allowed)
    {
        // Portable profiles keep their own launcher and may already be polling the bridge.
        if (!StandardInstall) return;
        var processes = Process.GetProcessesByName("Next Music");
        foreach (var process in processes) process.Dispose();
        if (processes.Length > 0) return;
        if (!Installed) throw new RemoteFault("Подключите дополнение SideWidget к Next Music на ПК-хосте.");
        if (!allowed()) throw new RemoteFault("Доступ к пульту отозван или пульт выключен.");
        try
        {
            using var started = Process.Start(new ProcessStartInfo(executable)
            {
                UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(executable)!
            });
        }
        catch (System.ComponentModel.Win32Exception) { throw new RemoteFault("Откройте Next Music на ПК-хосте."); }
    }
}
