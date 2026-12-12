namespace SideWidget.Remote;

// The media service serializes observations and selections under its session gate.
public sealed class PlaybackSelection(string? rememberedSource = null)
{
    public readonly record struct Player(string Id, string Source, bool Playing);
    Player? last;
    bool manual;

    public string? LastSource => last?.Source ?? rememberedSource;

    public string? IdleSource(string? latestMusic)
    {
        // A later video/notification session can be the last Windows session, but not
        // the last verified music player. Respect explicit selection over this hint.
        if (manual) return LastSource;
        return latestMusic ?? LastSource;
    }

    public static bool MatchesTarget(Player player, string id)
    {
        if (player.Id == id || string.Equals(player.Source, id, StringComparison.OrdinalIgnoreCase)) return true;
        if (MusicRoom.IsNextMusic(id)) return MusicRoom.IsNextMusic(player.Source);
        if (id.StartsWith("browser:", StringComparison.Ordinal) && MusicRoom.BrowserForSource(id) is { } browser)
            return MusicRoom.BrowserForSource(player.Source) == browser;
        var separator = id.LastIndexOf(':');
        return separator > 0 && string.Equals(player.Source, id[..separator], StringComparison.OrdinalIgnoreCase);
    }

    public string? QueueTarget(Player[] players, string? preferredId, string? latestMusic = null)
    {
        if (preferredId is null && latestMusic is not null && !manual && !players.Any(player => player.Playing))
            preferredId = latestMusic;
        if (preferredId is null) return Follow(players);
        return MatchingPlayer(players, preferredId);
    }

    public static string? MatchingPlayer(IEnumerable<Player> players, string preferredId)
    {
        var matches = players.Where(player => MatchesTarget(player, preferredId)).ToArray();
        // Background launches can leave the old tab open and paused while another tab starts.
        var active = matches.Where(player => player.Playing).ToArray();
        var candidates = active.Length > 0 ? active : matches;
        if (candidates.Any(player => player.Id == preferredId)) return preferredId;
        return candidates.Length == 1 ? candidates[0].Id : null;
    }

    public string? Follow(Player[] players, string? choice = null)
    {
        var active = players.Where(player => player.Playing).ToArray();
        var candidates = active.Length > 0 ? active : players;
        if (choice is not null)
        {
            if (!candidates.Any(player => player.Id == choice))
                throw new RemoteFault("Проигрыватель изменился. Обновите состояние пульта и повторите.");
            manual = true;
            last = candidates.First(player => player.Id == choice);
        }
        else if (active.Length == 0 && last is null && rememberedSource is not null)
        {
            // A paused video in another app must not replace the music destination on restart.
            var browser = MusicRoom.BrowserForSource(rememberedSource);
            var matches = players.Where(player => browser is not null
                ? MusicRoom.BrowserForSource(player.Source) == browser
                : MusicRoom.IsNextMusic(rememberedSource) && MusicRoom.IsNextMusic(player.Source)).Take(2).ToArray();
            if (matches.Length != 1) return null;
            last = matches[0];
        }
        else if (active.Length == 1 || last is null && players.Length == 1)
        {
            last = candidates[0];
            manual = false;
        }
        else if (active.Length > 1 && !manual) return null;
        else if (last is { } previous && !candidates.Any(player => player.Id == previous.Id))
        {
            var matches = candidates.Where(player => string.Equals(player.Source, previous.Source,
                StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (matches.Length != 1) return null;
            last = matches[0];
        }
        return last?.Id;
    }
}
