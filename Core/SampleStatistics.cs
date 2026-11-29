public static class SampleStatistics
{
    public static double? Average(IEnumerable<(double? Value, double Seconds)> samples, double? window = null)
    {
        double weighted = 0, seconds = 0;
        foreach (var (value, duration) in samples)
        {
            if (value is not double finite || !double.IsFinite(finite) || duration <= 0 || !double.IsFinite(duration)) continue;
            weighted += finite * duration;
            seconds += duration;
        }
        return seconds > 0 && (window ?? seconds) > 0 ? weighted / (window ?? seconds) : null;
    }

    public static double? Peak(IEnumerable<double?> samples)
    {
        double? peak = null;
        foreach (var sample in samples)
            if (sample is double value && double.IsFinite(value) && (!peak.HasValue || value > peak.Value))
                peak = value;
        return peak;
    }
}
