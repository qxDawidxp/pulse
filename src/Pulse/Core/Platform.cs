using System.Diagnostics;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Pulse;

/// <summary>Everything that differs between Windows and Linux lives behind this interface.</summary>
public interface IPlatform
{
    string Name { get; }
    bool IsAdmin { get; }
    string AdminWord { get; }               // "admin" / "root"
    string SystemWord { get; }              // "Windows" / "system"
    PingMonitor Ping { get; }

    Snapshot Sample();
    HardwareInfo Hardware(Snapshot s);
    PcSpecs Specs(Snapshot s);
    string? SetTweak(Tweak t, bool on);
    ProcDetail Details(ProcInfo p, Snapshot s);
    IReadOnlyCollection<string> Protected { get; }
    int ForegroundPid();
    Bitmap? Icon(string? path, string exe);

    List<StartupItem> Startup();
    string? SetStartup(StartupItem item, bool enable);
    bool StartsWithSystem { get; }
    string? SetStartsWithSystem(bool on);

    List<InstalledApp> InstalledApps();
    string? Uninstall(InstalledApp app, out string? clipboard);

    List<CleanupItem> CleanupItems();
    long Measure(CleanupItem item);
    long Clean(CleanupItem item);

    List<PowerPlan> PowerPlans();
    string? SetPowerPlan(PowerPlan p);
    string? AddPerformancePlan();

    /// <summary>Debloat page items with their current state (empty where the platform has none).</summary>
    List<DebloatItem> DebloatItems();
    /// <summary>Removes / turns off (clean = true) or undoes one item. Returns a problem to show, or null.</summary>
    string? ApplyDebloat(DebloatItem item, bool clean);

    List<MemArea> MemoryAreas();
    MemStats MemoryStats();
    /// <summary>Frees memory from the chosen areas. Never trims the processes in <paramref name="skip"/> (the game). Returns a problem to show, or null.</summary>
    string? CleanMemory(ICollection<string> areas, ISet<int> skip);

    List<DriveRow> Drives();
    HashSet<string> ScanExclusions(string root);

    /// <summary>Starts an elevated copy. null = it started (now quit); "" = the user said no; otherwise the problem.</summary>
    string? RestartAsAdmin();
    void OpenFolder(string path);
    void RevealFile(string path);
    void OpenUrl(string url);

    static IPlatform Create() => OperatingSystem.IsWindows() ? new WinPlatform() : new LinuxPlatform();
}

public static class Shell
{
    public static void Start(string file, string args = "")
    {
        try { Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = OperatingSystem.IsWindows() })?.Dispose(); }
        catch (Exception ex) { Log.Error(ex); }
    }

    /// <summary>Runs a command and returns its exit code and output (empty on failure).</summary>
    public static (int Code, string Output) Run(string file, string args, int timeoutMs = 8000)
    {
        try
        {
            var psi = new ProcessStartInfo(file, args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEndAsync();
            _ = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } return (-1, ""); }
            return (p.ExitCode, o.Result);
        }
        catch
        {
            return (-1, "");
        }
    }

    /// <summary>Runs a command hidden and returns exit code, output and error output (code -1 on failure or timeout).</summary>
    public static (int Code, string Output, string Error) RunFull(string file, string args, int timeoutMs = 8000)
    {
        try
        {
            var psi = new ProcessStartInfo(file, args)
            {
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi)!;
            var o = p.StandardOutput.ReadToEndAsync();
            var e = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(true); } catch { } return (-1, "", L.T("It took too long and was stopped.")); }
            return (p.ExitCode, o.Result, e.Result);
        }
        catch (Exception ex)
        {
            return (-1, "", ex.Message);
        }
    }

    public static (int ok, int fail, string err) Kill(IEnumerable<int> pids, bool tree = false)
    {
        int ok = 0, fail = 0;
        string err = "";
        foreach (var pid in pids.ToList())
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                p.Kill(tree);
                ok++;
            }
            catch (ArgumentException) { }
            catch (Exception ex) { fail++; err = ex.Message; }
        }
        return (ok, fail, err);
    }

    public static (int ok, int fail, string err) SetPriority(IEnumerable<int> pids, ProcessPriorityClass cls)
    {
        int ok = 0, fail = 0;
        string err = "";
        foreach (var pid in pids.ToList())
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                p.PriorityClass = cls;
                ok++;
            }
            catch (ArgumentException) { }
            catch (Exception ex) { fail++; err = ex.Message; }
        }
        return (ok, fail, err);
    }
}

// ------------------------------------------------------------------ shared records

public sealed class DetailLine
{
    public string Key { get; init; } = "";
    public string Value { get; init; } = "";
}

public sealed class DetailSection
{
    public string Header { get; init; } = "";
    public List<DetailLine> Lines { get; } = new();
    public DetailSection Add(string k, string? v)
    {
        if (!string.IsNullOrWhiteSpace(v)) Lines.Add(new DetailLine { Key = k, Value = v });
        return this;
    }
}

public sealed class ProcDetail
{
    public string Title { get; set; } = "";
    public string Subtitle { get; set; } = "";
    public string WhatIsIt { get; set; } = "";
    public string Safety { get; set; } = "";
    public IBrush SafetyBrush { get; set; } = Palette.Sub;
    public List<DetailSection> Sections { get; } = new();
    public List<string> Connections { get; } = new();
}

