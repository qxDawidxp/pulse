namespace Pulse;

public static class GameDetect
{
    public static readonly HashSet<string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        "RobloxPlayerBeta.exe", "RobloxPlayerBeta", "sober", "Minecraft.Windows.exe", "javaw.exe", "FortniteClient-Win64-Shipping.exe",
        "VALORANT-Win64-Shipping.exe", "cs2.exe", "cs2", "GTA5.exe", "GTA5_Enhanced.exe", "r5apex.exe", "r5apex_dx12.exe",
        "Overwatch.exe", "RocketLeague.exe", "eldenring.exe", "Cyberpunk2077.exe", "Mindustry.exe", "SDHDShip.exe",
        "FiveM.exe", "League of Legends.exe", "Marvel-Win64-Shipping.exe", "RainbowSix.exe", "destiny2.exe",
        "TslGame.exe", "cod.exe", "RustClient.exe", "Terraria.exe", "Warframe.x64.exe", "dota2.exe", "dota2", "SlayTheSpire.exe",
    };

    public static readonly HashSet<string> NotGames = new(StringComparer.OrdinalIgnoreCase)
    {
        "dwm.exe", "brave.exe", "chrome.exe", "msedge.exe", "firefox.exe", "opera.exe", "Discord.exe", "Spotify.exe", "claude.exe",
        "ChatGPT.exe", "steamwebhelper.exe", "steam.exe", "msedgewebview2.exe", "explorer.exe", "Pulse.exe", "Pulse", "MedalEncoder.exe",
        "Medal.exe", "obs64.exe", "obs", "blender.exe", "blender", "RazerAppEngine.exe", "Obsidian.exe", "Code.exe", "code",
        "devenv.exe", "UnrealEditor.exe", "Taskmgr.exe", "RobloxStudioBeta.exe", "Xorg", "Xwayland", "gnome-shell", "kwin_wayland",
        "kwin_x11", "plasmashell", "brave", "chrome", "firefox", "Discord", "discord", "steamwebhelper", "steam", "spotify",
    };

    public static AppGroup? Detect(List<AppGroup> apps, int foregroundPid)
    {
        var known = apps.Where(a => Known.Contains(a.Exe)).OrderByDescending(a => a.Gpu + a.Cpu).FirstOrDefault();
        if (known != null) return known;
        var fg = foregroundPid > 0 ? apps.FirstOrDefault(a => a.Pids.Contains(foregroundPid)) : null;
        if (fg != null && !fg.IsSystem && !NotGames.Contains(fg.Exe) && fg.Gpu >= 10) return fg;
        return apps.Where(a => !a.IsSystem && !NotGames.Contains(a.Exe) && a.Gpu >= 25).OrderByDescending(a => a.Gpu).FirstOrDefault();
    }
}

public static class LagDoctor
{
    public static readonly HashSet<string> Recorders = new(StringComparer.OrdinalIgnoreCase)
    {
        "MedalEncoder.exe", "Medal.exe", "obs64.exe", "obs32.exe", "obs", "Streamlabs OBS.exe", "NVIDIA Share.exe",
        "Outplayed.exe", "Overwolf.exe", "GameBar.exe", "GameBarFTServer.exe", "gpu-screen-recorder", "replay-sorcery",
    };

