using System.Collections;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.Json;
using SideWidget.Infrastructure;
using SideWidget.Core;
using SideWidget.Remote;

namespace SideWidget.App;

/// <summary>Owns the LAN listener. Never selects Windows' current internet/VPN route.</summary>
sealed class PhoneRemoteService : IDisposable
{
    readonly string directory;
    readonly RemoteAccess access;
    readonly Func<MusicRoom?, Task<object>> snapshot;
    readonly Func<RemoteCommand, MusicRoom?, Task> command;
    readonly Func<RemoteAdapter, int, MusicRoom, Task<IAsyncDisposable>> advertise;
    readonly Func<Guid?, Task<object>> discover;
    readonly Func<string?, CancellationToken, Task<RemotePlayback?>>? readPlayback;
    public Func<string?>? LastSource { get; init; }
    public NextMusicBridge? MusicBridge { get; init; }
    bool NextSelected
    {
        get
        {
            if (MusicBridge is null) return false;
            var source = config.Room?.SourceId ?? LastSource?.Invoke();
            return source is null ? MusicBridge.CanControl : MusicRoom.IsNextMusic(source);
        }
    }
    public Func<string[]> ConnectedBrowsers { get; init; } = () => [];
    readonly SemaphoreSlim gate = new(1, 1);
    readonly SemaphoreSlim setupGate = new(1, 1);
    long networkGeneration;
    readonly System.Threading.Timer retry;
    RemoteConfiguration config;
    RemoteServer? server;
    readonly MusicHistory history;
    readonly Func<string?, CancellationToken, Task<bool>>? isIdle;
    readonly Func<string, CancellationToken, Task<string?>>? readTitle;
    RemotePlaybackSession playback;
    CancellationTokenSource playerStop = new();
    public RemotePlaybackSession? HomePlayback => config.Room is null ? playback : null;
    RemoteAdapter? listening;
    IAsyncDisposable? discovery;
    string? discoveryError;
    string? error;
    volatile bool disposed;
    string SettingsPath => Path.Combine(directory, "settings.json");

    public PhoneRemoteService(string directory, Func<MusicRoom?, Task<object>> snapshot, Func<RemoteCommand, MusicRoom?, Task> command,
        Func<RemoteAdapter, int, MusicRoom, Task<IAsyncDisposable>> advertise, Func<Guid?, Task<object>> discover,
        Func<string?, CancellationToken, Task<RemotePlayback?>>? readPlayback = null,
        MusicHistory? history = null, Func<string?, CancellationToken, Task<bool>>? isIdle = null,
        Func<string, CancellationToken, Task<string?>>? readTitle = null)
    {
        this.directory = directory; this.snapshot = snapshot; this.command = command; this.advertise = advertise; this.discover = discover;
        this.readPlayback = readPlayback;
        this.history = history ?? new MusicHistory(directory);
        this.isIdle = isIdle;
        this.readTitle = readTitle;
        playback = new(this.history, readPlayback);
        Directory.CreateDirectory(directory);
        access = new RemoteAccess(Path.Combine(directory, "devices.json"));
        config = File.Exists(SettingsPath) ? JsonSerializer.Deserialize<RemoteConfiguration>(File.ReadAllText(SettingsPath)) ?? new() : new();
        // Existing HTTPS listeners must be enabled explicitly before serving over HTTP.
        if (config.Version == 1) config = config with { Version = 2, Enabled = false };
        config.Validate();
        StartMonitor();
        retry = new(async _ => await Refresh(), null, TimeSpan.Zero, TimeSpan.FromSeconds(5));
    }

    bool CanQueue(string device) => !disposed && config.Enabled &&
        (config.Room is null ? access.CanOpenHomeTrack(device) : access.Permissions(device)?.Tracks == true);

    void StartMonitor()
    {
        if (readPlayback is null) return;
        var token = playerStop.Token;
        var target = config.Room?.SourceId;
        _ = playback.WatchQueue(CanQueue, request =>
        {
            var room = config.Room;
            if (token.IsCancellationRequested || room?.SourceId != target) throw new RemoteFault("Проигрыватель комнаты изменился.");
            return command(request, room);
        }, readPlayback, isIdle, token);
    }

    public (int Count, string? Error) QueueSummary => playback.Summary(CanQueue);
    public int QueueCount => QueueSummary.Count;
    public MusicQueueState QueueState() => playback.State(CanQueue);
    public void MoveTrack(string id, string? beforeId) => playback.Move(id, beforeId, CanQueue);
    public void RemoveTrack(string id) => playback.Remove(id, CanQueue);

