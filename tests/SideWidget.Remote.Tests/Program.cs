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
await MusicQueueChecks.Run(directory, Check);
var now = DateTimeOffset.UtcNow;
var access = new RemoteAccess(Path.Combine(directory, "devices.json"), () => now);
var templateFile = Path.Combine(directory, "fixture-addon.js");
File.WriteAllText(templateFile, "key=__SIDEWIDGET_KEY__");
var setup = new SideWidget.App.NextMusicSetup(directory, directory, templateFile);
Directory.CreateDirectory(Path.Combine(directory, "next-music", "Addons"));
Check(setup.Available && !setup.Installed, "Next Music profile alone does not mean add-on installed");
setup.Connect();
var addonKey = File.ReadAllText(setup.KeyPath);
Check(setup.Installed && addonKey.Length == 64 && File.ReadAllText(setup.AddonPath) == "key=" + addonKey, "Next Music installation writes paired template");
File.Delete(setup.AddonPath);
Check(!setup.Installed, "orphan key cannot claim an installed add-on");
setup.Connect();
Check(File.ReadAllText(setup.KeyPath) == addonKey, "add-on repair keeps the existing key");
File.WriteAllText(setup.AddonPath, "key=" + new string('0',64));
Check(!setup.Installed, "mismatched Next Music add-on key is not a valid installation");
setup.Connect();
Check(setup.Installed && File.ReadAllText(setup.KeyPath) == addonKey, "mismatched script repair preserves the host key");
var oldScript = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "next-music-0.4.23.js.txt"))
    .Replace("__SIDEWIDGET_KEY__", addonKey).ReplaceLineEndings("\r\n");
var addonBackup = Path.Combine(Path.GetDirectoryName(setup.KeyPath)!, "sidewidget.js.bak");
File.WriteAllText(setup.AddonPath, oldScript);
setup.RefreshBundledAddon();
Check(File.ReadAllText(setup.AddonPath) == "key=" + addonKey && File.ReadAllText(addonBackup) == oldScript,
    "startup updates an opted-in release add-on and backs up the old script without rotating its key");