    static bool Eq(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

    public static List<Finding> Analyze(IPlatform plat, IReadOnlyList<Snapshot> hist, AppGroup? game, List<AppGroup> apps, string? powerPlan)
    {
        var f = new List<Finding>();
        if (hist.Count == 0) return f;
        var last = hist[^1];
        var recent = hist.Skip(Math.Max(0, hist.Count - 10)).ToList();
        string gname = game?.Display ?? "your game";
        string? gexe = game?.Exe;
        bool win = OperatingSystem.IsWindows();
        string os = win ? "Windows" : "Linux";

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
        string ramHogs = Top(others.Where(a => !a.IsSystem), a => a.Mem, a => Fmt.Bytes(a.Mem), 5);
        if (ram >= 90 || (ram >= 80 && pagesIn > 150))
            f.Add(new Finding
            {
                Severity = Sev.Critical,
                Title = "Your PC is running out of RAM",
                Detail = $"{usedGb:0.0} of {totalGb:0.0} GB in use, only {freeGb:0.0} GB free. " +
                         (pagesIn > 50 ? $"{os} is pulling {pagesIn:0} pages/s back from the disk (swapping). That is exactly what causes stutters, freezes and FPS drops. " : "") +
                         $"Biggest RAM users besides {gname}: {ramHogs}.",
                ActionLabel = "Choose apps to close",
                ActionKey = "boost",
            });
        else if (ram >= 80)
            f.Add(new Finding
            {
                Severity = Sev.Warning,
                Title = "RAM is getting full",
                Detail = $"{usedGb:0.0} of {totalGb:0.0} GB in use ({freeGb:0.0} GB free). Games stutter once it fills up. Biggest users: {ramHogs}.",
                ActionLabel = "Choose apps to close",
                ActionKey = "boost",
            });
        else
            f.Add(new Finding { Severity = Sev.Good, Title = "RAM is fine", Detail = $"{freeGb:0.0} GB of {totalGb:0.0} GB free." });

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
        string cpuTop = string.Join(", ", avgCpu.OrderByDescending(kv => kv.Value).Take(3).Select(kv => $"{DisplayOf(apps, kv.Key)} ({kv.Value:0}%)"));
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
                Detail = $"It's running at about {ghz:0.0} GHz ({perf:0}% of its top speed) while busy. That usually means a power-saving mode or overheating.",
                ActionLabel = "Change power mode",
                ActionKey = "boost",
            });
        if (last.CpuTempC is double ct && ct >= 90)
            f.Add(new Finding { Severity = Sev.Warning, Title = $"CPU is very hot ({ct:0}°C)", Detail = "It will slow itself down to cool off. Check the cooler and dust." });

        // ---------- GPU ----------
        if (gpu >= 95)
        {
            bool gameIsTop = gexe != null && avgGpu.OrderByDescending(kv => kv.Value).FirstOrDefault().Key is string topExe && Eq(topExe, gexe);
            f.Add(new Finding
            {
                Severity = Sev.Warning,
                Title = "Graphics card is at 100%",
                Detail = gameIsTop
                    ? $"{gname} is using all of your GPU. Lower the graphics quality or cap the FPS in the game's settings for smoother frames."
                    : $"Your GPU is maxed out. Top GPU users: {string.Join(", ", avgGpu.OrderByDescending(kv => kv.Value).Take(3).Select(kv => $"{DisplayOf(apps, kv.Key)} ({kv.Value:0}%)"))}.",
            });
        }
        foreach (var kv in avgGpu.Where(kv => kv.Value >= 10 && (gexe == null || !Eq(kv.Key, gexe)) && !Eq(kv.Key, "dwm.exe") && !GameDetect.NotGames.Contains(kv.Key) || kv.Value >= 10 && LagDoctor.Recorders.Contains(kv.Key))
                                   .OrderByDescending(kv => kv.Value).Take(2))
            f.Add(new Finding
            {
                Severity = Sev.Warning,
                Title = $"{DisplayOf(apps, kv.Key)} is using {kv.Value:0}% of your GPU",
                Detail = "Something besides the game is using the graphics card. Browsers playing video, wallpaper apps, overlays and recorders are common culprits.",
                ActionLabel = "Show processes",
                ActionKey = "processes",
            });

