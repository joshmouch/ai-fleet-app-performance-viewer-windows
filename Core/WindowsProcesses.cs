using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

public static class WindowsProcesses
{
    private const uint QueryLimitedInformation = 0x1000;

    public readonly record struct Entry(int Pid, int ParentPid, string Name);

    public static Entry[] Capture()
    {
        using var snapshot = CreateToolhelp32Snapshot(2, 0); // TH32CS_SNAPPROCESS
        if (snapshot.IsInvalid)
            throw new Win32Exception();

        var entries = new List<Entry>();
        var entry = new ProcessEntry { Size = (uint)Marshal.SizeOf<ProcessEntry>() };
        bool found = Process32FirstW(snapshot, ref entry);
        while (found)
        {
            entries.Add(new(entry.Pid, entry.ParentPid, ExecutableName(entry.Executable)));
            found = Process32NextW(snapshot, ref entry);
        }
        int error = Marshal.GetLastWin32Error();
        if (error != 18) // ERROR_NO_MORE_FILES
            throw new Win32Exception(error);
        return entries.ToArray();
    }

    private static string ExecutableName(string path) =>
        path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? path[..^4] : path;

    public static bool TryReadCpu(int pid, out long started, out TimeSpan cpu)
    {
        using var process = OpenProcess(QueryLimitedInformation, false, pid);
        started = 0;
        cpu = default;
        if (process.IsInvalid || !GetProcessTimes(process, out long created, out _, out long kernel, out long user))
            return false;
        started = DateTime.FromFileTimeUtc(created).Ticks;
        cpu = TimeSpan.FromTicks(kernel + user);
        return true;
    }

    public static string ReadCommandLine(int pid, string expectedName, long expectedStart = 0)
    {
        // Verify and read through one handle so a reused PID cannot switch the target mid-read.
        using var process = OpenProcess(QueryLimitedInformation, false, pid);
        if (process.IsInvalid)
            return null;
        if (expectedStart != 0 &&
            (!GetProcessTimes(process, out long created, out _, out _, out _) ||
             Math.Abs(DateTime.FromFileTimeUtc(created).Ticks - expectedStart) >= TimeSpan.TicksPerMillisecond))
            return null;

        var image = new StringBuilder(32768);
        int length = image.Capacity;
        if (string.IsNullOrEmpty(expectedName) || !QueryFullProcessImageNameW(process, 0, image, ref length) ||
            !ExecutableName(Path.GetFileName(image.ToString())).Equals(ExecutableName(expectedName),
                StringComparison.OrdinalIgnoreCase))
            return null;

        const int ProcessCommandLineInformation = 60;
        const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
        const int StatusBufferTooSmall = unchecked((int)0xC0000023);
        int status = NtQueryInformationProcess(process, ProcessCommandLineInformation, IntPtr.Zero, 0, out int bytes);
        if ((status != StatusInfoLengthMismatch && status != StatusBufferTooSmall) ||
            bytes < Marshal.SizeOf<UnicodeString>() || bytes > ushort.MaxValue + Marshal.SizeOf<UnicodeString>())
            return null;
        var buffer = Marshal.AllocHGlobal(bytes);
        try
        {
            if (NtQueryInformationProcess(process, ProcessCommandLineInformation, buffer, bytes, out _) != 0)
                return null;
            var command = Marshal.PtrToStructure<UnicodeString>(buffer);
            long offset = command.Buffer.ToInt64() - buffer.ToInt64();
            return offset >= Marshal.SizeOf<UnicodeString>() && offset <= bytes - command.Length && command.Length % 2 == 0
                ? Marshal.PtrToStringUni(command.Buffer, command.Length / 2) : null;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ProcessEntry
    {
        public uint Size, Usage;
        public int Pid;
        public UIntPtr DefaultHeap;
        public uint Module, Threads;
        public int ParentPid, Priority;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string Executable;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length, MaximumLength;
        public IntPtr Buffer;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeFileHandle CreateToolhelp32Snapshot(uint flags, uint pid);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool Process32FirstW(SafeFileHandle snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern bool Process32NextW(SafeFileHandle snapshot, ref ProcessEntry entry);

    [DllImport("kernel32.dll")]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll")]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited,
        out long kernel, out long user);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder image,
        ref int length);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(SafeProcessHandle process, int informationClass, IntPtr buffer,
        int length, out int returned);
}
