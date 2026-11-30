using System.ComponentModel;
using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows.Media;
using Microsoft.Win32;

namespace PCPulse;

public static class GameDetect
{
    public static readonly HashSet<string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        "RobloxPlayerBeta.exe", "Minecraft.Windows.exe", "javaw.exe", "FortniteClient-Win64-Shipping.exe",
        "VALORANT-Win64-Shipping.exe", "cs2.exe", "GTA5.exe", "GTA5_Enhanced.exe", "r5apex.exe", "r5apex_dx12.exe",
        "Overwatch.exe", "RocketLeague.exe", "eldenring.exe", "Cyberpunk2077.exe", "Mindustry.exe", "SDHDShip.exe",
        "FiveM.exe", "League of Legends.exe", "Marvel-Win64-Shipping.exe", "RainbowSix.exe", "destiny2.exe",
        "TslGame.exe", "cod.exe", "RustClient.exe", "Terraria.exe", "Warframe.x64.exe", "dota2.exe", "SlayTheSpire.exe",
    };

    public static readonly HashSet<string> NotGames = new(StringComparer.OrdinalIgnoreCase)
    {
        "dwm.exe", "brave.exe", "chrome.exe", "msedge.exe", "firefox.exe", "opera.exe", "opera_gx.exe", "Discord.exe",
        "Spotify.exe", "claude.exe", "ChatGPT.exe", "steamwebhelper.exe", "steam.exe", "msedgewebview2.exe", "explorer.exe",
        "PCPulse.exe", "MedalEncoder.exe", "Medal.exe", "obs64.exe", "blender.exe", "RazerAppEngine.exe", "Obsidian.exe",
        "Code.exe", "devenv.exe", "UnrealEditor.exe", "Taskmgr.exe", "RobloxStudioBeta.exe", "Grok Bot.exe",
    };

    public static AppGroup? Detect(List<AppGroup> apps, int foregroundPid)
    {
        var known = apps.Where(a => Known.Contains(a.Exe)).OrderByDescending(a => a.Gpu + a.Cpu).FirstOrDefault();
        if (known != null) return known;
        var fg = apps.FirstOrDefault(a => a.Pids.Contains(foregroundPid));
        if (fg != null && !fg.IsWindows && !NotGames.Contains(fg.Exe) && fg.Gpu >= 10) return fg;
        return apps.Where(a => !a.IsWindows && !NotGames.Contains(a.Exe) && a.Gpu >= 25)
                   .OrderByDescending(a => a.Gpu).FirstOrDefault();
    }
}

public static class LagDoctor
{
    public static readonly HashSet<string> Recorders = new(StringComparer.OrdinalIgnoreCase)
    {
        "MedalEncoder.exe", "Medal.exe", "obs64.exe", "obs32.exe", "Streamlabs OBS.exe", "NVIDIA Share.exe",
        "Outplayed.exe", "Overwolf.exe", "GameBar.exe", "GameBarFTServer.exe", "action_svc.exe",
    };

