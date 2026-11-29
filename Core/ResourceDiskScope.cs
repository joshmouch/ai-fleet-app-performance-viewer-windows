#nullable enable

public static class ResourceDiskScope
{
    private static readonly StringComparer PathComparer = StringComparer.OrdinalIgnoreCase;
    private static bool IsWindowsSystem(FileIoKey file) => file.Pid == 4 && PathComparer.Equals(file.Process, "System");

    public static DiskIoRow[] Rows(PerformanceWindow frame, ResourceNode node, Func<string, bool> includesGuest, bool includeAll,
        bool attributeKernel = true)
    {
        if (node.Kind is ResourceKind.WindowsIo or ResourceKind.UnattributedIo)
        {
            var workload = node.Kind == ResourceKind.WindowsIo ? DiskIoWorkload.WindowsFile : DiskIoWorkload.Unattributed;
            return AttributeKernelIo(SelectFiles(frame, null, null, includeAll, attributeKernel)
                .Where(file => DiskIoBreakdown.Classify(file.File.Path) == workload)
                .Select(file => new DiskIoRow(file.File, frame.Host, file.Totals)), attributeKernel: attributeKernel);
        }

        var backing = BackingPaths(frame, node, includeAll);
        var files = SelectFiles(frame, node.Disk,
            node.Kind is ResourceKind.VirtualDisk or ResourceKind.VirtualMachine ? backing : null, includeAll, attributeKernel)
            .Where(row => node.FolderPath == null || DiskPathHierarchy.Contains(node.FolderPath, row.File.Path))
            .GroupBy(row => row.File).Select(group => new MeasuredFile(group.Key, DiskIoMerge.Sum(group.Select(row => row.Totals))))
            .ToArray();
        var scoped = frame with { DiskPaths = frame.DiskPaths with { Files = files } };
        return AttributeKernelIo(GuestProjection.DiskRows(scoped, includesGuest,
            backing == null ? null : guest => guest.BackingPaths.Any(backing.Contains)), frame.Resources?.VirtualDisks, attributeKernel);
    }

    public static DiskIoRow[] AttributeKernelIo(IEnumerable<DiskIoRow> rows, VirtualDiskMeasurement[]? virtualDisks = null,
        bool attributeKernel = true)
    {
        if (!attributeKernel) return rows.ToArray();

        var owners = (virtualDisks ?? []).Where(disk => disk.Machine != null)
            .ToLookup(disk => disk.Path, disk => disk.Machine!, PathComparer);
        return rows.Select(row =>
        {
            var file = row.Key;
            if (row.Guest.HasValue || !IsWindowsSystem(file)) return row;

            string machine = row.Machine;
            string workload;
            if (string.IsNullOrEmpty(file.Path))
                workload = "Unattributed Windows disk I/O";
            else if (FileIoKey.IsVirtualDisk(file.Path))
            {
                var matches = owners[file.Path].Distinct(PathComparer).Take(2).ToArray();
                if (matches.Length == 1) machine = matches[0];
                workload = $"Virtual disk · {file.Filename}";
            }
            else
            {
                // These names identify operating-system files, even when the initiating application is unknown.
                workload = file.Filename.ToUpperInvariant() switch
                {
                    "PAGEFILE.SYS" or "SWAPFILE.SYS" => "Windows paging",
                    "HIBERFIL.SYS" => "Windows hibernation",
                    "$MFT" or "$MFTMIRR" or "$LOGFILE" or "$BITMAP" or "$BOOT" or "$SECURE" or "$VOLUME" or
                    "$ATTRDEF" or "$BADCLUS" or "$UPCASE" or "$QUOTA" or "$OBJID" or "$REPARSE" or "$USNJRNL"
                        or "$USNJRNL:$J" => $"Filesystem metadata · {file.Filename}",
                    _ => $"Windows file · {file.Filename}"
                };
            }
            return row with { Key = file with { Pid = -1, Process = workload }, Machine = machine };
        }).ToArray();
    }

