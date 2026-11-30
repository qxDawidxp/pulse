using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace PCPulse;

/// <summary>Collects one full picture of the system each time Sample() is called.</summary>
internal sealed class Sampler
{
    readonly PdhQuery _q = new();
    readonly IntPtr _cCpu, _cPerf, _cPagesIn, _cNpp, _cDiskIdle, _cDiskBytes, _cNetRx, _cNetTx, _cGpuEng, _cGpuProcMem, _cGpuAdapterMem;
    readonly Nvml _nv = new();
    public readonly PingMonitor Ping = new();

    readonly Dictionary<int, RawProc> _prev = new();
    readonly Stopwatch _sw = Stopwatch.StartNew();
    TimeSpan _prevT;
    readonly double _baseMHz;
    readonly int _nCpu = Environment.ProcessorCount;
    readonly Dictionary<(int, long), string?> _paths = new();
    readonly Dictionary<string, string> _descs = new(StringComparer.OrdinalIgnoreCase);
    readonly string _winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);

    static readonly HashSet<string> KernelNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Registry", "Memory Compression", "Secure System", "smss.exe", "csrss.exe", "wininit.exe",
        "services.exe", "lsass.exe", "lsaiso.exe", "winlogon.exe", "MsMpEng.exe", "NisSrv.exe", "MpDefenderCoreService.exe",
        "dwm.exe", "fontdrvhost.exe", "audiodg.exe", "WUDFHost.exe", "svchost.exe", "SgrmBroker.exe", "MemCompression",
    };

    public Sampler()
    {
        _cCpu = _q.Add(@"\Processor Information(_Total)\% Processor Utility");
        if (_cCpu == IntPtr.Zero) _cCpu = _q.Add(@"\Processor(_Total)\% Processor Time");
        _cPerf = _q.Add(@"\Processor Information(_Total)\% Processor Performance");
        _cPagesIn = _q.Add(@"\Memory\Pages Input/sec");
        _cNpp = _q.Add(@"\Memory\Pool Nonpaged Bytes");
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

        s.Cpu = Math.Clamp(PdhQuery.Value(_cCpu), 0, 100);
        s.CpuPerf = PdhQuery.Value(_cPerf);
        s.CpuGHz = _baseMHz * s.CpuPerf / 100 / 1000;

        var m = new Native.MEMORYSTATUSEX();
        Native.GlobalMemoryStatusEx(m);
        s.RamTotal = m.ullTotalPhys;
        s.RamAvail = m.ullAvailPhys;
        s.CommitLimit = m.ullTotalPageFile;
        s.CommitUsed = m.ullTotalPageFile - m.ullAvailPageFile;
        s.PagesIn = PdhQuery.Value(_cPagesIn);
        s.NonPagedPool = PdhQuery.Value(_cNpp, true);

        s.DiskActive = Math.Clamp(100 - PdhQuery.Value(_cDiskIdle), 0, 100);
        s.DiskBytes = PdhQuery.Value(_cDiskBytes);
        s.NetRx = PdhQuery.Array(_cNetRx).Sum(x => x.Value);
        s.NetTx = PdhQuery.Array(_cNetTx).Sum(x => x.Value);

        // ---- GPU: per engine, per process ----
        var engTotal = new Dictionary<string, double>();
        var engType = new Dictionary<string, string>();
        var procEng = new Dictionary<int, Dictionary<string, double>>();
        var procEnc = new Dictionary<int, double>();
        foreach (var (name, v) in PdhQuery.Array(_cGpuEng))
        {
            if (!TryPid(name, out int pid)) continue;
            int li = name.IndexOf("_luid_", StringComparison.Ordinal);
            int ti = name.IndexOf("_engtype_", StringComparison.Ordinal);
            if (li < 0 || ti < li) continue;
            string key = name.Substring(li, ti - li);
            string type = name.Substring(ti + 9);
            engTotal[key] = engTotal.GetValueOrDefault(key) + v;
            engType[key] = type;
            if (!procEng.TryGetValue(pid, out var d)) procEng[pid] = d = new Dictionary<string, double>();
            d[key] = d.GetValueOrDefault(key) + v;
            if (type.Contains("Encode", StringComparison.OrdinalIgnoreCase)) procEnc[pid] = procEnc.GetValueOrDefault(pid) + v;
        }
        if (engTotal.Count > 0)
        {
            s.Gpu = Math.Min(100, engTotal.Values.Max());
            s.Gpu3D = Math.Min(100, engTotal.Where(e => engType[e.Key] == "3D").Select(e => e.Value).DefaultIfEmpty(0).Max());
            s.GpuEncode = Math.Min(100, engTotal.Where(e => engType[e.Key].Contains("Encode", StringComparison.OrdinalIgnoreCase)).Select(e => e.Value).DefaultIfEmpty(0).Max());
        }
        var procVram = new Dictionary<int, long>();
        foreach (var (name, v) in PdhQuery.Array(_cGpuProcMem, true))
            if (TryPid(name, out int pid)) procVram[pid] = procVram.GetValueOrDefault(pid) + (long)v;
        s.VramUsedPdh = (long)PdhQuery.Array(_cGpuAdapterMem, true).Select(x => x.Value).DefaultIfEmpty(0).Max();

        // ---- Processes ----
        var now = _sw.Elapsed;
        double dt = Math.Max(0.05, (now - _prevT).TotalSeconds);
        _prevT = now;
        var raws = ProcessSnapshot.Read();
        var alive = new HashSet<(int, long)>();
        foreach (var r in raws)
        {
            if (r.Pid == 0) continue;
            s.ThreadCount += r.Threads;
            s.HandleCount += r.Handles;
            var key = (r.Pid, r.CreateTime);
            alive.Add(key);
            string? path = PathFor(r.Pid, r.CreateTime);
            var pi = new ProcInfo
            {
                Pid = r.Pid, ParentPid = r.ParentPid, Threads = r.Threads, Handles = r.Handles, Session = r.Session,
                Exe = r.Name, Path = path, PrivateWs = r.PrivateWs, WorkingSet = r.WorkingSet, Commit = r.Commit,
                CreateTime = r.CreateTime,
            };
            pi.Display = Describe(path, r.Name);
            pi.IsWindows = path != null
                ? path.StartsWith(_winDir, StringComparison.OrdinalIgnoreCase)
                : (r.Session == 0 || KernelNames.Contains(r.Name));
            if (KernelNames.Contains(r.Name)) pi.IsWindows = true;

            if (_prev.TryGetValue(r.Pid, out var p) && p.CreateTime == r.CreateTime)
            {
                pi.Cpu = Math.Max(0, (r.CpuTime - p.CpuTime) / (dt * 1e7 * _nCpu) * 100);
                pi.HardFaults = Math.Max(0, ((long)r.HardFaults - p.HardFaults) / dt);
                pi.IoBytes = Math.Max(0, (r.Io - p.Io) / dt);
            }
            if (procEng.TryGetValue(r.Pid, out var engs)) pi.Gpu = Math.Min(100, engs.Values.Max());
            pi.GpuEncode = procEnc.GetValueOrDefault(r.Pid);
            pi.Vram = procVram.GetValueOrDefault(r.Pid);
            s.Procs.Add(pi);
        }
        _prev.Clear();
        foreach (var r in raws) _prev[r.Pid] = r;
        foreach (var k in _paths.Keys.Where(k => !alive.Contains(k)).ToList()) _paths.Remove(k);

        s.ProcessCount = s.Procs.Count;
        s.Uptime = TimeSpan.FromMilliseconds(Native.GetTickCount64());
        s.Nv = _nv.Read();
        s.Ping = Ping.Stats();
        return s;
    }

    static bool TryPid(string instance, out int pid)
    {
        pid = 0;
        if (!instance.StartsWith("pid_", StringComparison.Ordinal)) return false;
        int us = instance.IndexOf('_', 4);
        return us > 4 && int.TryParse(instance.AsSpan(4, us - 4), out pid);
    }

    string? PathFor(int pid, long create)
    {
        var key = (pid, create);
        if (_paths.TryGetValue(key, out var path)) return path;
        path = null;
        IntPtr h = Native.OpenProcess(Native.PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (h != IntPtr.Zero)
        {
            var sb = new StringBuilder(1024);
            int size = sb.Capacity;
            if (Native.QueryFullProcessImageName(h, 0, sb, ref size)) path = sb.ToString();
            Native.CloseHandle(h);
        }
        _paths[key] = path;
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
}

/// <summary>NVIDIA driver library (ships with every NVIDIA driver) for temps, fan, power.</summary>
internal sealed class Nvml
{
    [DllImport("nvml.dll")] static extern int nvmlInit_v2();
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetName(IntPtr device, byte[] name, uint length);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetTemperature(IntPtr device, int sensor, out uint temp);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetFanSpeed(IntPtr device, out uint speed);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint milliwatts);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetClockInfo(IntPtr device, int type, out uint mhz);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out Util util);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out Mem mem);
    [DllImport("nvml.dll")] static extern int nvmlDeviceGetCurrentClocksThrottleReasons(IntPtr device, out ulong reasons);

    [StructLayout(LayoutKind.Sequential)] struct Util { public uint Gpu, Memory; }
    [StructLayout(LayoutKind.Sequential)] struct Mem { public ulong Total, Free, Used; }

    IntPtr _dev;
    bool _ok;
    string _name = "";

    public Nvml()
    {
        try
        {
            if (nvmlInit_v2() == 0 && nvmlDeviceGetHandleByIndex_v2(0, out _dev) == 0)
            {
                _ok = true;
                var buf = new byte[96];
                if (nvmlDeviceGetName(_dev, buf, (uint)buf.Length) == 0)
                    _name = Encoding.ASCII.GetString(buf).TrimEnd('\0');
            }
        }
        catch { _ok = false; }
    }

    public NvInfo? Read()
    {
        if (!_ok) return null;
        try
        {
            var n = new NvInfo { Name = _name };
            nvmlDeviceGetTemperature(_dev, 0, out n.TempC);
            n.HasFan = nvmlDeviceGetFanSpeed(_dev, out n.FanPct) == 0;
            if (nvmlDeviceGetPowerUsage(_dev, out uint mw) == 0) n.PowerW = mw / 1000.0;
            nvmlDeviceGetClockInfo(_dev, 0, out n.ClockMHz);
            if (nvmlDeviceGetUtilizationRates(_dev, out var u) == 0) n.Util = u.Gpu;
            if (nvmlDeviceGetMemoryInfo(_dev, out var mem) == 0) { n.VramTotal = mem.Total; n.VramUsed = mem.Used; }
            try { nvmlDeviceGetCurrentClocksThrottleReasons(_dev, out n.Throttle); } catch { }
            return n;
        }
        catch
        {
            _ok = false;
            return null;
        }
    }
}

