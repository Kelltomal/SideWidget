using System.Diagnostics;
using System.Runtime.InteropServices;
using SideWidget.Core;
using static SideWidget.App.CoreAudioInterop;

namespace SideWidget.App;

internal sealed record SourceVolume(float Volume, bool Muted);

public sealed partial class AudioService : IDisposable
{
    private readonly object gate = new();
    private readonly Notifications notifications = new();
    private IMMDeviceEnumerator? notificationEnumerator;
    private bool disposed;
    public event Action? DevicesChanged;

    public AudioService()
    {
        notifications.Changed = () => { RefreshLevelNotifications(); DevicesChanged?.Invoke(); };
        try { notificationEnumerator = CreateEnumerator(); Check(notificationEnumerator.RegisterEndpointNotificationCallback(notifications)); }
        catch (COMException) { Release(notificationEnumerator); notificationEnumerator = null; }
        BeginLevelNotifications();
    }

    public object Get() { lock (gate) { ObjectDisposedException.ThrowIf(disposed, this); return Snapshot(); } }

    internal object SelectOutput(string id)
    {
        const int render = 0, console = 0, multimedia = 1;
        const uint active = 1;
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            IMMDeviceEnumerator? enumerator = null;
            IMMDevice? device = null;
            IPolicyConfig? policy = null;
            try
            {
                enumerator = CreateEnumerator();
                if (string.IsNullOrWhiteSpace(id) || enumerator.GetDevice(id, out device) < 0 ||
                    device.GetState(out var state) < 0 || state != active ||
                    ((IMMEndpoint)device).GetDataFlow(out var flow) < 0 || flow != render)
                    throw new CommandFault("audio_output", "Устройство вывода недоступно.");

                var previousMedia = DefaultId(enumerator, render, multimedia);
                var previousConsole = DefaultId(enumerator, render, console);
                if (previousMedia == id && previousConsole == id) return Snapshot();
                policy = CreatePolicyConfig();
                if (previousMedia != id) Check(policy.SetDefaultEndpoint(id, multimedia));
                try
                {
                    if (previousConsole != id) Check(policy.SetDefaultEndpoint(id, console));
                }
                catch (COMException)
                {
                    if (previousMedia is not null && previousMedia != id && DefaultId(enumerator, render, multimedia) == id)
                        policy.SetDefaultEndpoint(previousMedia, multimedia);
                    throw;
                }
                return Snapshot();
            }
            catch (Exception error) when (error is COMException or InvalidCastException)
            {
                throw new CommandFault("audio_output", "Не удалось переключить устройство вывода.");
            }
            finally { Release(policy); Release(device); Release(enumerator); }
        }
    }

    private static string? DefaultId(IMMDeviceEnumerator enumerator, int flow, int role)
    {
        if (enumerator.GetDefaultAudioEndpoint(flow, role, out var device) < 0) return null;
        try { return device.GetId(out var id) >= 0 ? id : null; }
        finally { Release(device); }
    }

    internal SourceVolume? RemoteSource(string source, string? outputId, double limit,
        double? volume = null, bool? muted = null, Func<bool>? allowed = null)
    {
        if (string.IsNullOrWhiteSpace(source)) return null;
        using var process = MediaAudioProcess.Find(source);
        if (process is null) return null;
        var processes = MediaAudioProcess.Tree(process.Id);
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            IMMDeviceEnumerator? enumerator = null;
            var levels = new List<SourceVolume>();
            try
            {
                enumerator = CreateEnumerator();
                if (outputId is not null)
                {
                    Check(enumerator.GetDevice(outputId, out var device));
                    try { ReadDevice(device); }
                    finally { Release(device); }
                }
                else
                {
                    Check(enumerator.EnumAudioEndpoints(0, 1, out var devices));
                    try
                    {
                        Check(devices.GetCount(out var count));
                        for (uint index = 0; index < count; index++)
                        {
                            if (devices.Item(index, out var device) < 0) continue;
                            try { ReadDevice(device); }
                            finally { Release(device); }
                        }
                    }
                    finally { Release(devices); }
                }
            }
            catch (COMException) when (allowed is null) { }
            catch (COMException) { throw new InvalidOperationException("Громкость источника недоступна."); }
            finally { Release(enumerator); }
            return levels.Count == 0 ? null : new(levels.Max(level => level.Volume), levels.All(level => level.Muted));

            void ReadDevice(IMMDevice device)
            {
                VisitSessions(device, (_, session) =>
                {
                    if (session.GetState(out var state) < 0 || state == 2 ||
                        session.GetProcessId(out var pid) != 0 || !processes.Contains((int)pid) || process.HasExited) return;
                    var simple = (ISimpleAudioVolume)session;
                    if (allowed is not null && !allowed()) throw new InvalidOperationException("Доступ к пульту отозван или пульт выключен.");
                    var context = Guid.Empty;
                    if (volume is { } value) Check(simple.SetMasterVolume((float)Math.Min(value, limit), ref context));
                    if (muted is { } disable)
                    {
                        if (!disable && simple.GetMasterVolume(out var before) >= 0 && before > limit)
                            Check(simple.SetMasterVolume((float)limit, ref context));
                        Check(simple.SetMute(disable, ref context));
                    }
                    if (simple.GetMasterVolume(out var current) >= 0 && simple.GetMute(out var isMuted) >= 0)
                        levels.Add(new(current, isMuted));
                });
            }
        }
    }

    public object Set(double? volume, bool? muted, bool? microphoneMuted, string? sessionId)
    {
        if (volume is { } level && (!double.IsFinite(level) || level < 0 || level > 1)) throw new ArgumentOutOfRangeException(nameof(volume));
        if (sessionId is not null && (sessionId.Length == 0 || sessionId.Length > 4096)) throw new ArgumentException("Некорректная аудиосессия.", nameof(sessionId));
        if (sessionId is not null && microphoneMuted is not null) throw new ArgumentException("Микрофон не относится к сессии воспроизведения.");
        lock (gate)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            var enumerator = CreateEnumerator();
            try
            {
                if (volume is not null || muted is not null)
                {
                    Check(enumerator.GetDefaultAudioEndpoint(0, 1, out var device));
                    try
                    {
                        if (sessionId is null) WithEndpoint(device, endpoint =>
                        {
                            var context = Guid.Empty;
                            if (volume is { } v) Check(endpoint.SetMasterVolumeLevelScalar((float)v, ref context));
                            if (muted is { } m) Check(endpoint.SetMute(m, ref context));
                        });
                        else
                        {
                            var found = false;
                            VisitSessions(device, (id, session) =>
                            {
                                if (!string.Equals(id, sessionId, StringComparison.Ordinal)) return;
                                var simple = (ISimpleAudioVolume)session;
                                var context = Guid.Empty;
                                if (volume is { } v) Check(simple.SetMasterVolume((float)v, ref context));
                                if (muted is { } m) Check(simple.SetMute(m, ref context));
                                found = true;
                            });
                            if (!found) throw new InvalidOperationException("Аудиосессия завершена или устройство изменилось. Обновите микшер.");
                        }
                    }
                    finally { Release(device); }
                }
                if (microphoneMuted is { } microphone)
                {
                    Check(enumerator.GetDefaultAudioEndpoint(1, 2, out var device));
                    try { WithEndpoint(device, endpoint => { var context = Guid.Empty; Check(endpoint.SetMute(microphone, ref context)); }); }
                    finally { Release(device); }
                }
            }
            finally { Release(enumerator); }
            return Snapshot();
        }
    }

    private object Snapshot()
    {
        IMMDeviceEnumerator? enumerator = null;
        var devices = new List<object>();
        var sessions = new List<object>();
        float? volume = null;
        bool? muted = null, microphoneMuted = null;
        var message = new List<string>();
        try
        {
            enumerator = CreateEnumerator();
            for (var flow = 0; flow <= 1; flow++)
            {
                var defaultId = DefaultId(enumerator, flow, flow == 0 ? 1 : 2);
                Check(enumerator.EnumAudioEndpoints(flow, 1, out var collection));
                try
                {
                    Check(collection.GetCount(out var count));
                    for (uint index = 0; index < count; index++)
                    {
                        if (collection.Item(index, out var device) < 0) continue;
                        try
                        {
                            Check(device.GetId(out var id));
                            devices.Add(new { id, name = DeviceName(device, id), flow = flow == 0 ? "output" : "input", @default = id == defaultId });
                        }
                        catch (COMException) { }
                        finally { Release(device); }
                    }
                }
                finally { Release(collection); }
            }
            if (enumerator.GetDefaultAudioEndpoint(0, 1, out var output) >= 0)
            {
                try
                {
                    WithEndpoint(output, endpoint => { Check(endpoint.GetMasterVolumeLevelScalar(out var v)); Check(endpoint.GetMute(out var m)); volume = v; muted = m; });
                    VisitSessions(output, (id, session) =>
                    {
                        try
                        {
                            Check(session.GetState(out var state));
                            if (state == 2) return;
                            var simple = (ISimpleAudioVolume)session;
                            Check(simple.GetMasterVolume(out var v)); Check(simple.GetMute(out var m));
                            Check(session.GetDisplayName(out var name));
                            Check(session.GetProcessId(out var pid));
                            if (session.IsSystemSoundsSession() == 0) name = "Системные звуки";
                            else if (string.IsNullOrWhiteSpace(name) || name.StartsWith('@'))
                            {
                                try { using var process = Process.GetProcessById((int)pid); name = process.ProcessName; }
                                catch (Exception e) when (e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception) { name = "Приложение " + pid; }
                            }
                            sessions.Add(new { id, name, volume = v, muted = m });
                        }
                        catch (COMException) { }
                    });
                }
                catch (COMException) { message.Add("Устройство вывода изменилось. Обновите состояние."); }
                finally { Release(output); }
            }
            else message.Add("Нет устройства вывода по умолчанию.");
            if (enumerator.GetDefaultAudioEndpoint(1, 2, out var input) >= 0)
            {
                try { WithEndpoint(input, endpoint => { Check(endpoint.GetMute(out var m)); microphoneMuted = m; }); }
                catch (COMException) { message.Add("Состояние микрофона недоступно."); }
                finally { Release(input); }
            }
        }
        catch (COMException) { message.Add("Core Audio недоступен."); }
        finally { Release(enumerator); }
        return new { available = volume.HasValue, volume, muted, microphoneMuted, devices, sessions,
            message = message.Count > 0 ? string.Join(" ", message) : null };
    }

    private static string DeviceName(IMMDevice device, string fallback)
    {
        if (device.OpenPropertyStore(0, out var store) < 0) return fallback;
        try
        {
            var key = new PropertyKey { Format = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), Id = 14 };
            if (store.GetValue(ref key, out var value) < 0) return fallback;
            try { return value.Type == 31 ? Marshal.PtrToStringUni(value.Pointer) ?? fallback : fallback; }
            finally { PropVariantClear(ref value); }
        }
        finally { Release(store); }
    }

    private static void WithEndpoint(IMMDevice device, Action<IAudioEndpointVolume> action)
    {
        var iid = EndpointVolume;
        Check(device.Activate(ref iid, 23, IntPtr.Zero, out var value));
        try { action((IAudioEndpointVolume)value); }
        finally { Release(value); }
    }

    private static void VisitSessions(IMMDevice device, Action<string, IAudioSessionControl2> action)
    {
        Check(device.GetId(out var deviceId));
        var iid = SessionManager;
        Check(device.Activate(ref iid, 23, IntPtr.Zero, out var manager));
        try
        {
            Check(((IAudioSessionManager2)manager).GetSessionEnumerator(out var enumerator));
            try
            {
                Check(enumerator.GetCount(out var count));
                for (var index = 0; index < count; index++)
                {
                    if (enumerator.GetSession(index, out var session) < 0) continue;
                    try { if (session.GetSessionInstanceIdentifier(out var id) >= 0) action(deviceId + "|" + id, session); }
                    finally { Release(session); }
                }
            }
            finally { Release(enumerator); }
        }
        finally { Release(manager); }
    }

    public void Dispose()
    {
        lock (gate)
        {
            if (disposed) return;
            EndLevelNotifications();
            disposed = true;
            notifications.Changed = null;
            if (notificationEnumerator is not null) { notificationEnumerator.UnregisterEndpointNotificationCallback(notifications); Release(notificationEnumerator); notificationEnumerator = null; }
        }
    }

    [ComVisible(true), ClassInterface(ClassInterfaceType.None)]
    private sealed class Notifications : IMMNotificationClient
    {
        internal Action? Changed;
        private int Notify() { try { Changed?.Invoke(); } catch { /* Never propagate managed exceptions across a native callback. */ } return 0; }
        public int OnDeviceStateChanged(string id, uint state) => Notify();
        public int OnDeviceAdded(string id) => Notify();
        public int OnDeviceRemoved(string id) => Notify();
        public int OnDefaultDeviceChanged(int flow, int role, string? id) => Notify();
        public int OnPropertyValueChanged(string id, PropertyKey key) => Notify();
    }
}
