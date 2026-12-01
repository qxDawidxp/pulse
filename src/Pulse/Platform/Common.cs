using System.Text.RegularExpressions;
using Avalonia.Media;

namespace Pulse;

/// <summary>What each platform could find out about a process, used to explain it in plain words.</summary>
public sealed class ProcFacts
{
    public string Exe = "", Display = "";
    public string? Path, Description, Company, Product, Package, PackageSummary, Parent;
    public List<string> Services = new();
    public bool IsSystem, KernelThread, InSystemFolder;
}

/// <summary>Bits shared by both platforms.</summary>
internal static class Common
{
    static readonly HashSet<string> GenericParents = new(StringComparer.OrdinalIgnoreCase)
    {
        "explorer.exe", "svchost.exe", "services.exe", "systemd", "init", "bash", "sh", "zsh", "fish", "cmd.exe", "powershell.exe",
        "pwsh.exe", "WindowsTerminal.exe", "conhost.exe", "sihost.exe", "wininit.exe", "kthreadd",
    };

    /// <summary>Fills "What is it?" and the safety verdict. Never leaves it at "unknown" if anything can be found out.</summary>
    public static void Explain(ProcDetail d, ProcFacts f)
    {
        string desc = !string.IsNullOrWhiteSpace(f.Description) ? f.Description!.TrimEnd('.') : f.Display;
        string serviceList = string.Join(", ", f.Services.Take(6)) + (f.Services.Count > 6 ? ", …" : "");
        bool inTemp = f.Path != null && Regex.IsMatch(f.Path, @"[\\/](Temp|tmp|Downloads)[\\/]", RegexOptions.IgnoreCase);

        var k = Knowledge.Lookup(f.Exe);
        if (k is { } kv)
        {
            d.WhatIsIt = L.T(kv.What) + (f.Services.Count > 0 ? " " + L.F($"Runs: {serviceList}.") : "");
            SetSafety(d, kv.S);
            return;
        }
        if (f.KernelThread)
        {
            d.WhatIsIt = L.T("Linux kernel thread: internal kernel work (drivers, memory, scheduling).");
            SetSafety(d, Knowledge.Safety.Essential);
            return;
        }
        if (inTemp)
        {
            d.WhatIsIt = L.F($"{desc} is running from a temporary or downloads folder. Installed apps rarely do this.");
            d.Safety = L.T("Not recognised. If you don't know what it is, scan it with your antivirus.");
            d.SafetyBrush = Palette.Amber;
            return;
        }
        if (f.Services.Count > 0)
        {
            if (f.InSystemFolder)
            {
                d.WhatIsIt = L.F($"Runs these system services: {serviceList}.");
                SetSafety(d, Knowledge.Safety.Essential);
            }
            else
            {
                d.WhatIsIt = f.Company != null ? L.F($"Background service from {f.Company}: {serviceList}.") : L.F($"Background service: {serviceList}.");
                d.Safety = L.T("Usually fine to end, but features that need this service stop until it starts again (often by itself).");
                d.SafetyBrush = Palette.Amber;
            }
            return;
        }
        if (f.Package != null)
        {
            d.WhatIsIt = f.PackageSummary != null ? L.F($"{f.PackageSummary} (from the {f.Package} package).") : L.F($"Part of the {f.Package} package.");
            SetSafety(d, f.IsSystem ? Knowledge.Safety.Caution : Knowledge.Safety.Safe);
            return;
        }
        if (f.InSystemFolder)
        {
            d.WhatIsIt = OperatingSystem.IsWindows() ? L.F($"{desc}. Part of Windows.") : L.F($"{desc}. Part of the system.");
            d.Safety = L.T("Part of the system. Usually best left alone; most restart by themselves if ended.");
            d.SafetyBrush = Palette.Amber;
            return;
        }
        if (f.Parent != null && !GenericParents.Contains(f.Parent) && f.Description == null)
        {
            d.WhatIsIt = L.F($"Helper process started by {f.Parent}.");
            d.Safety = L.F($"Usually safe to end, but {f.Parent} may stop working properly until you restart it.");
            d.SafetyBrush = Palette.Amber;
            return;
        }
        if (f.Description != null || f.Company != null)
        {
            string product = !string.IsNullOrWhiteSpace(f.Product) && !string.Equals(f.Product, desc, StringComparison.OrdinalIgnoreCase) ? f.Product! : "";
            d.WhatIsIt = f.Company != null
                ? (product.Length > 0 ? L.F($"{desc}, part of {product} by {f.Company}.") : L.F($"{desc} by {f.Company}."))
                : desc + ".";
            SetSafety(d, f.IsSystem ? Knowledge.Safety.Caution : Knowledge.Safety.Safe);
            return;
        }
        if (f.Path == null && f.IsSystem)
        {
            d.WhatIsIt = L.T("Protected system process. The system hides its details from apps.");
            SetSafety(d, Knowledge.Safety.Essential);
            return;
        }
        d.WhatIsIt = f.Path != null ? L.F($"A program at {f.Path}. It doesn't describe itself.") : L.T("Pulse can't find out more about this one. Use 'Search online' to look it up.");
        d.Safety = L.T("Unknown. End it only if you know what it is.");
        d.SafetyBrush = Palette.Sub;
    }

    static void SetSafety(ProcDetail d, Knowledge.Safety s)
    {
        (d.Safety, d.SafetyBrush) = s switch
        {
            Knowledge.Safety.Essential => (L.T("Part of the system. Don't end it."), Palette.Red),
            Knowledge.Safety.Caution => (L.T("Usually fine to end, but something visible may stop working until it restarts."), Palette.Amber),
            _ => (L.T("Safe to end. Unsaved work in it will be lost."), Palette.Green),
        };
    }

