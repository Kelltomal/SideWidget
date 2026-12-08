using System.Diagnostics;
using System.Runtime.InteropServices;
using SideWidget.Core;

namespace SideWidget.App;

/// <summary>Analyses either the default output or a verified media source. PCM stays in memory.</summary>
public sealed class AudioSpectrumService(bool trackOnly = false) : IDisposable
{
    private const int TrackLeaseMilliseconds = 3000;
    private readonly object gate = new();
    private AudioSpectrumFrame latest = new(false, "Визуализация выключена", new float[32], 0, 0);
    private CancellationTokenSource? cancellation;
    private Thread? worker;
    private long generation, sequence;
    private bool disposed, enabled;
    private string? trackSource;
    private long trackLeaseUntil;
    private bool trackCaptureFailed;

    // The public array contract remains compatible while callers cannot mutate shared state.
    public AudioSpectrumFrame Latest
    {
        get { var frame = Volatile.Read(ref latest); return frame with { Bands = (float[])frame.Bands.Clone() }; }
    }

    internal AudioSpectrumFrame ReadTrack(string? source, Func<AudioSpectrumFrame>? readSystemFallback = null)
    {
        lock (gate)
        {
            if (!trackOnly) throw new InvalidOperationException("Track capture requires a dedicated spectrum service.");
            if (source != trackSource)
            {
                SetEnabled(false);
                trackSource = source;
            }
            if (source is not null)
            {
                trackLeaseUntil = Environment.TickCount64 + TrackLeaseMilliseconds;
                SetEnabled(true);
                cancellation?.CancelAfter(TrackLeaseMilliseconds);
            }
            if (readSystemFallback is not null && (source is null || trackCaptureFailed))
                return readSystemFallback();
            return Latest;
        }
    }

    public void SetEnabled(bool enabled)
    {
        lock (gate)
        {
            if (disposed || enabled == this.enabled) return;
            this.enabled = enabled;
            var epoch = Interlocked.Increment(ref generation);
            if (!enabled)
            {
                cancellation?.Cancel();
                // Never join a COM worker on the UI thread. Its finally releases the stream;
                // a rapid re-enable starts only after that cleanup, keeping one worker maximum.
                Publish(new(false, "Визуализация выключена", new float[32], 0, NextSequence()), epoch);
                return;
            }
            Publish(new(false, trackOnly ? null : "Подключение к системному звуку", new float[32], 0, NextSequence()), epoch);
            if (worker is null) StartWorker(epoch);
        }
    }

    public void Dispose()
    {
        lock (gate) { if (disposed) return; SetEnabled(false); disposed = true; }
    }

    private long NextSequence() => Interlocked.Increment(ref sequence);
    private void StartWorker(long epoch)
    {
        var source = cancellation = new CancellationTokenSource();
        var target = trackSource;
        if (trackOnly) source.CancelAfter((int)Math.Clamp(trackLeaseUntil - Environment.TickCount64, 0, TrackLeaseMilliseconds));
        worker = new Thread(() => Run(source, epoch, target)) { IsBackground = true, Name = "SideWidget audio spectrum" };
        worker.SetApartmentState(ApartmentState.MTA);
        worker.Start();
    }

    private void Publish(AudioSpectrumFrame frame, long epoch, bool captureFailed = false)
    {
        // Pair generation check and write atomically with disable; no stale frame can win.
        lock (gate)
        {
            if (generation != epoch) return;
            trackCaptureFailed = captureFailed;
            Volatile.Write(ref latest, frame);
        }
    }

