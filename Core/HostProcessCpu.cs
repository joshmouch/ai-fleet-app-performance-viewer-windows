using System.ComponentModel;
using System.Diagnostics;

public sealed class HostProcessCpu
{
    private sealed record Reading(long Timestamp, DateTimeOffset End,
        Dictionary<(int Pid, long Started), (string Name, TimeSpan Time)> Processes, int Unavailable, WindowsProcesses.Entry[] Snapshot);

    private Reading previous = Read();
    public IReadOnlyList<WindowsProcesses.Entry> Snapshot => previous.Snapshot;
    public int Unavailable => previous.Unavailable;

    public CpuProcessSample Next(int logicalProcessors)
    {
        var before = previous;
        previous = Read();
        double seconds = Stopwatch.GetElapsedTime(before.Timestamp, previous.Timestamp).TotalSeconds;
        var rows = new List<CpuProcessRow>();
        foreach (var (identity, current) in previous.Processes)
        {
            if (before.Processes.TryGetValue(identity, out var first) && current.Time > first.Time)
                rows.Add(new(identity.Pid, current.Name, (current.Time - first.Time).TotalSeconds / seconds,
                    Started: identity.Started));
        }
        return new(Math.Max(1, logicalProcessors), seconds, rows.ToArray(),
            ProcessCores: rows.Sum(row => row.Cores), End: previous.End);
    }

    private static Reading Read()
    {
        var times = new Dictionary<(int, long), (string, TimeSpan)>();
        int unavailable = 0;
        var snapshot = OperatingSystem.IsWindows() ? WindowsProcesses.Capture() : Array.Empty<WindowsProcesses.Entry>();
        if (OperatingSystem.IsWindows())
        {
            foreach (var entry in snapshot)
            {
                if (entry.Pid == 0) continue;
                if (WindowsProcesses.TryReadCpu(entry.Pid, out long started, out var cpu))
                    times[(entry.Pid, started)] = (entry.Name, cpu);
                else
                    unavailable++;
            }
        }
        else foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                if (process.Id == 0) continue;
                try
                {
                    times[(process.Id, process.StartTime.ToUniversalTime().Ticks)] =
                        (process.ProcessName, process.TotalProcessorTime);
                }
                catch (Exception e) when (e is InvalidOperationException or Win32Exception)
                {
                    unavailable++;
                }
            }
        }
        return new(Stopwatch.GetTimestamp(), DateTimeOffset.UtcNow, times, unavailable, snapshot);
    }
}