/// <summary>Pings a server once a second to measure internet latency, jitter and packet loss.</summary>
public sealed class PingMonitor
{
    readonly object _lock = new();
    readonly Queue<double> _results = new();
    public string Host { get; set; } = "1.1.1.1";

    public async Task RunAsync(CancellationToken ct)
    {
        using var ping = new Ping();
        while (!ct.IsCancellationRequested)
        {
            double ms = -1;
            try
            {
                var r = await ping.SendPingAsync(Host, 1000);
                if (r.Status == IPStatus.Success) ms = r.RoundtripTime;
            }
            catch { }
            lock (_lock)
            {
                _results.Enqueue(ms);
                while (_results.Count > 30) _results.Dequeue();
            }
            try { await Task.Delay(1000, ct); } catch { break; }
        }
    }

    public PingStats Stats()
    {
        double[] r;
        lock (_lock) r = _results.ToArray();
        var s = new PingStats { Host = Host, Count = r.Length };
        if (r.Length == 0) return s;
        s.Last = r[^1];
        var ok = r.Where(x => x >= 0).ToArray();
        s.LossPct = 100.0 * (r.Length - ok.Length) / r.Length;
        if (ok.Length > 0) s.Avg = ok.Average();
        if (ok.Length > 1)
        {
            double sum = 0;
            for (int i = 1; i < ok.Length; i++) sum += Math.Abs(ok[i] - ok[i - 1]);
            s.Jitter = sum / (ok.Length - 1);
        }
        return s;
    }
}
