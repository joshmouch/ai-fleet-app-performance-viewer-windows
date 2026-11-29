#nullable enable
using System.Text.Json.Serialization;

public sealed record WindowsDiskActivity(DateTimeOffset Start, FileIoTotals Totals)
{
    [JsonIgnore] public DateTimeOffset End => Start.AddSeconds(1);
    [JsonIgnore] public long BytesPerSecond => Totals.TotalBytes;
    [JsonIgnore] public double MegabytesPerSecond => BytesPerSecond / 1_000_000.0;
}

// One-second host disk completions with a file object, including files whose names
// arrive later. A separate device sample includes transfers without a file object.
public sealed class WindowsDiskActivitySamples
{
    private readonly (long Second, FileIoTotals Totals)[] samples = new (long, FileIoTotals)[8];
    private long traceSecond;

    public void Advance(DateTimeOffset heartbeat) =>
        traceSecond = Math.Max(traceSecond, heartbeat.UtcTicks / TimeSpan.TicksPerSecond);

    public long CompleteBefore(DateTimeOffset at) =>
        Math.Max(0, Math.Min(at.UtcTicks / TimeSpan.TicksPerSecond, traceSecond) - 1) * TimeSpan.TicksPerSecond;

    public void Record(DateTimeOffset at, ulong fileObject, FileIoTotals completed)
    {
        if (fileObject == 0) return;
        long second = at.UtcTicks / TimeSpan.TicksPerSecond;
        ref var sample = ref samples[second % samples.Length];
        if (sample.Second > second) return;
        if (sample.Second != second) sample = (second, default);
        sample.Totals.Add(completed);
    }

    public WindowsDiskActivity? Read(DateTimeOffset at)
    {
        // Leave a full second behind the processed trace for out-of-order buffers.
        long now = at.UtcTicks / TimeSpan.TicksPerSecond;
        long second = CompleteBefore(at) / TimeSpan.TicksPerSecond - 1;
        if (second <= now - samples.Length) return null;
        var sample = samples[second % samples.Length];
        return new(new DateTimeOffset(second * TimeSpan.TicksPerSecond, TimeSpan.Zero),
            sample.Second == second ? sample.Totals : default);
    }
}
