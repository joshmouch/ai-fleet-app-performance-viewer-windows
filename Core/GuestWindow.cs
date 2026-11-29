public sealed record GuestCpuWindow(DateTimeOffset End, ClusterCpuSample Sample);
public sealed record GuestDiskWindow(string Machine, string Target, string Device, string[] BackingPaths,
    double Seconds, MeasuredFile[] Files, bool Limited, string Status);
public sealed record GuestWindow(GuestCpuWindow Cpu, GuestDiskWindow[] Disks, string DiskInventoryStatus, string CpuStatus = null);
public sealed record RankedCpuProcess(string Machine, CpuProcessRow Row, double? HostPercent, string Target = null);

public static class GuestProjection
{
    public static bool HasAttribution(GuestCpuCoverage coverage) => coverage.SampleAvailable && coverage.AttributedCores > 0;
    public static double? HostPercent(CpuProcessSample host, double? cores) =>
        host.LogicalProcessors > 0 ? 100 * cores / host.LogicalProcessors : null;

    public static IEnumerable<RankedCpuProcess> CpuRows(PerformanceWindow frame, Func<string, bool> selected)
    {
        var cluster = frame.Guests?.Cpu?.Sample;
        bool Expand(GuestCpuCoverage g) => selected(g.Machine) && HasAttribution(g);
        if (cluster == null || !cluster.Coverage.Any(Expand))
        {
            var targets = cluster?.Coverage.SelectMany(coverage => (coverage.ReplacedRows ?? [])
                .Select(row => (row.Pid, row.Started, coverage.Machine)))
                .ToLookup(row => (row.Pid, row.Started), row => row.Machine);
            foreach (var row in frame.Cpu.Rows)
                yield return new(frame.Host, row, HostPercent(frame.Cpu, row.Cores),
                    targets?[(row.Pid, row.Started)].FirstOrDefault());
            yield break;
        }

        // Keep wrappers and guest shares within the same host measurement window.
        var host = cluster.Host;
        foreach (var row in host.Rows)
            yield return new(frame.Host, row, HostPercent(host, row.Cores));
        foreach (var coverage in cluster.Coverage)
        {
            if (!Expand(coverage))
            {
                foreach (var row in coverage.ReplacedRows ?? [])
                    yield return new(frame.Host, row, HostPercent(host, row.Cores), coverage.Machine);
                continue;
            }
            foreach (var guest in cluster.Guests.Where(g => (g.Target ?? g.Name) == coverage.Machine))
                foreach (var row in guest.Rows)
                    yield return new(guest.Name, row, HostPercent(host, row.AttributedCores), coverage.Machine);
        }
    }

    public static DiskIoRow[] DiskRows(PerformanceWindow frame, Func<string, bool> selected,
        Func<GuestDiskWindow, bool> inScope = null)
    {
        var devices = (frame.Guests?.Disks ?? []).Where(d => inScope?.Invoke(d) ?? true).ToArray();
        var disks = devices.Where(d => selected(d.Target) && d.Seconds > 0 && d.Files.Length > 0).ToArray();
        if (disks.Length == 0)
            return frame.DiskPaths.Files.Select(f => new DiskIoRow(f.File, frame.Host, f.Totals)).ToArray();
        var entries = frame.DiskPaths.Files.ToDictionary(f => f.File, f => f.Totals);
        var backing = entries.ToLookup(pair => pair.Key.Path, StringComparer.OrdinalIgnoreCase);
        var claims = devices.SelectMany(device => device.BackingPaths.Distinct(StringComparer.OrdinalIgnoreCase))
            .ToLookup(path => path, StringComparer.OrdinalIgnoreCase);
        var expansions = disks
            .Select(d => new DiskIoExpansion(d.Machine, d.BackingPaths.Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(path => claims[path].Count() == 1).SelectMany(path => backing[path]).ToArray(),
                d.Files.ToDictionary(f => f.File, f => f.Totals), d.Seconds)).ToArray();
        return DiskIoMerge.Expand(frame.Host, entries, expansions, true);
    }
}
