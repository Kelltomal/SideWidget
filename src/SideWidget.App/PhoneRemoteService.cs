using System.Collections;
using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Security.Cryptography.X509Certificates;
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
    readonly SemaphoreSlim gate = new(1, 1);
    readonly SemaphoreSlim setupGate = new(1, 1);
    long networkGeneration;
    readonly System.Threading.Timer retry;
    RemoteConfiguration config;
    RemoteServer? server;
    RemoteCertificates? certificates;
    X509Certificate2? leaf;
    RemoteAdapter? listening;
    IAsyncDisposable? discovery;
    string? discoveryError;
    string? error;
    volatile bool disposed;
    string SettingsPath => Path.Combine(directory, "settings.json");

    public PhoneRemoteService(string directory, Func<MusicRoom?, Task<object>> snapshot, Func<RemoteCommand, MusicRoom?, Task> command,
        Func<RemoteAdapter, int, MusicRoom, Task<IAsyncDisposable>> advertise, Func<Guid?, Task<object>> discover)
    {
        this.directory = directory; this.snapshot = snapshot; this.command = command; this.advertise = advertise; this.discover = discover;
        Directory.CreateDirectory(directory);
        access = new RemoteAccess(Path.Combine(directory, "devices.json"));
        config = File.Exists(SettingsPath) ? JsonSerializer.Deserialize<RemoteConfiguration>(File.ReadAllText(SettingsPath)) ?? new() : new();
        config.Validate();
        retry = new(async _ => await Refresh(), null, TimeSpan.Zero, TimeSpan.FromSeconds(5));
    }

    public async Task<object> Info()
    {
        await gate.WaitAsync();
        try { return InfoUnsafe(); } finally { gate.Release(); }
    }
    object InfoUnsafe() => new
    {
        enabled = config.Enabled, running = server?.Running == true, lanAccess = config.LanAccess && config.Room is null,
        adapterId = config.AdapterId, config.Port, config.SetupPort,
        room = config.Room, discoveryError,
        adapters = Adapters(false).Select(a => new { a.Id, a.Name, address = a.Address.ToString() }).ToArray(),
        secureUrl = listening is null ? null : config.SecureOrigin(listening.Address) + "/",
        setupUrl = listening is null ? null : $"http://{listening.Address}:{config.SetupPort}/",
        fingerprint = config.Room?.DnsName is null ? certificates?.Fingerprint : null, access = access.Info(), message = error,
        startup = LiteInstallation.Startup().Get()
    };

    public Task<object> Configure(bool enabled, string? adapterId, int port, int setupPort, bool startup)
        => ConfigureCore(enabled, adapterId, port, setupPort, startup, Interlocked.Increment(ref networkGeneration));

    async Task<object> ConfigureCore(bool enabled, string? adapterId, int port, int setupPort, bool startup, long generation)
    {
        await gate.WaitAsync();
        try
        {
            if (disposed) throw new ObjectDisposedException(nameof(PhoneRemoteService));
            if (generation != Volatile.Read(ref networkGeneration)) throw new CommandFault("remote_network", "Настройка отменена более новым действием в другом окне.");
            if (enabled && !Adapters().Any(a => a.Id == adapterId)) throw new RemoteFault("Выберите доступный домашний адаптер. Сеть Windows должна быть частной.");
            var proposed = config with { Enabled = enabled, AdapterId = adapterId, Port = port, SetupPort = setupPort };
            proposed.Validate();
            LiteInstallation.Startup().Set(startup);
            Save(proposed); access.ClearEphemeral(); await StopListener();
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
            if (room?.DnsName is not null)
            {
                room.Validate();
                using var certificate = FindOfficeCertificate(room);
            }
            Save(config with { Room = room });
            access.ClearEphemeral();
            await StopListener();
            await RefreshUnsafe();
            return InfoUnsafe();
        }
        finally { gate.Release(); }
    }

    public Task<object> Discover() => discover(config.Room?.Id);

    public async Task<object> Setup(string? adapterId, int port, int setupPort, bool startup)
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
            var plan = SideWidget.Core.PhoneNetworkPlan.Create(candidate.Id, Environment.ProcessPath!, candidate.Address, candidate.Mask, port, setupPort);
            await PhoneNetworkSetup.Configure(plan, directory);
            return await ConfigureCore(true, candidate.Id, port, setupPort, startup, generation);
        }
        finally { setupGate.Release(); }
    }

    public async Task<object> Invite()
    {
        await gate.WaitAsync();
        try
        {
            if (listening is null || server is null) throw new RemoteFault("Сначала включите пульт в домашней сети.");
            var invite = access.CreateInvite();
            return new { setupUrl = $"http://{listening.Address}:{config.SetupPort}/#invite={invite.Token}",
                secureUrl = config.SecureOrigin(listening.Address) + $"/#invite={invite.Token}", invite.Expires };
        }
        finally { gate.Release(); }
    }
    public void Decide(string id, bool approved, RemotePermissions? permissions) => access.Decide(id, approved, permissions);
    public void Revoke(string id) => access.Revoke(id);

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
            if (server is not null && Equals(listening, candidate) &&
                (config.Room?.DnsName is not null ? leaf?.NotAfter.ToUniversalTime() > DateTime.UtcNow :
                    !RemoteCertificates.NeedsRenewal(leaf, DateTimeOffset.UtcNow))) return;
            await StopListener();
            var room = config.Room;
            byte[]? root = null;
            if (room?.DnsName is not null) leaf = FindOfficeCertificate(room);
            else
            {
                certificates ??= new RemoteCertificates(Path.Combine(directory, "certificates"));
                leaf = certificates.Get(candidate.Address);
                root = certificates.ExportRoot();
            }
            var next = new RemoteServer(access, candidate, config, leaf, root, Path.Combine(AppContext.BaseDirectory, "Web"),
                () => snapshot(room), request => command(request, room));
            try { await next.StartAsync(); server = next; listening = candidate; error = null; }
            catch { await next.DisposeAsync(); leaf.Dispose(); leaf = null; throw; }
            if (room is not null)
            {
                try { discovery = await advertise(candidate, config.Port, room); }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    discoveryError = "Обнаружение по сети недоступно. Откройте пульт по HTTPS-адресу.";
                }
            }
        }
        catch (RemoteFault fault) { error = fault.Message; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            error = "Не удалось открыть пульт: " + (ex is IOException ? "проверьте занятость портов, папку приложения и Windows Firewall для частной сети." : "проверьте домашнюю сеть, порты и сертификат. Тип: " + ex.GetType().Name);
        }
    }

    static X509Certificate2 FindOfficeCertificate(MusicRoom room)
    {
        foreach (var location in new[] { StoreLocation.CurrentUser, StoreLocation.LocalMachine })
        {
            using var store = new X509Store(StoreName.My, location);
            try { store.Open(OpenFlags.ReadOnly | OpenFlags.OpenExistingOnly); }
            catch (System.Security.Cryptography.CryptographicException) { continue; }
            var entries = store.Certificates.Find(X509FindType.FindByThumbprint, room.CertificateThumbprint!, validOnly: false);
            try
            {
                var match = entries.OfType<X509Certificate2>().FirstOrDefault(certificate => certificate.HasPrivateKey &&
                    certificate.NotBefore.ToUniversalTime() <= DateTime.UtcNow && certificate.NotAfter.ToUniversalTime() > DateTime.UtcNow &&
                    certificate.MatchesHostname(room.DnsName!, allowWildcards: true, allowCommonName: false));
                if (match is not null) return new X509Certificate2(match);
            }
            finally { foreach (var certificate in entries) certificate.Dispose(); }
        }
        throw new RemoteFault("В хранилище «Личное» Windows нужен действующий сертификат для DNS-имени комнаты с доступным закрытым ключом.");
    }
    async Task StopListener()
    {
        listening = null;
        try { if (server is { } previous) { server = null; await previous.DisposeAsync(); } }
        finally
        {
            discoveryError = null;
            leaf?.Dispose(); leaf = null;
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
        if (disposed) return; disposed = true; retry.Dispose(); access.ClearEphemeral();
        _ = Shutdown();
    }
    async Task Shutdown()
    {
        await gate.WaitAsync();
        try { await StopListener(); certificates?.Dispose(); }
        finally { gate.Release(); }
    }
}