        var nv = last.Nv;
        if (nv != null)
        {
            bool thermal = (nv.Throttle & (0x20 | 0x40 | 0x8)) != 0 && gpu > 40;
            if (thermal)
                f.Add(new Finding { Severity = Sev.Critical, Title = "GPU is overheating and slowing itself down", Detail = $"The {nv.Name} is at {nv.TempC}°C and is lowering its clocks to cool off. Clean the dust out of the PC and check the case fans are spinning." });
            else if (nv.TempC >= 83)
                f.Add(new Finding { Severity = Sev.Warning, Title = $"GPU is hot ({nv.TempC}°C)", Detail = "Above about 83°C most cards start lowering their speed. Check airflow and dust." });
            else
                f.Add(new Finding { Severity = Sev.Good, Title = $"GPU temperature is fine ({nv.TempC}°C)", Detail = $"{nv.Name} · {nv.PowerW:0} W · {nv.ClockMHz} MHz." });
            if (nv.VramTotal > 0 && (double)nv.VramUsed / nv.VramTotal > 0.92)
                f.Add(new Finding { Severity = Sev.Warning, Title = "Video memory is almost full", Detail = $"{Fmt.Bytes(nv.VramUsed)} of {Fmt.Bytes(nv.VramTotal)} VRAM used. Lower texture quality, or close other apps using the GPU (browsers, Discord, recorders)." });
        }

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
                Detail = $"The disk was {disk:0}% busy. " + (pagesIn > 100 ? $"A lot of that is {os} swapping because RAM is full. " : "") + $"Most disk activity: {ioTop}.",
            });
        }
        foreach (var d in plat.Drives().Where(d => d.Total > 0 && 100.0 * d.Free / d.Total < 10).Take(2))
        {
            double freePct = 100.0 * d.Free / d.Total;
            f.Add(new Finding
            {
                Severity = freePct < 5 ? Sev.Critical : Sev.Warning,
                Title = $"{d.Title} is almost full",
                Detail = $"Only {Fmt.Bytes(d.Free)} free ({freePct:0}%). The system needs free space for swap and updates, and games stutter when it runs out.",
                ActionLabel = "Find what's using it",
                ActionKey = "storage",
            });
        }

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
            f.Add(new Finding { Severity = Sev.Info, Title = "Something is downloading", Detail = $"{Fmt.Rate(rx)} coming in. Downloads (Steam, system updates, browsers, launchers) can raise your ping in online games." });

        if (avgCpu.TryGetValue("MsMpEng.exe", out double def) && def >= 10)
            f.Add(new Finding { Severity = Sev.Info, Title = "Windows Defender is scanning", Detail = $"Defender is using {def:0}% CPU. Scans usually finish on their own. It's safe to wait it out." });

        // ---------- Leaks ----------
        var leakers = apps.Where(a => a.Handles >= 100_000).OrderByDescending(a => a.Handles).ToList();
        foreach (var a in leakers)
            f.Add(new Finding
            {
                Severity = a.Handles >= 500_000 ? Sev.Critical : Sev.Warning,
                Title = $"{a.Display} is leaking memory ({a.Handles:N0} handles)",
                Detail = $"A normal app holds a few hundred to a few thousand handles. {a.Display} ({a.Exe}) has {a.Handles:N0}. Every one of them uses kernel memory that games can't use, and the number keeps growing the longer your PC is on. Restarting the app frees it instantly. Updating or reinstalling it may stop the leak.",
                ActionLabel = a.IsSystem ? null : "End it now",
                ActionKey = a.IsSystem ? null : "kill",
                Target = a,
            });
        if (win && last.KernelMem > 0.9 * Fmt.GB)
            f.Add(new Finding
            {
                Severity = Sev.Warning,
                Title = "Windows kernel memory is unusually high",
                Detail = $"Non-paged pool is {Fmt.Bytes(last.KernelMem)} (normal is under ~500 MB). That RAM can't be used by games. " +
                         (leakers.Count > 0
                             ? $"The likely cause is the handle leak in {leakers[0].Display} (see above). Ending it should bring this down."
                             : "It's almost always a driver leak (network, RGB/peripheral software or anti-cheat drivers). A restart frees it."),
            });
        if (last.Uptime.TotalDays >= 3)
            f.Add(new Finding { Severity = Sev.Info, Title = $"Your PC has been on for {(int)last.Uptime.TotalDays} days", Detail = "A restart clears leaked memory and finishes pending updates." });
        if (last.ProcessCount > 300)
            f.Add(new Finding
            {
                Severity = Sev.Info,
                Title = $"{last.ProcessCount} processes are running",
                Detail = "That's a lot. Apps built on web tech run many processes each: " + Top(apps.Where(a => !a.IsSystem), a => a.Pids.Count, a => $"{a.Pids.Count}", 5) + ".",
            });
        if (powerPlan != null && (powerPlan.Contains("saver", StringComparison.OrdinalIgnoreCase) || powerPlan.Contains("power-saver", StringComparison.OrdinalIgnoreCase)))
            f.Add(new Finding { Severity = Sev.Warning, Title = "Power saving mode is on", Detail = "Your CPU speed is being limited to save power.", ActionLabel = "Change power mode", ActionKey = "boost" });

        return f.OrderBy(x => x.Severity).ToList();
    }

    /// <summary>Plain-text summary to paste into Discord, a forum post or a support ticket.</summary>
    public static string Report(List<Finding> findings, Snapshot s, AppGroup? game)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"Pulse lag report · {DateTime.Now:g} · {(OperatingSystem.IsWindows() ? "Windows" : "Linux")}");
        sb.AppendLine($"CPU {s.Cpu:0}% · RAM {(s.RamTotal - s.RamAvail) / Fmt.GB:0.0}/{s.RamTotal / Fmt.GB:0.0} GB · GPU {s.Gpu:0}% · ping {s.Ping.Avg:0} ms ({s.Ping.LossPct:0}% loss)");
        if (game != null) sb.AppendLine($"Game: {game.Display} · CPU {game.Cpu:0}% · RAM {Fmt.Bytes(game.Mem)} · GPU {game.Gpu:0}%");
        sb.AppendLine();
        foreach (var f in findings) sb.AppendLine($"[{f.SeverityLabel}] {f.Title}: {f.Detail}");
        return sb.ToString();
    }

    static string DisplayOf(List<AppGroup> apps, string exe) =>
        apps.FirstOrDefault(a => Eq(a.Exe, exe))?.Display ?? (exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe[..^4] : exe);

    static Dictionary<string, double> AvgBy(List<Snapshot> recent, Func<ProcInfo, double> sel)
    {
        var d = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var s in recent)
            foreach (var p in s.Procs)
            {
                double v = sel(p);
                if (v > 0) d[p.Exe] = d.GetValueOrDefault(p.Exe) + v;
            }
        foreach (var k in d.Keys.ToList()) d[k] /= recent.Count;
        return d;
    }
}

