using SideWidget.Remote;
using System.Net;
using System.Net.Http.Json;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;

if (args.Length == 2 && args[0] == "--browser-fixture") { await BrowserFixture.Run(Path.GetFullPath(args[1])); return; }
if (args is ["--inspect-network-setup"])
{
    using var audit = JsonDocument.Parse(File.ReadAllText(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SideWidget/phone-remote/network-setup-last.json")));
    var actualPlan = audit.RootElement.GetProperty("plan").Deserialize<SideWidget.Core.PhoneNetworkPlan>()!;
    var ready = SideWidget.App.PhoneNetworkSetup.IsReady(actualPlan);
    Console.WriteLine(JsonSerializer.Serialize(new { ready, actualPlan.Application, actualPlan.LocalAddress, actualPlan.RemoteSubnet, actualPlan.Ports, readOnly = true }));
    Environment.ExitCode = ready ? 0 : 1; return;
}

var checks = 0;
void Check(bool condition, string message) { if (!condition) throw new Exception(message); checks++; }
void Reject(Action action, string message) { try { action(); } catch (RemoteFault) { checks++; return; } throw new Exception(message); }
Check(SideWidget.App.PhoneNetworkSetup.TryRun(["--phone-network-setup"], out var invalidMode) && invalidMode == 64, "malformed privileged helper request is rejected before any mutation");
Check(!SideWidget.App.PhoneNetworkSetup.TryRun(["--verify-portable", "unused.json"], out _), "portable CLI remains outside network helper mode");
Check(!SideWidget.App.PhoneNetworkSetup.TryRun([], out _), "normal startup remains outside helper mode");
var actualCandidates = SideWidget.App.PhoneRemoteService.SetupAdapters();
Check(actualCandidates.All(a => RemoteNetwork.IsHomeAddress(a.Address) && !a.Name.Contains("VPN", StringComparison.OrdinalIgnoreCase) && !a.Name.Contains("TUN", StringComparison.OrdinalIgnoreCase)), "read-only real candidate enumeration excludes VPN");
if (actualCandidates.FirstOrDefault() is { } actual)
{
    var scope = SideWidget.Core.PhoneNetworkPlan.Create(actual.Id, Path.GetFullPath("SideWidget.App.exe"), actual.Address, actual.Mask, 47831);
    var inspect = typeof(SideWidget.App.PhoneNetworkSetup).GetMethod("Inspect", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
    var status = JsonSerializer.SerializeToElement(inspect.Invoke(null, [scope]));
    Check(status.GetProperty("category").ValueKind == JsonValueKind.Number && status.GetProperty("category").GetInt32() is 0 or 1 or 2, "real NLM reads selected home category without privilege: " + status.GetProperty("categoryError").GetString());
}
var directory = Path.Combine(Path.GetTempPath(), "SideWidget.Remote.Tests", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(directory);
var legacyDirectory = Directory.CreateDirectory(Path.Combine(directory, "legacy-https")).FullName;
File.WriteAllText(Path.Combine(legacyDirectory, "settings.json"), """
    {"Version":1,"Enabled":true,"AdapterId":"old","Port":47831,"SetupPort":47830,
     "Room":{"Id":"57f6062c-8a1b-4aba-874d-bd1f409d6660","Name":"Office","SourceId":"player","OutputId":"speaker","VolumeLimit":0.65,"DnsName":"music.office.test","CertificateThumbprint":"old"}}
    """);
using (var legacy = new SideWidget.App.PhoneRemoteService(legacyDirectory, _ => Task.FromResult<object>(new { }), (_, _) => Task.CompletedTask,
    (_, _, _) => throw new InvalidOperationException("Legacy HTTPS settings must not open an HTTP listener automatically."), _ => Task.FromResult<object>(Array.Empty<object>())))
{
    var migrated = JsonSerializer.SerializeToElement(await legacy.Info());
    Check(!migrated.GetProperty("enabled").GetBoolean() && !migrated.GetProperty("running").GetBoolean(), "HTTPS upgrade requires explicit HTTP activation");
    Check(migrated.GetProperty("room").GetProperty("DnsName").GetString() == "music.office.test", "existing room and DNS settings are preserved");
}
var staleDirectory = Path.Combine(directory, "stale-setup");
using (var service = new SideWidget.App.PhoneRemoteService(staleDirectory, _ => Task.FromResult<object>(new { }), (_, _) => Task.CompletedTask,
    (_, _, _) => throw new InvalidOperationException("Stale settings must not advertise."), _ => Task.FromResult<object>(Array.Empty<object>())))
{
    var serviceType = service.GetType();
    serviceType.GetField("networkGeneration", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!.SetValue(service, 2L);
    var configure = serviceType.GetMethod("ConfigureCore", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
    var rejected = false;
    try { await (Task<object>)configure.Invoke(service, [false, null, 47831, false, 1L])!; }
    catch (SideWidget.Core.CommandFault) { rejected = true; }
    Check(rejected && !File.Exists(Path.Combine(staleDirectory, "settings.json")), "late setup cannot persist after newer disable generation; no startup/network mutation");
}
var now = DateTimeOffset.UtcNow;
var access = new RemoteAccess(Path.Combine(directory, "devices.json"), () => now);
var invite = access.CreateInvite();
var pairing = access.BeginPair(invite.Token, "Android");
Reject(() => access.BeginPair(invite.Token, "Second"), "invite must be single use");
Check(access.PollPair(pairing.Id, pairing.Secret).Status == "pending", "desktop approval required");
Reject(() => access.PollPair(pairing.Id, "wrong"), "poll secret required");
access.Decide(pairing.Id, true);
var approved = access.PollPair(pairing.Id, pairing.Secret);
Check(approved.Status == "approved" && approved.Token is not null, "approved receives key");
Check(access.Authorize(approved.Token!) is not null, "key authorizes");
Check(new RemoteAccess(Path.Combine(directory, "devices.json")).Authorize(approved.Token!) is not null, "trust survives restart");
Check(!File.ReadAllText(Path.Combine(directory, "devices.json")).Contains(approved.Token!), "raw key never persisted");
access.Revoke(approved.DeviceId!);
Check(access.Authorize(approved.Token!) is null, "revocation is immediate");
var expired = access.CreateInvite(); now = now.AddMinutes(6);
Reject(() => access.BeginPair(expired.Token, "Android"), "invite expires");
var denied = access.BeginPair(access.CreateInvite().Token, "Android"); access.Decide(denied.Id, false);
Check(access.PollPair(denied.Id, denied.Secret).Status == "denied", "denial visible");
for (var i = 0; i < 8; i++) { var p = access.BeginPair(access.CreateInvite().Token, "Phone " + i); access.Decide(p.Id, true); }
Reject(() => access.BeginPair(access.CreateInvite().Token, "Ninth"), "device count bounded");
Console.WriteLine($"PASS {checks} remote access checks");

Check(RemoteNetwork.IsHomeAddress(IPAddress.Parse("192.168.1.10")), "home IPv4 accepted");
Check(!RemoteNetwork.IsHomeAddress(IPAddress.Parse("8.8.8.8")), "public IPv4 excluded");
Check(RemoteNetwork.IsPhysicalCandidate(NetworkInterfaceType.Wireless80211, "Intel Wi-Fi"), "physical Wi-Fi candidate");
Check(!RemoteNetwork.IsPhysicalCandidate(NetworkInterfaceType.Ethernet, "WireGuard Tunnel"), "VPN Ethernet excluded");
Check(!RemoteNetwork.IsPhysicalCandidate(NetworkInterfaceType.Ethernet, "Hyper-V Virtual Ethernet"), "virtual excluded");
var adapter = new RemoteAdapter("test", "Loopback test", IPAddress.Loopback, IPAddress.Parse("255.0.0.0"));
Check(!RemoteNetwork.SameSubnet(IPAddress.Parse("192.168.1.4"), adapter), "foreign subnet excluded");
int Port() { var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); var port = ((IPEndPoint)listener.LocalEndpoint).Port; listener.Stop(); return port; }
var httpPort = Port();
var config = new RemoteConfiguration(Port: httpPort);
var web = Path.Combine(directory, "Web"); Directory.CreateDirectory(web); File.WriteAllText(Path.Combine(web, "remote.html"), "remote shell");
var httpAccess = new RemoteAccess(Path.Combine(directory, "http-devices.json"));
var commands = new List<RemoteCommand>();
TaskCompletionSource? dispatchReached = null, releaseDispatch = null;
TaskCompletionSource<RemoteCommand>? autoStarted = null;
RemotePlayback? sampledPlayback = null;
int failNextQueueLaunch = 0, queueLaunchAttempts = 0;
await using var server = new RemoteServer(httpAccess, adapter, config, web,
    () => Task.FromResult<object>(new { media = new { available = true, sessions = new[] { new { id = "live-session", artwork = "data:image/png;base64,dGVzdA==" } } }, audio = new { volume = .5, muted = false } }),
    async c =>
    {
        if (dispatchReached is not null) { dispatchReached.TrySetResult(); await releaseDispatch!.Task; }
        if (c.StillAuthorized?.Invoke() != true) throw new RemoteFault("Access revoked before dispatch");
        if (c.QueueId is not null)
        {
            Interlocked.Increment(ref queueLaunchAttempts);
            if (Interlocked.Exchange(ref failNextQueueLaunch, 0) != 0) throw new InvalidOperationException("Transient player failure");
        }
        commands.Add(c);
        autoStarted?.TrySetResult(c);
    },
    (_, _) => Task.FromResult(Volatile.Read(ref sampledPlayback)));
await server.StartAsync();
using var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false };
using var client = new HttpClient(handler) { BaseAddress = new Uri($"http://127.0.0.1:{httpPort}"), Timeout = TimeSpan.FromSeconds(10) };
client.DefaultRequestHeaders.Add("Origin", client.BaseAddress.GetLeftPart(UriPartial.Authority));
Check((await client.GetAsync("/")).IsSuccessStatusCode, "HTTP shell served directly");
Check((await client.GetAsync("/api/state")).StatusCode == HttpStatusCode.Unauthorized, "key required");
using (var evil = new HttpRequestMessage(HttpMethod.Post, "/api/pair/start") { Content = JsonContent.Create(new { invite = "x", name = "Android" }) })
{ evil.Headers.Add("Origin", "https://evil.test"); Check((await client.SendAsync(evil)).StatusCode == HttpStatusCode.Forbidden, "foreign Origin rejected"); }
using (var evil = new HttpRequestMessage(HttpMethod.Get, "/") )
{ evil.Headers.Host = "evil.test:" + httpPort; Check((await client.SendAsync(evil)).StatusCode == HttpStatusCode.Forbidden, "foreign Host rejected"); }
using (var missingOrigin = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = client.BaseAddress })
    Check((await missingOrigin.PostAsJsonAsync("/api/pair/start", new { invite = "x", name = "Android" })).StatusCode == HttpStatusCode.Forbidden, "POST requires the exact origin");
Check((await client.GetAsync("/remote/root.crt")).StatusCode == HttpStatusCode.NotFound, "certificate endpoint removed");
var newInvite = httpAccess.CreateInvite();
var startedResponse = await client.PostAsJsonAsync("/api/pair/start", new { invite = newInvite.Token, name = "Android test" });
Check(startedResponse.IsSuccessStatusCode, "HTTP pair starts");
var started = (await startedResponse.Content.ReadFromJsonAsync<PairStarted>())!;
httpAccess.Decide(started.Id, true);
var poll = await client.PostAsJsonAsync("/api/pair/poll", new { id = started.Id, secret = started.Secret });
var deviceKey = (await poll.Content.ReadFromJsonAsync<PairResult>())!;
client.DefaultRequestHeaders.Add("X-SideWidget-Key", deviceKey.Token);
Check((await client.GetAsync("/api/state")).IsSuccessStatusCode, "paired phone reads state");
var artworkState = (await client.GetFromJsonAsync<JsonElement>("/api/state"));
var artworkKey = artworkState.GetProperty("media").GetProperty("sessions")[0].GetProperty("artworkKey").GetString();
client.DefaultRequestHeaders.Add("X-SideWidget-Artwork", artworkKey);
var cachedState = await client.GetFromJsonAsync<JsonElement>("/api/state");
Check(!cachedState.GetProperty("media").GetProperty("sessions")[0].TryGetProperty("artwork", out _), "known artwork not retransmitted");
Check(cachedState.GetProperty("media").GetProperty("sessions")[0].GetProperty("artworkKey").GetString() == artworkKey, "artwork version stable");
var command = new { requestId = Guid.NewGuid().ToString(), command = "next", id = "live-session" };
Check((await client.PostAsJsonAsync("/api/command", command)).IsSuccessStatusCode && commands.Count == 1, "paired command executes");
Check((await client.PostAsJsonAsync("/api/command", command)).StatusCode == HttpStatusCode.BadRequest && commands.Count == 1, "duplicate command not executed");
Check((await client.PostAsJsonAsync("/api/command", new { requestId = Guid.NewGuid().ToString(), command = "volume", volume = 2 })).StatusCode == HttpStatusCode.BadRequest, "volume bounds");
Check((await client.PostAsJsonAsync("/api/command", new { requestId = Guid.NewGuid().ToString(), command = "mute", muted = true, microphoneMuted = true })).StatusCode == HttpStatusCode.BadRequest, "microphone excluded");
Check((await client.GetAsync("/index.html")).StatusCode == HttpStatusCode.NotFound, "desktop HTML excluded");
using var slowBody = new SlowJsonContent(JsonSerializer.Serialize(new { requestId = Guid.NewGuid().ToString(), command = "next", id = "live-session" }));
slowBody.Headers.ContentType = new("application/json");
var slowRequest = client.PostAsync("/api/command", slowBody);
await slowBody.Started.Task.WaitAsync(TimeSpan.FromSeconds(3));
httpAccess.Revoke(deviceKey.DeviceId!);
slowBody.Release.TrySetResult();
Check((await slowRequest).StatusCode == HttpStatusCode.Unauthorized && commands.Count == 1, "revocation during body read prevents command");
Check((await client.GetAsync("/api/state")).StatusCode == HttpStatusCode.Unauthorized, "revoked key rejected by HTTP");
var queuedPair = httpAccess.BeginPair(httpAccess.CreateInvite().Token, "Queued test"); httpAccess.Decide(queuedPair.Id, true);
var queuedKey = httpAccess.PollPair(queuedPair.Id, queuedPair.Secret);
client.DefaultRequestHeaders.Remove("X-SideWidget-Key"); client.DefaultRequestHeaders.Add("X-SideWidget-Key", queuedKey.Token);
dispatchReached = new(TaskCreationOptions.RunContinuationsAsynchronously); releaseDispatch = new(TaskCreationOptions.RunContinuationsAsynchronously);
var queuedRequest = client.PostAsJsonAsync("/api/command", new { requestId = Guid.NewGuid().ToString(), command = "next", id = "live-session" });
await dispatchReached.Task.WaitAsync(TimeSpan.FromSeconds(3)); httpAccess.Revoke(queuedKey.DeviceId!); releaseDispatch.TrySetResult();
Check((await queuedRequest).StatusCode == HttpStatusCode.BadRequest && commands.Count == 1, "revocation before dispatch prevents command");
var homePair = httpAccess.BeginPair(httpAccess.CreateInvite().Token, "Home track test");
httpAccess.Decide(homePair.Id, true);
var homeDevice = httpAccess.PollPair(homePair.Id, homePair.Secret);
client.DefaultRequestHeaders.Remove("X-SideWidget-Key");
client.DefaultRequestHeaders.Add("X-SideWidget-Key", homeDevice.Token);
using (var catalog = JsonDocument.Parse("""
    {"result":{"id":9406625,"title":"The Big Bang","volumes":[[
      {"id":"60698766","title":"Whachadoin?","version":"Boombotz Remix; feat. Spank Rock, M.I.A. & Santigold","durationMs":301960,"artists":[{"name":"N.A.S.A."}]},
      {"id":"60698771","title":"Whachadoin?","version":"Villains Remix","durationMs":312980,"artists":[{"name":"N.A.S.A."}]},
      {"id":123,"title":"Another song","artists":[{"name":"N.A.S.A."}]}
    ]]}}
    """))
{
    const string albumUrl = "https://music.yandex.ru/album/9406625?utm_source=web";
    var active = new RemotePlayback("live-session", "Vivaldi.test", "Whachadoin?", "N.A.S.A.", true, 5, 302, 1, 0)
        { Album = "The Big Bang" };
    Check(YandexTrack.FindAlbumTrack(albumUrl, active, catalog.RootElement) == "https://music.yandex.ru/album/9406625/track/60698766",
        "album links select the currently playing track and yield its canonical link");
    Check(YandexTrack.FindAlbumTrack(albumUrl, active with { Duration = 0 }, catalog.RootElement) is null,
        "an ambiguous remix is not selected when playback duration is unavailable");
    Check(YandexTrack.FindAlbumTrack(albumUrl, active with { Album = "Different album" }, catalog.RootElement) is null,
        "an album link does not select a track playing from a different album");
    Check(YandexTrack.FindAlbumTrack(albumUrl, active with { Playing = false }, catalog.RootElement) is null,
        "an album link needs an actively playing track");
}
var trackUrl = "https://music.yandex.ru/album/1/track/2";
Task<HttpResponseMessage> SendTrack() => client.PostAsJsonAsync("/api/command", new { requestId = Guid.NewGuid(), command = "track", trackUrl });
Check(!(await client.GetFromJsonAsync<JsonElement>("/api/state")).GetProperty("canOpenTrack").GetBoolean(), "home playback links are opt-in");
Check((await SendTrack()).StatusCode == HttpStatusCode.Forbidden, "home token without track permission cannot launch");
httpAccess.SetHomeTracks(homeDevice.DeviceId!, true);
Check(new RemoteAccess(Path.Combine(directory, "http-devices.json")).CanOpenHomeTrack(homeDevice.DeviceId!), "granted permission survives restart");
Check((await client.GetFromJsonAsync<JsonElement>("/api/state")).GetProperty("canOpenTrack").GetBoolean(), "web remote receives updated grant with existing token");
Check((await SendTrack()).IsSuccessStatusCode && commands.Last().TrackUrl == trackUrl, "home track command dispatches");
Check((await client.PostAsJsonAsync("/api/command", new { requestId = Guid.NewGuid(), command = "track", id = "browser-session", trackUrl })).IsSuccessStatusCode &&
    commands.Last().Id == "browser-session", "track command forwards the selected browser session");
using (var inactiveAlbum = await client.PostAsJsonAsync("/api/command", new
{
    requestId = Guid.NewGuid(), command = "queue.add", trackUrl = "https://music.yandex.ru/album/9406625"
}))
{
    var problem = await inactiveAlbum.Content.ReadFromJsonAsync<JsonElement>();
    Check(inactiveAlbum.StatusCode == HttpStatusCode.BadRequest &&
        problem.GetProperty("message").GetString() == "Включите трек из этого альбома или вставьте ссылку на трек.",
        "album links require a current track through the authenticated queue endpoint");
}
var beforeQueue = commands.Count;
Task<HttpResponseMessage> AddTrack(string url) => client.PostAsJsonAsync("/api/command", new { requestId = Guid.NewGuid(), command = "queue.add", trackUrl = url });
Check((await AddTrack(trackUrl)).IsSuccessStatusCode && commands.Count == beforeQueue, "adding a track does not interrupt playback");
Check((await AddTrack("https://music.yandex.ru/album/1/track/3")).IsSuccessStatusCode, "second track is accepted");
var pendingTracks = (await client.GetFromJsonAsync<JsonElement>("/api/state")).GetProperty("queue").GetProperty("tracks");
Check(pendingTracks.GetArrayLength() == 2 && pendingTracks[0].GetProperty("url").GetString() == trackUrl, "queue order is shared through remote state");
var selectedQueueId = pendingTracks[1].GetProperty("id").GetString();
var playingTrack = new RemotePlayback("browser-session", "Vivaldi.test", "Currently playing", "Artist", true, 119.5, 120, 1, 0);
Volatile.Write(ref sampledPlayback, playingTrack with { Position = 60 });
await Task.Delay(650);
Volatile.Write(ref sampledPlayback, null);
await Task.Delay(650);
Check((await client.PostAsJsonAsync("/api/command", new { requestId = Guid.NewGuid(), command = "queue.play", queueId = selectedQueueId })).IsSuccessStatusCode &&
    commands.Last().TrackUrl == "https://music.yandex.ru/album/1/track/3" && commands.Last().PlaybackSource == "Vivaldi.test",
    "play now starts the chosen item in the remembered browser after its media session disappears");
Check((await client.GetFromJsonAsync<JsonElement>("/api/state")).GetProperty("queue").GetProperty("tracks").GetArrayLength() == 1, "other tracks remain in the queue");
autoStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
Volatile.Write(ref sampledPlayback, playingTrack with { Playing = false, Position = 60 });
await Task.Delay(650);
Check(!autoStarted.Task.IsCompleted, "pausing mid-track leaves the queue in place");
Volatile.Write(ref sampledPlayback, playingTrack);
await Task.Delay(650);
Check(!autoStarted.Task.IsCompleted, "track is preserved while it still plays near the end");
Volatile.Write(ref sampledPlayback, playingTrack with { Playing = false, Position = 120 });
var advanced = await autoStarted.Task.WaitAsync(TimeSpan.FromSeconds(4));
Check(advanced.TrackUrl == trackUrl && advanced.PlaybackSource == "Vivaldi.test", "host starts FIFO on natural end without a phone poll and targets the same source");
autoStarted = null;
Volatile.Write(ref sampledPlayback, playingTrack with { Position = 60 });
Check((await AddTrack(trackUrl)).IsSuccessStatusCode, "track queued for recovery test");
var failedId = (await client.GetFromJsonAsync<JsonElement>("/api/state")).GetProperty("queue").GetProperty("tracks")[0].GetProperty("id").GetString();
Interlocked.Exchange(ref failNextQueueLaunch, 1);
Check(!(await client.PostAsJsonAsync("/api/command", new { requestId = Guid.NewGuid(), command = "queue.play", queueId = failedId })).IsSuccessStatusCode,
    "temporary failure is reported while retaining the queued item");
autoStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
var attemptsAfterFailure = Volatile.Read(ref queueLaunchAttempts);
await Task.Delay(650);
Check(Volatile.Read(ref queueLaunchAttempts) == attemptsAfterFailure, "recovery does not interrupt the playing track");
Interlocked.Exchange(ref failNextQueueLaunch, 1);
Volatile.Write(ref sampledPlayback, playingTrack);
await Task.Delay(650);
Volatile.Write(ref sampledPlayback, playingTrack with { Playing = false, Position = 120 });
var recovered = await Task.WhenAny(autoStarted.Task, Task.Delay(4000));
Check(recovered == autoStarted.Task && autoStarted.Task.Result.QueueId == failedId &&
    Volatile.Read(ref queueLaunchAttempts) == attemptsAfterFailure + 2,
    "queue observes the next natural end after a failure and retries once while the source is idle");
autoStarted = null;
httpAccess.SetHomeTracks(homeDevice.DeviceId!, false);
Check((await SendTrack()).StatusCode == HttpStatusCode.Forbidden, "home track permission is revoked immediately");
Check((await AddTrack(trackUrl)).StatusCode == HttpStatusCode.Forbidden, "untrusted phones cannot add tracks to the queue");
Check(YandexTrack.DesktopUri(trackUrl + "?utm=chat")?.AbsoluteUri == "yandexmusic://album/1/track/2", "native application receives only the canonical desktop URI");
Check(YandexTrack.DesktopUri("https://music.yandex.ru/track/2") is null, "short URL is left to the browser player");
await server.DisposeAsync();
await server.StartAsync();
Check((await client.GetAsync("/")).IsSuccessStatusCode, "listener restarts on same address");
await server.DisposeAsync();
var roomAccess = new RemoteAccess(Path.Combine(directory, "room-devices.json"));
Reject(() => roomAccess.BeginPair("", "Without room"), "direct pairing requires an open room");
var roomCommands = new List<RemoteCommand>();
await using var roomServer = new RemoteServer(roomAccess, adapter,
    config with { Room = new(Guid.NewGuid(), "Office", "live-session", "speaker", .65) },
    web, () => Task.FromResult<object>(new { media = new { sessions = Array.Empty<object>() } }),
    request => { roomCommands.Add(request); return Task.CompletedTask; });
await roomServer.StartAsync();
client.DefaultRequestHeaders.Remove("X-SideWidget-Key");
var roomStart = await client.PostAsJsonAsync("/api/pair/start", new { invite = "", name = "Office desktop" });
Check(roomStart.IsSuccessStatusCode, "room accepts explicit access request by direct HTTP link");
var roomPair = (await roomStart.Content.ReadFromJsonAsync<PairStarted>())!;
Check(roomAccess.PollPair(roomPair.Id, roomPair.Secret).Status == "pending", "room requires owner approval");
roomAccess.Decide(roomPair.Id, true, new RemotePermissions(false, true, true));
var roomKey = roomAccess.PollPair(roomPair.Id, roomPair.Secret);
Check(roomAccess.Authorize(roomKey.Token!, room: false) is null, "office key cannot control the closed room via home mode");
client.DefaultRequestHeaders.Add("X-SideWidget-Key", roomKey.Token);
var roomState = await client.GetFromJsonAsync<JsonElement>("/api/state");
Check(!roomState.GetProperty("permissions").GetProperty("playback").GetBoolean(), "client receives approved capabilities");
Check((await client.PostAsJsonAsync("/api/command", command)).StatusCode == HttpStatusCode.Forbidden, "playback requires its own permission");
Check((await client.PostAsJsonAsync("/api/command", new { requestId = Guid.NewGuid(), command = "volume", volume = .4 })).IsSuccessStatusCode,
    "approved volume dispatches");
Check((await client.PostAsJsonAsync("/api/command", new { requestId = Guid.NewGuid(), command = "track", trackUrl = "https://music.yandex.ru/album/1/track/2?utm=chat" })).IsSuccessStatusCode &&
    roomCommands.Last().TrackUrl == "https://music.yandex.ru/album/1/track/2", "track command sends canonical URL");
Check((await client.PostAsJsonAsync("/api/command", new { requestId = Guid.NewGuid(), command = "track", trackUrl = "https://music.yandex.ru.evil.test/track/2" })).StatusCode == HttpStatusCode.BadRequest &&
    roomCommands.Count == 2, "arbitrary URLs never dispatch");
roomAccess.SetPermissions(roomKey.DeviceId!, new(true, false, false), room: true);
Check(roomAccess.Authorize(roomKey.Token!) == roomKey.DeviceId, "permission edit preserves the paired token");
roomState = await client.GetFromJsonAsync<JsonElement>("/api/state");
Check(roomState.GetProperty("permissions").GetProperty("playback").GetBoolean() &&
    !roomState.GetProperty("permissions").GetProperty("tracks").GetBoolean(), "connected browser receives edited rights");
Check((await client.PostAsJsonAsync("/api/command", new { requestId = Guid.NewGuid(), command = "volume", volume = .4 })).StatusCode == HttpStatusCode.Forbidden &&
    (await SendTrack()).StatusCode == HttpStatusCode.Forbidden, "revoked capabilities are rejected immediately");
Check((await client.PostAsJsonAsync("/api/command", command)).IsSuccessStatusCode, "newly granted playback works without pairing");
Check(new RemoteAccess(Path.Combine(directory, "room-devices.json")).Permissions(roomKey.DeviceId!) == new RemotePermissions(true, false, false),
    "edited rights survive restart");
await roomServer.DisposeAsync();
var officeRoom = new MusicRoom(Guid.NewGuid(), "Office", "live-session", "speaker", .65, "music.office.test");
Reject(() => (officeRoom with { DnsName = "https://music.office.test" }).Validate(), "invalid DNS name rejected");
await using var officeServer = new RemoteServer(roomAccess, adapter, config with { Room = officeRoom },
    web, () => Task.FromResult<object>(new { }), _ => Task.CompletedTask);
await officeServer.StartAsync();
Check((await client.GetAsync("/")).StatusCode == HttpStatusCode.Forbidden, "IP alias not accepted when corporate DNS is configured");
using var officeClient = new HttpClient(new SocketsHttpHandler
{
    UseProxy = false,
    ConnectCallback = async (_, cancellation) =>
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try { await socket.ConnectAsync(IPAddress.Loopback, httpPort, cancellation); return new NetworkStream(socket, ownsSocket: true); }
        catch { socket.Dispose(); throw; }
    }
}) { BaseAddress = new Uri($"http://{officeRoom.DnsName}:{httpPort}/") };
var officeBootstrap = await officeClient.GetFromJsonAsync<JsonElement>("/remote/config");
Check(officeBootstrap.GetProperty("room").GetString() == officeRoom.Name, "DNS origin serves room directly over HTTP");
officeClient.DefaultRequestHeaders.Add("Origin", officeClient.BaseAddress.GetLeftPart(UriPartial.Authority));
Check((await officeClient.PostAsJsonAsync("/api/pair/start", new { invite = "", name = "Office desktop DNS" })).IsSuccessStatusCode,
    "trusted DNS origin can request access");
Check((await officeClient.GetAsync("/remote/root.crt")).StatusCode == HttpStatusCode.NotFound, "corporate CA not offered as SideWidget root");
Console.WriteLine($"PASS {checks} remote access/network/HTTP checks; local synthetic media only");

sealed class SlowJsonContent(string json) : HttpContent
{
    readonly byte[] bytes = System.Text.Encoding.UTF8.GetBytes(json);
    public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    protected override bool TryComputeLength(out long length) { length = bytes.Length; return true; }
    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
    {
        await stream.WriteAsync(bytes.AsMemory(0, 1)); await stream.FlushAsync(); Started.TrySetResult();
        await Release.Task; await stream.WriteAsync(bytes.AsMemory(1));
    }
}
