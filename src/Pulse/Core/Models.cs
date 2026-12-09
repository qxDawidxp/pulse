using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Immutable;

namespace Pulse;

public sealed class ProcInfo
{
    public int Pid, ParentPid, Threads, Handles;
    public string Exe = "", Display = "";
    public string? Path;
    public double Cpu, Gpu, GpuEncode, HardFaults, IoBytes;
    public long PrivateWs, WorkingSet, Commit, Vram, StartTicks;
    public bool IsSystem;
}

public sealed class NvInfo
{
    public string Name = "";
    public uint TempC, FanPct, ClockMHz, Util;
    public double PowerW;
    public ulong VramTotal, VramUsed, Throttle;
    public bool HasFan;
}

public sealed class PingStats
{
    public double Avg, Jitter, LossPct, Last = -1;
    public int Count;
    public string Host = "";
}

public sealed class Snapshot
{
    public DateTime Time;
    public double Cpu, CpuPerf, CpuGHz;
    public double? CpuTempC;
    public ulong RamTotal, RamAvail, CommitUsed, CommitLimit;
    public double PagesIn, KernelMem;
    /// <summary>Kernel paged pool (resident) and driver/system code in RAM, in bytes (Windows). Linux puts all kernel memory in KernelMem.</summary>
    public double KernelPaged, DriverMem;
    /// <summary>CPU spent on hardware interrupts and DPCs (Windows), percent of the whole CPU. Not charged to any process.</summary>
    public double Interrupts;
    public double DiskActive, DiskBytes;
    public double NetRx, NetTx;
    public double Gpu, GpuEncode;
    public long VramUsed, VramTotal;
    public string GpuName = "";
    public NvInfo? Nv;
    public PingStats Ping = new();
    public List<ProcInfo> Procs = new();
    public int ProcessCount, ThreadCount, HandleCount;
    public TimeSpan Uptime;
    public double RamUsedPct => RamTotal == 0 ? 0 : 100.0 * (RamTotal - RamAvail) / RamTotal;
}

/// <summary>All processes that share one executable, e.g. the 17 "claude.exe" processes.</summary>
public sealed class AppGroup
{
    public string Exe { get; set; } = "";
    public string Display { get; set; } = "";
    public string? Path { get; set; }
    public List<int> Pids { get; } = new();
    public double Cpu { get; set; }
    public long Mem { get; set; }
    public double Gpu { get; set; }
    public double GpuEnc { get; set; }
    public long Vram { get; set; }
    public double Faults { get; set; }
    public double Io { get; set; }
    public long Handles { get; set; }
    public bool IsSystem { get; set; }
    public Bitmap? Icon { get; set; }

    public string CpuText => L.F($"{Cpu:0}% CPU");
    public string MemText => Fmt.Bytes(Mem);
    public string GpuText => Gpu >= 1 ? L.F($"{Gpu:0}% GPU") : "";
    public double Score => Mem / Fmt.GB * 10 + Cpu + Gpu;

    public static List<AppGroup> Build(Snapshot s)
    {
        var d = new Dictionary<string, AppGroup>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in s.Procs)
        {
            if (!d.TryGetValue(p.Exe, out var g))
            {
                g = new AppGroup { Exe = p.Exe, Display = p.Display, Path = p.Path, IsSystem = p.IsSystem };
                d[p.Exe] = g;
            }
            if (g.Path == null && p.Path != null) { g.Path = p.Path; g.Display = p.Display; g.IsSystem = p.IsSystem; }
            g.Pids.Add(p.Pid);
            g.Cpu += p.Cpu;
            g.Mem += p.PrivateWs;
            g.Gpu += p.Gpu;
            g.GpuEnc += p.GpuEncode;
            g.Vram += p.Vram;
            g.Faults += p.HardFaults;
            g.Io += p.IoBytes;
            g.Handles += p.Handles;
        }
        foreach (var g in d.Values) { g.Gpu = Math.Min(100, g.Gpu); g.GpuEnc = Math.Min(100, g.GpuEnc); }
        return d.Values.ToList();
    }
}

public abstract class Notifier : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void N(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}

