using Microsoft.Win32;
using SideWidget.Core;
using System.Text.Json;

namespace SideWidget.App;

internal static class MusicExtensionHost
{
    // Derived from the public key in tools/sidewidget-music-extension/manifest.json.
    internal const string ExtensionId = "bjnhdfdpjlncmlahjkkhififlacfleic";
    const string Name = "com.sidewidget.music";

    public static object Register(string browser)
    {
        var vendor = browser switch
        {
            "Chrome" => @"Google\Chrome",
            "Edge" => @"Microsoft\Edge",
            "Vivaldi" => "Vivaldi",
            _ => throw new CommandFault("remote_extension", "Выберите браузер.")
        };
        var executable = Environment.ProcessPath;
        if (!string.Equals(Path.GetFileName(executable), "SideWidget.App.exe", StringComparison.OrdinalIgnoreCase))
            throw new CommandFault("remote_extension", "Запустите SideWidget.App.exe.");
        try
        {
            var directory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "SideWidget", "native-messaging");
            Directory.CreateDirectory(directory);
            var path = Path.Combine(directory, $"{Name}.{browser.ToLowerInvariant()}.json");
            var manifest = new
            {
                name = Name, description = "SideWidget Yandex Music bridge", path = executable, type = "stdio",
                allowed_origins = new[] { $"chrome-extension://{ExtensionId}/" }
            };
            File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(manifest));
            File.Move(path + ".tmp", path, true);
            using var key = Registry.CurrentUser.CreateSubKey($@"Software\{vendor}\NativeMessagingHosts\{Name}");
            key.SetValue("", path);
            if (browser == "Vivaldi")
            {
                using var fallback = Registry.CurrentUser.CreateSubKey($@"Software\Google\Chrome\NativeMessagingHosts\{Name}");
                if (fallback.GetValue("") is null) fallback.SetValue("", path);
            }
            return new { browser };
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            throw new CommandFault("remote_extension", "Не удалось зарегистрировать расширение для текущего пользователя Windows.");
        }
    }
}
