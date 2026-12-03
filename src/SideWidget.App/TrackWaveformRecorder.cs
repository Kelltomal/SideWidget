using SideWidget.Core;

namespace SideWidget.App;

internal sealed class TrackWaveformRecorder : IDisposable
{
    private readonly MediaService media;
    private readonly AudioSpectrumService systemSpectrum;
    private readonly AudioSpectrumService capture = new(trackOnly: true);
    private readonly CancellationTokenSource stop = new();
    private readonly Task worker;
    private readonly object gate = new();
    private volatile bool enabled;
    private volatile string? preferredId;
    private volatile WaveformPlayback? playback;
    private WaveformPlayback? recordedTrack;
    private TrackWaveformHistory? history;

    public TrackWaveformRecorder(MediaService media, AudioSpectrumService systemSpectrum, VisualizerOptions settings)
    {
        this.media = media;
        this.systemSpectrum = systemSpectrum;
        Configure(settings);
        worker = Task.Run(() => Run(stop.Token));
    }

    public void Configure(VisualizerOptions settings) => enabled = settings.Enabled && settings.Brightness > 0;
    public void Prefer(string id) => preferredId = id;

    public object? Read(string id)
    {
        if (!enabled) return null;
        lock (gate)
        {
            if (recordedTrack is not { } track || track.Id != id || history is null) return null;
            return new { track.Title, track.Artist, durationSeconds = track.Duration, levels = history.Snapshot() };
        }
    }

    private async Task Run(CancellationToken token)
    {
        try { await Task.WhenAll(MonitorPlayback(token), Collect(token)); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    private async Task MonitorPlayback(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(350));
        do
        {
            if (!enabled) { playback = null; continue; }
            var preference = preferredId;
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(1));
            try
            {
                var next = await media.ReadWaveformPlayback(preference, deadline.Token);
                if (preferredId == preference) playback = next;
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { playback = null; }
        } while (await timer.WaitForNextTickAsync(token));
    }

    private async Task Collect(CancellationToken token)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(40));
        long sequence = long.MinValue;
        string? source = null;
        while (await timer.WaitForNextTickAsync(token))
        {
            var track = playback;
            var now = Environment.TickCount64;
            if (!enabled || track is null || !track.Playing || now - track.Timestamp > 1800)
            {
                lock (gate) history?.Interrupt();
                if (source is not null) capture.ReadTrack(null);
                source = null;
                sequence = long.MinValue;
                continue;
            }

            var frame = capture.ReadTrack(track.Source, () => systemSpectrum.Latest);
            lock (gate)
            {
                var previous = recordedTrack;
                if (previous is null || previous.Id != track.Id || previous.Title != track.Title ||
                    previous.Artist != track.Artist || previous.Duration != track.Duration)
                {
                    recordedTrack = track;
                    history = new TrackWaveformHistory(track.Duration);
                    sequence = long.MinValue;
                }
                if (!frame.Available || source != track.Source)
                {
                    history!.Interrupt();
                    sequence = long.MinValue;
                }
                source = track.Source;
                if (!frame.Available || frame.Sequence == sequence) continue;

                var position = track.Position + (now - track.Timestamp) * track.Rate / 1000;
                history!.Add(position, now, track.Rate, frame);
                sequence = frame.Sequence;
            }
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        capture.Dispose();
        _ = worker.ContinueWith(_ => stop.Dispose(), TaskScheduler.Default);
    }
}
