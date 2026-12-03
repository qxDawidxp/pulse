using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Pulse;

/// <summary>
/// RAM cleaner on Windows. Uses the same documented-but-undocumented calls as RAMMap and Mem Reduct:
/// NtSetSystemInformation(SystemMemoryListInformation) for the standby/modified lists, SetSystemFileCacheSize
/// for the file cache, and EmptyWorkingSet per process so the game can be left alone.
/// </summary>
internal sealed unsafe partial class WinPlatform
{
    public List<MemArea> MemoryAreas()
    {
        var list = new List<MemArea>
        {
            new() { Id = "workingset", Default = true, NeedsAdmin = false, Name = L.T("Apps' working sets"),
                Description = L.T("Takes memory that apps are holding but not using right now. They get it back the moment they need it. The game you're playing is left alone.") },
            new() { Id = "filecache", Default = true, NeedsAdmin = true, Name = L.T("System file cache"),
                Description = L.T("Memory Windows uses to keep recently opened files close at hand.") },
            new() { Id = "modified", Default = true, NeedsAdmin = true, Name = L.T("Modified page list"),
                Description = L.T("Changed memory waiting to be written to the page file. Writing it out lets that RAM be reused.") },
            new() { Id = "standbylow", Default = true, NeedsAdmin = true, Name = L.T("Standby list (low priority only)"),
                Description = L.T("Cached data Windows is least likely to need again. Safe to throw away.") },
            new() { Id = "standby", Default = false, NeedsAdmin = true, Name = L.T("Standby list (everything)"),
                Description = L.T("Throws away all cached data. Fixes the 'standby list' stutter some games have, but apps open a little slower until the cache fills again.") },
            new() { Id = "registry", Default = false, NeedsAdmin = true, Name = L.T("Registry cache"),
                Description = L.T("Writes the registry's pending changes to disk and frees the memory it used for them.") },
        };
        if (Environment.OSVersion.Version.Build >= 10240)
            list.Add(new() { Id = "combine", Default = false, NeedsAdmin = true, Name = L.T("Combine identical pages"),
                Description = L.T("Finds memory pages with the same contents and keeps just one copy. Takes a few seconds of CPU.") });
        return list;
    }

    public MemStats MemoryStats()
    {
        var st = new MemStats();
        var m = new Win.MEMORYSTATUSEX { dwLength = (uint)sizeof(Win.MEMORYSTATUSEX) };
        if (Win.GlobalMemoryStatusEx(ref m) != 0)
        {
            st.PhysTotal = (long)m.ullTotalPhys;
            st.PhysUsed = (long)(m.ullTotalPhys - m.ullAvailPhys);
            st.CommitTotal = (long)m.ullTotalPageFile;
            st.CommitUsed = (long)(m.ullTotalPageFile - m.ullAvailPageFile);
        }
        var pi = new WinMem.PERFORMANCE_INFORMATION { cb = (uint)sizeof(WinMem.PERFORMANCE_INFORMATION) };
        if (WinMem.K32GetPerformanceInfo(&pi, pi.cb) != 0)
            st.Cache = (long)(pi.SystemCache * pi.PageSize);
        if (IsAdmin)
        {
            WinMem.EnablePrivileges();
            WinMem.SYSTEM_MEMORY_LIST_INFORMATION li;
            if (Win.NtQuerySystemInformation(WinMem.SystemMemoryListInformation, (IntPtr)(&li), sizeof(WinMem.SYSTEM_MEMORY_LIST_INFORMATION), out _) == 0)
            {
                long page = (long)Math.Max(4096, (long)pi.PageSize);
                long standby = 0;
                for (int i = 0; i < 8; i++) standby += (long)li.PageCountByPriority[i];
                st.Standby = standby * page;
                st.Modified = (long)li.ModifiedPageCount * page;
            }
        }
        return st;
    }

    public string? CleanMemory(ICollection<string> areas, ISet<int> skip)
    {
        var failed = new List<string>();
        bool privs = IsAdmin && WinMem.EnablePrivileges();
        var names = MemoryAreas().ToDictionary(a => a.Id, a => a.Name);

        if (areas.Contains("workingset")) TrimWorkingSets(skip);
        if (!privs)
        {
            var skipped = areas.Where(a => a != "workingset" && names.ContainsKey(a)).ToList();
            return skipped.Count == 0 ? null
                : L.T("Only your apps' memory was trimmed. The system cache and standby list need admin: use Restart as admin.");
        }

        void Try(string id, Func<bool> act)
        {
            if (!areas.Contains(id)) return;
            try { if (!act()) failed.Add(names[id]); }
            catch (Exception ex) { Log.Error(ex); failed.Add(names[id]); }
        }
        Try("filecache", () => WinMem.SetSystemFileCacheSize(unchecked((nuint)(-1)), unchecked((nuint)(-1)), 0) != 0);
        Try("modified", () => WinMem.MemoryCommand(WinMem.MemoryFlushModifiedList));
        if (areas.Contains("standby")) Try("standby", () => WinMem.MemoryCommand(WinMem.MemoryPurgeStandbyList));
        else Try("standbylow", () => WinMem.MemoryCommand(WinMem.MemoryPurgeLowPriorityStandbyList));
        Try("registry", () => WinMem.NtSetSystemInformation(WinMem.SystemRegistryReconciliationInformation, null, 0) >= 0);
        Try("combine", () =>
        {
            var c = new WinMem.MEMORY_COMBINE_INFORMATION_EX();
            return WinMem.NtSetSystemInformation(WinMem.SystemCombinePhysicalMemoryInformation, &c, sizeof(WinMem.MEMORY_COMBINE_INFORMATION_EX)) >= 0;
        });
        return failed.Count == 0 ? null : L.F($"Windows didn't allow: {string.Join(", ", failed)}.");
    }