public sealed class ProcRow : Notifier
{
    public string Key { get; init; } = "";
    public List<int> Pids { get; private set; } = new();
    public string Exe { get; private set; } = "";
    public string? Path { get; private set; }
    public bool IsSystem { get; private set; }

    string _name = "";
    public string Name { get => _name; private set { if (_name != value) { _name = value; N(nameof(Name)); } } }
    string _sub = "";
    public string Sub { get => _sub; private set { if (_sub != value) { _sub = value; N(nameof(Sub)); } } }
    string _kind = "";
    public string Kind { get => _kind; private set { if (_kind != value) { _kind = value; N(nameof(Kind)); } } }
    Bitmap? _icon;
    public Bitmap? Icon { get => _icon; set { if (_icon != value) { _icon = value; N(nameof(Icon)); } } }

    double _cpu;
    public double Cpu { get => _cpu; private set { if (Math.Abs(_cpu - value) < 0.05) return; _cpu = value; N(nameof(CpuText)); N(nameof(CpuHeat)); } }
    public string CpuText => $"{_cpu:0.0}%";
    public IBrush CpuHeat => Palette.Heat(_cpu, 3, 12, 35);

    long _mem;
    public long Mem { get => _mem; private set { if (Math.Abs(_mem - value) < 256 * 1024) return; _mem = value; N(nameof(MemText)); N(nameof(MemHeat)); } }
    public string MemText => Fmt.Bytes(_mem);
    public IBrush MemHeat => Palette.Heat(_mem / Fmt.MB, 300, 1024, 2048);

    double _gpu;
    public double Gpu { get => _gpu; private set { if (Math.Abs(_gpu - value) < 0.2) return; _gpu = value; N(nameof(GpuText)); N(nameof(GpuHeat)); } }
    public string GpuText => _gpu < 0.5 ? "" : $"{_gpu:0}%";
    public IBrush GpuHeat => Palette.Heat(_gpu, 5, 20, 50);

    long _vram;
    public long Vram { get => _vram; private set { if (Math.Abs(_vram - value) < 512 * 1024) return; _vram = value; N(nameof(VramText)); } }
    public string VramText => _vram < Fmt.MB ? "" : Fmt.Bytes(_vram);

    double _disk;
    public double Disk { get => _disk; private set { if (Math.Abs(_disk - value) < 512) return; _disk = value; N(nameof(DiskText)); N(nameof(DiskHeat)); } }
    public string DiskText => _disk < 1024 ? "" : Fmt.Rate(_disk);
    public IBrush DiskHeat => Palette.Heat(_disk / Fmt.MB, 1, 10, 50);

    double _faults;
    public double Faults { get => _faults; private set { if (Math.Abs(_faults - value) < 0.5) return; _faults = value; N(nameof(FaultsText)); N(nameof(FaultsHeat)); } }
    public string FaultsText => _faults < 1 ? "" : $"{_faults:0}/s";
    public IBrush FaultsHeat => Palette.Heat(_faults, 10, 50, 200);

    public void From(AppGroup g)
    {
        Pids = g.Pids; Exe = g.Exe; Path = g.Path; IsSystem = g.IsSystem;
        Name = g.Display;
        Sub = g.Pids.Count > 1 ? Plural(g.Pids.Count) : "";
        Kind = g.IsSystem ? L.T("System") : L.T("App");
        Cpu = g.Cpu; Mem = g.Mem; Gpu = g.Gpu; Vram = g.Vram; Disk = g.Io; Faults = g.Faults;
        Smooth(g.Cpu, g.Mem, g.Gpu, g.Vram, g.Io, g.Faults);
    }

    /// <summary>A row for memory or CPU that belongs to no process (kernel, shared memory, interrupts), so the list adds up.</summary>
    public void Special(string name, string sub, string explain, double cpu, long mem)
    {
        Pids = new List<int>(); Exe = ""; Path = null; IsSystem = true; IsSpecial = true; Explain = explain;
        Name = name; Sub = sub; Kind = L.T("System");
        Cpu = cpu; Mem = mem; Gpu = 0; Vram = 0; Disk = 0; Faults = 0;
        Smooth(cpu, mem, 0, 0, 0, 0);
    }

