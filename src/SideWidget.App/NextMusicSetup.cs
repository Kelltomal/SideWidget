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
