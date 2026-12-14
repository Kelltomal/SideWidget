using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text.Json;
using SideWidget.Remote;

static class BrowserFixture
{
    public static async Task Run(string projectRoot)
    {
        var directory = Path.Combine(Path.GetTempPath(), "SideWidget.Remote.Browser", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var access = new RemoteAccess(Path.Combine(directory, "devices.json"));
        var idle = false; var playing = true; var volume = .55; var number = 1; var muted = false; double position = 42;
        var multiple = false;
        string? selected = null;
        object Session(string id, string title) => new
        {
            id, title, artist = "Демонстрационные данные", source = "Тест Яндекс Музыки", playing,
            positionSeconds = position, durationSeconds = 240, canPlay = true, canPause = true,
            canPrevious = true, canNext = true, canSeek = true
        };
        object[] Sessions()
        {
            if (idle) return [];
            var first = Session("fixture-session", number == 1 ? "Тестовая композиция" : "Следующая тестовая композиция");
            return multiple ? [first, Session("fixture-other", "Второй проигрыватель")] : [first];
        }
        var history = new MusicHistory(directory);
        var shared = new RemotePlaybackSession(history);
        // Never contact the installed player's port, key or profile.
        using var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        var addonPort = ((IPEndPoint)socket.LocalEndpoint).Port;
        socket.Stop();
        var addonKey = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var keyFile = Path.Combine(directory, "fixture.key");
        File.WriteAllText(keyFile, addonKey);
        using var nextMusic = new SideWidget.App.NextMusicBridge(keyFile, addonPort, new MusicHistory(Path.Combine(directory,"player")));
        var useNextMusic = false;
        async Task Dispatch(RemoteCommand request)
        {
            if (request.Command == "select") selected = request.Id;
            if (request.Command == "pause") playing = false;
            if (request.Command == "play") playing = true;
            if (request.Command is "next" or "track") number++;
            if (request.Command == "track")
            {
                if (idle && request.Id is not null) throw new RemoteFault("Unexpected stale player ID");
                if (useNextMusic) await nextMusic.Play(request.TrackUrl!, request.StillAuthorized!);
                idle = false;
                playing = true;
            }
            if (request.Command == "mute") muted = request.Muted!.Value;
            if (request.Command == "seek") position = request.PositionSeconds!.Value;
            if (request.Command == "volume") volume = request.Volume!.Value;
        }
        await using var host = new RemoteServer(access, new("fixture", "Loopback fixture", IPAddress.Loopback, IPAddress.Parse("255.0.0.0")),
            new(Port: 47841), Path.Combine(projectRoot, "src/SideWidget.Web/dist"),
            () => Task.FromResult<object>(new
            {
                media = new { available = true, selectedId = idle ? null : multiple ? selected : "fixture-session", sessions = Sessions() },
                audio = new { sources = new Dictionary<string, object> { ["fixture-session"] = new { volume, muted } } }
            }), Dispatch, playbackSession: shared);
        await host.StartAsync();
        var output = Path.Combine(projectRoot, "output/phone-remote-browser.json");
        var invite = access.CreateInvite();
        File.WriteAllText(output, JsonSerializer.Serialize(new { url = "http://127.0.0.1:47841/#invite=" + invite.Token, fixture = true }));
        Console.WriteLine("Browser fixture ready on loopback. Type approve / revoke / stop. Synthetic media only.");
        while (true)
        {
            var action = await Console.In.ReadLineAsync();
            if (action is null or "stop") break;
            if (action == "next-music")
            {
                nextMusic.Listen();
                useNextMusic = true;
                Console.WriteLine(JsonSerializer.Serialize(new { addonKey, addonPort }));
                continue;
            }
            if (action == "standard-player") useNextMusic = false;
            var info = JsonSerializer.SerializeToElement(access.Info(), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (action == "idle") idle = true;
            if (action == "add-local")
                await shared.Submit(new(Guid.NewGuid().ToString("N"), "queue.add", TrackUrl: "https://music.yandex.ru/track/888")
                    { StillAuthorized = () => true }, "", null, access.CanOpenHomeTrack, Dispatch, null, default);
            if (action == "move-local")
            {
                var tracks = shared.State(access.CanOpenHomeTrack).Tracks;
                shared.Move(tracks[1].Id, tracks[0].Id, access.CanOpenHomeTrack);
            }
            if (action == "play-local")
            {
                var first = shared.State(access.CanOpenHomeTrack).Tracks[0];
                await shared.Submit(new(Guid.NewGuid().ToString("N"), "queue.play") { QueueId = first.Id, StillAuthorized = () => true },
                    "", null, access.CanOpenHomeTrack, Dispatch, null, default);
                if (history.Entries() is not [{ Played: true, Sent: false }, { Played: false, Sent: true }])
                    throw new Exception("Unexpected local/guest history");
            }
            if (action == "multiple") { multiple = true; selected = null; }
            if (action == "solo") multiple = false;
            if (action == "disconnect") await host.DisposeAsync();
            if (action == "reconnect") await host.StartAsync();
            if (action == "invite") File.WriteAllText(output, JsonSerializer.Serialize(new { url = "http://127.0.0.1:47841/#invite=" + access.CreateInvite().Token, fixture = true }));
            if (action == "allow-tracks") foreach (var p in info.GetProperty("pending").EnumerateArray())
                access.Decide(p.GetProperty("id").GetString()!, true, new(true, true, true, true), home: true);
            if (action == "observe")
            {
                history.Observe("local", "Ночное шоссе", "Тихий океан", "https://music.yandex.ru/album/33/track/555");
                history.Observe("Windows", "Северный ветер", "Маяк");
            }
            if (action == "clear") history.Clear();
            if (action is "lock-library" or "unlock-library") foreach (var device in info.GetProperty("devices").EnumerateArray())
                access.SetPermissions(device.GetProperty("id").GetString()!, new(true, true, true, action == "unlock-library"), room: false);
            if (action == "approve") foreach (var p in info.GetProperty("pending").EnumerateArray()) access.Decide(p.GetProperty("id").GetString()!, true);
            if (action == "revoke") foreach (var d in info.GetProperty("devices").EnumerateArray()) access.Revoke(d.GetProperty("id").GetString()!);
            Console.WriteLine("Fixture action: " + action);
        }
    }
}
