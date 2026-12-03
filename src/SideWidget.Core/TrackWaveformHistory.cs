namespace SideWidget.Core;

public sealed class TrackWaveformHistory(double duration)
{
    private const int BinCount = 480;
    private readonly float[] levels = new float[BinCount];
    private (double Position, long Timestamp, float Level)? previous;

    public void Add(double position, long timestamp, double rate, AudioSpectrumFrame frame)
    {
        position = Math.Clamp(position, 0, duration);
        var rms = double.IsFinite(frame.Rms) ? Math.Clamp(frame.Rms, 0, 1) : 0;
        var peak = float.IsFinite(frame.Peak) ? Math.Max(rms, Math.Min(1, frame.Peak)) : rms;
        var level = (float)Math.Sqrt(Math.Max(0, .7 * rms + .3 * peak - .003));
        var end = Bin(position);
        if (previous is { } last)
        {
            var elapsed = timestamp - last.Timestamp;
            var advance = position - last.Position;
            if (elapsed is >= 0 and <= 250 && advance >= 0 && advance <= elapsed * rate / 1000 + .2)
            {
                var start = Bin(last.Position);
                for (var bin = start + 1; bin < end; bin++)
                {
                    var mix = (float)(bin - start) / (end - start);
                    levels[bin] = Math.Max(levels[bin], last.Level + (level - last.Level) * mix);
                }
            }
        }
        levels[end] = Math.Max(levels[end], level);
        previous = (position, timestamp, level);
    }

    public void Interrupt() => previous = null;
    public float[] Snapshot() => (float[])levels.Clone();

    private int Bin(double position) => Math.Min(BinCount - 1, (int)Math.Floor(position / duration * BinCount));
}