/// <summary>Plain-English notes on common processes and whether ending them is safe.</summary>
public static class Knowledge
{
    public enum Safety { Essential, Caution, Safe }

    static readonly Dictionary<string, (string What, Safety S)> Db = new(StringComparer.OrdinalIgnoreCase)
    {
        // Windows core
        ["System"] = ("The Windows kernel itself.", Safety.Essential),
        ["Registry"] = ("Holds the Windows registry in memory.", Safety.Essential),
        ["smss"] = ("Session Manager: starts your Windows session.", Safety.Essential),
        ["csrss"] = ("Client/Server Runtime: core part of Windows.", Safety.Essential),
        ["wininit"] = ("Starts core Windows services at boot.", Safety.Essential),
        ["winlogon"] = ("Handles signing in, locking and signing out.", Safety.Essential),
        ["services"] = ("Service Control Manager: runs all Windows services.", Safety.Essential),
        ["lsass"] = ("Local Security Authority: passwords and sign-in security.", Safety.Essential),
        ["svchost"] = ("Service Host: runs Windows services in groups. Many copies are normal.", Safety.Essential),
        ["dwm"] = ("Desktop Window Manager: draws every window on screen.", Safety.Essential),
        ["explorer"] = ("Windows Explorer: the taskbar, Start menu and file windows. Ending it hides the taskbar until it restarts.", Safety.Caution),
        ["Memory Compression"] = ("Compresses unused memory so more fits in RAM. Big numbers here mean RAM is tight.", Safety.Essential),
        ["MsMpEng"] = ("Microsoft Defender Antivirus scanning engine.", Safety.Essential),
        ["audiodg"] = ("Windows audio engine (sound effects and mixing).", Safety.Caution),
        ["fontdrvhost"] = ("Font driver host: renders fonts securely.", Safety.Essential),
        ["sihost"] = ("Shell Infrastructure Host: parts of the desktop UI.", Safety.Essential),
        ["ctfmon"] = ("Text input (keyboard layouts, IME, touch keyboard).", Safety.Caution),
        ["SearchHost"] = ("Windows Search box in the taskbar.", Safety.Safe),
        ["SearchIndexer"] = ("Indexes files so Windows Search is fast. Can use disk after big changes.", Safety.Caution),
        ["RuntimeBroker"] = ("Checks permissions for Microsoft Store apps.", Safety.Safe),
        ["Taskmgr"] = ("Windows Task Manager.", Safety.Safe),
        ["TiWorker"] = ("Windows Update installer. Busy while updates install.", Safety.Caution),
        ["WmiPrvSE"] = ("WMI provider: answers system-info queries from apps.", Safety.Caution),
        ["spoolsv"] = ("Print spooler.", Safety.Caution),
        ["conhost"] = ("Console window host for command-line programs.", Safety.Safe),
        ["dllhost"] = ("COM surrogate: runs bits of other programs (thumbnails etc.).", Safety.Safe),
        ["msedgewebview2"] = ("Edge WebView2: the built-in browser engine many apps use for their windows.", Safety.Caution),
        // Games and launchers
        ["RobloxPlayerBeta"] = ("Roblox game client.", Safety.Safe),
        ["RobloxCrashHandler"] = ("Roblox crash reporter. Runs next to the game.", Safety.Safe),
        ["steam"] = ("Steam client.", Safety.Safe),
        ["steamwebhelper"] = ("Steam's built-in browser (store, library, chat). Closing it breaks the Steam window until Steam restarts.", Safety.Caution),
        ["EpicGamesLauncher"] = ("Epic Games Launcher.", Safety.Safe),
        ["EOSOverlayRenderer-Win64-Shipping"] = ("Epic Online Services overlay shown in Epic games.", Safety.Safe),
        ["EADesktop"] = ("EA app.", Safety.Safe),
        ["javaw"] = ("Java program without a console. Often Minecraft.", Safety.Safe),
        // Chat, media, tools
        ["Discord"] = ("Discord chat and voice.", Safety.Safe),
        ["Spotify"] = ("Spotify music player.", Safety.Safe),
        ["claude"] = ("The Claude desktop app.", Safety.Safe),
        ["ChatGPT"] = ("ChatGPT desktop app.", Safety.Safe),
        ["brave"] = ("Brave browser. One process per tab and extension is normal.", Safety.Safe),
        ["chrome"] = ("Google Chrome. One process per tab and extension is normal.", Safety.Safe),
        ["msedge"] = ("Microsoft Edge browser.", Safety.Safe),
        ["firefox"] = ("Firefox browser.", Safety.Safe),
        ["Medal"] = ("Medal clip-recording app.", Safety.Safe),
        ["MedalEncoder"] = ("Medal's recorder: keeps a replay buffer using the GPU video encoder.", Safety.Safe),
        ["obs64"] = ("OBS Studio streaming/recording.", Safety.Safe),
        ["NGenuity2Helper"] = ("HyperX NGENUITY background helper for headset/mouse/keyboard lighting and settings. Known to leak handles on some versions.", Safety.Safe),
        ["RazerAppEngine"] = ("Razer Synapse: Razer device settings and lighting.", Safety.Safe),
        ["nvcontainer"] = ("NVIDIA app container (overlay, ShadowPlay, driver updates).", Safety.Caution),
        ["NVIDIA Overlay"] = ("NVIDIA in-game overlay and instant replay.", Safety.Safe),
        ["OneDrive"] = ("OneDrive file sync.", Safety.Safe),
        ["Code"] = ("Visual Studio Code.", Safety.Safe),
        ["Pulse"] = ("This app.", Safety.Safe),
        // Linux
        ["systemd"] = ("The Linux init system: starts and supervises everything.", Safety.Essential),
        ["Xorg"] = ("X11 display server: draws your desktop.", Safety.Essential),
        ["Xwayland"] = ("Runs X11 apps on a Wayland desktop.", Safety.Essential),
        ["gnome-shell"] = ("GNOME desktop shell.", Safety.Essential),
        ["kwin_wayland"] = ("KDE window manager / compositor.", Safety.Essential),
        ["kwin_x11"] = ("KDE window manager / compositor.", Safety.Essential),
        ["plasmashell"] = ("KDE Plasma desktop shell (panel, widgets).", Safety.Caution),
        ["pipewire"] = ("PipeWire: sound and screen sharing.", Safety.Caution),
        ["pulseaudio"] = ("PulseAudio sound server.", Safety.Caution),
        ["NetworkManager"] = ("Manages your network connections.", Safety.Essential),
        ["dbus-daemon"] = ("D-Bus: lets desktop apps talk to each other.", Safety.Essential),
        ["sober"] = ("Sober: runs Roblox on Linux.", Safety.Safe),
        ["wineserver"] = ("Wine/Proton server for Windows games.", Safety.Caution),
    };

    public static (string What, Safety S)? Lookup(string exe)
    {
        var key = exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe[..^4] : exe;
        return Db.TryGetValue(key, out var v) ? v : null;
    }
}
