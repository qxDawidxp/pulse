using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace PCPulse;

public sealed class ProcInfo
{
    public int Pid, ParentPid, Threads, Handles, Session;
    public string Exe = "", Display = "";
    public string? Path;
    public double Cpu, Gpu, GpuEncode, HardFaults, IoBytes;
    public long PrivateWs, WorkingSet, Commit, Vram, CreateTime;
    public bool IsWindows;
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
    public ulong RamTotal, RamAvail, CommitUsed, CommitLimit;
    public double PagesIn, NonPagedPool;
    public double DiskActive, DiskBytes;
    public double NetRx, NetTx;
    public double Gpu, Gpu3D, GpuEncode;
    public long VramUsedPdh;
    public NvInfo? Nv;
    public PingStats Ping = new();
    public List<ProcInfo> Procs = new();
    public int ProcessCount, ThreadCount, HandleCount;
    public TimeSpan Uptime;
    public double RamUsedPct => RamTotal == 0 ? 0 : 100.0 * (RamTotal - RamAvail) / RamTotal;
}

/// <summary>All processes that share one .exe, e.g. the 17 "claude.exe" processes.</summary>
public sealed class AppGroup
{
    public string Exe { get; set; } = "";
    public string Display { get; set; } = "";
    public string? Path { get; set; }
    public List<int> Pids { get; } = new();
    public double Cpu { get; set; }
    public long Mem { get; set; }
    public long Commit { get; set; }
    public double Gpu { get; set; }
    public double GpuEnc { get; set; }
    public long Vram { get; set; }
    public double Faults { get; set; }
    public double Io { get; set; }
    public long Handles { get; set; }
    public bool IsWindows { get; set; }
    public ImageSource? Icon { get; set; }

    public string CpuText => $"{Cpu:0}% CPU";
    public string MemText => Fmt.Bytes(Mem);
    public string GpuText => Gpu >= 1 ? $"{Gpu:0}% GPU" : "";
    public double Score => Mem / Fmt.GB * 10 + Cpu + Gpu;

    public static List<AppGroup> Build(Snapshot s)
    {
        var d = new Dictionary<string, AppGroup>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in s.Procs)
        {
            if (!d.TryGetValue(p.Exe, out var g))
            {
                g = new AppGroup { Exe = p.Exe, Display = p.Display, Path = p.Path, IsWindows = p.IsWindows };
                d[p.Exe] = g;
            }
            if (g.Path == null && p.Path != null) { g.Path = p.Path; g.Display = p.Display; g.IsWindows = p.IsWindows; }
            g.Pids.Add(p.Pid);
            g.Cpu += p.Cpu;
            g.Mem += p.PrivateWs;
            g.Commit += p.Commit;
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

public sealed class ProcRow : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    void N(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));

    public string Key { get; init; } = "";
    public List<int> Pids { get; private set; } = new();
    public string Exe { get; private set; } = "";
    public string? Path { get; private set; }
    public bool IsWindows { get; private set; }

    string _name = "";
    public string Name { get => _name; private set { if (_name != value) { _name = value; N(nameof(Name)); } } }
    string _sub = "";
    public string Sub { get => _sub; private set { if (_sub != value) { _sub = value; N(nameof(Sub)); } } }
    string _kind = "";
    public string Kind { get => _kind; private set { if (_kind != value) { _kind = value; N(nameof(Kind)); } } }
    ImageSource? _icon;
    public ImageSource? Icon { get => _icon; set { if (_icon != value) { _icon = value; N(nameof(Icon)); } } }

    double _cpu;
    public double Cpu { get => _cpu; private set { if (Math.Abs(_cpu - value) < 0.05) return; _cpu = value; N(nameof(Cpu)); N(nameof(CpuText)); N(nameof(CpuHeat)); } }
    public string CpuText => $"{_cpu:0.0}%";
    public Brush CpuHeat => Theme.Heat(_cpu, 3, 12, 35);

