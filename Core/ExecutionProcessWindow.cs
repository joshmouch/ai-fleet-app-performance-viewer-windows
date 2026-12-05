using System.Security.Cryptography;
using System.Text;

/// <summary>One process's physical bytes in one minute, as AI Fleet's execution tree records it.</summary>
public sealed record ExecutionProcessRow(int Pid, string Process, long ReadBytes, long WriteBytes);

/// <summary>
/// A Disk history window built from AI Fleet's execution tree (ClickHouse <see cref="Table"/>, the process rows a host's producers
/// write) instead of this viewer's own file-window archive: the viewer reads the tree as one of its sources while staying its own
/// product (AI Fleet plan row G2.15). The tree keeps bytes per process, not per file, so every row's path is empty: the window's
/// bytes are all captured and none are named.
/// </summary>
public static class ExecutionProcessWindow
{
    public const string Table = "ai_fleet_execution.bounded_process_runs";

    /// <summary>The ClickHouse log comment every history read carries, so AI Fleet's plan can see the viewer reading the tree.</summary>
    public const string LogComment = "ai-fleet-performance-viewer";

    public static StoredFileWindow From(string host, DateTimeOffset start, DateTimeOffset end, IEnumerable<ExecutionProcessRow> rows)
    {
        if (end <= start) throw new InvalidDataException("Invalid execution window interval.");
        var merged = rows.Where(r => r.ReadBytes > 0 || r.WriteBytes > 0)
            .GroupBy(r => (r.Pid, r.Process))
            .Select(g => new StoredFileRow(g.Key.Pid, g.Key.Process, "", g.Sum(r => r.ReadBytes), g.Sum(r => r.WriteBytes), 0, 0))
            .OrderByDescending(r => r.ReadBytes + r.WriteBytes).ToArray();
        long captured = 0;
        checked { foreach (var r in merged) captured += r.ReadBytes + r.WriteBytes; }
        // One window per host and minute: the same identity on every read of it.
        var capture = new Guid(MD5.HashData(Encoding.UTF8.GetBytes(host + "|" + StoredFileWindow.Utc(end))));
        var window = new StoredFileWindow(StoredFileWindow.CurrentSchema, host, capture, Math.Max(1, end.ToUnixTimeSeconds() / 60),
            "host", "physical", StoredFileWindow.Utc(start), StoredFileWindow.Utc(end), "complete", 0, captured, 0, 0, merged);
        return StoredFileWindow.Decode(window.Encode());
    }
}
