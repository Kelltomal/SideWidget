using System.Diagnostics;
using System.Text.Json;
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
                    var playing = await media.Get();
                    if (room is not null)
                    {
                        var sessions = JsonSerializer.SerializeToElement(playing, Protocol.Json).GetProperty("sessions");
                        var sourceId = room.ResolveSource(sessions.EnumerateArray().Select(session => session.GetProperty("id").GetString()!));
                        var selected = sessions.EnumerateArray().Where(session => session.GetProperty("id").GetString() == sourceId).ToArray();
                        return new { media = new { available = true, sessions = selected, message = selected.Length == 0 ? "Владелец должен выбрать активный проигрыватель на ПК." : null },
                            audio = await Task.Run(() => audio.RemoteOutput(room.OutputId, room.VolumeLimit)) };
                    }
                    var levels = JsonSerializer.SerializeToElement(await Task.Run(audio.Get), Protocol.Json);
                    return new { media = playing, audio = new { volume = levels.GetProperty("volume"), muted = levels.GetProperty("muted"), available = levels.GetProperty("available") } };
                }),
                async (request, room) => { await onUi(async () =>
                {
                    void CheckAccess() { if (request.StillAuthorized?.Invoke() != true) throw new RemoteFault("Доступ к пульту отозван или пульт выключен."); }
                    void CheckRoomSource(IReadOnlyCollection<string> activeIds)
                    {
                        if (room is not null && request.Id != room.ResolveSource(activeIds))
                            throw new RemoteFault("Эта медиасессия не выбрана владельцем комнаты.");
                    }
                    CheckAccess();
                    if (room is not null && (request.Command is "volume" or "mute"))
                        await Task.Run(() => audio.RemoteOutput(room.OutputId, room.VolumeLimit, request.Volume, request.Muted, request.StillAuthorized));
                    else if (room is not null && request.Command == "track")
                        await desktopState.YandexMusic.Play(request.TrackUrl!, request.StillAuthorized!);
                    else if (request.Command == "volume") await Task.Run(() => { CheckAccess(); return audio.Set(request.Volume, null, null, null); });
                    else if (request.Command == "mute") await Task.Run(() => { CheckAccess(); return audio.Set(null, request.Muted, null, null); });
                    else await media.Command(request.Id!, request.Command, request.PositionSeconds, request.StillAuthorized, CheckRoomSource);
                    return new { };
                }); }, LanMusicDiscovery.Advertise, LanMusicDiscovery.Find);
        }
        catch (Exception error) when (error is IOException or JsonException or RemoteFault or UnauthorizedAccessException)
        { phoneRemoteError = "Настройки пульта недоступны. Данные сохранены; проверьте папку phone-remote. Тип: " + error.GetType().Name; }
        try { desktopState.YandexMusic.Listen(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
    string? phoneRemoteError {get=>desktopState.PhoneRemoteError;set=>desktopState.PhoneRemoteError=value;}
    async Task<object> PhoneRemoteCommand(Command command)
    {
        var remote = phoneRemote ?? throw new CommandFault("remote", phoneRemoteError ?? "Пульт ещё не готов.");
        var p = command.Params;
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
                        p.TryGetProperty("dnsName", out _) ? Protocol.Text(p, "dnsName", 251).Trim() : null,
                        p.TryGetProperty("certificateThumbprint", out _) ? Protocol.Text(p, "certificateThumbprint", 64).Replace(" ", "") : null));
                case "remote.get": return await remote.Info();
                case "remote.configure":
                    return await remote.Configure(p.GetProperty("enabled").GetBoolean(), Protocol.Text(p, "adapterId", 256), p.GetProperty("port").GetInt32(), p.GetProperty("setupPort").GetInt32(), p.GetProperty("startup").GetBoolean());
                case "remote.setup":
                    return await remote.Setup(Protocol.Text(p, "adapterId", 256), p.GetProperty("port").GetInt32(), p.GetProperty("setupPort").GetInt32(), p.GetProperty("startup").GetBoolean());
                case "remote.invite": return await remote.Invite();
                case "remote.decide":
                    var permissions = p.TryGetProperty("playback", out var playback) ?
                        new RemotePermissions(playback.GetBoolean(), p.GetProperty("volume").GetBoolean(), p.GetProperty("tracks").GetBoolean()) : null;
                    remote.Decide(Protocol.Text(p, "id", 32), p.GetProperty("approved").GetBoolean(), permissions);
                    return await remote.Info();
                case "remote.revoke": remote.Revoke(Protocol.Text(p, "id", 32)); return await remote.Info();
                default: throw new CommandFault("remote", "Неизвестная команда пульта.");
            }
        }
        catch (RemoteFault error) { throw new CommandFault("remote", error.Message); }
    }

    static async Task<Uri> RemotePlayerUri(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != "https" || uri.Port < 1024 ||
            uri.UserInfo.Length != 0 || uri.AbsolutePath != "/" || uri.Query.Length != 0)
            throw new CommandFault("remote_network", "Введите HTTPS-адрес SideWidget в доступной локальной сети.");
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