    long _mem;
    public long Mem { get => _mem; private set { if (Math.Abs(_mem - value) < 256 * 1024) return; _mem = value; N(nameof(Mem)); N(nameof(MemText)); N(nameof(MemHeat)); } }
    public string MemText => Fmt.Bytes(_mem);
    public Brush MemHeat => Theme.Heat(_mem / Fmt.MB, 300, 1024, 2048);

    double _gpu;
    public double Gpu { get => _gpu; private set { if (Math.Abs(_gpu - value) < 0.2) return; _gpu = value; N(nameof(Gpu)); N(nameof(GpuText)); N(nameof(GpuHeat)); } }
    public string GpuText => _gpu < 0.5 ? "" : $"{_gpu:0}%";
    public Brush GpuHeat => Theme.Heat(_gpu, 5, 20, 50);

    long _vram;
    public long Vram { get => _vram; private set { if (Math.Abs(_vram - value) < 512 * 1024) return; _vram = value; N(nameof(Vram)); N(nameof(VramText)); } }
    public string VramText => _vram < Fmt.MB ? "" : Fmt.Bytes(_vram);

    double _disk;
    public double Disk { get => _disk; private set { if (Math.Abs(_disk - value) < 512) return; _disk = value; N(nameof(Disk)); N(nameof(DiskText)); N(nameof(DiskHeat)); } }
    public string DiskText => _disk < 1024 ? "" : Fmt.Rate(_disk);
    public Brush DiskHeat => Theme.Heat(_disk / Fmt.MB, 1, 10, 50);

    double _faults;
    public double Faults { get => _faults; private set { if (Math.Abs(_faults - value) < 0.5) return; _faults = value; N(nameof(Faults)); N(nameof(FaultsText)); N(nameof(FaultsHeat)); } }
    public string FaultsText => _faults < 1 ? "" : $"{_faults:0}/s";
    public Brush FaultsHeat => Theme.Heat(_faults, 10, 50, 200);

    public void From(AppGroup g)
    {
        Pids = g.Pids; Exe = g.Exe; Path = g.Path; IsWindows = g.IsWindows;
        Name = g.Display;
        Sub = g.Pids.Count > 1 ? $"{g.Pids.Count} processes" : "";
        Kind = g.IsWindows ? "Windows" : "App";
        Cpu = g.Cpu; Mem = g.Mem; Gpu = g.Gpu; Vram = g.Vram; Disk = g.Io; Faults = g.Faults;
        if (Icon == null && Path != null) Icon = IconCache.Get(Path);
    }

    public void From(ProcInfo p)
    {
        Pids = new List<int> { p.Pid }; Exe = p.Exe; Path = p.Path; IsWindows = p.IsWindows;
        Name = p.Display;
        Sub = $"{p.Exe} · PID {p.Pid}";
        Kind = p.IsWindows ? "Windows" : "App";
        Cpu = p.Cpu; Mem = p.PrivateWs; Gpu = p.Gpu; Vram = p.Vram; Disk = p.IoBytes; Faults = p.HardFaults;
        if (Icon == null && Path != null) Icon = IconCache.Get(Path);
    }
}

public sealed class BoostItem : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    void N(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));

    public string Exe { get; init; } = "";
    public string Name { get; set; } = "";
    public ImageSource? Icon { get; set; }
    public string Note { get; init; } = "";
    public Visibility NoteVisibility => Note.Length > 0 ? Visibility.Visible : Visibility.Collapsed;

    long _mem; double _cpu; int _count;
    public long Mem => _mem;
    public string InfoText => $"{Fmt.Bytes(_mem)}   ·   {_cpu:0}% CPU" + (_count > 1 ? $"   ·   {_count} processes" : "");

    public void Set(AppGroup g)
    {
        if (_mem == g.Mem && Math.Abs(_cpu - g.Cpu) < 0.5 && _count == g.Pids.Count) return;
        _mem = g.Mem; _cpu = g.Cpu; _count = g.Pids.Count;
        N(nameof(InfoText)); N(nameof(Mem));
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

    public Brush SeverityBrush => Severity switch
    {
        Sev.Critical => Theme.Red,
        Sev.Warning => Theme.Amber,
        Sev.Info => Theme.Blue,
        _ => Theme.Green,
    };
    public string SeverityLabel => Severity switch
    {
        Sev.Critical => "PROBLEM",
        Sev.Warning => "CHECK",
        Sev.Info => "INFO",
        _ => "OK",
    };
    public Visibility ActionVisibility => ActionKey == null ? Visibility.Collapsed : Visibility.Visible;
}