setup.RefreshBundledAddon();
Check(File.ReadAllText(addonBackup) == oldScript, "repeated starts leave the original backup intact");
foreach (var keep in new[] { oldScript + "// user change", oldScript.Replace(addonKey, new string('0',64)) })
{
    File.WriteAllText(setup.AddonPath, keep);
    setup.RefreshBundledAddon();
    Check(File.ReadAllText(setup.AddonPath) == keep, "startup preserves modified and unpaired scripts");
}
File.Delete(setup.AddonPath);
setup.RefreshBundledAddon();
Check(!File.Exists(setup.AddonPath), "startup never reinstalls a removed add-on");
setup.Connect();
var addonPort = Port();
var addonHistory = new MusicHistory(Path.Combine(directory, "addon-history"));
using (var bridge = new SideWidget.App.NextMusicBridge(setup.KeyPath, addonPort, addonHistory))
using (var addon = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri($"http://127.0.0.1:{addonPort}") })
{
    bridge.Listen();
    for (var attempt = 0; ; attempt++)
    {
        try
        {
            Check((await addon.GetAsync("/next")).StatusCode == HttpStatusCode.Forbidden, "add-on requests require the matching key");
            break;
        }
        catch (HttpRequestException) when (attempt < 20) { await Task.Delay(100); }
    }
    var observed = new { trackId = "709", title = "Сторонний трек", artist = "Исполнитель" };
    Check((await addon.PostAsJsonAsync("/playing", observed)).StatusCode == HttpStatusCode.Forbidden, "history reports require add-on key");
    Check((await addon.GetAsync("/status")).StatusCode == HttpStatusCode.Forbidden, "bridge diagnostics require authentication");
    addon.DefaultRequestHeaders.Add("X-SideWidget-Next-Music", addonKey);
    async Task<string?> AddonState()
    {
        var status = await addon.GetAsync("/status");
        Check(status.StatusCode == HttpStatusCode.OK, "the running bridge provides non-consuming diagnostics");
        var data = await status.Content.ReadFromJsonAsync<JsonElement>();
        Check(data.EnumerateObject().Count() == 1, "diagnostics never return track or pairing data");
        return data.GetProperty("state").GetString();
    }
    Check(await AddonState() == "waiting", "an installed file and a running host do not establish add-on readiness");
    Check((await addon.PostAsJsonAsync("/playing", observed with { trackId = "https://example.test/1" })).StatusCode == HttpStatusCode.BadRequest,
        "an add-on cannot insert an arbitrary URL into music history");
    Check((await addon.PostAsJsonAsync("/playing", observed)).StatusCode == HttpStatusCode.NoContent &&
        addonHistory.Entries().Single() is { Url: "https://music.yandex.ru/track/709", Played: true, Sent: false },
        "independent playback enters history before the first remote command");
    var playback = bridge.Play("https://music.yandex.ru/track/712", () => true);
    Check(await AddonState() == "waiting", "history and diagnostic queries cannot take the pending command or count as queue polls");
    var work = await addon.GetFromJsonAsync<JsonElement>("/next");
    Check(work.GetProperty("trackId").GetString() == "712", "idle Next Music receives requested track");
    Check(await AddonState() == "connected", "a valid next request establishes a live connection");
    Check((await addon.GetAsync("/next")).StatusCode == HttpStatusCode.NoContent, "bridge delivers once");
    var reply = await addon.PostAsJsonAsync("/result", new { requestId = work.GetProperty("requestId").GetString(), outcome = "playing" });
    Check(reply.IsSuccessStatusCode, "Next Music confirms matching request");
    await playback.WaitAsync(TimeSpan.FromSeconds(2));
    Check(!await bridge.Control("pause", () => true), "legacy add-on uses Windows controls");
    addon.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.sidewidget.next-v2+json");
    var waiting = addon.GetFromJsonAsync<JsonElement>("/next");
    for (var i = 0; i < 100 && !bridge.CanControl; i++) await Task.Delay(10);
    var pauseCommand = bridge.Control("pause", () => true);
    var pauseWork = await waiting.WaitAsync(TimeSpan.FromSeconds(2));
    Check(pauseWork.GetProperty("command").GetString() == "pause", "control wakes idle add-on");
    await addon.PostAsJsonAsync("/result", new { requestId = pauseWork.GetProperty("requestId").GetString(), outcome = "accepted" });
    Check(await pauseCommand, "add-on accepted pause");
    addon.DefaultRequestHeaders.Accept.Clear();
    File.WriteAllText(setup.KeyPath, "truncated");
    Check(!setup.Installed, "broken bridge key invalidates the displayed add-on status");
    setup.Connect();
    var replacementKey = File.ReadAllText(setup.KeyPath);
    Check(setup.Installed && replacementKey != addonKey, "explicit repair replaces a malformed key");
    var afterRepair = bridge.Play("https://music.yandex.ru/track/713", () => true);
    Check((await addon.GetAsync("/next")).StatusCode == HttpStatusCode.Forbidden, "live bridge rejects stale add-on key");
    addon.DefaultRequestHeaders.Remove("X-SideWidget-Next-Music");
    addon.DefaultRequestHeaders.Add("X-SideWidget-Next-Music", replacementKey);
    Check(await AddonState() == "key-rejected", "rotating the key invalidates the old connection and detects a stale running copy");
    var repairedWork = await addon.GetFromJsonAsync<JsonElement>("/next");
    Check(repairedWork.GetProperty("trackId").GetString() == "713", "repaired bridge delivers without restarting SideWidget");
    await addon.PostAsJsonAsync("/result", new { requestId = repairedWork.GetProperty("requestId").GetString(), outcome = "playing" });
    await afterRepair.WaitAsync(TimeSpan.FromSeconds(2));
    Check(await AddonState() == "connected", "successful repair clears stale-key diagnostics");
    var authorized = true;
    var revoked = bridge.Play("https://music.yandex.ru/track/712", () => Volatile.Read(ref authorized));
    Volatile.Write(ref authorized, false);
    try { await revoked.WaitAsync(TimeSpan.FromSeconds(2)); throw new Exception("revoked work succeeded"); }
    catch (RemoteFault) { checks++; }
    Check((await addon.GetAsync("/next")).StatusCode == HttpStatusCode.NoContent, "cold launch removed after revocation");
    Check(bridge.ReadPlayback() is null, "an old independent history entry cannot supply a player clock");
    var probe = await addon.GetFromJsonAsync<JsonElement>("/next");
    Check(probe.GetProperty("observe").GetBoolean(), "a fallback read requests a live sample only on demand");
    var pausedSample = new { trackId = "715", title = "Тишина", artist = "Автор", playing = false, position = 41.5, duration = 180, rate = 1.25 };
    Check((await addon.PostAsJsonAsync("/playing", pausedSample)).IsSuccessStatusCode &&
        bridge.ReadPlayback() is { Playing: false, Idle: false, Position: 41.5, Duration: 180, Rate: 1.25 } &&
        addonHistory.Entries().Length == 1, "paused Next Music blocks idle start but does not enter history");
    var withClock = bridge.Play("https://music.yandex.ru/track/715", () => true);
    var priority = await addon.GetFromJsonAsync<JsonElement>("/next");
    Check(priority.GetProperty("trackId").GetString() == "715", "launch takes precedence over fallback telemetry");
    await addon.PostAsJsonAsync("/result", new { requestId = priority.GetProperty("requestId").GetString(), outcome = "playing" });
    await withClock.WaitAsync(TimeSpan.FromSeconds(2));
    await addon.PostAsJsonAsync("/playing", pausedSample with { playing = true, position = 42 });
    Check(bridge.ReadPlayback() is { Playing: true, Position: 42, Source: LastMusicPlayer.Next } &&
        addonHistory.Entries()[0].Url == "https://music.yandex.ru/track/715", "the add-on supplies a clock even without Windows media sessions");
    // Run the real queue monitor against the authenticated add-on clock with no OS samples.
    var fallbackQueue = new RemotePlaybackSession();
    var firstSample = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var dispatched = new TaskCompletionSource<RemoteCommand>(TaskCreationOptions.RunContinuationsAsynchronously);
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    await fallbackQueue.Submit(new(Guid.NewGuid().ToString("N"), "queue.add", TrackUrl: "https://music.yandex.ru/track/716")
        { StillAuthorized = () => true }, "client", LastMusicPlayer.Next, _ => true, _ => Task.CompletedTask, null, deadline.Token);
    await addon.PostAsJsonAsync("/playing", pausedSample with { playing = true, position = 179.85 });
    var monitor = fallbackQueue.WatchQueue(_ => true, request =>
    {
        dispatched.TrySetResult(request);
        return Task.CompletedTask;
    }, (_, _) =>
    {
        var current = bridge.ReadPlayback();
        firstSample.TrySetResult();
        return Task.FromResult(current);
    }, (_, _) => Task.FromResult(true), deadline.Token);
    await firstSample.Task.WaitAsync(deadline.Token);
    await addon.PostAsJsonAsync("/playing", pausedSample with { playing = false, position = 180 });
    var advancedTrack = await dispatched.Task.WaitAsync(deadline.Token);
    deadline.Cancel();
    await monitor;
    Check(advancedTrack is { PlaybackSource: LastMusicPlayer.Next, TrackUrl: "https://music.yandex.ru/track/716" } &&
        fallbackQueue.Count(_ => true) == 0, "Next Music end advances exactly the queued track without any Windows clock");
}
var remembered = new LastMusicPlayer(directory);
remembered.Remember("browser:Edge");
remembered.Remember("https://music.yandex.ru/track/1");
Check(new LastMusicPlayer(directory).Source == "browser:Edge", "restart retains last music browser only");
remembered.Remember(LastMusicPlayer.Next);
Check(new LastMusicPlayer(directory).Source == LastMusicPlayer.Next, "Next Music can replace the last browser");