    public Task LocalTrack(RemoteCommand request)
    {
        var current = playback;
        var token = playerStop.Token;
        var room = config.Room;
        bool Active() => !disposed && !token.IsCancellationRequested && ReferenceEquals(playback, current);
        return current.Submit(request with { StillAuthorized = Active }, "", room?.SourceId ?? request.Id, CanQueue,
            action => command(action, room), readTitle, token);
    }

    // The local extension uses the desktop queue even when the network listener is disabled.
    // It may not clear history, select another device or issue unrestricted desktop commands.
    public async Task<object> ExtensionLibrary(JsonElement message)
    {
        if (disposed) throw new RemoteFault("SideWidget закрывается.");
        if (message.TryGetProperty("body", out var body))
        {
            if (body.ValueKind != JsonValueKind.Object) throw new RemoteFault("Некорректная команда очереди.");
            if (body.TryGetProperty("nextControl", out var control))
            {
                if (!NextSelected || control.GetString() is not ("play" or "pause" or "previous" or "next"))
                    throw new RemoteFault("Выберите Next Music в SideWidget.");
                var action = control.GetString()!;
                var current = playback;
                bool Active() => !disposed && current == playback && NextSelected;
                return await current.RunPlayerCommand<object>(action, LastMusicPlayer.Next, async () =>
                {
                    if (!await MusicBridge!.Control(action, Active))
                        throw new RemoteFault("Нет связи с дополнением Next Music.");
                    return new { accepted = true };
                });
            }
            var request = RemoteServer.ParseCommand(body);
            if (request.Id is not null || request.Command is not ("track" or "queue.add" or "queue.play" or "queue.move" or "queue.remove"))
                throw new RemoteFault("Команда недоступна в очереди.");
            if (NextSelected && request.Command == "track")
                request = request with { PlaybackSource = LastMusicPlayer.Next };
            await LocalTrack(request);
            return new { accepted = true };
        }
        var known = message.TryGetProperty("historyVersion", out var field) && field.ValueKind == JsonValueKind.String
            ? field.GetString() : null;
        var selected = NextSelected;
        var connected = selected && MusicBridge!.CanControl;
        var sample = connected ? MusicBridge!.ReadPlayback() : null;
        var nextMusic = selected ? new { connected, sample?.Title, sample?.Artist, sample?.Playing,
            sample?.Position, sample?.Duration } : null;
        return new { nextMusic, queue = QueueState(), history = known is { Length: > 0 and <= 32 } ? history.Snapshot(known) : null };
    }

    public async Task<object> Info()
    {
        await gate.WaitAsync();
        try { return InfoUnsafe(); } finally { gate.Release(); }
    }
    object InfoUnsafe() => new
    {
        enabled = config.Enabled, running = server?.Running == true,
        adapterId = config.AdapterId, config.Port,
        room = config.Room, discoveryError, browsers = ConnectedBrowsers(),
        nextMusic = new { NextMusicSetup.Default.Available, NextMusicSetup.Default.Installed },
        adapters = Adapters(false).Select(a => new { a.Id, a.Name, address = a.Address.ToString() }).ToArray(),
        url = listening is null ? null : config.Origin(listening.Address) + "/",
        access = access.Info(config.Room is not null), message = error,
        startup = LiteInstallation.Startup().Get()
    };

    public Task<object> Configure(bool enabled, string? adapterId, int port, bool startup)
        => ConfigureCore(enabled, adapterId, port, startup, Interlocked.Increment(ref networkGeneration));

    async Task<object> ConfigureCore(bool enabled, string? adapterId, int port, bool startup, long generation)
    {
        await gate.WaitAsync();
        try
        {
            if (disposed) throw new ObjectDisposedException(nameof(PhoneRemoteService));
            if (generation != Volatile.Read(ref networkGeneration)) throw new CommandFault("remote_network", "Настройка отменена более новым действием в другом окне.");
            if (enabled && !Adapters().Any(a => a.Id == adapterId)) throw new RemoteFault("Выберите доступный домашний адаптер. Сеть Windows должна быть частной.");
            var proposed = config with { Enabled = enabled, AdapterId = adapterId, Port = port };
            proposed.Validate();
            LiteInstallation.Startup().Set(startup);
            if (proposed != config)
            {
                Save(proposed);
                access.ClearEphemeral();
                await StopListener();
                if (!enabled) playback.Count(CanQueue); // Discard guest requests. Local tracks remain available offline.
            }
            await RefreshUnsafe(); return InfoUnsafe();
        }
        finally { gate.Release(); }
    }