    static bool Eq(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    public static List<Finding> Analyze(IReadOnlyList<Snapshot> hist, AppGroup? game, List<AppGroup> apps, string? powerPlan)
    {
        var f = new List<Finding>();
        if (hist.Count == 0) return f;
        var last = hist[^1];
        var recent = hist.Skip(Math.Max(0, hist.Count - 10)).ToList();
        string gname = game?.Display ?? "your game";
        string? gexe = game?.Exe;

        double ram = recent.Average(x => x.RamUsedPct);
        double pagesIn = recent.Average(x => x.PagesIn);
        double cpu = recent.Average(x => x.Cpu);
        double perf = recent.Average(x => x.CpuPerf);
        double ghz = recent.Average(x => x.CpuGHz);
        double gpu = recent.Average(x => x.Gpu);
        double disk = recent.Average(x => x.DiskActive);

        var avgCpu = AvgBy(recent, p => p.Cpu);
        var avgGpu = AvgBy(recent, p => p.Gpu);
        var avgIo = AvgBy(recent, p => p.IoBytes);
        var others = apps.Where(a => gexe == null || !Eq(a.Exe, gexe)).ToList();

        string Top(IEnumerable<AppGroup> src, Func<AppGroup, double> sel, Func<AppGroup, string> fmt, int n) =>
            string.Join(", ", src.OrderByDescending(sel).Take(n).Select(a => $"{a.Display} ({fmt(a)})"));

        // ---------- RAM ----------
        double usedGb = (last.RamTotal - last.RamAvail) / Fmt.GB, totalGb = last.RamTotal / Fmt.GB, freeGb = last.RamAvail / Fmt.GB;
        string ramHogs = Top(others.Where(a => !a.IsWindows), a => a.Mem, a => Fmt.Bytes(a.Mem), 5);
        if (ram >= 90 || (ram >= 80 && pagesIn > 150))
        {
            f.Add(new Finding
            {
                Severity = Sev.Critical,
                Title = "Your PC is running out of RAM",
                Detail = $"{usedGb:0.0} of {totalGb:0.0} GB in use, only {freeGb:0.0} GB free. " +
                         (pagesIn > 50 ? $"Windows is pulling {pagesIn:0} pages/s back from the disk (swapping). That is exactly what causes stutters, freezes and FPS drops. " : "") +
                         $"Biggest RAM users besides {gname}: {ramHogs}.",
                ActionLabel = "Choose apps to close",
                ActionKey = "boost",
            });
        }
        else if (ram >= 80)
        {
            f.Add(new Finding
            {
                Severity = Sev.Warning,
                Title = "RAM is getting full",
                Detail = $"{usedGb:0.0} of {totalGb:0.0} GB in use ({freeGb:0.0} GB free). Games stutter once it fills up. Biggest users: {ramHogs}.",
                ActionLabel = "Choose apps to close",
                ActionKey = "boost",
            });
        }
        else
        {
            f.Add(new Finding { Severity = Sev.Good, Title = "RAM is fine", Detail = $"{freeGb:0.0} GB of {totalGb:0.0} GB free." });
        }

        // ---------- Game being swapped out ----------
        if (gexe != null)
        {
            double gf = recent.Average(s => s.Procs.Where(p => Eq(p.Exe, gexe)).Sum(p => p.HardFaults));
            if (gf > 30)
                f.Add(new Finding
                {
                    Severity = gf > 150 ? Sev.Critical : Sev.Warning,
                    Title = $"{gname} is waiting on the disk",
                    Detail = $"{gname} is hitting {gf:0} hard page faults per second. Parts of the game were pushed out of RAM and have to be read back from disk, which shows up as hitches. Freeing RAM fixes this.",
                    ActionLabel = "Free up RAM",
                    ActionKey = "boost",
                });
        }

        // ---------- CPU ----------
        string cpuTop = string.Join(", ", avgCpu.OrderByDescending(kv => kv.Value).Take(3)
            .Select(kv => $"{DisplayOf(apps, kv.Key)} ({kv.Value:0}%)"));
        if (cpu >= 90)
            f.Add(new Finding { Severity = Sev.Critical, Title = "CPU is maxed out", Detail = $"CPU averaged {cpu:0}% over the last 10 seconds. Top users: {cpuTop}.", ActionLabel = "Show processes", ActionKey = "processes" });
        else if (cpu >= 75)
            f.Add(new Finding { Severity = Sev.Warning, Title = "CPU is very busy", Detail = $"CPU averaged {cpu:0}%. Top users: {cpuTop}.", ActionLabel = "Show processes", ActionKey = "processes" });
        else
            f.Add(new Finding { Severity = Sev.Good, Title = "CPU has headroom", Detail = $"{cpu:0}% used on average. Top users: {cpuTop}." });

        foreach (var kv in avgCpu.Where(kv => kv.Value >= 10 && (gexe == null || !Eq(kv.Key, gexe))).OrderByDescending(kv => kv.Value).Take(3))
        {
            var a = apps.FirstOrDefault(x => Eq(x.Exe, kv.Key));
            if (a == null || Eq(a.Exe, "MsMpEng.exe")) continue;
            f.Add(new Finding
            {
                Severity = kv.Value >= 25 ? Sev.Warning : Sev.Info,
                Title = $"{a.Display} is using {kv.Value:0}% CPU in the background",
                Detail = $"That's CPU time {gname} can't use. Close it while playing if you don't need it.",
                ActionLabel = "Show processes",
                ActionKey = "processes",
            });
        }

        if (cpu > 40 && perf > 0 && perf < 60)
            f.Add(new Finding
            {
                Severity = Sev.Warning,
                Title = "CPU is running slower than normal",
                Detail = $"It's running at about {ghz:0.0} GHz ({perf:0}% of its rated speed) while busy. That usually means a power-saving plan or overheating.",
                ActionLabel = "Change power plan",
                ActionKey = "boost",
            });

        // ---------- GPU ----------
        var nv = last.Nv;
        if (gpu >= 95)
        {
            bool gameIsTop = gexe != null && avgGpu.OrderByDescending(kv => kv.Value).FirstOrDefault().Key is string k && Eq(k, gexe);
            f.Add(new Finding
            {
                Severity = Sev.Warning,
                Title = "Graphics card is at 100%",
                Detail = gameIsTop
                    ? $"{gname} is using all of your GPU. Lower the graphics quality or cap the FPS in the game's settings for smoother frames."
                    : $"Your GPU is maxed out. Top GPU users: {string.Join(", ", avgGpu.OrderByDescending(kv => kv.Value).Take(3).Select(kv => $"{DisplayOf(apps, kv.Key)} ({kv.Value:0}%)"))}.",
            });
        }
        foreach (var kv in avgGpu.Where(kv => kv.Value >= 10 && (gexe == null || !Eq(kv.Key, gexe)) && !Eq(kv.Key, "dwm.exe")).OrderByDescending(kv => kv.Value).Take(2))
            f.Add(new Finding
            {
                Severity = Sev.Warning,
                Title = $"{DisplayOf(apps, kv.Key)} is using {kv.Value:0}% of your GPU",
                Detail = "Something besides the game is using the graphics card. Browsers playing video, wallpaper apps, overlays and recorders are common culprits.",
                ActionLabel = "Show processes",
                ActionKey = "processes",
            });

        if (nv != null)
        {
            bool thermal = (nv.Throttle & (0x20 | 0x40 | 0x8)) != 0 && gpu > 40;
            if (thermal)
                f.Add(new Finding { Severity = Sev.Critical, Title = "GPU is overheating and slowing itself down", Detail = $"The {nv.Name} is at {nv.TempC}°C and is lowering its clocks to cool off. Clean the dust out of the PC and check that the case fans are spinning." });
            else if (nv.TempC >= 83)
                f.Add(new Finding { Severity = Sev.Warning, Title = $"GPU is hot ({nv.TempC}°C)", Detail = "Above about 83°C most cards start lowering their speed. Check airflow and dust." });
            else
                f.Add(new Finding { Severity = Sev.Good, Title = $"GPU temperature is fine ({nv.TempC}°C)", Detail = $"{nv.Name} · {nv.PowerW:0} W · {nv.ClockMHz} MHz." });

            if (nv.VramTotal > 0 && (double)nv.VramUsed / nv.VramTotal > 0.92)
                f.Add(new Finding { Severity = Sev.Warning, Title = "Video memory is almost full", Detail = $"{Fmt.Bytes(nv.VramUsed)} of {Fmt.Bytes(nv.VramTotal)} VRAM used. Lower texture quality, or close other apps using the GPU (browsers, Discord, recorders)." });
        }

        // ---------- Recorders ----------
        var rec = apps.Where(a => Recorders.Contains(a.Exe) || a.GpuEnc > 3).ToList();
        if (rec.Count > 0)
            f.Add(new Finding
            {
                Severity = Sev.Info,
                Title = $"{string.Join(", ", rec.Select(r => r.Display).Distinct())} recording in the background",
                Detail = $"Clip/replay recording keeps the video encoder busy and holds {Fmt.Bytes(rec.Sum(r => r.Mem))} of RAM. The impact is usually small, but turn it off if you don't use it, especially when RAM is tight.",
            });

        // ---------- Disk ----------
        if (disk >= 85)
        {
            string ioTop = string.Join(", ", avgIo.OrderByDescending(kv => kv.Value).Take(3).Select(kv => $"{DisplayOf(apps, kv.Key)} ({Fmt.Rate(kv.Value)})"));
            f.Add(new Finding
            {
                Severity = Sev.Warning,
                Title = "Your disk is very busy",
                Detail = $"The disk was {disk:0}% busy. " + (pagesIn > 100 ? "A lot of that is Windows swapping because RAM is full. " : "") + $"Most disk activity: {ioTop}.",
            });
        }

        // ---------- Disk space ----------
        try
        {
            var sys = new DriveInfo(System.IO.Path.GetPathRoot(Environment.SystemDirectory)!);
            double freePct = 100.0 * sys.AvailableFreeSpace / sys.TotalSize;
            if (freePct < 10)
                f.Add(new Finding
                {
                    Severity = freePct < 5 ? Sev.Critical : Sev.Warning,
                    Title = $"Drive {sys.Name.TrimEnd('\\')} is almost full",
                    Detail = $"Only {Fmt.Bytes(sys.AvailableFreeSpace)} free ({freePct:0}%). Windows needs free space for its page file and updates, and games stutter when it runs out.",
                    ActionLabel = "Find what's using it",
                    ActionKey = "storage",
                });
        }
        catch { }

        // ---------- Network ----------
        var pg = last.Ping;
        if (pg.Count >= 5)
        {
            if (pg.LossPct >= 99)
                f.Add(new Finding { Severity = Sev.Warning, Title = "Can't reach the internet test server", Detail = $"Pings to {pg.Host} aren't coming back. Either you're offline or something is blocking ping." });
            else if (pg.LossPct >= 3 || pg.Avg >= 120 || pg.Jitter >= 30)
                f.Add(new Finding
                {
                    Severity = Sev.Warning,
                    Title = "Your internet connection is unstable",
                    Detail = $"Ping to {pg.Host}: {pg.Avg:0} ms, jitter {pg.Jitter:0} ms, {pg.LossPct:0}% packets lost. Lag from this comes from your network (Wi‑Fi, router or provider), not your PC. Try a cable instead of Wi‑Fi and pause downloads.",
                });
            else
                f.Add(new Finding { Severity = Sev.Good, Title = "Internet looks fine", Detail = $"{pg.Avg:0} ms ping, {pg.Jitter:0} ms jitter, {pg.LossPct:0}% packet loss to {pg.Host}." });
        }
        double rx = recent.Average(x => x.NetRx);
        if (rx > 3 * Fmt.MB)
            f.Add(new Finding { Severity = Sev.Info, Title = "Something is downloading", Detail = $"{Fmt.Rate(rx)} coming in. Downloads (Steam, Windows Update, browsers, launchers) can raise your ping in online games." });

        // ---------- Defender ----------
        if (avgCpu.TryGetValue("MsMpEng.exe", out double def) && def >= 10)
            f.Add(new Finding { Severity = Sev.Info, Title = "Windows Defender is scanning", Detail = $"Defender is using {def:0}% CPU. Scans usually finish on their own. It's safe to wait it out." });

        // ---------- Handle leaks ----------
        var leakers = apps.Where(a => a.Handles >= 100_000).OrderByDescending(a => a.Handles).ToList();
        foreach (var a in leakers)
            f.Add(new Finding
            {
                Severity = a.Handles >= 500_000 ? Sev.Critical : Sev.Warning,
                Title = $"{a.Display} is leaking memory ({a.Handles:N0} handles)",
                Detail = $"A normal app holds a few hundred to a few thousand handles. {a.Display} ({a.Exe}) has {a.Handles:N0}. Every one of them uses Windows kernel memory that games can't use, and the number keeps growing the longer your PC is on. Restarting the app frees it instantly. Updating or reinstalling it may stop the leak.",
                ActionLabel = a.IsWindows ? null : "End it now",
                ActionKey = a.IsWindows ? null : "kill",
                Target = a,
            });

        // ---------- Kernel memory / uptime / process count ----------
        if (last.NonPagedPool > 0.9 * Fmt.GB)
            f.Add(new Finding
            {
                Severity = Sev.Warning,
                Title = "Windows kernel memory is unusually high",
                Detail = $"Non-paged pool is {Fmt.Bytes(last.NonPagedPool)} (normal is under ~500 MB). That RAM can't be used by games. " +
                         (leakers.Count > 0
                             ? $"The likely cause is the handle leak in {leakers[0].Display} (see above). Ending it should bring this down."
                             : "It's almost always a driver leak (network, RGB/peripheral software or anti-cheat drivers). A restart frees it. If it keeps growing, update your network and peripheral drivers."),
            });
        if (last.Uptime.TotalDays >= 3)
            f.Add(new Finding { Severity = Sev.Info, Title = $"Your PC has been on for {(int)last.Uptime.TotalDays} days", Detail = "A restart clears leaked memory and finishes pending updates." });
        if (last.ProcessCount > 300)
            f.Add(new Finding
            {
                Severity = Sev.Info,
                Title = $"{last.ProcessCount} processes are running",
                Detail = "That's a lot. Apps built on web tech run many processes each: " +
                         Top(apps.Where(a => !a.IsWindows), a => a.Pids.Count, a => $"{a.Pids.Count}", 5) + ".",
            });

        // ---------- Power plan ----------
        if (powerPlan != null && powerPlan.Contains("saver", StringComparison.OrdinalIgnoreCase))
            f.Add(new Finding { Severity = Sev.Warning, Title = "Power saver plan is on", Detail = "Windows is limiting your CPU speed to save power.", ActionLabel = "Change power plan", ActionKey = "boost" });

        return f.OrderBy(x => x.Severity).ToList();
    }

    static string DisplayOf(List<AppGroup> apps, string exe) =>
        apps.FirstOrDefault(a => Eq(a.Exe, exe))?.Display ?? (exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe[..^4] : exe);

    static Dictionary<string, double> AvgBy(List<Snapshot> recent, Func<ProcInfo, double> sel)
    {
        var d = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in recent)
            foreach (var p in s.Procs)
            {
                if (p.Pid == 4 && sel(p) == 0) continue;
                d[p.Exe] = d.GetValueOrDefault(p.Exe) + sel(p);
            }
        foreach (var k in d.Keys.ToList()) d[k] /= recent.Count;
        d.Remove("System Idle Process");
        return d;
    }
}

