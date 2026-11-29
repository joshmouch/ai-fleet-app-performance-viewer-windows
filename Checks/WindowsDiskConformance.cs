#nullable enable
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Diagnostics.Tracing;
using Microsoft.Diagnostics.Tracing.Session;

internal static class WindowsDiskConformance
{
    private const int WindowCount = 3;
    private const int WindowSeconds = 60;
    private const double Tolerance = 0.05;
    private const long SliceTicks = TimeSpan.TicksPerSecond / 10;
    // The Microsoft-Windows-Kernel-Disk provider used by Resource Monitor's WDC session.
    private static readonly Guid KernelDisk = new("C7BDE69A-E1E0-4177-B6EF-283AD1525271");
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task RunAsync(Uri viewer)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Disk conformance requires a Windows viewer and Windows ETW.");

        using var http = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All })
            { Timeout = TimeSpan.FromSeconds(6) };
        var endpoint = new Uri(viewer, "/api/windows");
        var initial = await ReadFrameAsync(http, endpoint);
        if (initial == null)
            throw new InvalidOperationException("Open Source mode with live disk tracing on the local Windows host.");

        var slices = new Dictionary<long, TraceSlice>();
        using var session = new TraceEventSession($"PerformanceViewer-DiskConformance-{Environment.ProcessId}");
        session.EnableProvider(KernelDisk, TraceEventLevel.Verbose, ulong.MaxValue,
            new TraceEventProviderOptions { EventIDsToEnable = [10, 11] });
        var source = session.Source;
        source.Dynamic.All += Record;
        source.UnhandledEvents += Record;
        var traceStart = DateTimeOffset.UtcNow;
        var processing = Task.Run(source.Process);
        List<DiskWindow> windows;
        int lost;
        try
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds((WindowCount + 1) * WindowSeconds));
            windows = await ReadWindowsAsync(http, endpoint, traceStart, deadline.Token);
            lost = session.EventsLost;
        }
        finally
        {
            session.Stop();
            await processing.WaitAsync(TimeSpan.FromSeconds(6));
        }
        if (lost != 0)
            throw new InvalidDataException($"The reference provider lost {lost} events.");

        var passed = true;
        foreach (var window in windows)
        {
            var lower = SumSlices(window.Start.UtcTicks, window.End.UtcTicks, includeEdges: false);
            var upper = SumSlices(window.Start.UtcTicks, window.End.UtcTicks, includeEdges: true);
            var difference = Difference(window.Viewer.TotalBytes, lower.Total.TotalBytes, upper.Total.TotalBytes);
            var readDifference = Difference(window.Viewer.ReadBytes, lower.Total.ReadBytes, upper.Total.ReadBytes);
            var writeDifference = Difference(window.Viewer.WriteBytes, lower.Total.WriteBytes, upper.Total.WriteBytes);
            var headerSamples = window.FileActivity.Select(sample =>
            {
                var reference = SumSlices(sample.Start.UtcTicks, sample.End.UtcTicks, includeEdges: false).FileActivity;
                var error = Difference(sample.BytesPerSecond, reference.TotalBytes, reference.TotalBytes);
                return new { sample.Start, sample.End, Viewer = sample.Totals, Reference = reference, ErrorPercent = 100 * error };
            }).ToArray();
            var fileBytes = headerSamples.Sum(sample => sample.Reference.TotalBytes);
            var fileError = headerSamples.Sum(sample => Math.Abs(sample.Viewer.TotalBytes - sample.Reference.TotalBytes));
            var headerPassed = headerSamples.Length >= 3 && fileBytes > 0 && fileError <= fileBytes * Tolerance &&
                headerSamples.All(sample => sample.Reference.TotalBytes < 250_000_000 || sample.ErrorPercent <= 100 * Tolerance);
            var withinTolerance = lower.Total.TotalBytes != 0 && difference <= Tolerance &&
                readDifference <= Tolerance && writeDifference <= Tolerance && headerPassed;
            passed &= withinTolerance;
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                window.Start, window.End, window.Frames, window.Viewer, window.WindowsSystem,
                window.WindowsSystemWithoutPath, window.DeviceMbPerSecond, window.LateBytes,
                ReferenceLower = lower, ReferenceUpper = upper, ErrorPercent = 100 * difference,
                ReadErrorPercent = 100 * readDifference, WriteErrorPercent = 100 * writeDifference,
                FileActivity = headerSamples, FileActivityErrorPercent = fileBytes == 0 ? (double?)null : 100.0 * fileError / fileBytes,
                FileActivityPassed = headerPassed,
                Passed = withinTolerance
            }, Json));
        }
        if (!passed)
            throw new InvalidDataException("Viewer transfer bytes or Disk Activity totals differed from the matching Windows reference by more than 5%.");

        void Record(TraceEvent entry)
        {
            var id = (int)entry.ID;
            if (entry.ProviderGuid != KernelDisk || id is not (10 or 11)) return;

            // Decode the manifest independently of the viewer's ETW parser.
            var payload = entry.EventData();
            if (payload.Length < 24 + entry.PointerSize) throw new InvalidDataException("Missing Kernel-Disk FileObject.");
            long bytes = BitConverter.ToUInt32(payload, 8);
            ulong fileObject = entry.PointerSize == 8 ? BitConverter.ToUInt64(payload, 24) : BitConverter.ToUInt32(payload, 24);
            if (bytes == 0) return;
            long slice = entry.TimeStamp.ToUniversalTime().Ticks / SliceTicks;
            var count = id == 10 ? new FileIoTotals { ReadBytes = bytes, Reads = 1 }
                : new FileIoTotals { WriteBytes = bytes, Writes = 1 };
            var totals = slices.GetValueOrDefault(slice);
            totals.Total.Add(count);
            if (entry.ProcessID == 4) totals.WindowsSystem.Add(count);
            if (fileObject != 0) totals.FileActivity.Add(count);
            slices[slice] = totals;
        }

        TraceSlice SumSlices(long start, long end, bool includeEdges)
        {
            TraceSlice totals = default;
            foreach (var (key, slice) in slices)
            {
                long first = key * SliceTicks, last = first + SliceTicks;
                if (includeEdges ? first < end && last > start : first >= start && last <= end)
                {
                    totals.Total.Add(slice.Total);
                    totals.WindowsSystem.Add(slice.WindowsSystem);
                    totals.FileActivity.Add(slice.FileActivity);
                }
            }
            return totals;
        }
    }

    private static async Task<List<DiskWindow>> ReadWindowsAsync(HttpClient http, Uri endpoint,
        DateTimeOffset traceStart, CancellationToken stop)
    {
        var windows = new List<DiskWindow>();
        DiskWindow? window = null;
        Guid capture = Guid.Empty;
        long sequence = 0;
        while (windows.Count < WindowCount)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), stop);
            var frame = await ReadFrameAsync(http, endpoint, stop);
            if (frame == null || frame.Capture == capture && frame.Sequence == sequence) continue;

            var disk = frame.DiskPaths;
            var start = disk.End.AddSeconds(-disk.Seconds);
            if (start < traceStart || disk.Seconds <= 0) continue;
            disk.RequireHostAggregate();
            if (disk.EventsLost != 0)
                throw new InvalidDataException($"The viewer lost {disk.EventsLost} disk events.");
            if (frame.Capture != capture || frame.Sequence != sequence + 1 || window != null &&
                Math.Abs((start - window.End).TotalMilliseconds) > 50)
                window = null;
            capture = frame.Capture;
            sequence = frame.Sequence;

            var resources = frame.Resources!;
            var measured = disk.Totals();
            if (frame.Parts is not { Length: 2 } parts ||
                !DiskIoMerge.Sum(parts.Select(part => part.DiskPaths.Totals())).Equals(measured) ||
                Math.Abs(parts.Sum(part => part.DiskPaths.Seconds) - disk.Seconds) > .001 ||
                parts[^1].DiskPaths.End != disk.End || parts.Any(part => part.DiskPaths.Seconds <= 0))
                throw new InvalidDataException("The live refresh must preserve both measured observations and their combined totals.");
            var byDisk = DiskIoMerge.Sum(resources.Files.Select(file => file.Totals));
            if (measured.TotalBytes != disk.CapturedBytes || !measured.Equals(byDisk))
                throw new InvalidDataException("The viewer host and per-disk byte or operation totals disagree.");

            var host = ResourceTree.Build(true, [frame], (_, _) => true, includeAllDisks: true);
            var projected = ResourceDiskScope.Rows(frame, host, _ => true, includeAll: true);
            var system = disk.Files.Where(file => file.File.Pid == 4).ToArray();
            var kernelOnly = frame with
            {
                DiskPaths = disk with { Files = system },
                Resources = resources with { Files = resources.Files.Where(file => file.File.Pid == 4).ToArray() }
            };
            var systemTotals = DiskIoMerge.Sum(system.Select(file => file.Totals));
            CheckProjection(projected, measured);
            CheckProjection(ResourceDiskScope.Rows(kernelOnly, host, _ => true, includeAll: true), systemTotals);
            window ??= new(start);
            if (disk.FileActivity is not { } activity || activity.End > disk.End)
                throw new InvalidDataException("Source mode is missing a valid, timestamped one-second Disk Activity measurement.");
            if (activity.Start < traceStart)
            {
                window = null;
                continue;
            }
            window.Record(disk.End, measured, systemTotals,
                DiskIoMerge.Sum(system.Where(file => file.File.Path.Length == 0).Select(file => file.Totals)),
                resources.Disks.Sum(d => d.ReadMiB.GetValueOrDefault() + d.WriteMiB.GetValueOrDefault()) * disk.Seconds,
                activity, disk.LateBytes);
            if ((window.End - window.Start).TotalSeconds < WindowSeconds) continue;
            windows.Add(window);
            window = null;
        }
        return windows;
    }

    private static void CheckProjection(DiskIoRow[] rows, FileIoTotals original)
    {
        if (rows.Any(row => row.Key.Pid == 4 && !row.Guest.HasValue ||
            row.Totals.ReadBytes < 0 || row.Totals.WriteBytes < 0 || row.Totals.Reads < 0 || row.Totals.Writes < 0) ||
            !DiskIoMerge.Sum(rows.Select(row => row.Totals)).Equals(original))
            throw new InvalidDataException("The viewer System and guest attribution did not conserve host I/O.");
    }

    private static async Task<PerformanceWindow?> ReadFrameAsync(HttpClient http, Uri endpoint, CancellationToken stop = default)
    {
        var frames = await http.GetFromJsonAsync<SourceFrame[]>(endpoint, Json, stop);
        return frames?.FirstOrDefault(s => s.Selected && !s.Replay && !s.Stale && s.Frame is { Resources: not null } frame &&
            frame.Host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase))?.Frame;
    }

    private static double Difference(long measured, long lower, long upper) =>
        measured < lower ? (double)(lower - measured) / lower : measured > upper
            ? (double)(measured - upper) / Math.Max(1, upper) : 0;

    private sealed record SourceFrame(bool Selected, bool Replay, bool Stale, PerformanceWindow? Frame);
    private struct TraceSlice
    {
        [JsonInclude] public FileIoTotals Total;
        [JsonInclude] public FileIoTotals WindowsSystem;
        [JsonIgnore] public FileIoTotals FileActivity;
    }
    private sealed class DiskWindow(DateTimeOffset start)
    {
        public DateTimeOffset Start { get; } = start;
        public DateTimeOffset End { get; private set; }
        public int Frames { get; private set; }
        public List<WindowsDiskActivity> FileActivity { get; } = [];
        public FileIoTotals Viewer, WindowsSystem, WindowsSystemWithoutPath;
        public long LateBytes { get; private set; }
        private double deviceMiB;
        public double DeviceMbPerSecond => deviceMiB * 1.048576 / (End - Start).TotalSeconds;

        public void Record(DateTimeOffset end, FileIoTotals viewer, FileIoTotals system, FileIoTotals systemWithoutPath,
            double measuredDeviceMiB, WindowsDiskActivity activity, long lateBytes)
        {
            End = end;
            Frames++;
            Viewer.Add(viewer);
            WindowsSystem.Add(system);
            WindowsSystemWithoutPath.Add(systemWithoutPath);
            LateBytes += lateBytes;
            deviceMiB += measuredDeviceMiB;
            if (FileActivity.Count == 0 || FileActivity[^1].Start < activity.Start) FileActivity.Add(activity);
        }
    }
}
