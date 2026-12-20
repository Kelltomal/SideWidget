using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using SideWidget.Core;
using SideWidget.Remote;

namespace SideWidget.App;

sealed partial class Controller
{
    PhoneRemoteService? phoneRemote {get=>desktopState.PhoneRemote;set=>desktopState.PhoneRemote=value;}

    async Task<object> DownloadMusicExtension()
    {
        SideWidget.Infrastructure.GitHubMusicExtension? extension;
        try { extension = await githubUpdates.GetMusicExtensionAsync(); }
        catch (Exception error) when (error is HttpRequestException or IOException or JsonException or OperationCanceledException)
        { throw new CommandFault("remote_extension", "GitHub недоступен. Попробуйте скачать расширение позже."); }
        if (extension is null) throw new CommandFault("remote_extension", "Расширение ещё не опубликовано на GitHub.");
        using var browser = Process.Start(new ProcessStartInfo(extension.DownloadUrl.AbsoluteUri) { UseShellExecute = true });
        return new { version = extension.Version.ToString() };
    }
    public Func<Uri, Task<object>> OpenRemotePlayer {get;set;} = _ => throw new CommandFault("remote", "Окно пульта недоступно.");
    public void InitializePhoneRemote(Func<Func<Task<object>>, Task<object>> onUi)
    {
        if(desktopState.PhoneRemoteInitialized)return;
        desktopState.PhoneRemoteInitialized=true;
        try
        {
            phoneRemote = new(Path.Combine(Store.DirectoryPath, "phone-remote"),
                room => onUi(async () =>
                {
                    var playing = (JsonObject)JsonSerializer.SerializeToNode(await media.Get(), Protocol.Json)!;
                    var sessions = playing["sessions"]!.AsArray();
                    if (room is not null)
                    {
                        var roomSource = PlaybackSelection.MatchingPlayer(sessions.OfType<JsonObject>().Select(session =>
                            new PlaybackSelection.Player(session["id"]!.GetValue<string>(), session["source"]!.GetValue<string>(),
                                session["playing"]!.GetValue<bool>())), room.SourceId);
                        for (var index = sessions.Count - 1; index >= 0; index--)
                            if (sessions[index]?["id"]?.GetValue<string>() != roomSource) sessions.RemoveAt(index);
                        playing["selectedId"] = roomSource;
                        playing["available"] = true;
                        playing["message"] = sessions.Count == 0 ? "Владелец должен выбрать активный проигрыватель на ПК." : null;
                    }
                    var players = sessions.OfType<JsonObject>().ToArray();
                    foreach (var session in players)
                    {
                        if (session["id"]?.GetValue<string>() is { } id && desktopState.Waveforms.Read(id) is { } history)
                            session["waveform"] = JsonSerializer.SerializeToNode(history, Protocol.Json);
                        if (session["source"]?.GetValue<string>() is { } source &&
                            desktopState.YandexMusic.TabTitle(source, session["title"]?.GetValue<string>() ?? "",
                                session["artist"]?.GetValue<string>() ?? "") is { } tabTitle) session["tabTitle"] = tabTitle;
                    }
                    var levels = await Task.Run(() =>
                    {
                        var result = new Dictionary<string, SourceVolume>();
                        foreach (var group in players.GroupBy(session => session["source"]?.GetValue<string>() ?? "", StringComparer.OrdinalIgnoreCase))
                        {
                            if (audio.RemoteSource(group.Key, room?.OutputId, room?.VolumeLimit ?? 1) is not { } level) continue;
                            foreach (var session in group)
                                if (session["id"]?.GetValue<string>() is { } id) result[id] = level;
                        }
                        return result;
                    });
                    return new { media = playing, audio = new { sources = levels, volumeLimit = room?.VolumeLimit } };
                }),
                async (request, room) =>
                {
                    var launchTarget = room?.SourceId ?? request.PlaybackSource;
                    var playingOnly = false;
                    await onUi(async () =>
                    {
                        void CheckAccess() { if (request.StillAuthorized?.Invoke() != true) throw new RemoteFault("Доступ к пульту отозван или пульт выключен."); }
                        CheckAccess();
                        if (request.Command == "select")
                        {
                            if (room is not null) throw new RemoteFault("Проигрыватель комнаты выбирает владелец.");
                            await media.SelectPlayer(request.Id!, request.StillAuthorized!);
                        }
                        else if (request.Command is "volume" or "mute")
                        {
                            var target = request.Id;
                            if (room is not null)
                            {
                                target = await media.ResolveRoomSource(room);
                                if (target is null || request.Id is not null && request.Id != target)
                                    throw new RemoteFault("Эта медиасессия не выбрана владельцем комнаты.");
                            }
                            var (found, source) = await media.TrackSource(target);
                            if (!found || string.IsNullOrEmpty(source))
                                throw new RemoteFault("Выберите играющий источник, чтобы изменить громкость.");
                            var level = await Task.Run(() => audio.RemoteSource(source, room?.OutputId, room?.VolumeLimit ?? 1,
                                request.Volume, request.Muted, request.StillAuthorized));
                            if (level is null) throw new RemoteFault("Громкость источника недоступна.");
                        }
                        else if (request.Command == "track")
                        {
                            if (launchTarget is null) (launchTarget, playingOnly) = await media.LaunchTarget(request.Id);
                        }
                        else if (room is not null && await media.ResolveRoomSource(room) != request.Id)
                            throw new RemoteFault("Эта медиасессия не выбрана владельцем комнаты.");
                        else await media.Command(request.Id!, request.Command, request.PositionSeconds, request.StillAuthorized);
                        return new { };
                    });
                    // The UI dispatch has a 15s deadline. A cold player can legitimately take 30s.
                    // Await playback outside the dispatcher so an accepted launch cannot outlive its owner.
                    if (request.Command == "track")
                        await desktopState.YandexMusic.Play(request.TrackUrl!, request.StillAuthorized!, launchTarget,
                            playingOnly: playingOnly && request.QueueId is null);
                }, LanMusicDiscovery.Advertise, LanMusicDiscovery.Find, async (id, token) =>
                {
                    if (await media.ReadWaveformPlayback(id, token, requireUnambiguous: true) is not { } track) return null;
                    var source = track.Source ?? track.Id[..track.Id.LastIndexOf(':')];
                    return new(track.Id, source, track.Title, track.Artist, track.Playing, track.Position,
                        track.Duration, track.Rate, track.Timestamp, track.Stopped) { Album = track.Album };
                }, desktopState.MusicHistory, media.QueueIsIdle, YandexTrack.ReadTitle)
                { MusicBridge = desktopState.YandexMusic.NextPlayer, LastSource = () => desktopState.YandexMusic.LastSource,
                    ConnectedBrowsers = desktopState.YandexMusic.ConnectedBrowsers };
            desktopState.YandexMusic.Library = phoneRemote.ExtensionLibrary;
        }
        catch (Exception error) when (error is IOException or JsonException or RemoteFault or UnauthorizedAccessException)
        { phoneRemoteError = "Настройки пульта недоступны. Данные сохранены; проверьте папку phone-remote. Тип: " + error.GetType().Name; }
        NextMusicSetup.Default.RefreshBundledAddon();
        try { desktopState.YandexMusic.Listen(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
    string? phoneRemoteError {get=>desktopState.PhoneRemoteError;set=>desktopState.PhoneRemoteError=value;}
    async Task<object> PhoneRemoteCommand(Command command)
    {
        var remote = phoneRemote ?? throw new CommandFault("remote", phoneRemoteError ?? "Пульт ещё не готов.");
        var p = command.Params;
        RemotePermissions Permissions()
        {
            var tracks = p.GetProperty("tracks").GetBoolean();
            return new(p.GetProperty("playback").GetBoolean(), p.GetProperty("volume").GetBoolean(), tracks,
                tracks && p.TryGetProperty("library", out var library) && library.GetBoolean());
        }
        try
        {
            switch (command.ActionId)
            {
                case "remote.discovery": return await remote.Discover();
                case "remote.open": return await OpenRemotePlayer(await RemotePlayerUri(Protocol.Text(p, "url", 512)));
                case "remote.room":
                    if (!p.GetProperty("enabled").GetBoolean()) return await remote.SetRoom(null);
                    return await remote.SetRoom(new MusicRoom(Guid.NewGuid(), Protocol.Text(p, "name", 60).Trim(),
                        Protocol.Text(p, "sourceId", 256), Protocol.Text(p, "outputId", 4096), p.GetProperty("volumeLimit").GetDouble(),
                        p.TryGetProperty("dnsName", out _) ? Protocol.Text(p, "dnsName", 251).Trim() : null));
                case "remote.get": return await remote.Info();
                case "remote.configure":
                    return await remote.Configure(p.GetProperty("enabled").GetBoolean(), Protocol.Text(p, "adapterId", 256), p.GetProperty("port").GetInt32(), p.GetProperty("startup").GetBoolean());
                case "remote.setup":
                    return await remote.Setup(Protocol.Text(p, "adapterId", 256), p.GetProperty("port").GetInt32(), p.GetProperty("startup").GetBoolean());
                case "remote.invite": return await remote.Invite(p.TryGetProperty("reuse", out var reuse) && reuse.GetBoolean());
                case "remote.decide":
                    var permissions = p.TryGetProperty("playback", out _) ? Permissions() : null;
                    return await remote.Decide(Protocol.Text(p, "id", 32), p.GetProperty("approved").GetBoolean(), permissions);
                case "remote.revoke": remote.Revoke(Protocol.Text(p, "id", 32)); return await remote.Info();
                case "remote.tracks": remote.SetHomeTracks(Protocol.Text(p, "id", 32), p.GetProperty("allowed").GetBoolean()); return await remote.Info();
                case "remote.permissions":
                    return await remote.SetPermissions(Protocol.Text(p, "id", 32),
                        Permissions());
                default: throw new CommandFault("remote", "Неизвестная команда пульта.");
            }
        }
        catch (RemoteFault error) { throw new CommandFault("remote", error.Message); }
    }

    static async Task<Uri> RemotePlayerUri(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttp || uri.Port < 1024 ||
            uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" || uri.Query.Length != 0)
            throw new CommandFault("remote_network", "Введите HTTP-адрес SideWidget в доступной локальной сети.");
        var adapters = PhoneRemoteService.TrustedAdapters();
        bool IsLocal(System.Net.IPAddress ip) => RemoteNetwork.IsHomeAddress(ip) && adapters.Any(adapter => RemoteNetwork.SameSubnet(ip, adapter));
        if (System.Net.IPAddress.TryParse(uri.Host, out var address) ? IsLocal(address) : await ResolvesLocally(uri.IdnHost, IsLocal))
            return uri;
        throw new CommandFault("remote_network", "Адрес пульта должен вести в доступную локальную подсеть.");
    }

    static async Task<bool> ResolvesLocally(string host, Func<System.Net.IPAddress, bool> isLocal)
    {
        if (!MusicRoom.IsDnsName(host)) return false;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try
        {
            var addresses = await System.Net.Dns.GetHostAddressesAsync(host, timeout.Token);
            return addresses.Length > 0 && addresses.All(isLocal);
        }
        catch (Exception error) when (error is System.Net.Sockets.SocketException or OperationCanceledException) { return false; }
    }
}
