using System.Runtime.InteropServices;
using System.Text;

namespace PCPulse;

internal static class Native
{
    [DllImport("ntdll.dll")]
    public static extern int NtQuerySystemInformation(int infoClass, IntPtr info, int length, out int returnLength);

    [StructLayout(LayoutKind.Sequential)]
    public sealed class MEMORYSTATUSEX
    {
        public uint dwLength = 64;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GlobalMemoryStatusEx([In, Out] MEMORYSTATUSEX buf);

    [DllImport("kernel32.dll")]
    public static extern ulong GetTickCount64();

    public const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern IntPtr OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool CloseHandle(IntPtr h);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder sb, ref int size);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    public const uint SHGFI_ICON = 0x100, SHGFI_LARGEICON = 0x0;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    public static extern IntPtr SHGetFileInfo(string path, uint attrs, ref SHFILEINFO info, uint size, uint flags);

    [DllImport("user32.dll")]
    public static extern bool DestroyIcon(IntPtr h);

    [DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int pid);

    [DllImport("dwmapi.dll")]
    public static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    public static ulong AvailableRam()
    {
        var m = new MEMORYSTATUSEX();
        GlobalMemoryStatusEx(m);
        return m.ullAvailPhys;
    }
}

/// <summary>Thin wrapper over the Windows performance counter (PDH) API.</summary>
internal sealed class PdhQuery
{
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    static extern uint PdhOpenQuery(string? source, IntPtr user, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    static extern uint PdhAddEnglishCounter(IntPtr query, string path, IntPtr user, out IntPtr counter);

    [DllImport("pdh.dll")]
    static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll")]
    static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, IntPtr type, out FmtValue value);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    static extern uint PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint bufferSize, out uint itemCount, IntPtr buffer);

    [StructLayout(LayoutKind.Explicit)]
    struct FmtValue
    {
        [FieldOffset(0)] public uint CStatus;
        [FieldOffset(8)] public double Double;
        [FieldOffset(8)] public long Large;
    }

    const uint FMT_DOUBLE = 0x200, FMT_LARGE = 0x400, FMT_NOCAP100 = 0x8000;
    const uint PDH_MORE_DATA = 0x800007D2;

    readonly IntPtr _q;

    public PdhQuery()
    {
        if (PdhOpenQuery(null, IntPtr.Zero, out _q) != 0) _q = IntPtr.Zero;
    }

    public IntPtr Add(string path)
    {
        if (_q == IntPtr.Zero) return IntPtr.Zero;
        return PdhAddEnglishCounter(_q, path, IntPtr.Zero, out var c) == 0 ? c : IntPtr.Zero;
    }

    public void Collect()
    {
        if (_q != IntPtr.Zero) PdhCollectQueryData(_q);
    }

    public static double Value(IntPtr counter, bool large = false)
    {
        if (counter == IntPtr.Zero) return 0;
        uint fmt = (large ? FMT_LARGE : FMT_DOUBLE) | FMT_NOCAP100;
        if (PdhGetFormattedCounterValue(counter, fmt, IntPtr.Zero, out var v) != 0) return 0;
        if (v.CStatus > 1) return 0;
        return large ? v.Large : v.Double;
    }

    public static List<(string Name, double Value)> Array(IntPtr counter, bool large = false)
    {
        var result = new List<(string, double)>();
        if (counter == IntPtr.Zero) return result;
        uint fmt = (large ? FMT_LARGE : FMT_DOUBLE) | FMT_NOCAP100;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            uint size = 0;
            uint r = PdhGetFormattedCounterArray(counter, fmt, ref size, out uint count, IntPtr.Zero);
            if (r != PDH_MORE_DATA || size == 0) return result;
            IntPtr buf = Marshal.AllocHGlobal((int)size);
            try
            {
                r = PdhGetFormattedCounterArray(counter, fmt, ref size, out count, buf);
                if (r == PDH_MORE_DATA) continue;
                if (r != 0) return result;
                int itemSize = IntPtr.Size + 16;
                for (int i = 0; i < count; i++)
                {
                    IntPtr p = buf + i * itemSize;
                    string name = Marshal.PtrToStringUni(Marshal.ReadIntPtr(p)) ?? "";
                    uint status = (uint)Marshal.ReadInt32(p, IntPtr.Size);
                    if (status > 1) continue;
                    long raw = Marshal.ReadInt64(p, IntPtr.Size + 8);
                    result.Add((name, large ? raw : BitConverter.Int64BitsToDouble(raw)));
                }
                return result;
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        return result;
    }
}

internal struct RawProc
{
    public int Pid, ParentPid, Threads, Handles, Session;
    public string Name;
    public long CpuTime, WorkingSet, PrivateWs, Commit, CreateTime, Io;
    public uint HardFaults;
}

/// <summary>Reads every process in one kernel call (much faster than Process.GetProcesses).</summary>
internal static class ProcessSnapshot
{
    static IntPtr _buf = IntPtr.Zero;
    static int _len = 1 << 20;

    public static List<RawProc> Read()
    {
        var list = new List<RawProc>(512);
        for (int attempt = 0; attempt < 6; attempt++)
        {
            if (_buf == IntPtr.Zero) _buf = Marshal.AllocHGlobal(_len);
            int st = Native.NtQuerySystemInformation(5, _buf, _len, out int need);
            if (st == unchecked((int)0xC0000004))
            {
                Marshal.FreeHGlobal(_buf);
                _buf = IntPtr.Zero;
                _len = Math.Max(need + (1 << 16), _len * 2);
                continue;
            }
            if (st != 0) return list;

            long off = 0;
            while (true)
            {
                IntPtr p = (IntPtr)(_buf.ToInt64() + off);
                int next = Marshal.ReadInt32(p, 0);
                var r = new RawProc
                {
                    Threads = Marshal.ReadInt32(p, 4),
                    PrivateWs = Marshal.ReadInt64(p, 8),
                    HardFaults = (uint)Marshal.ReadInt32(p, 16),
                    CreateTime = Marshal.ReadInt64(p, 32),
                    CpuTime = Marshal.ReadInt64(p, 40) + Marshal.ReadInt64(p, 48),
                };
                ushort nameLen = (ushort)Marshal.ReadInt16(p, 56);
                IntPtr nameBuf = Marshal.ReadIntPtr(p, 64);
                r.Name = nameBuf == IntPtr.Zero ? "" : Marshal.PtrToStringUni(nameBuf, nameLen / 2);
                r.Pid = (int)Marshal.ReadInt64(p, 80);
                r.ParentPid = (int)Marshal.ReadInt64(p, 88);
                r.Handles = Marshal.ReadInt32(p, 96);
                r.Session = Marshal.ReadInt32(p, 100);
                r.WorkingSet = Marshal.ReadInt64(p, 144);
                r.Commit = Marshal.ReadInt64(p, 184);
                r.Io = Marshal.ReadInt64(p, 232) + Marshal.ReadInt64(p, 240);
                list.Add(r);
                if (next == 0) break;
                off += next;
            }
            return list;
        }
        return list;
    }
}
