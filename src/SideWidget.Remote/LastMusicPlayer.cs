namespace SideWidget.Remote;

// Only store a known player identifier. Never persist URLs, titles, tab IDs or credentials.
public sealed class LastMusicPlayer
{
    public const string Next = "com.nextmusic.client";
    readonly string path;
    readonly object gate = new();
    volatile string? source;
    public string? Source => source;

    public LastMusicPlayer(string directory)
    {
        path = Path.Combine(directory, "last-music-player.txt");
        try
        {
            if (new FileInfo(path) is { Exists: true, Length: <= 64 } && File.ReadAllText(path) is { } saved && Known(saved))
                source = saved;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static bool Known(string value) => value is Next or "browser:Chrome" or "browser:Edge" or "browser:Vivaldi";

    public void Remember(string value)
    {
        if (!Known(value)) return;
        lock (gate)
        {
            if (source == value) return;
            source = value;
            try
            {
                File.WriteAllText(path + ".tmp", value);
                File.Move(path + ".tmp", path, true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }
}