var idleRoom = new MusicRoom(Guid.NewGuid(), "Office", "browser:Edge", "speaker", .5);
Check(idleRoom.ResolveSource(["Chrome:1", "MSEdge.exe:2"]) == "MSEdge.exe:2", "idle room binds first session from its browser only");
Check(idleRoom.ResolveSource(["Chrome:1"]) is null && idleRoom.ResolveSource(["MSEdge:1","MSEdge:2"]) is null, "idle room never guesses between tabs");
Check((idleRoom with { SourceId = LastMusicPlayer.Next }).ResolveSource(["Chrome:1", "Next Music.exe:" + Guid.Empty.ToString("N")]) is not null,
    "room reconnects to Next Music after a cold launch");
var selection = new PlaybackSelection();
var chromeTab = new PlaybackSelection.Player("chrome", "Chrome", true);
var edgeTab = new PlaybackSelection.Player("edge", "MSEdge", false);
Check(selection.Follow([edgeTab, chromeTab]) == "chrome", "playing browser wins over unrelated paused source");
Check(selection.Follow([edgeTab, chromeTab with { Playing = false }]) == "chrome", "all paused retains last active session");
Check(selection.Follow([]) is null && selection.LastSource == "Chrome", "gap remembers launch destination without exposing stale controls");
Check(selection.Follow([edgeTab]) is null && selection.LastSource == "Chrome", "unrelated paused source cannot take over");
Check(selection.Follow([edgeTab, chromeTab with { Id = "new", Playing = false }]) == "new", "replacement session follows source");
var both = new[] { edgeTab with { Playing = true }, chromeTab };
Check(selection.Follow(both) is null, "simultaneous playback requires choice");
Check(selection.Follow(both, "edge") == "edge" && selection.Follow(both) == "edge", "shared choice survives polls");
Reject(() => selection.Follow(both, "stale"), "reject closed choice");
Check(selection.Follow([chromeTab]) == "chrome", "single active player takes over again");