    void Save(RemoteConfiguration proposed)
    {
        proposed.Validate();
        var temporary = SettingsPath + ".tmp";
        File.WriteAllText(temporary, JsonSerializer.Serialize(proposed));
        File.Move(temporary, SettingsPath, true);
        config = proposed;
    }

    public async Task<object> SetRoom(MusicRoom? room)
    {
        await gate.WaitAsync();
        try
        {
            if (disposed) throw new ObjectDisposedException(nameof(PhoneRemoteService));
            if (room is not null && server?.Running != true) throw new RemoteFault("Сначала включите пульт на выбранном сетевом адаптере.");
            if (room is not null && config.Room is { } current) room = room with { Id = current.Id };
            if (room == config.Room) return InfoUnsafe();
            var changedTarget = room?.SourceId != config.Room?.SourceId;
            Save(config with { Room = room });
            access.ClearEphemeral();
            if (changedTarget)
            {
                playerStop.Cancel();
                playerStop.Dispose();
                playerStop = new();
                playback = new(history, readPlayback);
                StartMonitor();
            }
            await StopListener();
            await RefreshUnsafe();
            return InfoUnsafe();
        }
        finally { gate.Release(); }
    }

    public Task<object> Discover() => discover(config.Room?.Id);

    public async Task<object> Setup(string? adapterId, int port, bool startup)
    {
        if (!await setupGate.WaitAsync(0)) throw new CommandFault("remote_network", "Настройка сети уже выполняется. Завершите подтверждение Windows.");
        try
        {
            if (disposed) throw new ObjectDisposedException(nameof(PhoneRemoteService));
            var generation = Interlocked.Increment(ref networkGeneration);
            var candidates = SetupAdapters();
            var candidate = candidates.FirstOrDefault(a => a.Id == adapterId);
            if (candidate is null && string.IsNullOrEmpty(adapterId) && candidates.Select(a => a.Id).Distinct().Count() == 1) candidate = candidates[0];
            if (candidate is null) throw new CommandFault("remote_network", "Выберите домашний Wi-Fi или Ethernet с подключением к роутеру.");
            var plan = PhoneNetworkPlan.Create(candidate.Id, Environment.ProcessPath!, candidate.Address, candidate.Mask, port);
            await PhoneNetworkSetup.Configure(plan, directory);
            return await ConfigureCore(true, candidate.Id, port, startup, generation);
        }
        finally { setupGate.Release(); }
    }

    RemoteInvite? lastInvite;
    public async Task<object> Invite(bool reuse = false)
    {
        await gate.WaitAsync();
        try
        {
            if (listening is null || server is null) throw new RemoteFault("Сначала включите пульт в домашней сети.");
            var invite = reuse && lastInvite is not null && access.IsCurrent(lastInvite) ? lastInvite : access.CreateInvite();
            lastInvite = invite;
            return new { url = config.Origin(listening.Address) + $"/#invite={invite.Token}", invite.Expires };
        }
        finally { gate.Release(); }
    }
    public async Task<object> Decide(string id, bool approved, RemotePermissions? permissions)
    {
        await gate.WaitAsync();
        try
        {
            if (approved && config.Room is not null && permissions is null) throw new RemoteFault("Выберите права доступа.");
            access.Decide(id, approved, permissions, home: config.Room is null);
            return InfoUnsafe();
        }
        finally { gate.Release(); }
    }
    public void Revoke(string id) => access.Revoke(id);
    public void SetHomeTracks(string id, bool allowed) => access.SetHomeTracks(id, allowed);
    public async Task<object> SetPermissions(string id, RemotePermissions permissions)
    {
        await gate.WaitAsync();
        try
        {
            if (disposed) throw new ObjectDisposedException(nameof(PhoneRemoteService));
            access.SetPermissions(id, permissions, config.Room is not null);
            return InfoUnsafe();
        }
        finally { gate.Release(); }
    }