public static class Theme
{
    static SolidColorBrush B(string hex)
    {
        var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        b.Freeze();
        return b;
    }

    // Names kept from the first theme; colours now follow the bronze/bone artwork.
    public static readonly SolidColorBrush Blue = B("#C2AE8E"),   // bone (CPU, info)
        Purple = B("#A98BBF"),                                     // amethyst (RAM)
        Green = B("#8FB573"),                                      // sage (GPU, good)
        Amber = B("#D9A441"),                                      // bronze (disk, warnings)
        Teal = B("#82A5B8"),                                       // steel (network)
        Pink = B("#ECE6DA"),                                       // bone white (ping)
        Red = B("#C8463E"),                                        // crimson (problems)
        Sub = B("#9A9084");

    public static readonly SolidColorBrush Heat0 = Brushes.Transparent, Heat1 = B("#26C2AE8E"), Heat2 = B("#44D9A441"), Heat3 = B("#66C8463E");

    public static readonly SolidColorBrush BadBg = B("#33280C0A"), BadLine = B("#77C8463E"),
        WarnBg = B("#33291E08"), WarnLine = B("#66D9A441"), GoodBg = B("#33152010"), GoodLine = B("#558FB573");

    public static Brush Heat(double v, double a, double b, double c) => v >= c ? Heat3 : v >= b ? Heat2 : v >= a ? Heat1 : Heat0;
}

public static class Fmt
{
    public const double KB = 1024, MB = KB * 1024, GB = MB * 1024;

    public static string Bytes(double b) =>
        b >= GB * 0.95 ? $"{b / GB:0.0} GB" :
        b >= MB ? $"{b / MB:0} MB" :
        b >= KB ? $"{b / KB:0} KB" : $"{b:0} B";

    public static string Rate(double b) => b < 1 ? "0 B/s" : Bytes(b) + "/s";

    public static string Uptime(TimeSpan t) =>
        t.TotalDays >= 1 ? $"{(int)t.TotalDays}d {t.Hours}h" : $"{t.Hours}h {t.Minutes}m";
}

public static class IconCache
{
    static readonly Dictionary<string, ImageSource?> Cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Must be called on the UI thread.</summary>
    public static ImageSource? Get(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        if (Cache.TryGetValue(path, out var img)) return img;
        img = null;
        try
        {
            var info = new Native.SHFILEINFO();
            var r = Native.SHGetFileInfo(path, 0, ref info, (uint)Marshal.SizeOf<Native.SHFILEINFO>(), Native.SHGFI_ICON | Native.SHGFI_LARGEICON);
            if (r != IntPtr.Zero && info.hIcon != IntPtr.Zero)
            {
                var bs = Imaging.CreateBitmapSourceFromHIcon(info.hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
                bs.Freeze();
                img = bs;
                Native.DestroyIcon(info.hIcon);
            }
        }
        catch { }
        Cache[path] = img;
        return img;
    }
}

public sealed class Settings
{
    public List<string> BoostApps { get; set; } = new();
    public string? GameExe { get; set; }
    public string PingHost { get; set; } = "1.1.1.1";
    public double? OverlayLeft { get; set; }
    public double? OverlayTop { get; set; }

    static string FilePath => System.IO.Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PCPulse", "settings.json");

    public static Settings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize<Settings>(File.ReadAllText(FilePath)) ?? new Settings();
        }
        catch { }
        return new Settings();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(FilePath)!);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, new JsonSerializerOptions { WriteIndented = true }));
        }
        catch { }
    }
}