var restored = new PlaybackSelection("browser:Chrome");
Check(restored.Follow([edgeTab]) is null && restored.LastSource == "browser:Chrome", "restart ignores unrelated paused browser");
Check(restored.Follow([chromeTab with { Playing = false }, chromeTab with { Playing = false, Id = "clone" }]) is null,
    "restart does not guess among multiple paused tabs");
Check(restored.Follow([chromeTab with { Playing = false, Source = "Chrome.123" }, edgeTab]) == "chrome",
    "restart locates paused browser by the remembered family");
var restoredNext = new PlaybackSelection(LastMusicPlayer.Next);
Check(restoredNext.Follow([edgeTab, new("next", "Next Music.exe", false)]) == "next", "restart reconnects Next Music aliases");
Check(restoredNext.Follow([chromeTab]) == "chrome", "live player overrides persisted default");
var lostInvite = access.CreateInvite();
var retryKey = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
Reject(() => access.BeginPair(lostInvite.Token, "Test", retryKey: "bad"), "malformed recovery key does not consume an invite");
var interrupted = access.BeginPair(lostInvite.Token, "Test", retryKey: retryKey);
Check(access.BeginPair(lostInvite.Token, "Test", retryKey: retryKey) == interrupted,
    "lost pairing response can be recovered without a second prompt");