public sealed record PowerPlan(string Guid, string Name, bool Active)
{
    public override string ToString() => Name;
}

public static class PowerPlans
{
    const string HighPerf = "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c";

    public static List<PowerPlan> List()
    {
        var list = new List<PowerPlan>();
        var (_, output) = Run("/list");
        foreach (Match m in Regex.Matches(output, @"([0-9a-fA-F]{8}-[0-9a-fA-F-]{27})\s+\((.+?)\)\s*(\*)?"))
            list.Add(new PowerPlan(m.Groups[1].Value, m.Groups[2].Value.Trim(), m.Groups[3].Success));
        return list;
    }

    public static bool SetActive(string guid) => Run("/setactive " + guid).Code == 0;

    public static bool AddHighPerformance() => Run("-duplicatescheme " + HighPerf).Code == 0;

    static (int Code, string Output) Run(string args)
    {
        try
        {
            var psi = new ProcessStartInfo("powercfg", args)
            {
                RedirectStandardOutput = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            using var p = Process.Start(psi)!;
            string o = p.StandardOutput.ReadToEnd();
            p.WaitForExit(5000);
            return (p.ExitCode, o);
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }
    }
}

public sealed class StartupItem : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    public string Name { get; init; } = "";
    public string Command { get; init; } = "";
    public string Where { get; init; } = "";
    public RegistryKey Hive { get; init; } = Registry.CurrentUser;
    public string ApprovedSub { get; init; } = "";
    public string ValueName { get; init; } = "";
    public bool CanChange { get; init; }
    public ImageSource? Icon { get; set; }