    public static IEnumerable<GuestDiskWindow> DeviceWindows(PerformanceWindow frame, ResourceNode node) =>
        (frame.Guests?.Disks ?? []).Where(guest => guest.Seconds > 0 && guest.Machine == node.Machine &&
            guest.Target == node.Target && guest.Device == node.Device && guest.BackingPaths.Contains(node.BackingPath, PathComparer));

    public static DiskIoBreakdown? Breakdown(PerformanceWindow frame, int? disk, bool includeAll) =>
        frame.DiskPaths.Seconds > 0
            ? DiskIoBreakdown.Measure(SelectFiles(frame, disk, null, includeAll), frame.DiskPaths.Seconds)
            : null;

    public static (int Included, int Measured, double ExcludedMiB) DeviceCoverage(
        IEnumerable<PerformanceWindow> frames, bool includeAll)
    {
        int included = 0, measured = 0;
        double excludedMiB = 0;
        foreach (var frame in frames)
        {
            if (frame.Resources is not { } samples) continue;
            var visible = VisibleNumbers(samples, includeAll);
            foreach (var disk in samples.Disks)
            {
                if (disk.ReadMiB == null && disk.WriteMiB == null) continue;
                measured++;
                if (visible == null || visible.Contains(disk.Number)) included++;
                else excludedMiB += disk.ReadMiB.GetValueOrDefault() + disk.WriteMiB.GetValueOrDefault();
            }
        }
        return (included, measured, excludedMiB);
    }

    private static HashSet<string>? BackingPaths(PerformanceWindow frame, ResourceNode node, bool includeAll)
    {
        if (node.BackingPath != null) return new([node.BackingPath], PathComparer);
        if (node.Kind == ResourceKind.VirtualMachine)
            return node.Children.Select(child => child.BackingPath).OfType<string>().ToHashSet(PathComparer);
        if (frame.Resources is not { } samples) return null;
        if (node.Disk is int number)
            return samples.VirtualDisks.Where(file => file.Number == number).Select(file => file.Path).ToHashSet(PathComparer);
        var visible = VisibleNumbers(samples, includeAll);
        return visible == null ? null : samples.VirtualDisks.Where(file => visible.Contains(file.Number))
            .Select(file => file.Path).ToHashSet(PathComparer);
    }

    private static IEnumerable<MeasuredFile> SelectFiles(PerformanceWindow frame, int? disk, HashSet<string>? backing,
        bool includeAll, bool attributeKernel = false)
    {
        if (frame.Resources is not { } samples)
            return disk.HasValue ? [] : backing == null ? frame.DiskPaths.Files
                : frame.DiskPaths.Files.Where(file => backing.Contains(file.File.Path));

        var visible = VisibleNumbers(samples, includeAll);
        var devices = attributeKernel ? samples.Disks.Where(disk => disk.Mounts.Length == 0 &&
            !disk.StorageSpaces && disk.Kind != null).Select(disk => disk.Number).ToHashSet() : null;
        if (disk == null && visible == null && backing == null && (devices is not { Count: > 0 } || samples.Files.Length == 0))
            return frame.DiskPaths.Files;
        return samples.Files.Where(row => (disk.HasValue ? row.Number == disk : visible == null || visible.Contains(row.Number)) &&
            (backing == null || backing.Contains(row.File.Path)))
            .Select(row => new MeasuredFile(IsWindowsSystem(row.File) && row.File.Path.Length == 0 &&
                devices?.Contains(row.Number) == true
                ? row.File with { Pid = -1, Process = $"Disk {row.Number} · device I/O" }
                : row.File, row.Totals));
    }

    private static HashSet<int>? VisibleNumbers(ResourceMeasurements samples, bool includeAll) =>
        includeAll || samples.Disks.Length == 0 ? null : ResourceTree.VisibleDisks(samples, false).Select(disk => disk.Number).ToHashSet();
}