Reject(() => access.BeginPair(lostInvite.Token, "Test", retryKey: new string('A',64)), "a different client cannot reuse a QR");
Reject(() => access.BeginPair(lostInvite.Token, "Changed", retryKey: retryKey), "retry is bound to the displayed device name");
Reject(() => access.BeginPair("", "Test", openRoom: true, retryKey: retryKey), "another invite cannot claim a pending request");
access.Decide(interrupted.Id, false);
Check(access.BeginPair(lostInvite.Token, "Test", retryKey: retryKey) == interrupted &&
    access.PollPair(interrupted.Id, retryKey).Status == "denied", "retry cannot renew a denied request");
var invite = access.CreateInvite();
Check(access.IsCurrent(invite), "opening QR again can reuse active invitation");
var pairing = access.BeginPair(invite.Token, "Android");
Check(!access.IsCurrent(invite), "consumed invitation is no longer offered");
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
var snapshotCount = 0;
var musicSession = new RemotePlaybackSession();
await using var server = new RemoteServer(httpAccess, adapter, config, web,
    () => { Interlocked.Increment(ref snapshotCount); return Task.FromResult<object>(new { media = new { available = true, sessions = new[] { new { id = "live-session", artwork = "data:image/png;base64,dGVzdA==" } } }, audio = new { volume = .5, muted = false } }); },
    async c =>
    {
        if (dispatchReached is not null) { dispatchReached.TrySetResult(); await releaseDispatch!.Task; }
        if (c.StillAuthorized?.Invoke() != true) throw new RemoteFault("Access revoked before dispatch");
        if (c.QueueId is not null)
        {
            Interlocked.Increment(ref queueLaunchAttempts);
            var failure = Interlocked.Exchange(ref failNextQueueLaunch, 0);
            if (failure == 1) throw new RemoteFault("Player not connected yet", retryBeforeDispatch: true);
            if (failure == 2) throw new RemoteFault("Launch was sent but not confirmed");
        }
        commands.Add(c);
        autoStarted?.TrySetResult(c);
    },
    (_, _) => Task.FromResult(Volatile.Read(ref sampledPlayback)), playbackSession: musicSession);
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
var concurrentReads = await Task.WhenAll(client.GetAsync("/api/state"), client.GetAsync("/api/state"));
Check(concurrentReads.All(read => read.IsSuccessStatusCode) && snapshotCount == 1, "concurrent clients share one host player snapshot");
var artworkState = (await client.GetFromJsonAsync<JsonElement>("/api/state"));
var artworkKey = artworkState.GetProperty("media").GetProperty("sessions")[0].GetProperty("artworkKey").GetString();
client.DefaultRequestHeaders.Add("X-SideWidget-Artwork", artworkKey);
var cachedState = await client.GetFromJsonAsync<JsonElement>("/api/state");
Check(!cachedState.GetProperty("media").GetProperty("sessions")[0].TryGetProperty("artwork", out _), "known artwork not retransmitted");
Check(cachedState.GetProperty("media").GetProperty("sessions")[0].GetProperty("artworkKey").GetString() == artworkKey, "artwork version stable");
var command = new { requestId = Guid.NewGuid().ToString(), command = "next", id = "live-session" };
Check((await client.PostAsJsonAsync("/api/command", command)).IsSuccessStatusCode && commands.Count == 1, "paired command executes");
var previousReads = snapshotCount;
Check((await client.GetAsync("/api/state")).IsSuccessStatusCode && snapshotCount == previousReads + 1, "command refreshes host snapshot immediately");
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
await dispatchReached.Task.WaitAsync(TimeSpan.FromSeconds(3));
Check((await client.PostAsJsonAsync("/api/command", new {requestId = Guid.NewGuid(), command = "previous", id = "live-session"}))
    .StatusCode == HttpStatusCode.BadRequest, "conflicting transport command cannot overlap in-flight playback");