    static void TrimWorkingSets(ISet<int> skip)
    {
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                if (p.Id <= 4 || skip.Contains(p.Id)) continue;
                var h = Win.OpenProcess(WinMem.PROCESS_SET_QUOTA | Win.QUERY_LIMITED, 0, p.Id);
                if (h == IntPtr.Zero) continue;
                WinMem.K32EmptyWorkingSet(h);
                Win.CloseHandle(h);
            }
        }
    }
}

internal static unsafe class WinMem
{
    public const int SystemMemoryListInformation = 80;
    public const int SystemCombinePhysicalMemoryInformation = 130;
    public const int SystemRegistryReconciliationInformation = 155;
    public const int MemoryFlushModifiedList = 3, MemoryPurgeStandbyList = 4, MemoryPurgeLowPriorityStandbyList = 5;
    public const uint PROCESS_SET_QUOTA = 0x0100;

    [StructLayout(LayoutKind.Sequential)]
    public struct PERFORMANCE_INFORMATION
    {
        public uint cb;
        public nuint CommitTotal, CommitLimit, CommitPeak, PhysicalTotal, PhysicalAvailable, SystemCache, KernelTotal, KernelPaged, KernelNonpaged, PageSize;
        public uint HandleCount, ProcessCount, ThreadCount;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct SYSTEM_MEMORY_LIST_INFORMATION
    {
        public nuint ZeroPageCount, FreePageCount, ModifiedPageCount, ModifiedNoWritePageCount, BadPageCount;
        public fixed ulong PageCountByPriority[8];
        public fixed ulong RepurposedPagesByPriority[8];
        public nuint ModifiedPageCountPageFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct MEMORY_COMBINE_INFORMATION_EX { public IntPtr Handle; public nuint PagesCombined; public uint Flags; }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct TOKEN_PRIVILEGES { public uint Count; public long Luid; public uint Attributes; }

    [DllImport("ntdll.dll")] public static extern int NtSetSystemInformation(int cls, void* buf, int len);
    [DllImport("kernel32.dll")] public static extern int K32GetPerformanceInfo(PERFORMANCE_INFORMATION* pi, uint cb);
    [DllImport("kernel32.dll")] public static extern int K32EmptyWorkingSet(IntPtr h);
    [DllImport("kernel32.dll")] public static extern int SetSystemFileCacheSize(nuint min, nuint max, uint flags);
    [DllImport("advapi32.dll")] static extern int LookupPrivilegeValueW(char* system, char* name, long* luid);
    [DllImport("advapi32.dll", SetLastError = true)] static extern int AdjustTokenPrivileges(IntPtr token, int disableAll, TOKEN_PRIVILEGES* state, int len, IntPtr prev, IntPtr retLen);

    public static bool MemoryCommand(int cmd) => NtSetSystemInformation(SystemMemoryListInformation, &cmd, sizeof(int)) >= 0;

    static bool? _privs;

    /// <summary>Admin tokens carry these privileges but switched off; turn them on once.</summary>
    public static bool EnablePrivileges()
    {
        if (_privs is bool done) return done;
        bool ok = true;
        if (Win.OpenProcessToken((IntPtr)(-1), 0x0020 | 0x0008, out var token) == 0) return (_privs = false).Value;   // ADJUST_PRIVILEGES | QUERY
        foreach (var name in new[] { "SeProfileSingleProcessPrivilege", "SeIncreaseQuotaPrivilege" })
        {
            long luid;
            fixed (char* n = name)
                if (LookupPrivilegeValueW(null, n, &luid) == 0) { ok = false; continue; }
            var tp = new TOKEN_PRIVILEGES { Count = 1, Luid = luid, Attributes = 2 };   // SE_PRIVILEGE_ENABLED
            if (AdjustTokenPrivileges(token, 0, &tp, 0, IntPtr.Zero, IntPtr.Zero) == 0 || Marshal.GetLastPInvokeError() == 1300) ok = false;
        }
        Win.CloseHandle(token);
        return (_privs = ok).Value;
    }
}
