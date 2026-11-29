#nullable enable

public sealed record ResourcePoint(DateTimeOffset At, ResourceReading Reading, double Seconds)
{
    public static (double? Average, double? Peak, int Samples) Summarize(
        IReadOnlyList<ResourcePoint> history, Func<ResourceReading, double?> read)
    {
        double weighted = 0, seconds = 0;
        double? peak = null;
        int samples = 0;
        foreach (var point in history)
        {
            if (read(point.Reading) is not double value || !double.IsFinite(value) ||
                !double.IsFinite(point.Seconds) || point.Seconds <= 0)
                continue;

            seconds += point.Seconds;
            weighted += value * point.Seconds;
            peak = peak.HasValue ? Math.Max(peak.Value, value) : value;
            samples++;
        }
        return (samples == 0 ? null : weighted / seconds, peak, samples);
    }
}