Check((await client.GetAsync("/api/state")).IsSuccessStatusCode, "other clients can read while transport is busy");
httpAccess.Revoke(queuedKey.DeviceId!); releaseDispatch.TrySetResult();
Check((await queuedRequest).StatusCode == HttpStatusCode.BadRequest && commands.Count == 1, "revocation before dispatch prevents command");
var homePair = httpAccess.BeginPair(httpAccess.CreateInvite().Token, "Home track test");
httpAccess.Decide(homePair.Id, true, new(true, true, false), home: true);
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
Volatile.Write(ref sampledPlayback, playingTrack);
var retained = new { requestId = Guid.NewGuid(), command = "queue.add", trackUrl };
Check((await client.PostAsJsonAsync("/api/command", retained)).IsSuccessStatusCode, "item for lost confirmation");
var beforeUncertain = Volatile.Read(ref queueLaunchAttempts);
Interlocked.Exchange(ref failNextQueueLaunch, 2);
await Task.Delay(650);
Volatile.Write(ref sampledPlayback, playingTrack with { Playing = false, Position = 120 });
await Task.Delay(1800);
Check(Volatile.Read(ref queueLaunchAttempts) == beforeUncertain + 1, "no automatic replay when confirmation was lost");
var failedQueue = (await client.GetFromJsonAsync<JsonElement>("/api/state")).GetProperty("queue");
Check(failedQueue.GetProperty("error").GetString() == "Launch was sent but not confirmed" &&
    failedQueue.GetProperty("tracks").GetArrayLength() == 1, "uncertain launch stays visible to all clients");
await server.DisposeAsync();
RemoteCommand? reboundCommand = null;
await using (var rebound = new RemoteServer(httpAccess, adapter, config, web,
    () => Task.FromResult<object>(new { media = new { sessions = Array.Empty<object>() } }),
    command => { reboundCommand = command; return Task.CompletedTask; }, playbackSession: musicSession))
{
    await rebound.StartAsync();
    var afterRebind = (await client.GetFromJsonAsync<JsonElement>("/api/state")).GetProperty("queue");
    Check(afterRebind.GetProperty("tracks")[0].GetProperty("id").GetString() ==
        failedQueue.GetProperty("tracks")[0].GetProperty("id").GetString(), "listener rebind preserves queue identity");
    Check((await client.PostAsJsonAsync("/api/command", retained)).StatusCode == HttpStatusCode.BadRequest,
        "replayed add cannot duplicate a track after reconnect");
    await musicSession.RunPlayerCommand("select", "desktop-player", () => Task.FromResult(true));
    try { await musicSession.RunPlayerCommand("select", "failed-choice", () => Task.FromException<bool>(new RemoteFault("failed"))); }
    catch (RemoteFault) { }
    var retainedId = afterRebind.GetProperty("tracks")[0].GetProperty("id").GetString();
    Check((await client.PostAsJsonAsync("/api/command", new { requestId = Guid.NewGuid(), command = "queue.play", queueId = retainedId })).IsSuccessStatusCode &&
        reboundCommand is { Id: "desktop-player", PlaybackSource: null }, "desktop selection retargets the same queue only after success");
}
await server.StartAsync();
httpAccess.SetHomeTracks(homeDevice.DeviceId!, false);
Check((await SendTrack()).StatusCode == HttpStatusCode.Forbidden, "home track permission is revoked immediately");
Check((await AddTrack(trackUrl)).StatusCode == HttpStatusCode.Forbidden, "untrusted phones cannot add tracks to the queue");
Check(YandexTrack.DesktopUri(trackUrl + "?utm=chat")?.AbsoluteUri == "yandexmusic://album/1/track/2", "native application receives only the canonical desktop URI");
Check(YandexTrack.DesktopUri("https://music.yandex.ru/track/2") is null, "short URL is left to the browser player");
await server.DisposeAsync();
await server.StartAsync();
Check((await client.GetAsync("/")).IsSuccessStatusCode, "listener restarts on same address");
Directory.CreateDirectory(Path.Combine(web, "remote-assets"));
File.WriteAllText(Path.Combine(web, "remote-assets", "remote-testhash.js"), "// fixture");
using (var script = await client.GetAsync("/remote-assets/remote-testhash.js"))
    Check(script.Headers.CacheControl is { Private: true, MaxAge: not null }, "hashed UI files can be reused");
