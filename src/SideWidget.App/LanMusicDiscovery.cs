using System.Net;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using SideWidget.Remote;
using Windows.Devices.Enumeration;

namespace SideWidget.App;

sealed class LanMusicDiscovery : IAsyncDisposable
{
    const string Service = "_sidewidget._tcp";
    const uint Pending = 9506;
    const string Prefix = "System.Devices.Dnssd.";
    static readonly string[] Properties = [Prefix + "InstanceName", Prefix + "PortNumber", Prefix + "TextAttributes", "System.Devices.IpAddress"];
    static readonly Completion Completed = OnCompleted;
    IntPtr instance;
    uint index;

    public static async Task<IAsyncDisposable> Advertise(RemoteAdapter adapter, int port, MusicRoom room)
    {
        var announcement = new LanMusicDiscovery();
        try { await announcement.Start(adapter, port, room); return announcement; }
        catch { await announcement.DisposeAsync(); throw; }
    }

    async Task Start(RemoteAdapter adapter, int port, MusicRoom room)
    {
        var nic = NetworkInterface.GetAllNetworkInterfaces().First(n => n.Id == adapter.Id);
        index = checked((uint)nic.GetIPProperties().GetIPv4Properties()!.Index);
        var address = BitConverter.ToUInt32(adapter.Address.GetAddressBytes());
        string[] keys = room.DnsName is null ? ["v", "room"] : ["v", "room", "dns"];
        string[] values = room.DnsName is null ? ["2", room.Name] : ["2", room.Name, room.DnsName];
        instance = DnsServiceConstructInstance($"{room.Id:N}.{Service}.local", $"sidewidget-{room.Id:N}.local",
            ref address, IntPtr.Zero, checked((ushort)port), 0, 0, (uint)keys.Length, keys, values);
        if (instance == IntPtr.Zero) throw new InvalidOperationException("Не удалось создать объявление пульта.");
        await Change(false);
    }

    public static async Task<object> Find(Guid? localId)
    {
        var adapters = PhoneRemoteService.TrustedAdapters();
        if (adapters.Length == 0) return Array.Empty<object>();
        const string query = "System.Devices.AepService.ProtocolId:={4526e8c1-8aac-4153-9b16-55e86ada0e54} AND " +
            "System.Devices.Dnssd.Domain:=\"local\" AND System.Devices.Dnssd.ServiceName:=\"" + Service + "\"";
        var found = new Dictionary<Guid, (string Room, IPAddress Address, ushort Port, string? Dns)>();
        var watcher = DeviceInformation.CreateWatcher(query, Properties, DeviceInformationKind.AssociationEndpointService);
        void Add(DeviceInformation item)
        {
            var properties = item.Properties;
            if (!properties.TryGetValue(Properties[0], out var name) || name is not string instanceName ||
                !Guid.TryParseExact(instanceName, "N", out var id) || id == localId ||
                !properties.TryGetValue(Properties[1], out var rawPort) || rawPort is not ushort port || port < 1024 ||
                !properties.TryGetValue(Properties[2], out var attributes) || attributes is not string[] txt || !txt.Contains("v=2") ||
                !properties.TryGetValue(Properties[3], out var addresses) || addresses is not string[] ips) return;
            var room = txt.FirstOrDefault(value => value.StartsWith("room=", StringComparison.Ordinal))?[5..];
            if (string.IsNullOrWhiteSpace(room) || room.Length > 60 || room.Any(char.IsControl)) return;
            var address = ips.Select(ip => IPAddress.TryParse(ip, out var result) ? result : null)
                .FirstOrDefault(ip => ip is not null && RemoteNetwork.IsHomeAddress(ip) &&
                    adapters.Any(adapter => !adapter.Address.Equals(ip) && RemoteNetwork.SameSubnet(ip, adapter)));
            if (address is null) return;
            var dns = txt.FirstOrDefault(value => value.StartsWith("dns=", StringComparison.Ordinal))?[4..];
            lock (found)
                if (found.Count < 64) found[id] = (room, address, port, dns);
        }
        watcher.Added += (_, item) => Add(item);
        watcher.Updated += async (_, update) =>
        {
            try { Add(await DeviceInformation.CreateFromIdAsync(update.Id, Properties, DeviceInformationKind.AssociationEndpointService)); }
            catch (Exception error) when (error is not OutOfMemoryException) { }
        };
        watcher.Start();
        try { await Task.Delay(2500); }
        finally { if (watcher.Status is DeviceWatcherStatus.Started or DeviceWatcherStatus.EnumerationCompleted) watcher.Stop(); }
        KeyValuePair<Guid, (string Room, IPAddress Address, ushort Port, string? Dns)>[] rooms;
        lock (found) rooms = found.ToArray();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        return await Task.WhenAll(rooms.Select(async entry =>
        {
            var (room, ip, port, dns) = entry.Value;
            var host = ip.ToString();
            if (dns is not null && MusicRoom.IsDnsName(dns))
            {
                try
                {
                    var addresses = await Dns.GetHostAddressesAsync(dns, timeout.Token);
                    if (addresses.Length > 0 && addresses.All(ip.Equals)) host = dns;
                }
                catch (Exception ex) when (ex is System.Net.Sockets.SocketException or OperationCanceledException) { }
            }
            return new { id = entry.Key, room, url = $"http://{host}:{port}/" };
        }));
    }

