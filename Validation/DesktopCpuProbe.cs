using System.Diagnostics;
using System.Text.Json;

namespace PerformanceViewer.Validation;

public static class DesktopCpuProbe
{
    internal static async Task<(DesktopCpuCapture? Capture, MetricIssue? Issue, string? Detail)> ReadAsync(string provider, CancellationToken stop)
    {
        if (!OperatingSystem.IsWindows())
            return (null, MetricIssue.DesktopTableUnavailable, "Live desktop CPU requires the viewer in a Windows desktop session.");
        var executable = Path.Combine(Environment.SystemDirectory, "WindowsPowerShell", "v1.0", "powershell.exe");
        var script = Path.Combine(AppContext.BaseDirectory, "Read-DesktopCpu.ps1");
        if (!File.Exists(script))
            return (null, MetricIssue.CollectionFailed, "The viewer installation is missing the Windows desktop probe.");
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        foreach (var item in new[] { "-NoLogo", "-NoProfile", "-NonInteractive", "-STA", "-File", script, provider })
            info.ArgumentList.Add(item);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Windows desktop probe could not start.");
        using var bound = CancellationTokenSource.CreateLinkedTokenSource(stop);
        bound.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var output = process.StandardOutput.ReadToEndAsync(bound.Token);
            var error = process.StandardError.ReadToEndAsync(bound.Token);
            await process.WaitForExitAsync(bound.Token).ConfigureAwait(false);
            var json = await output.ConfigureAwait(false);
            var reason = await error.ConfigureAwait(false);
            var detail = reason.Split('\n', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault()?.Trim();
            if (process.ExitCode is 2 or 3 or 4)
                return (null, process.ExitCode == 2 ? MetricIssue.OpenDesktopView : MetricIssue.DesktopTableUnavailable,
                    detail ?? "The native view returned no readable CPU rows.");
            if (process.ExitCode != 0)
                throw new InvalidDataException(detail ?? "The native CPU table is unavailable.");
            return (DesktopCpuReference.Decode(json), null, null);
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
    }
}