HttpStatusCode? blocked = null;
for (var index = 0; index < 85; index++)
{
    using var shell = await client.GetAsync("/");
    if (shell.IsSuccessStatusCode) continue;
    blocked = shell.StatusCode; break;
}
Check(blocked == HttpStatusCode.TooManyRequests, "UI requests remain rate limited");
using (var stateAfterReload = await client.GetAsync("/api/state"))
    Check(stateAfterReload.IsSuccessStatusCode && stateAfterReload.Headers.CacheControl?.NoStore == true,
        "asset bursts cannot block or cache authorized playback state");
Check((await client.PostAsJsonAsync("/api/command", new { requestId = Guid.NewGuid(), command = "next", id = "live-session" })).IsSuccessStatusCode,
    "asset bursts do not drop playback commands");
await server.DisposeAsync();
var roomAccess = new RemoteAccess(Path.Combine(directory, "room-devices.json"));
Reject(() => roomAccess.BeginPair("", "Without room"), "direct pairing requires an open room");
var roomCommands = new List<RemoteCommand>();
var roomHistory = new MusicHistory(Path.Combine(directory, "room-history"));
roomHistory.Observe("private session path", "Только название", "Артист");
await using var roomServer = new RemoteServer(roomAccess, adapter,
    config with { Room = new(Guid.NewGuid(), "Office", "live-session", "speaker", .65) },
    web, () => Task.FromResult<object>(new { media = new { sessions = Array.Empty<object>() } }),
    request => { roomCommands.Add(request); return Task.CompletedTask; }, playbackSession: new(roomHistory));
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
// Sharing a URL used to grant neither history nor edits. An old pairing must stay that way.
const string historyHeader = "X-SideWidget-History";
client.DefaultRequestHeaders.Add(historyHeader, "*");
Check(!(await client.GetFromJsonAsync<JsonElement>("/api/state")).TryGetProperty("history", out _),
    "a link-only device cannot request local history");
Check((await AddTrack(trackUrl)).IsSuccessStatusCode && (await AddTrack("https://music.yandex.ru/track/7")).IsSuccessStatusCode,
    "guest can still submit songs");
var guestQueue = (await client.GetFromJsonAsync<JsonElement>("/api/state")).GetProperty("queue").GetProperty("tracks");
var a = guestQueue[0].GetProperty("id").GetString();
var b = guestQueue[1].GetProperty("id").GetString();
Task<HttpResponseMessage> EditQueue(string action, string? id, string? before = null) =>
    before == null ? client.PostAsJsonAsync("/api/command", new { requestId = Guid.NewGuid(), command = action, queueId = id })
    : client.PostAsJsonAsync("/api/command", new { requestId = Guid.NewGuid(), command = action, queueId = id, beforeId = before });
Check((await EditQueue("queue.remove", a)).StatusCode == HttpStatusCode.Forbidden &&
    (await EditQueue("queue.move", b, a)).StatusCode == HttpStatusCode.Forbidden, "editing requires an explicit grant");
roomAccess.SetPermissions(roomKey.DeviceId!, new(false, false, true, true), room: true);
Check(new RemoteAccess(Path.Combine(directory, "room-devices.json")).Permissions(roomKey.DeviceId!)?.Library == true,
    "history and queue permission survives restart");
var library = (await client.GetFromJsonAsync<JsonElement>("/api/state")).GetProperty("history");
var entries = library.GetProperty("entries");
Check(entries.GetArrayLength() == 3 && entries[0].GetProperty("sent").GetBoolean() &&
    entries[1].GetProperty("played").GetBoolean() && !library.ToString().Contains("private session path"),
    "history includes remote URL, playback and metadata but no player source");
client.DefaultRequestHeaders.Remove(historyHeader);
Check(!(await client.GetFromJsonAsync<JsonElement>("/api/state")).TryGetProperty("history", out _),
    "ordinary polls and other devices never receive a cached history");
