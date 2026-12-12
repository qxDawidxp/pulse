using System.Diagnostics;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Microsoft.Win32;

namespace Pulse;

internal sealed unsafe partial class WinPlatform : IPlatform
{
    public string Name => "Windows";
    public bool IsAdmin { get; } = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);
    public string AdminWord => "admin";
    public string SystemWord => "Windows";
    public PingMonitor Ping { get; } = new();

    static readonly string WinDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    static readonly HashSet<string> KernelNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Registry", "Memory Compression", "Secure System", "smss.exe", "csrss.exe", "wininit.exe",
        "services.exe", "lsass.exe", "lsaiso.exe", "winlogon.exe", "MsMpEng.exe", "NisSrv.exe", "MpDefenderCoreService.exe",
        "dwm.exe", "fontdrvhost.exe", "audiodg.exe", "WUDFHost.exe", "svchost.exe", "SgrmBroker.exe",
    };

    public IReadOnlyCollection<string> Protected { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Registry", "Memory Compression", "Secure System", "smss.exe", "csrss.exe", "wininit.exe", "winlogon.exe",
        "services.exe", "lsass.exe", "lsaiso.exe", "svchost.exe", "dwm.exe", "fontdrvhost.exe", "MsMpEng.exe", "sihost.exe",
    };

    // ------------------------------------------------------------------ sampling

    readonly Pdh _q = new();
    readonly IntPtr _cPp, _cDrv, _cSysCode, _cIntr, _cDpc;
    readonly IntPtr _cCpu, _cPerf, _cPagesIn, _cNpp, _cDiskIdle, _cDiskBytes, _cNetRx, _cNetTx, _cGpuEng, _cGpuProcMem, _cGpuAdapterMem;
    readonly Nvml _nv = new();
    readonly Dictionary<int, RawProc> _prev = new();
    readonly Stopwatch _sw = Stopwatch.StartNew();
    TimeSpan _prevT;
    readonly double _baseMHz;
    readonly int _nCpu = Environment.ProcessorCount;
    readonly Dictionary<(int, long), string?> _paths = new();
    readonly Dictionary<string, string> _descs = new(StringComparer.OrdinalIgnoreCase);

    // GPU engines are identified by a long instance-name fragment; map each to a small index once.
    readonly Dictionary<string, int> _engIdx = new();
    readonly List<byte> _engType = new(); // 0 other, 1 = 3D, 2 = video encode
    double[] _engTotal = new double[64];

    public WinPlatform()
    {
        _cCpu = _q.Add(@"\Processor Information(_Total)\% Processor Utility");
        if (_cCpu == IntPtr.Zero) _cCpu = _q.Add(@"\Processor(_Total)\% Processor Time");
        _cPerf = _q.Add(@"\Processor Information(_Total)\% Processor Performance");
        _cPagesIn = _q.Add(@"\Memory\Pages Input/sec");
        _cNpp = _q.Add(@"\Memory\Pool Nonpaged Bytes");
        _cPp = _q.Add(@"\Memory\Pool Paged Resident Bytes");
        _cDrv = _q.Add(@"\Memory\System Driver Resident Bytes");
        _cSysCode = _q.Add(@"\Memory\System Code Resident Bytes");
        _cIntr = _q.Add(@"\Processor(_Total)\% Interrupt Time");
        _cDpc = _q.Add(@"\Processor(_Total)\% DPC Time");
        _cDiskIdle = _q.Add(@"\PhysicalDisk(_Total)\% Idle Time");
        _cDiskBytes = _q.Add(@"\PhysicalDisk(_Total)\Disk Bytes/sec");
        _cNetRx = _q.Add(@"\Network Interface(*)\Bytes Received/sec");
        _cNetTx = _q.Add(@"\Network Interface(*)\Bytes Sent/sec");
        _cGpuEng = _q.Add(@"\GPU Engine(*)\Utilization Percentage");
        _cGpuProcMem = _q.Add(@"\GPU Process Memory(*)\Dedicated Usage");
        _cGpuAdapterMem = _q.Add(@"\GPU Adapter Memory(*)\Dedicated Usage");
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            _baseMHz = Convert.ToDouble(k?.GetValue("~MHz") ?? 0);
        }
        catch { }
        _q.Collect();
        foreach (var r in ProcessSnapshot.Read()) _prev[r.Pid] = r;
        _prevT = _sw.Elapsed;
    }

    public Snapshot Sample()
    {
        _q.Collect();
        var s = new Snapshot { Time = DateTime.Now };
        s.Cpu = Math.Clamp(Pdh.Value(_cCpu), 0, 100);
        s.CpuPerf = Pdh.Value(_cPerf);
        s.CpuGHz = _baseMHz * s.CpuPerf / 100 / 1000;

        var m = new Win.MEMORYSTATUSEX { dwLength = 64 };
        Win.GlobalMemoryStatusEx(ref m);
        s.RamTotal = m.ullTotalPhys;
        s.RamAvail = m.ullAvailPhys;
        s.CommitLimit = m.ullTotalPageFile;
        s.CommitUsed = m.ullTotalPageFile - m.ullAvailPageFile;
        s.PagesIn = Pdh.Value(_cPagesIn);
        s.KernelMem = Pdh.Value(_cNpp, true);
        s.KernelPaged = Pdh.Value(_cPp, true);
        s.DriverMem = Pdh.Value(_cDrv, true) + Pdh.Value(_cSysCode, true);
        s.Interrupts = Math.Clamp(Pdh.Value(_cIntr) + Pdh.Value(_cDpc), 0, 100);
        s.DiskActive = Math.Clamp(100 - Pdh.Value(_cDiskIdle), 0, 100);
        s.DiskBytes = Pdh.Value(_cDiskBytes);
        double rx = 0, tx = 0;
        Pdh.Each(_cNetRx, false, (_, v) => rx += v);
        Pdh.Each(_cNetTx, false, (_, v) => tx += v);
        s.NetRx = rx;
        s.NetTx = tx;

        // ---- GPU per engine and per process ----
        Array.Clear(_engTotal);
        var procEng = new Dictionary<long, double>();
        var procEnc = new Dictionary<int, double>();
        var engLookup = _engIdx.GetAlternateLookup<ReadOnlySpan<char>>();
        Pdh.Each(_cGpuEng, false, (name, v) =>
        {
            if (!TryPid(name, out int pid)) return;
            int li = name.IndexOf("_luid_");
            int ti = name.IndexOf("_engtype_");
            if (li < 0 || ti < li) return;
            var key = name[li..ti];
            if (!engLookup.TryGetValue(key, out int idx))
            {
                idx = _engIdx.Count;
                _engIdx[key.ToString()] = idx;
                var type = name[(ti + 9)..];
                _engType.Add(type.SequenceEqual("3D") ? (byte)1 : type.Contains("Encode", StringComparison.OrdinalIgnoreCase) ? (byte)2 : (byte)0);
                if (idx >= _engTotal.Length) Array.Resize(ref _engTotal, _engTotal.Length * 2);
            }
            _engTotal[idx] += v;
            long k = ((long)pid << 16) | (uint)idx;
            procEng[k] = procEng.GetValueOrDefault(k) + v;
            if (_engType[idx] == 2) procEnc[pid] = procEnc.GetValueOrDefault(pid) + v;
        });
        for (int i = 0; i < _engIdx.Count; i++)
        {
            s.Gpu = Math.Max(s.Gpu, _engTotal[i]);
            if (_engType[i] == 2) s.GpuEncode = Math.Max(s.GpuEncode, _engTotal[i]);
        }
        s.Gpu = Math.Min(100, s.Gpu);
        var procGpu = new Dictionary<int, double>();
        foreach (var (k, v) in procEng)
        {
            int pid = (int)(k >> 16);
            procGpu[pid] = Math.Max(procGpu.GetValueOrDefault(pid), v);
        }
        var procVram = new Dictionary<int, long>();
        Pdh.Each(_cGpuProcMem, true, (name, v) =>
        {
            if (TryPid(name, out int pid)) procVram[pid] = procVram.GetValueOrDefault(pid) + (long)v;
        });
        double adapterMem = 0;
        Pdh.Each(_cGpuAdapterMem, true, (_, v) => adapterMem = Math.Max(adapterMem, v));
        s.VramUsed = (long)adapterMem;

        // ---- processes ----
        var now = _sw.Elapsed;
        double dt = Math.Max(0.05, (now - _prevT).TotalSeconds);
        _prevT = now;
        var raws = ProcessSnapshot.Read();
        var alive = new HashSet<(int, long)>();
        s.Procs.Capacity = raws.Count;
        foreach (var r in raws)
        {
            if (r.Pid == 0) continue;
            s.ThreadCount += r.Threads;
            s.HandleCount += r.Handles;
            alive.Add((r.Pid, r.CreateTime));
            string? path = PathFor(r.Pid, r.CreateTime);
            var pi = new ProcInfo
            {
                Pid = r.Pid, ParentPid = r.ParentPid, Threads = r.Threads, Handles = r.Handles, Exe = r.Name, Path = path,
                PrivateWs = r.PrivateWs, WorkingSet = r.WorkingSet, Commit = r.Commit, StartTicks = r.CreateTime,
                Display = Describe(path, r.Name),
                IsSystem = KernelNames.Contains(r.Name) || (path != null ? path.StartsWith(WinDir, StringComparison.OrdinalIgnoreCase) : r.Session == 0),
            };
            if (_prev.TryGetValue(r.Pid, out var p) && p.CreateTime == r.CreateTime)
            {
                pi.Cpu = Math.Max(0, (r.CpuTime - p.CpuTime) / (dt * 1e7 * _nCpu) * 100);
                pi.HardFaults = Math.Max(0, ((long)r.HardFaults - p.HardFaults) / dt);
                pi.IoBytes = Math.Max(0, (r.Io - p.Io) / dt);
            }
            pi.Gpu = Math.Min(100, procGpu.GetValueOrDefault(r.Pid));
            pi.GpuEncode = procEnc.GetValueOrDefault(r.Pid);
            pi.Vram = procVram.GetValueOrDefault(r.Pid);
            s.Procs.Add(pi);
        }
        _prev.Clear();
        foreach (var r in raws) _prev[r.Pid] = r;
        if (_paths.Count > alive.Count * 2)
            foreach (var k in _paths.Keys.Where(k => !alive.Contains(k)).ToList()) _paths.Remove(k);

        s.ProcessCount = s.Procs.Count;
        s.Uptime = TimeSpan.FromMilliseconds(Win.GetTickCount64());
        s.Nv = _nv.Read();
        if (s.Nv != null) { s.GpuName = s.Nv.Name; s.VramTotal = (long)s.Nv.VramTotal; s.VramUsed = (long)s.Nv.VramUsed; }
        // Windows' per-app GPU memory counter sometimes reports nonsense (22 TB for Medal's video encoder).
        // No app can use more video memory than the card has, so impossible readings are dropped.
        long vramCap = s.VramTotal > 0 ? s.VramTotal : 64L << 30;
        foreach (var p in s.Procs)
            if (p.Vram < 0 || p.Vram > vramCap) p.Vram = 0;
        if (s.VramUsed < 0 || s.VramUsed > vramCap) s.VramUsed = 0;
        s.Ping = Ping.Stats();
        return s;
    }

    HardwareInfo? _hw;

    public HardwareInfo Hardware(Snapshot s)
    {
        if (_hw != null) return _hw;
        string os = "Windows", cpu = "", gpu = s.GpuName;
        try
        {
            using var cv = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            int build = int.TryParse(cv?.GetValue("CurrentBuildNumber") as string, out var b) ? b : 0;
            os = (build >= 22000 ? "Windows 11" : "Windows 10") + (cv?.GetValue("DisplayVersion") is string dv ? " " + dv : "");
            using var p = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            cpu = (p?.GetValue("ProcessorNameString") as string ?? "").Trim();
            if (gpu.Length == 0)
            {
                using var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}\0000");
                gpu = cls?.GetValue("DriverDesc") as string ?? "";
            }
        }
        catch { }
        int vram = (int)Math.Round(s.VramTotal / Fmt.GB);
        return _hw = new HardwareInfo(os, cpu, gpu, (int)Math.Round(s.RamTotal / Fmt.GB), vram);
    }

    static bool TryPid(ReadOnlySpan<char> instance, out int pid)
    {
        pid = 0;
        if (!instance.StartsWith("pid_")) return false;
        int us = instance[4..].IndexOf('_');
        return us > 0 && int.TryParse(instance.Slice(4, us), out pid);
    }

    string? PathFor(int pid, long create)
    {
        if (_paths.TryGetValue((pid, create), out var path)) return path;
        path = Win.ProcessPath(pid);
        _paths[(pid, create)] = path;
        return path;
    }

    string Describe(string? path, string exe)
    {
        string fallback = exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe[..^4] : exe;
        if (path == null) return fallback;
        if (_descs.TryGetValue(path, out var d)) return d;
        d = fallback;
        try
        {
            var desc = FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim();
            if (!string.IsNullOrEmpty(desc) && desc.Length < 60) d = desc;
        }
        catch { }
        _descs[path] = d;
        return d;
    }

    public int ForegroundPid()
    {
        Win.GetWindowThreadProcessId(Win.GetForegroundWindow(), out int pid);
        return pid;
    }

    // ------------------------------------------------------------------ process details

    public ProcDetail Details(ProcInfo p, Snapshot s)
    {
        var d = new ProcDetail { Title = p.Display, Subtitle = p.Exe };
        var facts = new ProcFacts
        {
            Exe = p.Exe, Display = p.Display, Path = p.Path, IsSystem = p.IsSystem, Parent = Common.ParentExe(p, s),
            InSystemFolder = p.Path != null && p.Path.StartsWith(WinDir, StringComparison.OrdinalIgnoreCase),
        };
        try { if (Win.ServicesByPid().TryGetValue(p.Pid, out var svcs)) facts.Services = svcs; } catch { }

        var proc = new DetailSection { Header = L.T("PROCESS") };
        proc.Add(L.T("PID"), p.Pid.ToString());
        proc.Add(L.T("Parent"), Common.ParentText(p, s));
        if (p.StartTicks > 0)
        {
            var started = DateTime.FromFileTime(p.StartTicks);
            string ago = Fmt.Span(DateTime.Now - started);
            proc.Add(L.T("Started"), $"{started:yyyy-MM-dd HH:mm}  (" + L.F($"{ago} ago") + ")");
        }
        IntPtr h = Win.OpenProcess(Win.QUERY_LIMITED, 0, p.Pid);
        string? cmd = null;
        if (h != IntPtr.Zero)
        {
            try
            {
                proc.Add(L.T("User"), User(h));
                if (Win.IsWow64Process2(h, out ushort pm, out _) != 0) proc.Add(L.T("Type"), pm == 0 ? L.T("64-bit") : L.T("32-bit"));
                cmd = CommandLine(h);
            }
            finally { Win.CloseHandle(h); }
        }
        else proc.Add(L.T("Access"), IsAdmin ? L.T("Windows won't let apps look inside this process.") : L.T("Windows won't let apps look inside this process (try Restart as admin)."));
        if (facts.Services.Count > 0) proc.Add(L.T("Services"), string.Join(", ", facts.Services));
        try
        {
            using var sp = Process.GetProcessById(p.Pid);
            proc.Add(L.T("Priority"), L.T(sp.PriorityClass.ToString()));
            proc.Add(L.T("CPU time used"), Fmt.Span(sp.TotalProcessorTime));
            proc.Add(L.T("Peak memory"), Fmt.Bytes(sp.PeakWorkingSet64));
        }
        catch { }
        d.Sections.Add(proc);

        d.Sections.Add(Common.LiveSection(p, L.T("Handles")));

        if (p.Path != null)
        {
            var file = new DetailSection { Header = L.T("FILE") };
            file.Add(L.T("Path"), p.Path);
            try
            {
                var vi = FileVersionInfo.GetVersionInfo(p.Path);
                facts.Description = string.IsNullOrWhiteSpace(vi.FileDescription) ? null : vi.FileDescription.Trim();
                facts.Company = string.IsNullOrWhiteSpace(vi.CompanyName) ? null : vi.CompanyName.Trim();
                facts.Product = string.IsNullOrWhiteSpace(vi.ProductName) ? null : vi.ProductName.Trim();
                file.Add(L.T("Description"), facts.Description);
                file.Add(L.T("Company"), facts.Company);
                file.Add(L.T("Product"), facts.Product);
                file.Add(L.T("Version"), vi.ProductVersion ?? vi.FileVersion);
                var fi = new FileInfo(p.Path);
                file.Add(L.T("File size"), Fmt.Bytes(fi.Length));
                file.Add(L.T("Modified"), fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm"));
            }
            catch { }
            file.Add(L.T("Command line"), cmd);
            d.Sections.Add(file);
        }

        Common.Explain(d, facts);
        Common.AddChildren(d, p, s);
        d.Connections.AddRange(Connections(p.Pid));
        return d;
    }

    static string? User(IntPtr h)
    {
        if (Win.OpenProcessToken(h, 0x8, out var tok) == 0) return null; // TOKEN_QUERY
        try
        {
            Win.GetTokenInformation(tok, 1, IntPtr.Zero, 0, out int len);
            if (len <= 0) return null;
            IntPtr buf = Marshal.AllocHGlobal(len);
            try
            {
                if (Win.GetTokenInformation(tok, 1, buf, len, out _) == 0) return null;
                IntPtr sid = Marshal.ReadIntPtr(buf);
                char* name = stackalloc char[256];
                char* dom = stackalloc char[256];
                int nl = 256, dl = 256;
                if (Win.LookupAccountSidW(null, sid, name, ref nl, dom, ref dl, out _) == 0) return null;
                var n = new string(name, 0, nl);
                var dm = new string(dom, 0, dl);
                return dm.Length > 0 && !dm.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase) ? $"{dm}\\{n}" : n;
            }
            finally { Marshal.FreeHGlobal(buf); }
        }
        finally { Win.CloseHandle(tok); }
    }

    static string? CommandLine(IntPtr h)
    {
        const int size = 65536;
        IntPtr buf = Marshal.AllocHGlobal(size);
        try
        {
            if (Win.NtQueryInformationProcess(h, 60, buf, size, out _) != 0) return null;
            ushort len = *(ushort*)buf;
            char* str = *(char**)((byte*)buf + 8);
            return str == null ? null : new string(str, 0, len / 2);
        }
        finally { Marshal.FreeHGlobal(buf); }
    }

    static readonly string[] TcpStates = { "", "Closed", "Listening", "Connecting", "Connecting", "Connected", "Closing", "Closing", "Closing", "Closing", "Closing", "Waiting", "Closing" };

    static List<string> Connections(int pid)
    {
        var list = new List<string>();
        try
        {
            int size = 0;
            Win.GetExtendedTcpTable(IntPtr.Zero, ref size, 1, 2, 5, 0);
            if (size > 0)
            {
                IntPtr buf = Marshal.AllocHGlobal(size);
                try
                {
                    if (Win.GetExtendedTcpTable(buf, ref size, 1, 2, 5, 0) == 0)
                    {
                        int n = *(int*)buf;
                        uint* row = (uint*)((byte*)buf + 4);
                        for (int i = 0; i < n; i++, row += 6)
                        {
                            if (row[5] != pid) continue;
                            int lport = Port(row[2]), rport = Port(row[4]);
                            string state = row[0] < TcpStates.Length ? TcpStates[row[0]] : "";
                            list.Add(row[0] == 2
                                ? L.F($"TCP  listening on port {lport}")
                                : $"TCP  {new IPAddress(row[3])}:{rport}  ·  " + L.T(state));
                        }
                    }
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
        }
        catch { }
        return list;
    }

    static int Port(uint p) => (int)(((p & 0xFF) << 8) | ((p >> 8) & 0xFF));

    // ------------------------------------------------------------------ icons

    readonly Dictionary<string, Bitmap?> _icons = new(StringComparer.OrdinalIgnoreCase);

    public Bitmap? Icon(string? path, string exe)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (_icons.TryGetValue(path, out var bmp)) return bmp;
        bmp = null;
        try
        {
            var info = new Win.SHFILEINFOW();
            IntPtr r;
            fixed (char* p = path) r = Win.SHGetFileInfoW(p, 0, ref info, (uint)sizeof(Win.SHFILEINFOW), 0x100); // SHGFI_ICON (32px)
            if (r != IntPtr.Zero && info.hIcon != IntPtr.Zero)
            {
                bmp = FromHIcon(info.hIcon);
                Win.DestroyIcon(info.hIcon);
            }
        }
        catch { }
        _icons[path] = bmp;
        return bmp;
    }

    static Bitmap? FromHIcon(IntPtr hIcon)
    {
        if (Win.GetIconInfo(hIcon, out var ii) == 0) return null;
        try
        {
            if (ii.hbmColor == IntPtr.Zero) return null;
            if (Win.GetObjectW(ii.hbmColor, sizeof(Win.BITMAP), out var bm) == 0) return null;
            int w = bm.bmWidth, h = bm.bmHeight;
            var bmi = new Win.BITMAPINFOHEADER { biSize = 40, biWidth = w, biHeight = -h, biPlanes = 1, biBitCount = 32 };
            var px = new byte[w * h * 4];
            IntPtr dc = Win.GetDC(IntPtr.Zero);
            fixed (byte* b = px) Win.GetDIBits(dc, ii.hbmColor, 0, (uint)h, b, ref bmi, 0);
            Win.ReleaseDC(IntPtr.Zero, dc);
            bool alpha = false;
            for (int i = 3; i < px.Length; i += 4) if (px[i] != 0) { alpha = true; break; }
            if (!alpha) for (int i = 3; i < px.Length; i += 4) px[i] = 255;
            var wb = new WriteableBitmap(new PixelSize(w, h), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Unpremul);
            using (var fb = wb.Lock())
                for (int y = 0; y < h; y++) Marshal.Copy(px, y * w * 4, fb.Address + y * fb.RowBytes, w * 4);
            return wb;
        }
        finally
        {
            if (ii.hbmColor != IntPtr.Zero) Win.DeleteObject(ii.hbmColor);
            if (ii.hbmMask != IntPtr.Zero) Win.DeleteObject(ii.hbmMask);
        }
    }

    // ------------------------------------------------------------------ startup apps

    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Run32Key = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
    const string Approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";

    public List<StartupItem> Startup()
    {
        var list = new List<StartupItem>();
        AddReg(list, Registry.CurrentUser, "HKCU", RunKey, "Run", L.T("Just you"), true);
        AddReg(list, Registry.LocalMachine, "HKLM", RunKey, "Run", L.T("All users"), IsAdmin);
        AddReg(list, Registry.LocalMachine, "HKLM", Run32Key, "Run32", L.T("All users (32-bit)"), IsAdmin);
        AddFolder(list, Environment.GetFolderPath(Environment.SpecialFolder.Startup), Registry.CurrentUser, "HKCU", L.T("Startup folder · you"), true);
        AddFolder(list, Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), Registry.LocalMachine, "HKLM", L.T("Startup folder · all users"), IsAdmin);
        AddAppx(list);
        AddTasks(list, IsAdmin);
        foreach (var it in list) it.Icon = it.Key.StartsWith("Appx|") ? null : Icon(it.Key.StartsWith("Task|") ? it.Match : ExePath(it.Command), "");
        return list.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    static void AddReg(List<StartupItem> list, RegistryKey hive, string hiveName, string path, string sub, string where, bool canChange)
    {
        try
        {
            using var k = hive.OpenSubKey(path);
            if (k == null) return;
            foreach (var name in k.GetValueNames())
            {
                if (string.IsNullOrEmpty(name)) continue;
                string cmd = k.GetValue(name)?.ToString() ?? "";
                list.Add(new StartupItem
                {
                    Name = name, Command = cmd, Where = where, Match = ExePath(cmd) ?? "",
                    Key = $"{hiveName}|{sub}|{name}", CanChange = canChange, Enabled = IsEnabled(hive, sub, name),
                });
            }
        }
        catch { }
    }

    static void AddFolder(List<StartupItem> list, string dir, RegistryKey hive, string hiveName, string where, bool canChange)
    {
        try
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            foreach (var file in Directory.GetFiles(dir))
            {
                string fn = Path.GetFileName(file);
                if (fn.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                list.Add(new StartupItem
                {
                    Name = Path.GetFileNameWithoutExtension(file), Command = file, Where = where, Match = ShortcutTarget(file),
                    Key = $"{hiveName}|StartupFolder|{fn}", CanChange = canChange, Enabled = IsEnabled(hive, "StartupFolder", fn),
                });
            }
        }
        catch { }
    }

    const string AppxTasks = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\SystemAppData";

    /// <summary>Microsoft Store apps start through "startup tasks" (State: 0/1 off, 2 on, 3/4 set by policy).</summary>
    static void AddAppx(List<StartupItem> list)
    {
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(AppxTasks);
            if (root == null) return;
            foreach (var pfn in root.GetSubKeyNames())
            {
                using var pk = root.OpenSubKey(pfn);
                if (pk == null) continue;
                foreach (var task in pk.GetSubKeyNames())
                {
                    using var tk = pk.OpenSubKey(task);
                    if (tk?.GetValue("State") is not int state) continue;
                    int us = pfn.LastIndexOf('_');
                    string pkg = us > 0 ? pfn[..us] : pfn, pub = us > 0 ? pfn[(us + 1)..] : "";
                    string name = AppxDisplayName(pkg, pub) ?? (pkg.Contains('.') ? pkg[(pkg.IndexOf('.') + 1)..] : pkg);
                    list.Add(new StartupItem
                    {
                        Name = name, Command = L.F($"Microsoft Store app · {pfn}"), Where = L.T("Store app · you"),
                        Key = $"Appx|{pfn}|{task}", Match = $"appx:{pkg}|{pub}",
                        CanChange = state is 0 or 1 or 2, Enabled = state is 2 or 4,
                    });
                }
            }
        }
        catch { }
    }

    /// <summary>
    /// Apps that start through Task Scheduler at sign-in or boot (OneDrive, updaters, some launchers). Windows' own tasks
    /// under \Microsoft\ are left out; the Debloat page covers the ones worth turning off.
    /// </summary>
    static void AddTasks(List<StartupItem> list, bool admin)
    {
        try
        {
            foreach (var (path, (enabled, xml)) in AllTasks())
            {
                if (path.StartsWith(@"\Microsoft\", StringComparison.OrdinalIgnoreCase)) continue;
                if (!Regex.IsMatch(xml, "<(LogonTrigger|BootTrigger)>")) continue;
                var cmd = Regex.Match(xml, "<Command>([^<]+)</Command>");
                if (!cmd.Success) continue;
                string exe = Environment.ExpandEnvironmentVariables(WebUtility.HtmlDecode(cmd.Groups[1].Value).Trim().Trim('"'));
                string name = path[(path.LastIndexOf('\\') + 1)..];
                name = Regex.Replace(name, @"[-_ ]?S-1-5-21-[\d-]+$|[-_ ]?\{[0-9A-Fa-f-]{36}\}$", "").Trim();
                bool system = Regex.IsMatch(xml, @"<UserId>(S-1-5-18|SYSTEM|NT AUTHORITY\\SYSTEM)</UserId>", RegexOptions.IgnoreCase)
                              || Regex.IsMatch(xml, "<RunLevel>HighestAvailable</RunLevel>");
                list.Add(new StartupItem
                {
                    Name = name, Command = exe, Where = L.T("Scheduled task"), Match = exe,
                    Key = "Task|" + path, CanChange = admin || !system, Enabled = enabled,
                });
            }
        }
        catch (Exception ex) { Log.Error(ex); }
    }

    /// <summary>Best-effort target of a .lnk file (the first absolute .exe path stored in it).</summary>
    static string ShortcutTarget(string file)
    {
        try
        {
            if (!file.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)) return file;
            var bytes = File.ReadAllBytes(file);
            var text = System.Text.Encoding.Unicode.GetString(bytes) + "\0" + System.Text.Encoding.Latin1.GetString(bytes);
            var m = Regex.Match(text, @"[A-Za-z]:\\[^\0<>""|?*]+?\.exe", RegexOptions.IgnoreCase);
            return m.Success ? m.Value : file;
        }
        catch { return file; }
    }

    static bool IsEnabled(RegistryKey hive, string sub, string name)
    {
        try
        {
            using var k = hive.OpenSubKey(Approved + sub);
            if (k?.GetValue(name) is byte[] b && b.Length > 0) return (b[0] & 1) == 0;
        }
        catch { }
        return true;
    }

    public string? SetStartup(StartupItem it, bool enable)
    {
        if (it.Key.StartsWith("Task|"))
        {
            var (code, o, e) = Shell.RunFull("schtasks.exe", $"/Change /TN \"{it.Key[5..]}\" {(enable ? "/Enable" : "/Disable")}", 20000);
            if (code != 0)
                return IsAdmin ? FirstLines(o + e, 3) : L.T("Windows needs admin rights to change this one. Use 'Restart as admin' in the sidebar.");
            it.Enabled = enable;
            return null;
        }
        var parts = it.Key.Split('|', 3);
        if (parts[0] == "Appx")
        {
            try
            {
                using var tk = Registry.CurrentUser.OpenSubKey($@"{AppxTasks}\{parts[1]}\{parts[2]}", true);
                if (tk == null) return L.T("Pulse can't change this one.");
                tk.SetValue("State", enable ? 2 : 1, RegistryValueKind.DWord);   // 1 = turned off by you; the app can't turn it back on
                tk.SetValue("UserEnabledStartupOnce", 1, RegistryValueKind.DWord);
                it.Enabled = enable;
                return null;
            }
            catch (Exception ex) { return ex.Message; }
        }
        var hive = parts[0] == "HKLM" ? Registry.LocalMachine : Registry.CurrentUser;
        try
        {
            using var k = hive.CreateSubKey(Approved + parts[1], true);
            var data = new byte[12];
            data[0] = (byte)(enable ? 2 : 3);
            if (!enable) BitConverter.GetBytes(DateTime.Now.ToFileTime()).CopyTo(data, 4);
            k.SetValue(parts[2], data, RegistryValueKind.Binary);
            it.Enabled = enable;
            return null;
        }
        catch (UnauthorizedAccessException) { return L.T("Windows needs admin rights to change this one. Use 'Restart as admin' in the sidebar."); }
        catch (Exception ex) { return ex.Message; }
    }

    public bool StartsWithSystem
    {
        get
        {
            try { return Registry.CurrentUser.OpenSubKey(RunKey)?.GetValue("Pulse") != null; }
            catch { return false; }
        }
    }

    public string? SetStartsWithSystem(bool on)
    {
        try
        {
            using var k = Registry.CurrentUser.CreateSubKey(RunKey, true);
            if (on) k.SetValue("Pulse", $"\"{SelfExe.Path}\" --minimized");
            else k.DeleteValue("Pulse", false);
            return null;
        }
        catch (Exception ex) { return ex.Message; }
    }

    public static string? ExePath(string cmd)
    {
        cmd = Environment.ExpandEnvironmentVariables(cmd.Trim());
        if (cmd.StartsWith('"'))
        {
            int e = cmd.IndexOf('"', 1);
            return e > 1 ? cmd[1..e] : null;
        }
        int i = cmd.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
        return i > 0 ? cmd[..(i + 4)] : cmd;
    }

    // ------------------------------------------------------------------ installed apps

    const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
    const string UninstallKey32 = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";

    static readonly string[] SharedRoots =
    {
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
    };

    public List<InstalledApp> InstalledApps()
    {
        var apps = new List<InstalledApp>();
        apps.AddRange(FromRegistry(Registry.LocalMachine, UninstallKey));
        apps.AddRange(FromRegistry(Registry.LocalMachine, UninstallKey32));
        apps.AddRange(FromRegistry(Registry.CurrentUser, UninstallKey));
        var steam = Common.SteamGames(SteamRoot());
        var epic = EpicGames();
        var gameFolders = new HashSet<string>(steam.Concat(epic).Where(a => a.Folder != null).Select(a => a.Folder!.TrimEnd('\\')), StringComparer.OrdinalIgnoreCase);
        var result = new List<InstalledApp>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in apps)
        {
            if (a.Folder != null && gameFolders.Contains(a.Folder.TrimEnd('\\'))) continue;
            if (!seen.Add(a.Name + "|" + a.Version)) continue;
            result.Add(a);
        }
        result.AddRange(steam);
        result.AddRange(epic);
        return result;
    }

    static string? SteamRoot()
    {
        try { return (Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam")?.GetValue("SteamPath") as string)?.Replace('/', '\\'); }
        catch { return null; }
    }

    static List<InstalledApp> FromRegistry(RegistryKey hive, string path)
    {
        var list = new List<InstalledApp>();
        try
        {
            using var root = hive.OpenSubKey(path);
            if (root == null) return list;
            foreach (var keyName in root.GetSubKeyNames())
            {
                if (keyName.StartsWith("Steam App ", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    using var k = root.OpenSubKey(keyName);
                    if (k?.GetValue("DisplayName") is not string name || string.IsNullOrWhiteSpace(name)) continue;
                    if (k.GetValue("SystemComponent") is int sc && sc == 1) continue;
                    if (k.GetValue("ParentKeyName") != null) continue;
                    if (k.GetValue("ReleaseType") is string rt && (rt.Contains("Update") || rt.Contains("Hotfix"))) continue;
                    string? icon = (k.GetValue("DisplayIcon") as string)?.Split(',')[0].Trim('"', ' ');
                    string? uninst = k.GetValue("UninstallString") as string;
                    string? folder = (k.GetValue("InstallLocation") as string)?.Trim('"', ' ');
                    if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder) || IsSharedRoot(folder))
                        folder = GuessFolder(icon) ?? GuessFolder(ExePath(uninst ?? ""));
                    DateTime? date = null;
                    if (k.GetValue("InstallDate") is string ds && DateTime.TryParseExact(ds, "yyyyMMdd", null, System.Globalization.DateTimeStyles.None, out var dt)) date = dt;
                    bool iconOk = icon != null && (icon.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || icon.EndsWith(".ico", StringComparison.OrdinalIgnoreCase));
                    list.Add(new InstalledApp
                    {
                        Name = name.Trim(),
                        Publisher = (k.GetValue("Publisher") as string ?? "").Trim(),
                        Version = k.GetValue("DisplayVersion") as string ?? "",
                        Source = "App",
                        Folder = folder,
                        IconPath = iconOk ? icon : null,
                        UninstallCommand = uninst,
                        Installed = date,
                        Size = (k.GetValue("EstimatedSize") is int es ? es : 0) * 1024L,
                    });
                }
                catch { }
            }
        }
        catch { }
        return list;
    }

    static bool IsSharedRoot(string folder)
    {
        try
        {
            var f = Path.GetFullPath(folder).TrimEnd('\\');
            if (f.Length <= 3) return true;
            if (f.StartsWith(WinDir, StringComparison.OrdinalIgnoreCase)) return true;
            if (f.Equals(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), StringComparison.OrdinalIgnoreCase)) return true;
            return SharedRoots.Any(r => r.Length > 0 && f.Equals(r.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
        }
        catch { return true; }
    }

    static string? GuessFolder(string? exe)
    {
        if (string.IsNullOrWhiteSpace(exe)) return null;
        try
        {
            var dir = Path.GetDirectoryName(Environment.ExpandEnvironmentVariables(exe));
            if (dir == null || !Directory.Exists(dir)) return null;
            if (dir.StartsWith(WinDir, StringComparison.OrdinalIgnoreCase)) return null;
            if (dir.Contains(@"\Package Cache\", StringComparison.OrdinalIgnoreCase) || dir.Contains(@"\Installer", StringComparison.OrdinalIgnoreCase)) return null;
            foreach (var r in SharedRoots.OrderByDescending(r => r.Length))
            {
                if (string.IsNullOrEmpty(r) || !dir.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase)) continue;
                return Path.Combine(r, dir[(r.Length + 1)..].Split('\\')[0]);
            }
            return Path.GetPathRoot(dir)?.Length == dir.Length ? null : dir;
        }
        catch { return null; }
    }

    static List<InstalledApp> EpicGames()
    {
        var list = new List<InstalledApp>();
        try
        {
            var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Epic\EpicGamesLauncher\Data\Manifests");
            if (!Directory.Exists(dir)) return list;
            foreach (var f in Directory.GetFiles(dir, "*.item"))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(f));
                    var r = doc.RootElement;
                    string name = r.TryGetProperty("DisplayName", out var n) ? n.GetString() ?? "" : "";
                    string folder = r.TryGetProperty("InstallLocation", out var l) ? l.GetString() ?? "" : "";
                    long size = r.TryGetProperty("InstallSize", out var s) && s.TryGetInt64(out var sz) ? sz : 0;
                    string exe = r.TryGetProperty("LaunchExecutable", out var e) ? e.GetString() ?? "" : "";
                    if (name.Length == 0) continue;
                    list.Add(new InstalledApp
                    {
                        Name = name, Publisher = "Epic Games", Source = "Epic", Folder = Directory.Exists(folder) ? folder : null, Size = size,
                        IconPath = folder.Length > 0 && exe.Length > 0 ? Path.Combine(folder, exe) : null,
                    });
                }
                catch { }
            }
        }
        catch { }
        return list;
    }

    public string? Uninstall(InstalledApp a, out string? clipboard)
    {
        clipboard = null;
        try
        {
            if (a.Source == "Steam" && a.Id != null) { Shell.Start($"steam://uninstall/{a.Id}"); return null; }
            if (a.Source == "Epic") return L.T("Epic games are uninstalled from the Epic Games Launcher (Library → ⋯ → Uninstall).");
            var cmd = a.UninstallCommand;
            if (string.IsNullOrWhiteSpace(cmd)) return L.T("This app didn't register an uninstaller. Use Windows Settings → Apps.");
            var msi = Regex.Match(cmd, @"msiexec(\.exe)?\s+/[IX]\s*(\{[0-9A-Fa-f-]+\})", RegexOptions.IgnoreCase);
            if (msi.Success) { Shell.Start("msiexec.exe", $"/x {msi.Groups[2].Value}"); return null; }
            Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{cmd}\"") { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden })?.Dispose();
            return null;
        }
        catch (Exception ex) { return ex.Message; }
    }

    // ------------------------------------------------------------------ cleanup

    public List<CleanupItem> CleanupItems()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string localLow = Path.Combine(Path.GetDirectoryName(local)!, "LocalLow");
        string user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string Chromium(string vendor) => Path.Combine(local, vendor, @"User Data\Default\Cache");
        return new List<CleanupItem>
        {
            new() { Name = L.T("Recycle Bin"), Description = L.T("Files you've deleted but not emptied yet."), IsTrash = true },
            new() { Name = L.T("Your temp files"), Description = L.T("Leftovers apps were supposed to delete. Files still in use are skipped."), Paths = new[] { Path.GetTempPath() } },
            new() { Name = L.T("Windows temp files"), Description = L.T("System temp folder."), Paths = new[] { Path.Combine(WinDir, "Temp") }, NeedsAdmin = true, AdminTag = L.T("needs admin") },
            new() { Name = L.T("Shader caches (DirectX + NVIDIA)"), Description = L.T("Rebuilt automatically. Games may stutter briefly the first time you play after cleaning."),
                    Paths = new[] { Path.Combine(local, "D3DSCache"), Path.Combine(local, @"NVIDIA\DXCache"), Path.Combine(local, @"NVIDIA\GLCache"), Path.Combine(localLow, @"NVIDIA\PerDriverVersion\DXCache") } },
            new() { Name = L.T("Crash dumps"), Description = L.T("Memory dumps saved when apps or Windows crashed."), Paths = new[] { Path.Combine(local, "CrashDumps"), Path.Combine(WinDir, "Minidump") } },
            new() { Name = L.T("Windows Update downloads"), Description = L.T("Update files that are already installed."), Paths = new[] { Path.Combine(WinDir, @"SoftwareDistribution\Download") }, NeedsAdmin = true, AdminTag = L.T("needs admin") },
            new() { Name = L.T("Browser caches"), Description = L.T("Brave, Chrome and Edge caches. Close the browser first, or files in use are skipped. You stay logged in."),
                    Paths = new[] { Chromium(@"BraveSoftware\Brave-Browser"), Chromium(@"Google\Chrome"), Chromium(@"Microsoft\Edge") } },
            new() { Name = L.T("Discord cache"), Description = L.T("Cached images and videos. Discord re-downloads what it needs. Close Discord first."),
                    Paths = new[] { Path.Combine(roaming, @"discord\Cache"), Path.Combine(roaming, @"discord\Code Cache") } },
            new() { Name = L.T("Downloads folder"), Description = L.T("Not cleaned automatically. Open it and delete what you don't need."), Paths = new[] { Path.Combine(user, "Downloads") }, CanClean = false },
            new() { Name = L.T("Old Windows install (Windows.old)"), Description = L.T("Left behind after a big Windows update. Remove it with Windows' own Disk Cleanup → 'Previous Windows installations'."),
                    Paths = new[] { Path.Combine(Path.GetPathRoot(WinDir)!, "Windows.old") }, CanClean = false },
        };
    }

    public long Measure(CleanupItem item)
    {
        if (item.IsTrash)
        {
            var info = new Win.SHQUERYRBINFO { cbSize = sizeof(Win.SHQUERYRBINFO) };
            return Win.SHQueryRecycleBinW(null, ref info) == 0 ? info.i64Size : 0;
        }
        return item.Paths.Sum(p => StorageScanner.FolderSize(p));
    }

    public long Clean(CleanupItem item)
    {
        if (item.IsTrash)
        {
            long before = Measure(item);
            Win.SHEmptyRecycleBinW(IntPtr.Zero, null, 0x1 | 0x2 | 0x4);
            return before;
        }
        return StorageScanner.DeleteContents(item.Paths);
    }

    // ------------------------------------------------------------------ power plans

    public List<PowerPlan> PowerPlans()
    {
        var list = new List<PowerPlan>();
        var (_, output) = Shell.Run("powercfg", "/list");
        foreach (Match m in Regex.Matches(output, @"([0-9a-fA-F]{8}-[0-9a-fA-F-]{27})\s+\((.+?)\)\s*(\*)?"))
            list.Add(new PowerPlan(m.Groups[1].Value, m.Groups[2].Value.Trim(), m.Groups[3].Success));
        return list;
    }

    public string? SetPowerPlan(PowerPlan p) => Shell.Run("powercfg", "/setactive " + p.Id).Code == 0 ? null : "Windows didn't accept that power plan.";

    public string? AddPerformancePlan() =>
        Shell.Run("powercfg", "-duplicatescheme 8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c").Code == 0 ? null : "Windows didn't allow adding the plan.";

    // ------------------------------------------------------------------ drives & shell

    public List<DriveRow> Drives() =>
        DriveInfo.GetDrives()
            .Where(d => d.IsReady && (d.DriveType == DriveType.Fixed || d.DriveType == DriveType.Removable))
            .Select(d => new DriveRow
            {
                Root = d.Name,
                Label = d.VolumeLabel.Length > 0 ? $"{d.VolumeLabel} ({d.Name.TrimEnd('\\')})" : DriveLabel(d.Name.TrimEnd('\\')),
                Total = d.TotalSize,
                Free = d.AvailableFreeSpace,
            })
            .ToList();

    static string DriveLabel(string letter) => L.F($"Drive {letter}");

    public HashSet<string> ScanExclusions(string root) => new();

    public string? RestartAsAdmin()
    {
        var exe = SelfExe.Path;
        if (exe == null || !File.Exists(exe)) return L.T("Couldn't find where Pulse is running from.");
        try
        {
            Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, Verb = "runas", WorkingDirectory = Path.GetDirectoryName(exe) })?.Dispose();
            return null;
        }
        catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223) { return ""; }   // the user said no
        catch (Exception ex)
        {
            Log.Error(ex);
            return ex.Message;
        }
    }

    public void OpenFolder(string path) => Shell.Start("explorer.exe", $"\"{path}\"");
    public void RevealFile(string path) => Shell.Start("explorer.exe", $"/select,\"{path}\"");
    public void OpenUrl(string url) => Shell.Start(url);
}
