using System.Text.RegularExpressions;

namespace Pulse;

/// <summary>Bits shared by both platforms.</summary>
internal static class Common
{
    public static void AddKnowledge(ProcDetail d, string exe)
    {
        var k = Knowledge.Lookup(exe);
        if (k is { } kv)
        {
            d.WhatIsIt = kv.What;
            (d.Safety, d.SafetyBrush) = kv.S switch
            {
                Knowledge.Safety.Essential => ("Part of the system. Don't end it.", Palette.Red),
                Knowledge.Safety.Caution => ("Usually fine to end, but something visible may stop working until it restarts.", Palette.Amber),
                _ => ("Safe to end. Unsaved work in it will be lost.", Palette.Green),
            };
        }
        else
        {
            d.WhatIsIt = "Pulse doesn't have notes on this one. Use 'Search online' to look it up.";
            d.Safety = "Unknown. End it only if you know what it is.";
            d.SafetyBrush = Palette.Sub;
        }
    }

    public static string ParentText(ProcInfo p, Snapshot s)
    {
        if (p.ParentPid <= 0) return "";
        var parent = s.Procs.FirstOrDefault(x => x.Pid == p.ParentPid);
        return parent != null ? $"{parent.Display}  (PID {parent.Pid})" : $"PID {p.ParentPid} (no longer running)";
    }

    public static DetailSection LiveSection(ProcInfo p, string handlesWord)
    {
        var live = new DetailSection { Header = "RIGHT NOW" };
        live.Add("CPU", $"{p.Cpu:0.0}%");
        live.Add("Memory (private)", Fmt.Bytes(p.PrivateWs));
        live.Add("Memory (total in RAM)", Fmt.Bytes(p.WorkingSet));
        if (p.Commit > 0) live.Add("Committed", Fmt.Bytes(p.Commit));
        live.Add("GPU", $"{p.Gpu:0}%" + (p.GpuEncode > 0.5 ? $"  (video encoder {p.GpuEncode:0}%)" : ""));
        if (p.Vram > 0) live.Add("Video memory", Fmt.Bytes(p.Vram));
        live.Add("Disk", Fmt.Rate(p.IoBytes));
        live.Add("Swapping", p.HardFaults >= 1 ? $"{p.HardFaults:0} page faults/s (waiting on the disk)" : "none");
        live.Add("Threads", p.Threads.ToString("N0"));
        if (p.Handles > 0) live.Add(handlesWord, p.Handles.ToString("N0") + (p.Handles > 100_000 ? "  ⚠ leak" : ""));
        return live;
    }

    public static void AddChildren(ProcDetail d, ProcInfo p, Snapshot s)
    {
        var kids = s.Procs.Where(x => x.ParentPid == p.Pid && x.Pid != p.Pid).OrderByDescending(x => x.PrivateWs).Take(12).ToList();
        if (kids.Count == 0) return;
        var sec = new DetailSection { Header = $"STARTED BY IT ({s.Procs.Count(x => x.ParentPid == p.Pid)})" };
        foreach (var k in kids) sec.Add($"PID {k.Pid}", $"{k.Display} · {Fmt.Bytes(k.PrivateWs)} · {k.Cpu:0.0}% CPU");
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
                    // Proton/runtime tools aren't games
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