    bool _enabled;
    public bool Enabled
    {
        get => _enabled;
        set { _enabled = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Enabled))); }
    }
}

public static class StartupManager
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    const string Run32Key = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Run";
    const string Approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\";

    public static List<StartupItem> Load(bool isAdmin)
    {
        var list = new List<StartupItem>();
        AddReg(list, Registry.CurrentUser, RunKey, "Run", "Just you", true);
        AddReg(list, Registry.LocalMachine, RunKey, "Run", "All users", isAdmin);
        AddReg(list, Registry.LocalMachine, Run32Key, "Run32", "All users (32-bit)", isAdmin);
        AddFolder(list, Environment.GetFolderPath(Environment.SpecialFolder.Startup), Registry.CurrentUser, "Startup folder · you", true);
        AddFolder(list, Environment.GetFolderPath(Environment.SpecialFolder.CommonStartup), Registry.LocalMachine, "Startup folder · all users", isAdmin);
        return list.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    static void AddReg(List<StartupItem> list, RegistryKey hive, string path, string sub, string where, bool canChange)
    {
        try
        {
            using var k = hive.OpenSubKey(path);
            if (k == null) return;
            foreach (var name in k.GetValueNames())
            {
                if (string.IsNullOrEmpty(name)) continue;
                list.Add(new StartupItem
                {
                    Name = name,
                    Command = k.GetValue(name)?.ToString() ?? "",
                    Where = where,
                    Hive = hive,
                    ApprovedSub = sub,
                    ValueName = name,
                    CanChange = canChange,
                    Enabled = IsEnabled(hive, sub, name),
                });
            }
        }
        catch { }
    }

    static void AddFolder(List<StartupItem> list, string dir, RegistryKey hive, string where, bool canChange)
    {
        try
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
            foreach (var file in Directory.GetFiles(dir))
            {
                string fn = System.IO.Path.GetFileName(file);
                if (fn.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase)) continue;
                list.Add(new StartupItem
                {
                    Name = System.IO.Path.GetFileNameWithoutExtension(file),
                    Command = file,
                    Where = where,
                    Hive = hive,
                    ApprovedSub = "StartupFolder",
                    ValueName = fn,
                    CanChange = canChange,
                    Enabled = IsEnabled(hive, "StartupFolder", fn),
                });
            }
        }
        catch { }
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

    /// <summary>Returns null on success, otherwise an error message.</summary>
    public static string? SetEnabled(StartupItem it, bool enable)
    {
        try
        {
            using var k = it.Hive.CreateSubKey(Approved + it.ApprovedSub, true);
            var data = new byte[12];
            data[0] = (byte)(enable ? 2 : 3);
            if (!enable) BitConverter.GetBytes(DateTime.Now.ToFileTime()).CopyTo(data, 4);
            k.SetValue(it.ValueName, data, RegistryValueKind.Binary);
            it.Enabled = enable;
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return "Windows needs admin rights to change this one. Use 'Restart as admin' in the sidebar.";
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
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
}