client.DefaultRequestHeaders.Add(historyHeader, library.GetProperty("version").GetString());
Check((await client.GetFromJsonAsync<JsonElement>("/api/state")).GetProperty("history").GetProperty("entries").ValueKind == JsonValueKind.Null,
    "unchanged history sends a revision only");
roomHistory.SetTitle(trackUrl, "Updated title");
Check((await client.GetFromJsonAsync<JsonElement>("/api/state")).GetProperty("history").GetProperty("entries")[1].GetProperty("title").GetString() == "Updated title",
    "title-only updates invalidate history");
Check((await EditQueue("queue.move", b, a)).IsSuccessStatusCode &&
    (await client.GetFromJsonAsync<JsonElement>("/api/state")).GetProperty("queue").GetProperty("tracks")[0].GetProperty("id").GetString() == b,
    "move by stable ID without playback control");
Check((await EditQueue("queue.move", b)).IsSuccessStatusCode &&
    (await client.GetFromJsonAsync<JsonElement>("/api/state")).GetProperty("queue").GetProperty("tracks")[1].GetProperty("id").GetString() == b,
    "omitting beforeId places track last");
Check((await EditQueue("queue.move", a, "bad")).StatusCode == HttpStatusCode.BadRequest &&
    (await EditQueue("queue.remove", a, b)).StatusCode == HttpStatusCode.BadRequest &&
    (await EditQueue("queue.remove", a)).IsSuccessStatusCode &&
    (await EditQueue("queue.move", b, a)).StatusCode == HttpStatusCode.BadRequest &&
    (await EditQueue("queue.remove", a)).StatusCode == HttpStatusCode.BadRequest && roomCommands.Count == 2,
    "stale or malformed edits never change a different item or reach the player");
var competing = await Task.WhenAll(EditQueue("queue.remove", b), EditQueue("queue.remove", b));
Check(competing.Count(reply => reply.IsSuccessStatusCode) == 1 && competing.Count(reply => reply.StatusCode == HttpStatusCode.BadRequest) == 1 &&
    (await client.GetFromJsonAsync<JsonElement>("/api/state")).GetProperty("queue").GetProperty("tracks").GetArrayLength() == 0,
    "only one concurrent client can remove the same entry");
Check((await EditQueue("history.clear", b)).StatusCode == HttpStatusCode.BadRequest && roomHistory.Entries().Length == 3,
    "guest cannot clear PC history");
roomHistory.Clear();
Check((await client.GetFromJsonAsync<JsonElement>("/api/state")).GetProperty("history").GetProperty("entries").GetArrayLength() == 0,
    "owner clearing history also invalidates the client's list");
roomAccess.SetPermissions(roomKey.DeviceId!, new(true, false, false), room: true);
Check(!(await client.GetFromJsonAsync<JsonElement>("/api/state")).TryGetProperty("history", out _) &&
    (await EditQueue("queue.remove", b)).StatusCode == HttpStatusCode.Forbidden, "playback-only device loses both capabilities");
client.DefaultRequestHeaders.Remove(historyHeader);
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
Check((await client.GetAsync("/remote/config")).IsSuccessStatusCode, "host IP remains available to clients without corporate DNS");
Check((await client.PostAsJsonAsync("/api/pair/start", new { invite = "", name = "Office desktop IP" })).IsSuccessStatusCode, "IP origin can pair with DNS room");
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
using (var crossed = new HttpRequestMessage(HttpMethod.Post, "/api/pair/start") { Content = JsonContent.Create(new { invite = "", name = "crossed" }) })
{
    crossed.Headers.Add("Origin", client.BaseAddress.GetLeftPart(UriPartial.Authority));
    Check((await officeClient.SendAsync(crossed)).StatusCode == HttpStatusCode.Forbidden, "IP and DNS origins cannot issue commands across origins");
}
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