    async Task Refresh()
    {
        if (disposed || !await gate.WaitAsync(0)) return;
        try { if (!disposed) await RefreshUnsafe(); }
        finally { gate.Release(); }
    }
    async Task RefreshUnsafe()
    {
        try
        {
            if (!config.Enabled) { await StopListener(); error = null; return; }
            var candidate = Adapters().FirstOrDefault(a => a.Id == config.AdapterId);
            if (candidate is null) { await StopListener(); error = "Домашняя сеть недоступна. Подключитесь к ней и задайте профиль «Частная сеть» в Windows. VPN не используется для пульта."; return; }
            if (server is not null && Equals(listening, candidate))
            {
                if (discovery is null && config.Room is { } activeRoom) await Advertise(candidate, activeRoom);
                return;
            }
            await StopListener();
            var room = config.Room;
            var next = new RemoteServer(access, candidate, config, Path.Combine(AppContext.BaseDirectory, "Web"),
                () => snapshot(room), request => command(request, room), readTitle: readTitle, playbackSession: playback);
            try { await next.StartAsync(); server = next; listening = candidate; error = null; }
            catch { await next.DisposeAsync(); throw; }
            if (room is not null) await Advertise(candidate, room);
        }
        catch (RemoteFault fault) { error = fault.Message; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            error = "Не удалось открыть пульт: " + (ex is IOException ? "проверьте занятость порта, папку приложения и Windows Firewall для частной сети." : "проверьте домашнюю сеть и порт. Тип: " + ex.GetType().Name);
        }
    }

    async Task Advertise(RemoteAdapter candidate, MusicRoom room)
    {
        try
        {
            discovery = await advertise(candidate, config.Port, room);
            discoveryError = null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            discoveryError = "Обнаружение по сети недоступно. Откройте пульт по HTTP-адресу.";
        }
    }

    async Task StopListener()
    {
        listening = null;
        try { if (server is { } previous) { server = null; await previous.DisposeAsync(); } }
        finally
        {
            discoveryError = null;
            if (discovery is { } advertisement) { discovery = null; await advertisement.DisposeAsync(); }
        }
    }

    internal static RemoteAdapter[] SetupAdapters() => Adapters(false);
    internal static RemoteAdapter[] TrustedAdapters() => Adapters();
    static RemoteAdapter[] Adapters(bool privateOnly = true)
    {
        var result = new List<RemoteAdapter>();
        try
        {
            var trusted = privateOnly ? PrivateAdapters() : [];
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up || privateOnly && !trusted.Contains(nic.Id.Trim('{', '}')) ||
                    !RemoteNetwork.IsPhysicalCandidate(nic.NetworkInterfaceType, nic.Description + " " + nic.Name)) continue;
                var properties = nic.GetIPProperties();
                if (!properties.GatewayAddresses.Any(g => RemoteNetwork.IsHomeAddress(g.Address))) continue;
                foreach (var address in properties.UnicastAddresses)
                    if (RemoteNetwork.IsHomeAddress(address.Address)) result.Add(new(nic.Id, nic.Name, address.Address, address.IPv4Mask));
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException) { }
        // Stable order; never order by the default route, metric or VPN's internet profile.
        return result.OrderBy(a => a.Id, StringComparer.Ordinal).ThenBy(a => a.Address.ToString(), StringComparer.Ordinal).ToArray();
    }

    static HashSet<string> PrivateAdapters()
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        object? manager = null, networks = null;
        try
        {
            manager = Activator.CreateInstance(Type.GetTypeFromCLSID(new Guid("DCB00C01-570F-4A9B-8D69-199FDBA5723B"))!);
            networks = ((dynamic)manager!).GetNetworks(1); // NLM_ENUM_NETWORK_CONNECTED
            foreach (var network in (IEnumerable)networks)
            {
                object? connections = null;
                try
                {
                    if ((int)((dynamic)network).GetCategory() is not (1 or 2)) continue; // Private / domain authenticated.
                    connections = ((dynamic)network).GetNetworkConnections();
                    foreach (var connection in (IEnumerable)connections)
                    {
                        try { result.Add(NetworkProfileInterop.AdapterId(connection).ToString()); }
                        finally { if (Marshal.IsComObject(connection)) Marshal.ReleaseComObject(connection); }
                    }
                }
                finally
                {
                    if (connections is not null && Marshal.IsComObject(connections)) Marshal.ReleaseComObject(connections);
                    if (Marshal.IsComObject(network)) Marshal.ReleaseComObject(network);
                }
            }
        }
        finally
        {
            if (networks is not null && Marshal.IsComObject(networks)) Marshal.ReleaseComObject(networks);
            if (manager is not null && Marshal.IsComObject(manager)) Marshal.ReleaseComObject(manager);
        }
        return result;
    }

    public void Dispose()
    {
        if (disposed) return; disposed = true; retry.Dispose(); playerStop.Cancel(); access.ClearEphemeral();
        _ = Shutdown();
    }
    async Task Shutdown()
    {
        await gate.WaitAsync();
        try { await StopListener(); }
        finally { playerStop.Dispose(); gate.Release(); }
    }
}
