using System.Text.Json;
using SideWidget.Remote;
using SideWidget.App;
using SideWidget.Core;

static class MusicQueueChecks
{
    const string Track = "https://music.yandex.ru/track/";
    static RemoteCommand Action(string name, string? url = null, string? id = null) =>
        new(Guid.NewGuid().ToString("N"), name, TrackUrl: url) { QueueId = id, StillAuthorized = () => true };

    public static async Task Run(string root, Action<bool, string> check)
    {
        var path = Path.Combine(root, "music-queue");
        var history = new MusicHistory(path);
        var url = "https://music.yandex.ru/album/11/track/1";
        history.Submitted(url + "?from=chat#fragment", true);
        history.Observe("session", "Один", "Автор");
        history.Observe("browser", "Один", "Автор", Track + 1);
        var single = history.Entries().Single();
        check(single.Sent && single.Played && single.Url == url && single.Title == "Один", "merge sent URL, OS metadata and exact ID, keep album without parameters");
        history.Observe("session", "Один", "Автор");
        check(history.Entries().Single() == single, "unchanged polling does not write or promote the same track");
        history.Observe("session", "Два", "Автор", "https://example.test/stream?secret");
        var restored = new MusicHistory(path);
        check(restored.Entries() is [{ Url: null, Title: "Два", Sent: false, Played: true }, { Sent: true, Played: true }], "persist played tracks without guessing links or storing stream URLs");
        history.Clear();
        history.Observe("session", "Два", "Автор");
        check(new MusicHistory(path).Entries().Length == 0, "clear survives reload and another identical poll");
        history.Submitted(Track + 2, false);
        history.SetTitle(Track + 2, "Добавлен");
        check(history.Entries().Single() is { Sent: false, Played: false, Title: "Добавлен" }, "locally queued tracks are not marked as sent or already played");
        var log = Path.Combine(path, "music-history.json");
        File.WriteAllText(log, JsonSerializer.Serialize(Enumerable.Range(1, 202).Select(id =>
            single with { Id = Guid.NewGuid().ToString("N"), Url = Track + id })));
        var capped = new MusicHistory(path);
        capped.Confirmed(Track + 203);
        check(capped.Entries().Length == 200 && capped.Entries()[^1].Url == Track + 199, "bounded history after restart");
        File.WriteAllText(log, "[");
        check(new MusicHistory(path).SaveFailed, "broken history does not prevent startup");
        var offlineHistory = new MusicHistory(Path.Combine(root, "offline-history"));
        var starts = new List<string>();
        var fail = true;
        using var offline = new PhoneRemoteService(Path.Combine(root, "offline-queue"),
            _ => Task.FromResult<object>(new { }), (request, _) =>
            {
                starts.Add(request.TrackUrl!);
                if (fail) throw new RemoteFault("Запуск не подтверждён.");
                return Task.CompletedTask;
            }, (_, _, _) => throw new Exception("offline player advertised"), _ => Task.FromResult<object>(new { }),
            history: offlineHistory, readTitle: (value, _) => Task.FromResult<string?>("Title " + value[^1]));
        foreach (var id in new[] { 1, 2, 3 }) await offline.LocalTrack(Action("queue.add", Track + id));
        var entries = offline.QueueState().Tracks;
        check(offline.QueueCount == 3 && entries[0].Title == "Title 1", "owner can queue while LAN control is off");
        offline.MoveTrack(entries[2].Id, entries[0].Id);
        offline.MoveTrack(entries[0].Id, null);
        check(offline.QueueState().Tracks.SequenceEqual([entries[2], entries[1], entries[0]]), "move before another stable ID and to the end");
        try { offline.MoveTrack(entries[1].Id, "missing"); throw new Exception("accepted stale order"); }
        catch (RemoteFault) { check(offline.QueueState().Tracks[0].Id == entries[2].Id, "stale move leaves order unchanged"); }
        var play = Action("queue.play", id: entries[1].Id);
        try { await offline.LocalTrack(play); throw new Exception("failed command acknowledged"); }
        catch (RemoteFault) { check(offline.QueueState().ErrorId == entries[1].Id && offline.QueueSummary == (3, "Запуск не подтверждён."), "failed forced play keeps its entry and error"); }
        fail = false;
        await offline.LocalTrack(play);
        check(starts.SequenceEqual([Track + 2, Track + 2]) && offline.QueueState() is { Error: null, Tracks.Length: 2 } &&
              offlineHistory.Entries()[0].Played, "explicit retry consumes exactly the confirmed item and promotes history");
        offline.RemoveTrack(entries[2].Id);
        check(offline.QueueState().Tracks.Single() == entries[0], "owner removes one item");
        var session = offline.HomePlayback!;
        await session.Submit(Action("queue.add", Track + 5), "guest", null, _ => true, _ => Task.CompletedTask, null, default);
        check(session.Count(_ => true) == 2 && offline.QueueCount == 1 && offlineHistory.Entries()[0].Sent,
            "revoked guest loses queued items while the owner retains local entries");
        async Task<JsonElement> Native(object message) => JsonSerializer.SerializeToElement(
            await offline.ExtensionLibrary(JsonSerializer.SerializeToElement(message)), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var local = await Native(new { });
        check(local.GetProperty("history").ValueKind == JsonValueKind.Null &&
            local.GetProperty("queue").GetProperty("tracks")[0].GetProperty("id").GetString() == entries[0].Id,
            "native popup uses the live offline queue and loads history on demand");
        var nativeHistory = (await Native(new { historyVersion = "*" })).GetProperty("history");
        var known = nativeHistory.GetProperty("version").GetString();
        check(nativeHistory.GetProperty("entries").GetArrayLength() == offlineHistory.Entries().Length &&
            (await Native(new { historyVersion = known })).GetProperty("history").GetProperty("entries").ValueKind == JsonValueKind.Null,
            "native popup reuses the same history version as the network clients");
        await Native(new { body = new { requestId = Guid.NewGuid(), command = "queue.add", trackUrl = Track + 10 } });
        var id10 = offline.QueueState().Tracks[1].Id;
        await Native(new { body = new { requestId = Guid.NewGuid(), command = "queue.move", queueId = id10, beforeId = entries[0].Id } });
        check(offline.QueueState().Tracks[0].Id == id10, "native reorder reaches the desktop queue");
        await Native(new { body = new { requestId = Guid.NewGuid(), command = "queue.play", queueId = id10 } });
        check(offline.QueueCount == 1 && starts.Last() == Track + 10 && offlineHistory.Entries()[0] is { Played:true, Sent:false },
            "native launch waits for confirmation and records local playback only once");
        foreach (var command in new[] { "music.history.clear", "queue.clear", "next", "volume" })
        {
            try { await Native(new { body = new { requestId = Guid.NewGuid(), command, id = "unrelated" } }); throw new Exception("native library bypass"); }
            catch (RemoteFault) { check(true, "native library denies " + command); }
        }
        foreach (var name in new[] { "queue.move", "queue.remove", "music.queue.get", "music.history.clear" })
        {
            try { RemoteServer.ParseCommand(JsonSerializer.SerializeToElement(new { requestId = Guid.NewGuid(), command = name })); throw new Exception("untrusted owner command"); }
            catch (RemoteFault) { check(true, "LAN denies an incomplete or privileged command " + name); }
        }
        try { Protocol.ValidateParams(new(1, "id", "music.queue.move", JsonSerializer.SerializeToElement(new { id = "test", owner = "spoof" }))); throw new Exception("unexpected parameter accepted"); }
        catch (CommandFault) { check(true, "desktop queue rejects undeclared fields"); }
        var selection = new PlaybackSelection();
        var old = new PlaybackSelection.Player("chrome.exe:old", "chrome.exe", false);
        var active = old with { Id = "chrome.exe:new", Playing = true };
        check(selection.QueueTarget([old, active], old.Id) == active.Id, "follow the new playing tab instead of the paused old tab");
        check(selection.QueueTarget([old, active, active with { Id = "chrome.exe:other" }], old.Id) is null,
            "never guess between two new playing tabs");

        check(PlaybackSelection.MatchingPlayer([old,active],"browser:Chrome") == active.Id &&
            PlaybackSelection.MatchingPlayer([old,active],"browser:Edge") is null,
            "room state and control use only the selected browser and prefer its active tab");

        var video = new PlaybackSelection.Player("video:1", "video", true);
        selection.Follow([video]);
        check(selection.IdleSource(LastMusicPlayer.Next) == LastMusicPlayer.Next,
            "a stale Windows session must not replace the last verified music player");
        check(selection.QueueTarget([video with { Playing = false }], null, LastMusicPlayer.Next) is null,
            "a paused video must not block an idle music destination");
        selection.Follow([old],old.Id);
        check(selection.IdleSource(LastMusicPlayer.Next) == old.Source,
            "explicit idle selection overrides the last music app");
        var clockless = RemotePlayback.FromPlayer("browser:Chrome", "Playing", "Artist", JsonSerializer.SerializeToElement(
            new { playing = true, position = 42, duration = -1, rate = 400 }));
        check(clockless is { Playing: true, Idle: false, Duration: 0, Position: 0, Rate: 1 }, "clockless playback is not an idle player");
        var nearEnd = new RemotePlayback("id", "browser", "Song", "Artist", true, 119.25, 120, 1, 1000);
        await Task.WhenAll(
            CheckLateEnd(),
            Watch("multiple players are not a natural end", nearEnd with { Timestamp = Environment.TickCount64 }, null, false),
            Watch("no clock is not an end", nearEnd, clockless! with { Source = nearEnd.Source, Timestamp = 1300 }, false),
            Watch("Windows to browser clock", nearEnd with { Source = "Chrome.exe" },
                nearEnd with { Source = "browser:Chrome", Playing = false, Position = 120, Timestamp = 1300 }, true),
            Watch("unrelated app at end", nearEnd with { Source = "Chrome.exe" },
                nearEnd with { Source = "browser:Edge", Playing = false, Position = 120, Timestamp = 1300 }, false),
            Watch("rounded last position", nearEnd, nearEnd with { Position = 119.77, Playing = false, Timestamp = 1300 }, true),
            Watch("position resets to zero", nearEnd, nearEnd with { Position = 0, Timestamp = 1300 }, true),
            Watch("player advances metadata", nearEnd, nearEnd with { Position = 0, Title = "Next", Timestamp = 1300 }, true),
            Watch("manual skip", nearEnd with { Position = 20 }, nearEnd with { Position = 0, Title = "Next", Timestamp = 1300 }, false),
            Watch("pause", nearEnd with { Position = 20 }, nearEnd with { Position = 20, Playing = false, Timestamp = 1300 }, false),
            Watch("idle player", null, null, true, true),
            Watch("first Windows read times out", null, null, true, true, true),
            Watch("already finished", nearEnd with { Playing = false,Position = 120 }, nearEnd with { Playing = false,Position = 120 }, true),
            Watch("stopped player", nearEnd with { Playing = false,Stopped = true,Position = 0 },
                nearEnd with { Playing = false,Stopped = true,Position = 0 }, true),
            Watch("previous pause at zero", nearEnd with { Playing = false,Position = 0 }, nearEnd with { Playing = false,Position = 0 }, false),
            Watch("seek to end", nearEnd with { Position = 20 }, nearEnd with { Playing = false,Position = 120,Timestamp = 1300 }, false),
            Watch("unknown player state", null, null, false));
        async Task CheckLateEnd()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var watch = new RemotePlaybackSession();
            var requests = new List<string>();
            var polls = 0;
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task Execute(RemoteCommand command)
            {
                requests.Add(command.TrackUrl!);
                if (requests.Count > 1) done.TrySetResult();
                return Task.CompletedTask;
            }
            foreach (var id in new[] { 70, 71 })
                await watch.Submit(Action("queue.add", Track + id), "guest", null, _ => true, Execute, null, timeout.Token);
            var monitor = watch.WatchQueue(_ => true, Execute, (_, _) =>
            {
                if (++polls == 6) done.TrySetResult();
                var sample = polls switch
                {
                    1 or 3 => nearEnd,
                    2 => nearEnd with { Position = 120, Playing = false },
                    _ => nearEnd with { Title = "First queued track", Position = 0.4 }
                };
                return Task.FromResult<RemotePlayback?>(sample with { Timestamp = polls * 300 });
            }, null, timeout.Token);
            await done.Task.WaitAsync(timeout.Token);
            timeout.Cancel();
            await monitor;
            check(requests.SequenceEqual([Track + 70]) && watch.State(_ => true).Tracks.Single().Url == Track + 71,
                "a late old Windows sample must not consume two queued tracks at a single end");
        }

        async Task Watch(string reason, RemotePlayback? first, RemotePlayback? next, bool expected, bool idle = false, bool timeoutFirst = false)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
            var watch = new RemotePlaybackSession();
            var requests = 0;
            var polls = 0;
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task Execute(RemoteCommand command)
            {
                requests++;
                done.TrySetResult();
                return Task.CompletedTask;
            }
            await watch.Submit(Action("queue.add", Track + 9), "guest", null, _ => true, Execute, null, timeout.Token);
            var monitor = watch.WatchQueue(_ => true, Execute, (_, _) =>
            {
                if (++polls == 7) done.TrySetResult();
                if (polls == 1 && timeoutFirst) throw new OperationCanceledException("Synthetic Windows timeout");
                return Task.FromResult(polls == 1 ? first : next);
            }, (_, _) => Task.FromResult(idle), timeout.Token);
            await done.Task.WaitAsync(timeout.Token);
            timeout.Cancel();
            await monitor;
            check(requests == (expected ? 1 : 0) && watch.Count(_ => true) == (expected ? 0 : 1), "automatic queue transition on " + reason);
        }
    }
}
