using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text;

namespace Pulse;

/// <summary>
/// NVIDIA's driver library (nvml.dll / libnvidia-ml.so.1). Functions are looked up by hand so this works
/// on both systems and with the native (AOT) build. If there's no NVIDIA card everything just returns null.
/// </summary>
internal sealed unsafe class Nvml
{
    [StructLayout(LayoutKind.Sequential)] struct Util { public uint Gpu, Memory; }
    [StructLayout(LayoutKind.Sequential)] struct Mem { public ulong Total, Free, Used; }
    [StructLayout(LayoutKind.Sequential)] struct ProcInfo2 { public uint Pid; public ulong UsedMem; public uint Gi, Ci; }
    [StructLayout(LayoutKind.Sequential)] struct UtilSample { public uint Pid; public ulong Ts; public uint Sm, MemU, Enc, Dec; }

    readonly delegate* unmanaged<int> _init;
    readonly delegate* unmanaged<uint, IntPtr*, int> _byIndex;
    readonly delegate* unmanaged<IntPtr, byte*, uint, int> _name;
    readonly delegate* unmanaged<IntPtr, int, uint*, int> _temp;
    readonly delegate* unmanaged<IntPtr, uint*, int> _fan;
    readonly delegate* unmanaged<IntPtr, uint*, int> _power;
    readonly delegate* unmanaged<IntPtr, int, uint*, int> _clock;
    readonly delegate* unmanaged<IntPtr, Util*, int> _util;
    readonly delegate* unmanaged<IntPtr, Mem*, int> _mem;
    readonly delegate* unmanaged<IntPtr, ulong*, int> _throttle;
    readonly delegate* unmanaged<IntPtr, uint*, ProcInfo2*, int> _gfxProcs;
    readonly delegate* unmanaged<IntPtr, uint*, ProcInfo2*, int> _cmpProcs;
    readonly delegate* unmanaged<IntPtr, UtilSample*, uint*, ulong, int> _procUtil;

    readonly IntPtr _dev;
    readonly bool _ok;
    readonly string _devName = "";
    ulong _lastTs;

    public Nvml()
    {
        try
        {
            string lib = OperatingSystem.IsWindows() ? "nvml.dll" : "libnvidia-ml.so.1";
            if (!NativeLibrary.TryLoad(lib, out var h)) return;
            IntPtr F(string n) => NativeLibrary.TryGetExport(h, n, out var p) ? p : IntPtr.Zero;
            _init = (delegate* unmanaged<int>)F("nvmlInit_v2");
            _byIndex = (delegate* unmanaged<uint, IntPtr*, int>)F("nvmlDeviceGetHandleByIndex_v2");
            _name = (delegate* unmanaged<IntPtr, byte*, uint, int>)F("nvmlDeviceGetName");
            _temp = (delegate* unmanaged<IntPtr, int, uint*, int>)F("nvmlDeviceGetTemperature");
            _fan = (delegate* unmanaged<IntPtr, uint*, int>)F("nvmlDeviceGetFanSpeed");
            _power = (delegate* unmanaged<IntPtr, uint*, int>)F("nvmlDeviceGetPowerUsage");
            _clock = (delegate* unmanaged<IntPtr, int, uint*, int>)F("nvmlDeviceGetClockInfo");
            _util = (delegate* unmanaged<IntPtr, Util*, int>)F("nvmlDeviceGetUtilizationRates");
            _mem = (delegate* unmanaged<IntPtr, Mem*, int>)F("nvmlDeviceGetMemoryInfo");
            _throttle = (delegate* unmanaged<IntPtr, ulong*, int>)F("nvmlDeviceGetCurrentClocksThrottleReasons");
            _gfxProcs = (delegate* unmanaged<IntPtr, uint*, ProcInfo2*, int>)F("nvmlDeviceGetGraphicsRunningProcesses_v3");
            _cmpProcs = (delegate* unmanaged<IntPtr, uint*, ProcInfo2*, int>)F("nvmlDeviceGetComputeRunningProcesses_v3");
            _procUtil = (delegate* unmanaged<IntPtr, UtilSample*, uint*, ulong, int>)F("nvmlDeviceGetProcessUtilization");
            if (_init == null || _byIndex == null || _init() != 0) return;
            IntPtr dev;
            if (_byIndex(0, &dev) != 0) return;
            _dev = dev;
            _ok = true;
            if (_name != null)
            {
                var buf = stackalloc byte[96];
                if (_name(_dev, buf, 96) == 0) _devName = Marshal.PtrToStringAnsi((IntPtr)buf) ?? "";
            }
        }
        catch { _ok = false; }
    }

    public bool Available => _ok;

    public NvInfo? Read()
    {
        if (!_ok) return null;
        var n = new NvInfo { Name = _devName };
        uint v;
        if (_temp != null && _temp(_dev, 0, &v) == 0) n.TempC = v;
        if (_fan != null && _fan(_dev, &v) == 0) { n.FanPct = v; n.HasFan = true; }
        if (_power != null && _power(_dev, &v) == 0) n.PowerW = v / 1000.0;
        if (_clock != null && _clock(_dev, 0, &v) == 0) n.ClockMHz = v;
        Util u;
        if (_util != null && _util(_dev, &u) == 0) n.Util = u.Gpu;
        Mem m;
        if (_mem != null && _mem(_dev, &m) == 0) { n.VramTotal = m.Total; n.VramUsed = m.Used; }
        ulong t;
        if (_throttle != null && _throttle(_dev, &t) == 0) n.Throttle = t;
        return n;
    }

    /// <summary>Per-process GPU memory (Linux; Windows reports this through performance counters instead).</summary>
    public Dictionary<int, long> ProcessMemory()
    {
        var d = new Dictionary<int, long>();
        if (!_ok) return d;
        void Collect(delegate* unmanaged<IntPtr, uint*, ProcInfo2*, int> fn)
        {
            if (fn == null) return;
            uint count = 64;
            var buf = stackalloc ProcInfo2[64];
            if (fn(_dev, &count, buf) != 0) return;
            for (int i = 0; i < count; i++)
                if (buf[i].UsedMem != ulong.MaxValue) d[(int)buf[i].Pid] = d.GetValueOrDefault((int)buf[i].Pid) + (long)buf[i].UsedMem;
        }
        Collect(_gfxProcs);
        Collect(_cmpProcs);
        return d;
    }

    /// <summary>Per-process GPU and video-encoder use in % since the last call.</summary>
    public Dictionary<int, (double Sm, double Enc)> ProcessUtil()
    {
        var d = new Dictionary<int, (double, double)>();
        if (!_ok || _procUtil == null) return d;
        uint count = 0;
        _procUtil(_dev, null, &count, _lastTs);
        if (count == 0 || count > 512) return d;
        var buf = stackalloc UtilSample[(int)count];
        if (_procUtil(_dev, buf, &count, _lastTs) != 0) return d;
        for (int i = 0; i < count; i++)
        {
            var s = buf[i];
            var cur = d.GetValueOrDefault((int)s.Pid);
            d[(int)s.Pid] = (Math.Max(cur.Item1, s.Sm), Math.Max(cur.Item2, s.Enc));
            if (s.Ts > _lastTs) _lastTs = s.Ts;
        }
        return d;
    }
}

/// <summary>Pings a server once a second to measure internet latency, jitter and packet loss.</summary>
public sealed class PingMonitor
{
    readonly object _lock = new();
    readonly Queue<double> _results = new();
    public string Host { get; set; } = "1.1.1.1";
    public volatile int IntervalMs = 1000;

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
            try { await Task.Delay(IntervalMs, ct); } catch { break; }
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