    async Task Change(bool remove)
    {
        var signal = new TaskCompletionSource<uint>(TaskCreationOptions.RunContinuationsAsynchronously);
        var context = GCHandle.Alloc(signal);
        var request = new RegisterRequest { Version = 1, Interface = index, Instance = instance, Callback = Completed,
            Context = GCHandle.ToIntPtr(context) };
        var result = remove ? DnsServiceDeRegister(ref request, IntPtr.Zero) : DnsServiceRegister(ref request, IntPtr.Zero);
        if (result == Pending) result = await signal.Task;
        else context.Free();
        if (result != 0) throw new InvalidOperationException($"Не удалось {(remove ? "снять" : "опубликовать")} объявление пульта (DNS {result}).");
    }

    public async ValueTask DisposeAsync()
    {
        if (instance == IntPtr.Zero) return;
        try { await Change(true); }
        catch (InvalidOperationException) { }
        finally { DnsServiceFreeInstance(instance); instance = IntPtr.Zero; }
    }

    static void OnCompleted(uint status, IntPtr context, IntPtr result)
    {
        var handle = GCHandle.FromIntPtr(context);
        var signal = (TaskCompletionSource<uint>)handle.Target!;
        handle.Free();
        if (result != IntPtr.Zero) DnsServiceFreeInstance(result);
        signal.TrySetResult(status);
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    delegate void Completion(uint status, IntPtr context, IntPtr instance);

    [StructLayout(LayoutKind.Sequential)]
    struct RegisterRequest
    {
        public uint Version, Interface;
        public IntPtr Instance;
        public Completion Callback;
        public IntPtr Context, Credentials;
        public int Unicast;
    }

    [DllImport("dnsapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    static extern IntPtr DnsServiceConstructInstance(string service, string host, ref uint address, IntPtr ipv6,
        ushort port, ushort priority, ushort weight, uint count,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] keys,
        [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPWStr)] string[] values);
    [DllImport("dnsapi.dll", ExactSpelling = true)]
    static extern uint DnsServiceRegister(ref RegisterRequest request, IntPtr cancel);
    [DllImport("dnsapi.dll", ExactSpelling = true)]
    static extern uint DnsServiceDeRegister(ref RegisterRequest request, IntPtr cancel);
    [DllImport("dnsapi.dll", ExactSpelling = true)]
    static extern void DnsServiceFreeInstance(IntPtr instance);
}
