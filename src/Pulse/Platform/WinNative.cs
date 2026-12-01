using System.Runtime.InteropServices;

namespace Pulse;

/// <summary>Windows API declarations. All signatures are blittable so they work in the native (AOT) build.</summary>
internal static unsafe class Win
{
    [DllImport("ntdll.dll")] public static extern int NtQuerySystemInformation(int cls, IntPtr buf, int len, out int ret);
    [DllImport("ntdll.dll")] public static extern int NtQueryInformationProcess(IntPtr h, int cls, IntPtr buf, int len, out int ret);

    [StructLayout(LayoutKind.Sequential)]
    public struct MEMORYSTATUSEX
    {
        public uint dwLength, dwMemoryLoad;
        public ulong ullTotalPhys, ullAvailPhys, ullTotalPageFile, ullAvailPageFile, ullTotalVirtual, ullAvailVirtual, ullAvailExtendedVirtual;
    }
    [DllImport("kernel32.dll")] public static extern int GlobalMemoryStatusEx(ref MEMORYSTATUSEX m);
    [DllImport("kernel32.dll")] public static extern ulong GetTickCount64();
    [DllImport("kernel32.dll")] public static extern IntPtr OpenProcess(uint access, int inherit, int pid);
    [DllImport("kernel32.dll")] public static extern int CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] public static extern int QueryFullProcessImageNameW(IntPtr h, int flags, char* buf, ref int size);
    [DllImport("kernel32.dll")] public static extern int IsWow64Process2(IntPtr h, out ushort processMachine, out ushort nativeMachine);
    public const uint QUERY_LIMITED = 0x1000;

    [DllImport("advapi32.dll")] public static extern int OpenProcessToken(IntPtr h, uint access, out IntPtr token);
    [DllImport("advapi32.dll")] public static extern int GetTokenInformation(IntPtr token, int cls, IntPtr buf, int len, out int ret);
    [DllImport("advapi32.dll")] public static extern int LookupAccountSidW(char* sys, IntPtr sid, char* name, ref int nameLen, char* domain, ref int domLen, out int use);

    [StructLayout(LayoutKind.Sequential)]
    public struct SHFILEINFOW
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        public fixed char szDisplayName[260];
        public fixed char szTypeName[80];
    }
    [DllImport("shell32.dll")] public static extern IntPtr SHGetFileInfoW(char* path, uint attrs, ref SHFILEINFOW info, uint size, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    public struct SHQUERYRBINFO { public int cbSize; public long i64Size; public long i64NumItems; }
    [DllImport("shell32.dll")] public static extern int SHQueryRecycleBinW(char* root, ref SHQUERYRBINFO info);
    [DllImport("shell32.dll")] public static extern int SHEmptyRecycleBinW(IntPtr hwnd, char* root, uint flags);

    [StructLayout(LayoutKind.Sequential)]
    public struct ICONINFO { public int fIcon; public int xHotspot, yHotspot; public IntPtr hbmMask, hbmColor; }
    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAPINFOHEADER
    {
        public int biSize, biWidth, biHeight;
        public short biPlanes, biBitCount;
        public int biCompression, biSizeImage, biXPelsPerMeter, biYPelsPerMeter, biClrUsed, biClrImportant;
    }
    [StructLayout(LayoutKind.Sequential)]
    public struct BITMAP { public int bmType, bmWidth, bmHeight, bmWidthBytes; public short bmPlanes, bmBitsPixel; public IntPtr bmBits; }
    [DllImport("user32.dll")] public static extern int GetIconInfo(IntPtr hIcon, out ICONINFO info);
    [DllImport("user32.dll")] public static extern int DestroyIcon(IntPtr h);
    [DllImport("gdi32.dll")] public static extern int GetObjectW(IntPtr h, int size, out BITMAP bm);
    [DllImport("gdi32.dll")] public static extern int GetDIBits(IntPtr hdc, IntPtr hbm, uint start, uint lines, void* bits, ref BITMAPINFOHEADER bmi, uint usage);
    [DllImport("gdi32.dll")] public static extern int DeleteObject(IntPtr h);
    [DllImport("user32.dll")] public static extern IntPtr GetDC(IntPtr hwnd);
    [DllImport("user32.dll")] public static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);

    [DllImport("user32.dll")] public static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);

    [DllImport("iphlpapi.dll")] public static extern uint GetExtendedTcpTable(IntPtr table, ref int size, int order, int af, int tableClass, uint reserved);

    // ---- Services (which Windows services run inside which process) ----
    [DllImport("advapi32.dll")] static extern IntPtr OpenSCManagerW(char* machine, char* db, uint access);
    [DllImport("advapi32.dll")] static extern int CloseServiceHandle(IntPtr h);
    [DllImport("advapi32.dll")] static extern int EnumServicesStatusExW(IntPtr sc, int level, uint type, uint state, IntPtr buf, int size, out int needed, out int count, ref int resume, char* group);

    /// <summary>Running services grouped by the process that hosts them (display names).</summary>
    public static Dictionary<int, List<string>> ServicesByPid()
    {
        var map = new Dictionary<int, List<string>>();
        IntPtr sc = OpenSCManagerW(null, null, 0x4); // SC_MANAGER_ENUMERATE_SERVICE
        if (sc == IntPtr.Zero) return map;
        try
        {
            int resume = 0;
            EnumServicesStatusExW(sc, 0, 0x30, 1, IntPtr.Zero, 0, out int needed, out _, ref resume, null);
            if (needed <= 0) return map;
            IntPtr buf = Marshal.AllocHGlobal(needed + 4096);
            try
            {
                resume = 0;
                if (EnumServicesStatusExW(sc, 0, 0x30, 1, buf, needed + 4096, out _, out int count, ref resume, null) == 0) return map;
                int size = IntPtr.Size == 8 ? 56 : 44;
                for (int i = 0; i < count; i++)
                {
                    byte* e = (byte*)buf + i * size;
                    char* display = *(char**)(e + IntPtr.Size);
                    int pid = *(int*)(e + 2 * IntPtr.Size + 28);
                    if (pid == 0 || display == null) continue;
                    if (!map.TryGetValue(pid, out var list)) map[pid] = list = new List<string>();
                    list.Add(new string(display));
                }
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        finally { CloseServiceHandle(sc); }
        return map;
    }

    // ---- PDH (performance counters) ----
    [DllImport("pdh.dll")] public static extern uint PdhOpenQueryW(char* src, IntPtr user, out IntPtr query);
    [DllImport("pdh.dll")] public static extern uint PdhAddEnglishCounterW(IntPtr query, char* path, IntPtr user, out IntPtr counter);
    [DllImport("pdh.dll")] public static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")] public static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint fmt, IntPtr type, out FmtValue value);
    [DllImport("pdh.dll")] public static extern uint PdhGetFormattedCounterArrayW(IntPtr counter, uint fmt, ref uint size, out uint count, IntPtr buf);

    [StructLayout(LayoutKind.Explicit)]
    public struct FmtValue
    {
        [FieldOffset(0)] public uint CStatus;
        [FieldOffset(8)] public double Double;
        [FieldOffset(8)] public long Large;
    }

    public static string? ProcessPath(int pid)
    {
        IntPtr h = OpenProcess(QUERY_LIMITED, 0, pid);
        if (h == IntPtr.Zero) return null;
        try
        {
            char* buf = stackalloc char[1024];
            int size = 1024;
            return QueryFullProcessImageNameW(h, 0, buf, ref size) != 0 ? new string(buf, 0, size) : null;
        }
        finally { CloseHandle(h); }
    }
}

/// <summary>Thin wrapper over Windows performance counters.</summary>
internal sealed unsafe class Pdh
{
    const uint FMT_DOUBLE = 0x200, FMT_LARGE = 0x400, FMT_NOCAP100 = 0x8000, MORE_DATA = 0x800007D2;
    readonly IntPtr _q;

    public Pdh()
    {
        if (Win.PdhOpenQueryW(null, IntPtr.Zero, out _q) != 0) _q = IntPtr.Zero;
    }

    public IntPtr Add(string path)
    {
        if (_q == IntPtr.Zero) return IntPtr.Zero;
        fixed (char* p = path)
            return Win.PdhAddEnglishCounterW(_q, p, IntPtr.Zero, out var c) == 0 ? c : IntPtr.Zero;
    }

    public void Collect()
    {
        if (_q != IntPtr.Zero) Win.PdhCollectQueryData(_q);
    }

    public static double Value(IntPtr c, bool large = false)
    {
        if (c == IntPtr.Zero) return 0;
        if (Win.PdhGetFormattedCounterValue(c, (large ? FMT_LARGE : FMT_DOUBLE) | FMT_NOCAP100, IntPtr.Zero, out var v) != 0 || v.CStatus > 1) return 0;
        return large ? v.Large : v.Double;
    }

    /// <summary>Calls back once per counter instance (no per-item allocations except the name span).</summary>
    public static void Each(IntPtr c, bool large, Action<ReadOnlySpan<char>, double> onItem)
    {
        if (c == IntPtr.Zero) return;
        uint fmt = (large ? FMT_LARGE : FMT_DOUBLE) | FMT_NOCAP100;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            uint size = 0;
            if (Win.PdhGetFormattedCounterArrayW(c, fmt, ref size, out _, IntPtr.Zero) != MORE_DATA || size == 0) return;
            IntPtr buf = Marshal.AllocHGlobal((int)size);
            try
            {
                uint r = Win.PdhGetFormattedCounterArrayW(c, fmt, ref size, out uint count, buf);
                if (r == MORE_DATA) continue;
                if (r != 0) return;
                int item = IntPtr.Size + 16;
                for (int i = 0; i < count; i++)
                {
                    byte* p = (byte*)buf + i * item;
                    char* name = *(char**)p;
                    uint status = *(uint*)(p + IntPtr.Size);
                    if (status > 1 || name == null) continue;
                    long raw = *(long*)(p + IntPtr.Size + 8);
                    onItem(new ReadOnlySpan<char>(name, StringExt.Length(name)), large ? raw : BitConverter.Int64BitsToDouble(raw));
                }
                return;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
    }
}

internal static class StringExt
{
    public static unsafe int Length(char* s)
    {
        int n = 0;
        while (s[n] != '\0') n++;
        return n;
    }
}

internal struct RawProc
{
    public int Pid, ParentPid, Threads, Handles, Session;
    public string Name;
    public long CpuTime, WorkingSet, PrivateWs, Commit, PeakWs, CreateTime, Io, ReadBytes, WriteBytes;
    public uint HardFaults;
}

/// <summary>Reads every process in one kernel call (much cheaper than Process.GetProcesses).</summary>
internal static unsafe class ProcessSnapshot
{
    static IntPtr _buf = IntPtr.Zero;
    static int _len = 1 << 20;
    static readonly Dictionary<string, string> Names = new(); // interned process names

    public static List<RawProc> Read()
    {
        var list = new List<RawProc>(512);
        for (int attempt = 0; attempt < 6; attempt++)
        {
            if (_buf == IntPtr.Zero) _buf = Marshal.AllocHGlobal(_len);
            int st = Win.NtQuerySystemInformation(5, _buf, _len, out int need);
            if (st == unchecked((int)0xC0000004))
            {
                Marshal.FreeHGlobal(_buf);
                _buf = IntPtr.Zero;
                _len = Math.Max(need + (1 << 16), _len * 2);
                continue;
            }
            if (st != 0) return list;
            byte* p = (byte*)_buf;
            while (true)
            {
                int next = *(int*)p;
                var r = new RawProc
                {
                    Threads = *(int*)(p + 4),
                    PrivateWs = *(long*)(p + 8),
                    HardFaults = *(uint*)(p + 16),
                    CreateTime = *(long*)(p + 32),
                    CpuTime = *(long*)(p + 40) + *(long*)(p + 48),
                    Pid = (int)*(long*)(p + 80),
                    ParentPid = (int)*(long*)(p + 88),
                    Handles = *(int*)(p + 96),
                    Session = *(int*)(p + 100),
                    PeakWs = *(long*)(p + 136),
                    WorkingSet = *(long*)(p + 144),
                    Commit = *(long*)(p + 184),
                    ReadBytes = *(long*)(p + 232),
                    WriteBytes = *(long*)(p + 240),
                };
                r.Io = r.ReadBytes + r.WriteBytes;
                ushort nameLen = *(ushort*)(p + 56);
                char* nameBuf = *(char**)(p + 64);
                r.Name = nameBuf == null ? "" : Intern(new ReadOnlySpan<char>(nameBuf, nameLen / 2));
                list.Add(r);
                if (next == 0) break;
                p += next;
            }
            return list;
        }
        return list;
    }

    static string Intern(ReadOnlySpan<char> s)
    {
        var lookup = Names.GetAlternateLookup<ReadOnlySpan<char>>();
        if (lookup.TryGetValue(s, out var v)) return v;
        var str = s.ToString();
        Names[str] = str;
        return str;
    }
}