public sealed class StartupItem : Notifier
{
    public string Name { get; init; } = "";
    public string Command { get; init; } = "";
    public string Where { get; init; } = "";
    public string Key { get; init; } = "";      // platform-specific locator
    public string Extra { get; init; } = "";
    public string Match { get; init; } = "";    // exe path/name it starts, or "appx:Name|PublisherId" for Store apps
    public bool CanChange { get; init; }
    public Bitmap? Icon { get; set; }
    bool _enabled;
    public bool Enabled { get => _enabled; set { _enabled = value; N(nameof(Enabled)); } }

    /// <summary>True if this entry is what starts <paramref name="a"/> (same exe, same install folder, or same Store package).</summary>
    public bool Launches(AppGroup a) => Launches(a.Exe, a.Path);

    public bool Launches(string exe, string? path)
    {
        var a = (Exe: exe, Path: path);
        if (Match.Length == 0) return false;
        if (Match.StartsWith("appx:"))
        {
            var p = Match[5..].Split('|');
            return a.Path != null && p.Length == 2
                && a.Path.Contains(@"\WindowsApps\" + p[0] + "_", StringComparison.OrdinalIgnoreCase)
                && a.Path.Contains("__" + p[1], StringComparison.OrdinalIgnoreCase);
        }
        string file = System.IO.Path.GetFileName(Match);
        if (file.Equals(a.Exe, StringComparison.OrdinalIgnoreCase) || System.IO.Path.GetFileNameWithoutExtension(file).Equals(a.Exe, StringComparison.OrdinalIgnoreCase)) return true;
        if (a.Path == null || !System.IO.Path.IsPathRooted(Match)) return false;
        string? d1 = System.IO.Path.GetDirectoryName(Match), d2 = System.IO.Path.GetDirectoryName(a.Path);
        return d1 != null && d2 != null && d1.Length > 3 && d1.Equals(d2, StringComparison.OrdinalIgnoreCase)
               && !d1.Equals(Environment.SystemDirectory, StringComparison.OrdinalIgnoreCase) && d1 != "/usr/bin" && d1 != "/bin";
    }
}

public sealed class InstalledApp : Notifier
{
    public string Name { get; init; } = "";
    public string Publisher { get; init; } = "";
    public string Version { get; init; } = "";
    public string Source { get; init; } = "";          // App, Steam, Epic, Flatpak, Snap, Package
    public string? Folder { get; init; }
    public string? IconPath { get; init; }
    public string? UninstallCommand { get; init; }
    public string? Id { get; init; }
    public DateTime? Installed { get; init; }
    public Bitmap? Icon { get; set; }

    long _size;
    public long Size { get => _size; set { _size = value; N(nameof(SizeText)); } }
    bool _measured;
    public bool Measured { get => _measured; set { _measured = value; N(nameof(SizeText)); } }
    public string SizeText => _size <= 0 ? (Measured ? "–" : "…") : Fmt.Bytes(_size) + (Measured || Source != "App" ? "" : "*");
    public string InstalledText => Installed?.ToString("d MMM yyyy") ?? "";
    public string FolderText => Folder ?? "";
    public bool IsGame => Source is "Steam" or "Epic" || Name.Contains("Roblox", StringComparison.OrdinalIgnoreCase) || Name.Contains("Minecraft", StringComparison.OrdinalIgnoreCase);
}

public sealed class CleanupItem : Notifier
{
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public string[] Paths { get; init; } = Array.Empty<string>();
    public bool CanClean { get; init; } = true;
    public bool IsTrash { get; init; }
    public bool NeedsAdmin { get; init; }
    public string AdminTag { get; init; } = "";

    long _size = -1;
    public long Size { get => _size; set { _size = value; N(nameof(SizeText)); } }
    public string SizeText => _size < 0 ? L.T("measuring…") : Fmt.Bytes(_size);
}

public sealed record PowerPlan(string Id, string Name, bool Active)
{
    public override string ToString() => Name;
}

public sealed class DriveRow
{
    public string Root { get; init; } = "";
    public string Label { get; init; } = "";
    public long Total { get; init; }
    public long Free { get; init; }
    public long Used => Total - Free;
    public double UsedPct => Total == 0 ? 0 : 100.0 * Used / Total;
    public string Title => Label;
    public string PctText => $"{UsedPct:0}%";
    public string Detail => L.F($"{Fmt.Bytes(Free)} free of {Fmt.Bytes(Total)}");
    public double BarWidth => Math.Max(2, UsedPct / 100 * 230);
    public IBrush BarBrush => UsedPct >= 90 ? Palette.Red : UsedPct >= 80 ? Palette.Amber : Palette.Bone;
    public override string ToString() => Title;
}

/// <summary>One thing the RAM cleaner can empty.</summary>
public sealed class MemArea
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public bool NeedsAdmin { get; init; }
    public bool Default { get; init; }
}

public sealed class MemStats
{
    public long PhysTotal, PhysUsed;
    /// <summary>Windows: committed memory vs. the commit limit (RAM + page file). Linux: swap.</summary>
    public long CommitTotal, CommitUsed;
    public long Cache;
    /// <summary>-1 when it can't be read (Windows needs admin).</summary>
    public long Standby = -1, Modified = -1;
    public double PhysPercent => PhysTotal > 0 ? 100.0 * PhysUsed / PhysTotal : 0;
}