    private void Run(CancellationTokenSource source, long epoch, string? target)
    {
        var token = source.Token;
        try
        {
            while (!token.IsCancellationRequested)
            {
                try { Capture(token, epoch, target); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { break; }
                catch (Exception ex) when (ex is COMException or NotSupportedException or ArgumentException or OverflowException or TimeoutException or System.ComponentModel.Win32Exception or InvalidOperationException)
                {
                    Publish(new(false, trackOnly ? null : "Системный звук недоступен", new float[32], 0, NextSequence()), epoch, captureFailed: trackOnly);
                }
                if (token.WaitHandle.WaitOne(1000)) break;
            }
        }
        finally
        {
            lock (gate)
            {
                source.Dispose(); cancellation = null; worker = null;
                if (trackOnly && Environment.TickCount64 >= trackLeaseUntil) SetEnabled(false);
                if (enabled && !disposed) StartWorker(generation);
            }
        }
    }

    private void Capture(CancellationToken token, long epoch, string? target)
    {
        CoreAudioInterop.IMMDeviceEnumerator? enumerator = null;
        CoreAudioInterop.IMMDevice? device = null;
        ILoopbackAudioClient? client = null;
        ILoopbackCaptureClient? capture = null;
        IntPtr wave = IntPtr.Zero;
        Process? process = null;
        var started = false;
        try
        {
            var audioId = typeof(ILoopbackAudioClient).GUID;
            string? endpointId = null;
            if (trackOnly)
            {
                process = target is null ? null : MediaAudioProcess.Find(target);
                if (process is null) throw new NotSupportedException();
                client = (ILoopbackAudioClient)ProcessAudioLoopback.Activate((uint)process.Id, audioId, token);
                wave = ProcessAudioLoopback.CreatePcmFormat();
            }
            else
            {
                enumerator = CoreAudioInterop.CreateEnumerator();
                CoreAudioInterop.Check(enumerator.GetDefaultAudioEndpoint(0, 1, out device));
                CoreAudioInterop.Check(device.GetId(out endpointId));
                CoreAudioInterop.Check(device.Activate(ref audioId, 23, IntPtr.Zero, out var audioObject));
                client = (ILoopbackAudioClient)audioObject;
                CoreAudioInterop.Check(client.GetMixFormat(out wave));
            }
            var formatBytes = new byte[18]; Marshal.Copy(wave, formatBytes, 0, 18);
            var extra = BitConverter.ToUInt16(formatBytes, 16);
            if (extra > 256) throw new NotSupportedException("Oversized audio format.");
            Array.Resize(ref formatBytes, 18 + extra); Marshal.Copy(wave, formatBytes, 0, formatBytes.Length);
            var format = AudioPcmFormat.Parse(formatBytes);
            var analyzer = new AudioSpectrumAnalyzer(format);
            const uint loopback = 0x00020000, autoConvertPcm = 0x80000000;
            CoreAudioInterop.Check(client.Initialize(0, loopback | (trackOnly ? autoConvertPcm : 0), 1000000, 0, wave, IntPtr.Zero));
            var captureId = typeof(ILoopbackCaptureClient).GUID;
            CoreAudioInterop.Check(client.GetService(ref captureId, out var captureObject));
            capture = (ILoopbackCaptureClient)captureObject;
            CoreAudioInterop.Check(client.Start()); started = true;
            var clock = Stopwatch.StartNew();
            long lastFrame = -40, lastPacket = 0, lastDeviceCheck = 0;
            // Bound native copies independently of device packet size.
            var buffer = new byte[4096 * format.BlockAlign];
            while (!token.IsCancellationRequested)
            {
                CoreAudioInterop.Check(capture.GetNextPacketSize(out var pending));
                var packets = 0;
                while (pending > 0 && packets++ < 64 && !token.IsCancellationRequested)
                {
                    CoreAudioInterop.Check(capture.GetBuffer(out var data, out var frames, out var flags, out _, out _));
                    try
                    {
                        if ((flags & 1) != 0) analyzer.Reset(); // discontinuity must not retain old device samples
                        if ((flags & 2) != 0) analyzer.AppendSilence((int)Math.Min(frames, int.MaxValue));
                        else
                        {
                            // Older frames cannot affect this FFT; skip them without allocation.
                            var kept = (int)Math.Min(frames, 4096u);
                            var skipBytes = checked((long)(frames - kept) * format.BlockAlign);
                            var bytes = checked(kept * format.BlockAlign);
                            Marshal.Copy(new IntPtr(checked(data.ToInt64() + skipBytes)), buffer, 0, bytes);
                            analyzer.Append(buffer.AsSpan(0, bytes));
                        }
                        lastPacket = clock.ElapsedMilliseconds;
                    }
                    finally { CoreAudioInterop.Check(capture.ReleaseBuffer(frames)); }
                    CoreAudioInterop.Check(capture.GetNextPacketSize(out pending));
                }
                var now = clock.ElapsedMilliseconds;
                if (now - lastFrame >= 40)
                {
                    // Windows may stop delivering packets during silence.
                    if (now - lastPacket >= 100) analyzer.AppendSilence(4096);
                    Publish(analyzer.Snapshot(NextSequence()), epoch); lastFrame = now;
                }
                if (now - lastDeviceCheck >= 1000)
                {
                    if (process?.HasExited == true) return;
                    if (enumerator is not null)
                    {
                        CoreAudioInterop.IMMDevice? current = null;
                        try
                        {
                            CoreAudioInterop.Check(enumerator.GetDefaultAudioEndpoint(0, 1, out current));
                            CoreAudioInterop.Check(current.GetId(out var currentId));
                            if (currentId != endpointId) return;
                        }
                        finally { CoreAudioInterop.Release(current); }
                    }
                    lastDeviceCheck = now;
                }
                if (token.WaitHandle.WaitOne(10)) break;
            }
        }
        finally
        {
            if (started) client?.Stop();
            if (wave != IntPtr.Zero) Marshal.FreeCoTaskMem(wave);
            CoreAudioInterop.Release(capture); CoreAudioInterop.Release(client);
            CoreAudioInterop.Release(device); CoreAudioInterop.Release(enumerator);
            process?.Dispose();
        }
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ILoopbackAudioClient
    {
        [PreserveSig] int Initialize(int mode, uint flags, long duration, long periodicity, IntPtr format, IntPtr session);
        [PreserveSig] int GetBufferSize(out uint frames);
        [PreserveSig] int GetStreamLatency(out long latency);
        [PreserveSig] int GetCurrentPadding(out uint frames);
        [PreserveSig] int IsFormatSupported(int mode, IntPtr format, out IntPtr closest);
        [PreserveSig] int GetMixFormat(out IntPtr format);
        [PreserveSig] int GetDevicePeriod(out long normal, out long minimum);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(IntPtr handle);
        [PreserveSig] int GetService(ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object service);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ILoopbackCaptureClient
    {
        [PreserveSig] int GetBuffer(out IntPtr data, out uint frames, out uint flags, out ulong position, out ulong counter);
        [PreserveSig] int ReleaseBuffer(uint frames);
        [PreserveSig] int GetNextPacketSize(out uint frames);
    }
}
