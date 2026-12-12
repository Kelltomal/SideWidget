namespace SideWidget.Remote;

// One player, queue and transport for the widget and all network clients.
// Network permissions are checked before each request. Clearing history stays local.
public sealed class RemotePlaybackSession(MusicHistory? history = null,
    Func<string?, CancellationToken, Task<RemotePlayback?>>? readCurrent = null)
{
    internal readonly Dictionary<string, DateTimeOffset> Requests = new();
    readonly RemoteTrackQueue queue = new();
    readonly SemaphoreSlim transport = new(1, 1);
    readonly SemaphoreSlim titleRequests = new(2, 2);

    public (int Count, string? Error) Summary(Func<string, bool> allowed) => queue.Summary(allowed);
    public int Count(Func<string, bool> allowed) => Summary(allowed).Count;
    public MusicQueueState State(Func<string, bool> allowed) => queue.State(allowed);
    public void Move(string id, string? beforeId, Func<string, bool> allowed) => queue.Move(id, beforeId, allowed);
    public void Remove(string id, Func<string, bool> allowed) => queue.Remove(id, allowed);
    internal MusicHistorySnapshot? History(string knownVersion) => history?.Snapshot(knownVersion);
    internal void ResetPlayback() => queue.ResetPlayback();

    // Desktop actions and remote controls must move the same queue, including while Wi-Fi reconnects.
    public async Task<T> RunPlayerCommand<T>(string action, string? target, Func<Task<T>> execute)
    {
        if (!transport.Wait(0)) throw new RemoteFault("Проигрыватель выполняет другую команду.");
        try
        {
            if (action is "previous" or "next" or "seek" or "track" or "pause") queue.ResetPlayback();
            var result = await execute();
            if (action is "select" or "track" or "play") queue.Follow(target);
            return result;
        }
        finally { transport.Release(); }
    }

    public async Task Submit(RemoteCommand request, string owner, string? target, Func<string, bool> allowed,
        Func<RemoteCommand, Task> dispatch, Func<string, CancellationToken, Task<string?>>? readTitle,
        CancellationToken token)
    {
        bool Active() => !token.IsCancellationRequested && request.StillAuthorized?.Invoke() == true;
        if (!Active()) throw new RemoteFault("Доступ к очереди отозван.");
        if (request.Command == "queue.move")
        {
            Move(request.QueueId!, request.BeforeId, allowed);
            return;
        }
        if (request.Command == "queue.remove")
        {
            Remove(request.QueueId!, allowed);
            return;
        }
        if (request.Command is "track" or "queue.add")
        {
            var link = YandexTrack.NormalizeLink(request.TrackUrl!);
            if (YandexTrack.AlbumId(link) is { } albumId)
            {
                var active = readCurrent is null ? null : await readCurrent(target, token);
                if (active is not { Playing: true })
                    throw new RemoteFault("Включите трек из этого альбома или вставьте ссылку на трек.");
                if (!Active()) throw new RemoteFault("Доступ к очереди отозван.");
                link = await YandexTrack.ResolveAlbum(link, albumId, active, token);
                if (!Active()) throw new RemoteFault("Доступ к очереди отозван.");
                target ??= active.Id;
                request = request with { Id = target };
            }
            request = request with { TrackUrl = link };
        }
        if (request.Command == "queue.add")
        {
            var url = request.TrackUrl!;
            var id = queue.Add(url, owner, target, allowed);
            Remember(id, url);
            return;
        }

        await RunPlayerCommand(request.Command, target, async () =>
        {
            if (!Active()) throw new RemoteFault("Доступ к пульту отозван или пульт выключен.");
            if (request.Command == "queue.play")
            {
                var item = queue.Play(request.QueueId!, target, allowed);
                await RunQueued(item, dispatch, Active);
            }
            else if (request.Command == "track")
            {
                var url = request.TrackUrl!;
                Remember(null, url);
                await dispatch(request with { TrackUrl = url, StillAuthorized = Active });
                history?.Confirmed(url);
            }
            else await dispatch(request);
            return true;
        });

        void Remember(string? id, string url)
        {
            var known = history?.Submitted(url, owner.Length > 0);
            if (known?.Title is { Length: > 0 } title)
            {
                if (id is not null) queue.SetTitle(id, title);
                return;
            }
            if (readTitle is not null && (id is not null || history is not null))
                _ = LookupTitle(id, url, readTitle, token);
        }
    }

    public async Task WatchQueue(Func<string, bool> allowed, Func<RemoteCommand, Task> dispatch,
        Func<string?, CancellationToken, Task<RemotePlayback?>> readPlayback,
        Func<string?, CancellationToken, Task<bool>>? isIdle, CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(300));
        try
        {
            while (await timer.WaitForNextTickAsync(token))
            {
                if (transport.CurrentCount == 0 || queue.WatchPlayer(allowed) is not { } watch) continue;
                try
                {
                    var sample = await readPlayback(watch.Player, token);
                    bool? empty = sample is null && isIdle is not null && (watch.CheckIdle || watch.WasPlaying)
                        ? await isIdle(watch.Player, token) : null;
                    var idle = watch.CheckIdle && (sample?.Idle == true || empty == true);
                    if (token.IsCancellationRequested || !transport.Wait(0)) continue;
                    try
                    {
                        if (queue.Observe(sample, watch.Revision, allowed, idle, unavailable: empty == false) is { } item)
                            await RunQueued(item, dispatch, () => !token.IsCancellationRequested, async () =>
                            {
                                await Task.Delay(TimeSpan.FromSeconds(1), token);
                                var current = await readPlayback(watch.Player, token);
                                return current is null ? isIdle is null || await isIdle(watch.Player, token)
                                    : current.Idle || !current.Playing && current.Duration > 0 && current.Position >= current.Duration - .5;
                            });
                    }
                    finally { transport.Release(); }
                }
                catch (Exception error) when (error is not OutOfMemoryException)
                {
                    // A timed-out Windows read is not a user pause. Leave the initial
                    // idle check armed until playback is seen or the short window expires.
                    queue.ResetPlayback(keepIdleCheck: true);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    async Task RunQueued(RemoteCommand item, Func<RemoteCommand, Task> dispatch, Func<bool> active,
        Func<Task<bool>>? retryWhenIdle = null)
    {
        string? failure = null;
        bool Allowed() => active() && item.StillAuthorized?.Invoke() == true;
        try
        {
            try { await Dispatch(); }
            catch (RemoteFault error) when (retryWhenIdle is not null && error.RetryBeforeDispatch && Allowed())
            {
                if (!await retryWhenIdle()) throw;
                await Dispatch();
            }
            history?.Confirmed(item.TrackUrl!);
        }
        catch (RemoteFault error) { failure = error.Message; throw; }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            failure = "ПК не подтвердил запуск трека из очереди.";
            throw;
        }
        finally { queue.Finish(item.QueueId!, failure); }

        Task Dispatch()
        {
            if (!Allowed()) throw new RemoteFault("Доступ к очереди отозван.");
            return dispatch(item with { StillAuthorized = Allowed });
        }
    }

    async Task LookupTitle(string? id, string url, Func<string, CancellationToken, Task<string?>> readTitle,
        CancellationToken token)
    {
        try
        {
            await titleRequests.WaitAsync(token);
            try
            {
                if (await readTitle(url, token) is { Length: > 0 and <= 240 } title)
                {
                    if (id is not null) queue.SetTitle(id, title);
                    history?.SetTitle(url, title);
                }
            }
            finally { titleRequests.Release(); }
        }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException) { }
    }
}