    public bool IsSpecial { get; private set; }
    public string Explain { get; private set; } = "";

    public void From(ProcInfo p)
    {
        Pids = new List<int> { p.Pid }; Exe = p.Exe; Path = p.Path; IsSystem = p.IsSystem;
        Name = p.Display;
        Sub = $"PID {p.Pid}";
        Kind = p.IsSystem ? L.T("System") : L.T("App");
        Cpu = p.Cpu; Mem = p.PrivateWs; Gpu = p.Gpu; Vram = p.Vram; Disk = p.IoBytes; Faults = p.HardFaults;
        Smooth(p.Cpu, p.PrivateWs, p.Gpu, p.Vram, p.IoBytes, p.HardFaults);
    }

    // Sorting uses smoothed values, so an app whose CPU flickers 1% ↔ 3% doesn't jump up and down the list every second.
    double _sCpu = -1, _sMem, _sGpu, _sVram, _sDisk, _sFaults;

    void Smooth(double cpu, double mem, double gpu, double vram, double disk, double faults)
    {
        if (_sCpu < 0) { _sCpu = cpu; _sMem = mem; _sGpu = gpu; _sVram = vram; _sDisk = disk; _sFaults = faults; return; }
        const double a = 0.25;
        _sCpu += a * (cpu - _sCpu); _sMem += a * (mem - _sMem); _sGpu += a * (gpu - _sGpu);
        _sVram += a * (vram - _sVram); _sDisk += a * (disk - _sDisk); _sFaults += a * (faults - _sFaults);
    }

    static string Plural(int n) => L.F($"{n} processes");

    public double SortValue(string key) => key switch
    {
        "Cpu" => _sCpu, "Mem" => _sMem, "Gpu" => _sGpu, "Vram" => _sVram, "Disk" => _sDisk, "Faults" => _sFaults, _ => 0,
    };
}

public sealed class BoostItem : Notifier
{
    public string Exe { get; init; } = "";
    public string Name { get; set; } = "";
    public Bitmap? Icon { get; set; }
    public string Note { get; init; } = "";
    public bool HasNote => Note.Length > 0;

    long _mem; double _cpu; int _count;
    public long Mem => _mem;
    public string InfoText => $"{Fmt.Bytes(_mem)}   ·   " + L.F($"{_cpu:0}% CPU") + (_count > 1 ? "   ·   " + L.F($"{_count} processes") : "");

    public void Set(AppGroup g)
    {
        if (_mem == g.Mem && Math.Abs(_cpu - g.Cpu) < 0.5 && _count == g.Pids.Count) return;
        _mem = g.Mem; _cpu = g.Cpu; _count = g.Pids.Count;
        N(nameof(InfoText));
    }

    bool _checked;
    public bool Checked { get => _checked; set { if (_checked != value) { _checked = value; N(nameof(Checked)); } } }
}

public enum Sev { Critical, Warning, Info, Good }

public sealed class Finding
{
    public Sev Severity { get; init; }
    public string Title { get; init; } = "";
    public string Detail { get; init; } = "";
    public string? ActionLabel { get; init; }
    public string? ActionKey { get; init; }
    public AppGroup? Target { get; init; }
    public StartupItem? Startup { get; set; }
    public bool HasStartup => Startup != null;

    public IBrush SeverityBrush => Severity switch
    {
        Sev.Critical => Palette.Red,
        Sev.Warning => Palette.Amber,
        Sev.Info => Palette.Bone,
        _ => Palette.Green,
    };
    public string SeverityLabel => Severity switch
    {
        Sev.Critical => L.T("PROBLEM"),
        Sev.Warning => L.T("CHECK"),
        Sev.Info => L.T("INFO"),
        _ => L.T("OK"),
    };
    public bool HasAction => ActionKey != null;
}

public static class Palette
{
    static ImmutableSolidColorBrush B(string hex) => new(Color.Parse(hex));