    public static string ParentText(ProcInfo p, Snapshot s)
    {
        if (p.ParentPid <= 0) return "";
        var parent = s.Procs.FirstOrDefault(x => x.Pid == p.ParentPid);
        return parent != null ? $"{parent.Display}  (PID {parent.Pid})" : L.F($"PID {p.ParentPid} (no longer running)");
    }

    public static string? ParentExe(ProcInfo p, Snapshot s) => s.Procs.FirstOrDefault(x => x.Pid == p.ParentPid)?.Display;

    public static DetailSection LiveSection(ProcInfo p, string handlesWord)
    {
        var live = new DetailSection { Header = L.T("RIGHT NOW") };
        live.Add(L.T("CPU"), $"{p.Cpu:0.0}%");
        live.Add(L.T("Memory (private)"), Fmt.Bytes(p.PrivateWs));
        live.Add(L.T("Memory (total in RAM)"), Fmt.Bytes(p.WorkingSet));
        if (p.Commit > 0) live.Add(L.T("Committed"), Fmt.Bytes(p.Commit));
        live.Add(L.T("GPU"), $"{p.Gpu:0}%" + (p.GpuEncode > 0.5 ? "  " + L.F($"(video encoder {p.GpuEncode:0}%)") : ""));
        if (p.Vram > 0) live.Add(L.T("Video memory"), Fmt.Bytes(p.Vram));
        live.Add(L.T("Disk"), Fmt.Rate(p.IoBytes));
        live.Add(L.T("Swapping"), p.HardFaults >= 1 ? L.F($"{p.HardFaults:0} page faults/s (waiting on the disk)") : L.T("none"));
        live.Add(L.T("Threads"), p.Threads.ToString("N0"));
        if (p.Handles > 0) live.Add(handlesWord, p.Handles.ToString("N0") + (p.Handles > 100_000 ? "  ⚠ " + L.T("leak") : ""));
        return live;
    }

    public static void AddChildren(ProcDetail d, ProcInfo p, Snapshot s)
    {
        var kids = s.Procs.Where(x => x.ParentPid == p.Pid && x.Pid != p.Pid).OrderByDescending(x => x.PrivateWs).Take(12).ToList();
        if (kids.Count == 0) return;
        int total = s.Procs.Count(x => x.ParentPid == p.Pid);
        var sec = new DetailSection { Header = L.F($"STARTED BY IT ({total})") };
        foreach (var k in kids) sec.Add($"PID {k.Pid}", $"{k.Display} · {Fmt.Bytes(k.PrivateWs)} · " + L.F($"{k.Cpu:0.0}% CPU"));
        d.Sections.Add(sec);
    }

    /// <summary>Steam games from every library folder (same file format on Windows and Linux).</summary>
    public static List<InstalledApp> SteamGames(string? steamRoot)
    {
        var list = new List<InstalledApp>();
        if (steamRoot == null || !Directory.Exists(steamRoot)) return list;
        try
        {
            var vdf = Path.Combine(steamRoot, "steamapps", "libraryfolders.vdf");
            var libs = new List<string> { steamRoot };
            if (File.Exists(vdf))
                foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                    libs.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
            foreach (var lib in libs.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var apps = Path.Combine(lib, "steamapps");
                if (!Directory.Exists(apps)) continue;
                foreach (var acf in Directory.GetFiles(apps, "appmanifest_*.acf"))
                {
                    string txt = File.ReadAllText(acf);
                    string V(string key) => Regex.Match(txt, $"\"{key}\"\\s+\"([^\"]*)\"").Groups[1].Value;
                    string name = V("name"), dir = V("installdir"), id = V("appid");
                    if (name.Length == 0 || dir.Length == 0) continue;
                    if (name.StartsWith("Proton", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Steam Linux Runtime", StringComparison.OrdinalIgnoreCase) || name.StartsWith("Steamworks Common", StringComparison.OrdinalIgnoreCase))
                        continue;
                    long.TryParse(V("SizeOnDisk"), out long size);
                    DateTime? updated = long.TryParse(V("LastUpdated"), out long lu) && lu > 0 ? DateTimeOffset.FromUnixTimeSeconds(lu).LocalDateTime : null;
                    string folder = Path.Combine(apps, "common", dir);
                    list.Add(new InstalledApp
                    {
                        Name = name, Publisher = "Steam", Source = "Steam", Folder = Directory.Exists(folder) ? folder : null, Id = id,
                        Installed = updated, Size = size,
                        IconPath = OperatingSystem.IsWindows() ? Path.Combine(steamRoot, "steam.exe") : null,
                    });
                }
            }
        }
        catch { }
        return list;
    }

    /// <summary>When one app's folder contains another's (Steam ⊃ its games), count the inner ones only once.</summary>
    public static void RemoveNestedSizes(List<InstalledApp> apps)
    {
        char sep = Path.DirectorySeparatorChar;
        var with = apps.Where(a => a.Folder != null && a.Measured && a.Size > 0)
                       .Select(a => (App: a, Dir: Path.GetFullPath(a.Folder!).TrimEnd(sep) + sep, a.Size))
                       .ToList();
        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var outer in with)
        {
            long nested = 0;
            var counted = new List<string>();
            foreach (var i in with.Where(o => o.App != outer.App && o.Dir.Length > outer.Dir.Length && o.Dir.StartsWith(outer.Dir, cmp)).OrderBy(o => o.Dir.Length))
            {
                if (counted.Any(c => i.Dir.StartsWith(c, cmp))) continue;
                counted.Add(i.Dir);
                nested += i.Size;
            }
            if (nested > 0) outer.App.Size = Math.Max(0, outer.Size - nested);
        }
    }
}