    public static readonly IBrush Bone = B("#C2AE8E"), Violet = B("#A98BBF"), Green = B("#8FB573"), Amber = B("#D9A441"),
        Steel = B("#82A5B8"), White = B("#ECE6DA"), Red = B("#C8463E"), Sub = B("#9A9084"), Transparent = Brushes.Transparent;

    public static readonly IBrush Heat1 = B("#26C2AE8E"), Heat2 = B("#44D9A441"), Heat3 = B("#66C8463E");

    public static readonly IBrush BadBg = B("#40280C0A"), BadLine = B("#88C8463E"),
        WarnBg = B("#40291E08"), WarnLine = B("#77D9A441"), GoodBg = B("#40152010"), GoodLine = B("#668FB573");

    public static IBrush Heat(double v, double a, double b, double c) => v >= c ? Heat3 : v >= b ? Heat2 : v >= a ? Heat1 : Transparent;
}

public static class Fmt
{
    public const double KB = 1024, MB = KB * 1024, GB = MB * 1024;

    public static string Bytes(double b) =>
        b >= GB * 0.95 ? $"{b / GB:0.0} GB" :
        b >= MB ? $"{b / MB:0} MB" :
        b >= KB ? $"{b / KB:0} KB" : $"{b:0} B";

    public static string Rate(double b) => b < 1 ? "0 B/s" : Bytes(b) + "/s";

    public static string Span(TimeSpan t) =>
        t.TotalDays >= 1 ? $"{(int)t.TotalDays}d {t.Hours}h" :
        t.TotalHours >= 1 ? $"{t.Hours}h {t.Minutes}m" :
        t.TotalMinutes >= 1 ? $"{t.Minutes}m {t.Seconds}s" : $"{t.Seconds}s";
}

public sealed class Settings
{
    public List<string> BoostApps { get; set; } = new();
    public string? GameExe { get; set; }
    public string PingHost { get; set; } = "1.1.1.1";
    public double? OverlayX { get; set; }
    public double? OverlayY { get; set; }
    public int RefreshMs { get; set; } = 1000;
    /// <summary>"auto" (system language), "en", "pl", "es" or "fr".</summary>
    public string Language { get; set; } = "auto";
    public bool CloseToTray { get; set; }
    /// <summary>RAM cleaner areas; null = each area's default.</summary>
    public List<string>? MemAreas { get; set; }
    /// <summary>Clean automatically when RAM use reaches this percent (0 = off).</summary>
    public int MemAutoPercent { get; set; }
    /// <summary>Clean automatically every N minutes (0 = off).</summary>
    public int MemAutoMinutes { get; set; }
    public bool TrayRamPercent { get; set; }
    /// <summary>Startup entries the user turned off; Pulse turns them off again if the app re-enables itself.</summary>
    public List<string> BlockedStartup { get; set; } = new();
    /// <summary>Debloat items whose apps Pulse removed, so they can still be reinstalled from the Debloat page.</summary>
    public List<string> DebloatRemoved { get; set; } = new();
    /// <summary>Game sessions this PC has shared with the community stats.</summary>
    public int SharedSessions { get; set; }
    public bool AutoUpdate { get; set; } = true;
    public string? SkippedVersion { get; set; }
    public DateTime LastUpdateCheck { get; set; }
    /// <summary>null = not asked yet. Nothing is sent unless this is true.</summary>
    public bool? CommunityConsent { get; set; }
    /// <summary>Random number, not tied to the person or PC. Lets reports be counted once and deleted on request.</summary>
    public string? InstallId { get; set; }
    public List<SessionReport> PendingReports { get; set; } = new();

    static string FilePath => System.IO.Path.Combine(Log.Dir, "settings.json");

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize(File.ReadAllText(FilePath), SettingsJson.Default.Settings) ?? new Settings();
        }
        catch { }
        return new Settings();
    }

    public void Save()
    {
        try { File.WriteAllText(FilePath, JsonSerializer.Serialize(this, SettingsJson.Default.Settings)); }
        catch { }
    }
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(Settings))]
[JsonSerializable(typeof(SessionReport))]
internal partial class SettingsJson : JsonSerializerContext { }
