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

    /// <summary>
    /// A known game only counts while it's actually being played: in front, drawing with the GPU or holding real memory.
    /// Roblox, for example, leaves a hidden tray copy running (0% CPU, ~30 MB) that isn't a game session.
    /// </summary>
    public static bool Active(AppGroup a, int foregroundPid) =>
        a.Pids.Contains(foregroundPid) || a.Gpu >= 3 || a.Mem >= 300L * 1024 * 1024;

    public static AppGroup? Detect(List<AppGroup> apps, int foregroundPid)
    {
        var known = apps.Where(a => Known.Contains(a.Exe) && Active(a, foregroundPid)).OrderByDescending(a => a.Gpu + a.Cpu).FirstOrDefault();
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

    public static List<Finding> Analyze(IPlatform plat, IReadOnlyList<Snapshot> hist, AppGroup? game, List<AppGroup> apps, string? powerPlan, PcSpecs? specs = null)
    {
        var f = new List<Finding>();
        if (hist.Count == 0) return f;
        var last = hist[^1];
        var recent = hist.Skip(Math.Max(0, hist.Count - 10)).ToList();
        string gname = game?.Display ?? L.T("your game");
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
                Title = L.T("Your PC is running out of RAM"),
                Detail = L.F($"{usedGb:0.0} of {totalGb:0.0} GB in use, only {freeGb:0.0} GB free. ") +
                         (pagesIn > 50 ? L.F($"{os} is pulling {pagesIn:0} pages/s back from the disk (swapping). That is exactly what causes stutters, freezes and FPS drops. ") : "") +
                         L.F($"Biggest RAM users besides {gname}: {ramHogs}."),
                ActionLabel = L.T("Choose apps to close"),
                ActionKey = "boost",
            });
        else if (ram >= 80)
            f.Add(new Finding
            {
                Severity = Sev.Warning,
                Title = L.T("RAM is getting full"),
                Detail = L.F($"{usedGb:0.0} of {totalGb:0.0} GB in use ({freeGb:0.0} GB free). Games stutter once it fills up. Biggest users: {ramHogs}."),
                ActionLabel = L.T("Choose apps to close"),
                ActionKey = "boost",
            });
        else
            f.Add(new Finding { Severity = Sev.Good, Title = L.T("RAM is fine"), Detail = L.F($"{freeGb:0.0} GB of {totalGb:0.0} GB free.") });

        if (gexe != null)
        {
            double gf = recent.Average(s => s.Procs.Where(p => Eq(p.Exe, gexe)).Sum(p => p.HardFaults));
            if (gf > 30)
                f.Add(new Finding
                {
                    Severity = gf > 150 ? Sev.Critical : Sev.Warning,
                    Title = L.F($"{gname} is waiting on the disk"),
                    Detail = L.F($"{gname} is hitting {gf:0} hard page faults per second. Parts of the game were pushed out of RAM and have to be read back from disk, which shows up as hitches. Freeing RAM fixes this."),
                    ActionLabel = L.T("Free up RAM"),
                    ActionKey = "boost",
                });
        }

        // ---------- CPU ----------
        string cpuTop = string.Join(", ", avgCpu.OrderByDescending(kv => kv.Value).Take(3).Select(kv => $"{DisplayOf(apps, kv.Key)} ({kv.Value:0}%)"));
        if (cpu >= 90)
            f.Add(new Finding { Severity = Sev.Critical, Title = L.T("CPU is maxed out"), Detail = L.F($"CPU averaged {cpu:0}% over the last 10 seconds. Top users: {cpuTop}."), ActionLabel = L.T("Show processes"), ActionKey = "processes" });
        else if (cpu >= 75)
            f.Add(new Finding { Severity = Sev.Warning, Title = L.T("CPU is very busy"), Detail = L.F($"CPU averaged {cpu:0}%. Top users: {cpuTop}."), ActionLabel = L.T("Show processes"), ActionKey = "processes" });
        else
            f.Add(new Finding { Severity = Sev.Good, Title = L.T("CPU has headroom"), Detail = L.F($"{cpu:0}% used on average. Top users: {cpuTop}.") });

        foreach (var kv in avgCpu.Where(kv => kv.Value >= 10 && (gexe == null || !Eq(kv.Key, gexe))).OrderByDescending(kv => kv.Value).Take(3))
        {
            var a = apps.FirstOrDefault(x => Eq(x.Exe, kv.Key));
            if (a == null || Eq(a.Exe, "MsMpEng.exe")) continue;
            f.Add(new Finding
            {
                Severity = kv.Value >= 25 ? Sev.Warning : Sev.Info,
                Title = L.F($"{a.Display} is using {kv.Value:0}% CPU in the background"),
                Detail = L.F($"That's CPU time {gname} can't use. Close it while playing if you don't need it."),
                ActionLabel = L.T("Show processes"),
                ActionKey = "processes",
                Target = a,
            });
        }

        if (cpu > 40 && perf > 0 && perf < 60)
            f.Add(new Finding
            {
                Severity = Sev.Warning,
                Title = L.T("CPU is running slower than normal"),
                Detail = L.F($"It's running at about {ghz:0.0} GHz ({perf:0}% of its top speed) while busy. That usually means a power-saving mode or overheating."),
                ActionLabel = L.T("Change power mode"),
                ActionKey = "boost",
            });
        if (last.CpuTempC is double ct && ct >= 90)
            f.Add(new Finding { Severity = Sev.Warning, Title = L.F($"CPU is very hot ({ct:0}°C)"), Detail = L.T("It will slow itself down to cool off. Check the cooler and dust.") });

        // ---------- GPU ----------
        if (gpu >= 95)
        {
            bool gameIsTop = gexe != null && avgGpu.OrderByDescending(kv => kv.Value).FirstOrDefault().Key is string topExe && Eq(topExe, gexe);
            string gpuTop = string.Join(", ", avgGpu.OrderByDescending(kv => kv.Value).Take(3).Select(kv => $"{DisplayOf(apps, kv.Key)} ({kv.Value:0}%)"));
            f.Add(new Finding
            {
                Severity = Sev.Warning,
                Title = L.T("Graphics card is at 100%"),
                Detail = gameIsTop
                    ? L.F($"{gname} is using all of your GPU. Lower the graphics quality or cap the FPS in the game's settings for smoother frames.")
                    : L.F($"Your GPU is maxed out. Top GPU users: {gpuTop}."),
            });
        }
        foreach (var kv in avgGpu.Where(kv => kv.Value >= 10 && (gexe == null || !Eq(kv.Key, gexe)) && !Eq(kv.Key, "dwm.exe") && !GameDetect.NotGames.Contains(kv.Key) || kv.Value >= 10 && Recorders.Contains(kv.Key))
                                   .OrderByDescending(kv => kv.Value).Take(2))
            f.Add(new Finding
            {
                Severity = Sev.Warning,
                Title = L.F($"{DisplayOf(apps, kv.Key)} is using {kv.Value:0}% of your GPU"),
                Detail = L.T("Something besides the game is using the graphics card. Browsers playing video, wallpaper apps, overlays and recorders are common culprits."),
                ActionLabel = L.T("Show processes"),
                ActionKey = "processes",
                Target = apps.FirstOrDefault(a => Eq(a.Exe, kv.Key)),
            });

        var nv = last.Nv;
        if (nv != null)
        {
            bool thermal = (nv.Throttle & (0x20 | 0x40 | 0x8)) != 0 && gpu > 40;
            if (thermal)
                f.Add(new Finding { Severity = Sev.Critical, Title = L.T("GPU is overheating and slowing itself down"), Detail = L.F($"The {nv.Name} is at {nv.TempC}°C and is lowering its clocks to cool off. Clean the dust out of the PC and check the case fans are spinning.") });
            else if (nv.TempC >= 83)
                f.Add(new Finding { Severity = Sev.Warning, Title = L.F($"GPU is hot ({nv.TempC}°C)"), Detail = L.T("Above about 83°C most cards start lowering their speed. Check airflow and dust.") });
            else
                f.Add(new Finding { Severity = Sev.Good, Title = L.F($"GPU temperature is fine ({nv.TempC}°C)"), Detail = $"{nv.Name} · {nv.PowerW:0} W · {nv.ClockMHz} MHz." });
            if (nv.VramTotal > 0 && (double)nv.VramUsed / nv.VramTotal > 0.92)
                f.Add(new Finding { Severity = Sev.Warning, Title = L.T("Video memory is almost full"), Detail = L.F($"{Fmt.Bytes(nv.VramUsed)} of {Fmt.Bytes(nv.VramTotal)} VRAM used. Lower texture quality, or close other apps using the GPU (browsers, Discord, recorders).") });
        }

        var rec = apps.Where(a => Recorders.Contains(a.Exe) || a.GpuEnc > 3).ToList();
        if (rec.Count > 0)
        {
            string names = string.Join(", ", rec.Select(r => r.Display).Distinct());
            f.Add(new Finding
            {
                Severity = Sev.Info,
                Title = L.F($"{names} recording in the background"),
                Detail = L.F($"Clip/replay recording keeps the video encoder busy and holds {Fmt.Bytes(rec.Sum(r => r.Mem))} of RAM. The impact is usually small, but turn it off if you don't use it, especially when RAM is tight."),
                Target = rec.OrderByDescending(r => r.Mem).First(),
            });
        }

        // ---------- Disk ----------
        if (disk >= 85)
        {
            string ioTop = string.Join(", ", avgIo.OrderByDescending(kv => kv.Value).Take(3).Select(kv => $"{DisplayOf(apps, kv.Key)} ({Fmt.Rate(kv.Value)})"));
            f.Add(new Finding
            {
                Severity = Sev.Warning,
                Title = L.T("Your disk is very busy"),
                Detail = L.F($"The disk was {disk:0}% busy. ") + (pagesIn > 100 ? L.F($"A lot of that is {os} swapping because RAM is full. ") : "") + L.F($"Most disk activity: {ioTop}."),
            });
        }
        foreach (var d in plat.Drives().Where(d => d.Total > 0 && 100.0 * d.Free / d.Total < 10).Take(2))
        {
            double freePct = 100.0 * d.Free / d.Total;
            f.Add(new Finding
            {
                Severity = freePct < 5 ? Sev.Critical : Sev.Warning,
                Title = L.F($"{d.Title} is almost full"),
                Detail = L.F($"Only {Fmt.Bytes(d.Free)} free ({freePct:0}%). The system needs free space for swap and updates, and games stutter when it runs out."),
                ActionLabel = L.T("Find what's using it"),
                ActionKey = "storage",
            });
        }

        // ---------- Network ----------
        var pg = last.Ping;
        if (pg.Count >= 5)
        {
            if (pg.LossPct >= 99)
                f.Add(new Finding { Severity = Sev.Warning, Title = L.T("Can't reach the internet test server"), Detail = L.F($"Pings to {pg.Host} aren't coming back. Either you're offline or something is blocking ping.") });
            else if (pg.LossPct >= 3 || pg.Avg >= 120 || pg.Jitter >= 30)
                f.Add(new Finding
                {
                    Severity = Sev.Warning,
                    Title = L.T("Your internet connection is unstable"),
                    Detail = L.F($"Ping to {pg.Host}: {pg.Avg:0} ms, jitter {pg.Jitter:0} ms, {pg.LossPct:0}% packets lost. Lag from this comes from your network (Wi‑Fi, router or provider), not your PC. Try a cable instead of Wi‑Fi and pause downloads."),
                });
            else
                f.Add(new Finding { Severity = Sev.Good, Title = L.T("Internet looks fine"), Detail = L.F($"{pg.Avg:0} ms ping, {pg.Jitter:0} ms jitter, {pg.LossPct:0}% packet loss to {pg.Host}.") });
        }
        double rx = recent.Average(x => x.NetRx);
        if (rx > 3 * Fmt.MB)
            f.Add(new Finding { Severity = Sev.Info, Title = L.T("Something is downloading"), Detail = L.F($"{Fmt.Rate(rx)} coming in. Downloads (Steam, system updates, browsers, launchers) can raise your ping in online games.") });

        if (avgCpu.TryGetValue("MsMpEng.exe", out double def) && def >= 10)
            f.Add(new Finding { Severity = Sev.Info, Title = L.T("Windows Defender is scanning"), Detail = L.F($"Defender is using {def:0}% CPU. Scans usually finish on their own. It's safe to wait it out.") });

        // ---------- Leaks ----------
        var leakers = apps.Where(a => a.Handles >= 100_000).OrderByDescending(a => a.Handles).ToList();
        foreach (var a in leakers)
        {
            string handles = a.Handles.ToString("N0");
            f.Add(new Finding
            {
                Severity = a.Handles >= 500_000 ? Sev.Critical : Sev.Warning,
                Title = L.F($"{a.Display} is leaking memory ({handles} handles)"),
                Detail = L.F($"A normal app holds a few hundred to a few thousand handles. {a.Display} ({a.Exe}) has {handles}. Every one of them uses kernel memory that games can't use, and the number keeps growing the longer your PC is on. Restarting the app frees it instantly. Updating or reinstalling it may stop the leak."),
                ActionLabel = a.IsSystem ? null : L.T("End it now"),
                ActionKey = a.IsSystem ? null : "kill",
                Target = a,
            });
        }
        if (win && last.KernelMem > 0.9 * Fmt.GB)
            f.Add(new Finding
            {
                Severity = Sev.Warning,
                Title = L.T("Windows kernel memory is unusually high"),
                Detail = L.F($"Non-paged pool is {Fmt.Bytes(last.KernelMem)} (normal is under ~500 MB). That RAM can't be used by games. ") +
                         (leakers.Count > 0
                             ? L.F($"The likely cause is the handle leak in {leakers[0].Display} (see above). Ending it should bring this down.")
                             : L.T("It's almost always a driver leak (network, RGB/peripheral software or anti-cheat drivers). A restart frees it.")),
            });
        if (last.Uptime.TotalDays >= 3)
        {
            int days = (int)last.Uptime.TotalDays;
            f.Add(new Finding { Severity = Sev.Info, Title = L.F($"Your PC has been on for {days} days"), Detail = L.T("A restart clears leaked memory and finishes pending updates.") });
        }
        if (last.ProcessCount > 300)
        {
            string many = Top(apps.Where(a => !a.IsSystem), a => a.Pids.Count, a => $"{a.Pids.Count}", 5);
            f.Add(new Finding { Severity = Sev.Info, Title = L.F($"{last.ProcessCount} processes are running"), Detail = L.F($"That's a lot. Apps built on web tech run many processes each: {many}.") });
        }
        if (powerPlan != null && powerPlan.Contains("saver", StringComparison.OrdinalIgnoreCase))
            f.Add(new Finding { Severity = Sev.Warning, Title = L.T("Power saving mode is on"), Detail = L.T("Your CPU speed is being limited to save power."), ActionLabel = L.T("Change power mode"), ActionKey = "boost" });

        SpecChecks.Add(f, specs, game);
        return f.OrderBy(x => x.Severity).ToList();
    }

    /// <summary>Plain-text summary to paste into Discord, a forum post or a support ticket.</summary>
    public static string Report(List<Finding> findings, Snapshot s, AppGroup? game)
    {
        var sb = new System.Text.StringBuilder();
        string os = OperatingSystem.IsWindows() ? "Windows" : "Linux";
        sb.AppendLine(L.F($"Pulse lag report · {DateTime.Now:yyyy-MM-dd HH:mm} · {os}"));
        sb.AppendLine(L.F($"CPU {s.Cpu:0}% · RAM {(s.RamTotal - s.RamAvail) / Fmt.GB:0.0}/{s.RamTotal / Fmt.GB:0.0} GB · GPU {s.Gpu:0}% · ping {s.Ping.Avg:0} ms ({s.Ping.LossPct:0}% loss)"));
        if (game != null) sb.AppendLine(L.F($"Game: {game.Display} · CPU {game.Cpu:0}% · RAM {Fmt.Bytes(game.Mem)} · GPU {game.Gpu:0}%"));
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

/// <summary>
/// Plain-English notes on common processes and whether ending them is safe. Text is English and
/// translated at display time (keys live in Assets/Lang/*.json). Anything not listed here gets a
/// description built from the file, its services or its package (see Common.Explain).
/// </summary>
public static class Knowledge
{
    public enum Safety { Essential, Caution, Safe }

    const Safety E = Safety.Essential, C = Safety.Caution, S = Safety.Safe;

    static readonly Dictionary<string, (string What, Safety S)> Db = new(StringComparer.OrdinalIgnoreCase)
    {
        // ---- Windows core ----
        ["System"] = ("The Windows kernel itself.", E),
        ["Registry"] = ("Holds the Windows registry in memory.", E),
        ["Secure System"] = ("Windows security features that run isolated from the rest of the system.", E),
        ["Memory Compression"] = ("Compresses unused memory so more fits in RAM. Big numbers here mean RAM is tight.", E),
        ["smss"] = ("Session Manager: starts your Windows session.", E),
        ["csrss"] = ("Client/Server Runtime: core part of Windows.", E),
        ["wininit"] = ("Starts core Windows services at boot.", E),
        ["winlogon"] = ("Handles signing in, locking and signing out.", E),
        ["services"] = ("Service Control Manager: runs all Windows services.", E),
        ["lsass"] = ("Local Security Authority: passwords and sign-in security.", E),
        ["LsaIso"] = ("Isolated part of Windows sign-in security (Credential Guard).", E),
        ["svchost"] = ("Service Host: runs Windows services in groups. Many copies are normal.", E),
        ["dwm"] = ("Desktop Window Manager: draws every window on screen.", E),
        ["fontdrvhost"] = ("Font driver host: renders fonts securely.", E),
        ["sihost"] = ("Shell Infrastructure Host: parts of the desktop UI.", E),
        ["MsMpEng"] = ("Microsoft Defender Antivirus scanning engine.", E),
        ["MpDefenderCoreService"] = ("Microsoft Defender core service.", E),
        ["NisSrv"] = ("Microsoft Defender network protection.", E),
        ["SgrmBroker"] = ("Windows System Guard: checks that Windows started securely.", E),
        ["WUDFHost"] = ("Hosts user-mode drivers (USB devices, sensors, fingerprint readers).", E),
        ["dasHost"] = ("Device Association: pairs Bluetooth and network devices.", C),
        ["spoolsv"] = ("Print spooler.", C),
        ["audiodg"] = ("Windows audio engine (sound effects and mixing).", C),
        ["explorer"] = ("Windows Explorer: the taskbar, Start menu and file windows. Ending it hides the taskbar until it restarts.", C),
        ["ctfmon"] = ("Text input (keyboard layouts, IME, touch keyboard).", C),
        ["conhost"] = ("Console window host for command-line programs.", S),
        ["OpenConsole"] = ("Console host used by Windows Terminal.", S),
        ["dllhost"] = ("COM surrogate: runs bits of other programs (thumbnails etc.).", S),
        ["RuntimeBroker"] = ("Checks permissions for Microsoft Store apps.", S),
        ["backgroundTaskHost"] = ("Runs background tasks for Microsoft Store apps.", S),
        ["ApplicationFrameHost"] = ("Draws the windows of Microsoft Store apps.", C),
        ["SearchHost"] = ("Windows Search box in the taskbar.", S),
        ["SearchApp"] = ("Windows Search box in the taskbar.", S),
        ["SearchIndexer"] = ("Indexes files so Windows Search is fast. Can use disk after big changes.", C),
        ["SearchProtocolHost"] = ("Helper for the Windows Search indexer.", S),
        ["SearchFilterHost"] = ("Helper for the Windows Search indexer.", S),
        ["StartMenuExperienceHost"] = ("The Start menu.", C),
        ["ShellExperienceHost"] = ("Taskbar pop-ups: clock, notifications, network and volume panels.", C),
        ["ShellHost"] = ("Quick Settings and other taskbar panels.", C),
        ["TextInputHost"] = ("Touch keyboard, emoji panel and handwriting input.", S),
        ["LockApp"] = ("The lock screen.", S),
        ["Widgets"] = ("Windows Widgets board.", S),
        ["WidgetService"] = ("Background service for Windows Widgets.", S),
        ["WidgetBoard"] = ("Windows Widgets board.", S),
        ["PhoneExperienceHost"] = ("Phone Link: connects your phone to Windows.", S),
        ["CrossDeviceService"] = ("Shares things between your PC and phone (Phone Link, nearby sharing).", S),
        ["SystemSettings"] = ("The Windows Settings app.", S),
        ["Taskmgr"] = ("Windows Task Manager.", S),
        ["smartscreen"] = ("Microsoft Defender SmartScreen: checks downloads and apps for danger.", C),
        ["SecurityHealthService"] = ("Windows Security service (status of antivirus, firewall, updates).", E),
        ["SecurityHealthSystray"] = ("Windows Security icon in the taskbar tray.", S),
        ["TiWorker"] = ("Windows Update installer. Busy while updates install.", C),
        ["TrustedInstaller"] = ("Windows Modules Installer: installs updates and Windows features.", C),
        ["MoUsoCoreWorker"] = ("Windows Update: checks for and downloads updates.", C),
        ["WmiPrvSE"] = ("WMI provider: answers system-info queries from apps.", C),
        ["CompPkgSrv"] = ("Component Package Support: helps Store apps use system features.", S),
        ["UserOOBEBroker"] = ("Windows setup helper that finishes first-run steps.", S),
        ["GameBar"] = ("Xbox Game Bar overlay (Win+G).", S),
        ["GameBarFTServer"] = ("Xbox Game Bar background helper.", S),
        ["GameBarPresenceWriter"] = ("Tells Xbox Game Bar which game is running.", S),
        ["gamingservices"] = ("Xbox Gaming Services: needed for Game Pass and Microsoft Store games.", C),
        ["gamingservicesnet"] = ("Xbox Gaming Services network helper.", C),
        ["XboxPcApp"] = ("Xbox app.", S),
        ["msedgewebview2"] = ("Edge WebView2: the built-in browser engine many apps use for their windows.", C),
        ["OneDrive"] = ("OneDrive file sync.", S),
        ["Teams"] = ("Microsoft Teams.", S),
        ["ms-teams"] = ("Microsoft Teams.", S),
        ["Copilot"] = ("Microsoft Copilot.", S),
        ["vmmem"] = ("Memory and CPU used by virtual machines (WSL, Docker, Windows Sandbox).", C),
        ["vmmemWSL"] = ("Memory and CPU used by Linux running under WSL.", C),
        ["wslservice"] = ("Windows Subsystem for Linux service.", C),
        ["powershell"] = ("Windows PowerShell command line.", S),
        ["pwsh"] = ("PowerShell command line.", S),
        ["cmd"] = ("Command Prompt.", S),
        ["WindowsTerminal"] = ("Windows Terminal.", S),
        // ---- Graphics and audio drivers ----
        ["NVDisplay.Container"] = ("NVIDIA display driver service (control panel, display settings).", C),
        ["nvcontainer"] = ("NVIDIA app container (overlay, ShadowPlay, driver updates).", C),
        ["NVIDIA Overlay"] = ("NVIDIA in-game overlay and instant replay.", S),
        ["NVIDIA Share"] = ("NVIDIA instant replay and recording.", S),
        ["NVIDIA Web Helper"] = ("NVIDIA app web helper (login, driver downloads).", S),
        ["nvsphelper64"] = ("NVIDIA ShadowPlay helper (recording hotkeys).", S),
        ["NVIDIA app"] = ("NVIDIA app (drivers, game settings, recording).", S),
        ["amdfendrsr"] = ("AMD crash and problem reporting service.", S),
        ["AMDRSServ"] = ("AMD Radeon Software service.", C),
        ["RadeonSoftware"] = ("AMD Radeon Software.", S),
        ["atieclxx"] = ("AMD display driver helper (hotkeys, display events).", C),
        ["igfxEM"] = ("Intel graphics driver helper (display events and hotkeys).", C),
        ["RtkAudUService64"] = ("Realtek audio driver service.", C),
        ["NahimicSvc64"] = ("Nahimic audio effects service.", C),
        ["NahimicSvc32"] = ("Nahimic audio effects service.", C),
        ["WavesSvc64"] = ("Waves MaxxAudio effects service.", C),
        ["FxSound"] = ("FxSound audio enhancer.", S),
        // ---- Games, launchers, anti-cheat ----
        ["RobloxPlayerBeta"] = ("Roblox game client.", S),
        ["RobloxStudioBeta"] = ("Roblox Studio.", S),
        ["RobloxCrashHandler"] = ("Roblox crash reporter. Runs next to the game.", S),
        ["steam"] = ("Steam client.", S),
        ["steamwebhelper"] = ("Steam's built-in browser (store, library, chat). Closing it breaks the Steam window until Steam restarts.", C),
        ["steamservice"] = ("Steam Client Service: installs games and runs Steam's anti-cheat checks.", S),
        ["gameoverlayui"] = ("Steam in-game overlay.", S),
        ["EpicGamesLauncher"] = ("Epic Games Launcher.", S),
        ["EpicWebHelper"] = ("Epic Games Launcher's built-in browser.", S),
        ["EOSOverlayRenderer-Win64-Shipping"] = ("Epic Online Services overlay shown in Epic games.", S),
        ["EADesktop"] = ("EA app.", S),
        ["EABackgroundService"] = ("EA app background service (updates, game installs).", S),
        ["EA"] = ("EA app.", S),
        ["upc"] = ("Ubisoft Connect.", S),
        ["UbisoftConnect"] = ("Ubisoft Connect.", S),
        ["Battle.net"] = ("Battle.net launcher (Blizzard / Activision games).", S),
        ["Agent"] = ("Blizzard update agent for Battle.net games.", S),
        ["RiotClientServices"] = ("Riot Client (League of Legends, VALORANT).", S),
        ["LeagueClient"] = ("League of Legends client.", S),
        ["GalaxyClient"] = ("GOG Galaxy launcher.", S),
        ["javaw"] = ("Java program without a console. Often Minecraft.", S),
        ["java"] = ("Java program. Often Minecraft or a game server.", S),
        ["MinecraftLauncher"] = ("Minecraft Launcher.", S),
        ["CurseForge"] = ("CurseForge mod manager.", S),
        ["Overwolf"] = ("Overwolf in-game app platform (overlays, stats apps).", S),
        ["EasyAntiCheat"] = ("Easy Anti-Cheat: required by some online games while they run.", C),
        ["EasyAntiCheat_EOS"] = ("Easy Anti-Cheat: required by some online games while they run.", C),
        ["BEService"] = ("BattlEye anti-cheat: required by some online games while they run.", C),
        ["vgc"] = ("Riot Vanguard anti-cheat service. VALORANT and League won't start without it.", C),
        ["vgtray"] = ("Riot Vanguard tray icon.", S),
        ["FACEIT"] = ("FACEIT client and anti-cheat.", S),
        ["LDPlayer"] = ("LDPlayer Android emulator.", S),
        ["dnplayer"] = ("LDPlayer Android emulator window.", S),
        ["Ld9BoxHeadless"] = ("LDPlayer virtual machine (runs Android). Uses a lot of RAM while open.", S),
        ["wallpaper64"] = ("Wallpaper Engine animated wallpaper. Can use GPU while you play.", S),
        ["wallpaper32"] = ("Wallpaper Engine animated wallpaper. Can use GPU while you play.", S),
        ["MSIAfterburner"] = ("MSI Afterburner GPU tuning and monitoring.", S),
        ["RTSS"] = ("RivaTuner Statistics Server: FPS counter and frame limiter overlay.", S),
        // ---- Peripherals and RGB ----
        ["NGenuity2Helper"] = ("HyperX NGENUITY background helper for headset/mouse/keyboard lighting and settings. Known to leak handles on some versions.", S),
        ["NGenuity2"] = ("HyperX NGENUITY peripheral software.", S),
        ["RazerAppEngine"] = ("Razer Synapse: Razer device settings and lighting.", S),
        ["RazerCentralService"] = ("Razer Central background service.", S),
        ["Razer Synapse Service"] = ("Razer Synapse background service.", S),
        ["lghub"] = ("Logitech G HUB: settings for Logitech mice, keyboards and headsets.", S),
        ["lghub_agent"] = ("Logitech G HUB background agent (applies device settings).", S),
        ["lghub_system_tray"] = ("Logitech G HUB tray icon.", S),
        ["iCUE"] = ("Corsair iCUE: lighting and settings for Corsair devices.", S),
        ["SteelSeriesGG"] = ("SteelSeries GG: settings for SteelSeries devices.", S),
        ["SteelSeriesEngine"] = ("SteelSeries Engine device service.", S),
        ["ArmouryCrate"] = ("ASUS Armoury Crate: lighting, fans and device settings.", S),
        ["ArmouryCrateService"] = ("ASUS Armoury Crate background service.", C),
        // ---- Chat, media, browsers, tools ----
        ["Discord"] = ("Discord chat and voice.", S),
        ["Spotify"] = ("Spotify music player.", S),
        ["claude"] = ("The Claude desktop app.", S),
        ["ChatGPT"] = ("ChatGPT desktop app.", S),
        ["WhatsApp"] = ("WhatsApp desktop app.", S),
        ["WhatsApp.Root"] = ("WhatsApp desktop app.", S),
        ["Telegram"] = ("Telegram desktop app.", S),
        ["brave"] = ("Brave browser. One process per tab and extension is normal.", S),
        ["chrome"] = ("Google Chrome. One process per tab and extension is normal.", S),
        ["msedge"] = ("Microsoft Edge browser.", S),
        ["firefox"] = ("Firefox browser.", S),
        ["opera"] = ("Opera browser.", S),
        ["Medal"] = ("Medal clip-recording app.", S),
        ["MedalEncoder"] = ("Medal's recorder: keeps a replay buffer using the GPU video encoder.", S),
        ["obs64"] = ("OBS Studio streaming/recording.", S),
        ["Obsidian"] = ("Obsidian notes app.", S),
        ["Code"] = ("Visual Studio Code.", S),
        ["devenv"] = ("Visual Studio.", S),
        ["VBCSCompiler"] = ("C# compiler server: stays running after a build to make the next one faster. Safe to end.", S),
        ["MSBuild"] = ("MSBuild: builds .NET and C++ projects.", S),
        ["dotnet"] = ("A .NET program or tool.", S),
        ["node"] = ("Node.js JavaScript program (often a developer tool or a part of another app).", S),
        ["python"] = ("Python program.", S),
        ["pythonw"] = ("Python program without a console window.", S),
        ["git"] = ("Git version control.", S),
        ["blender"] = ("Blender 3D.", S),
        ["Malwarebytes"] = ("Malwarebytes anti-malware.", S),
        ["MBAMService"] = ("Malwarebytes protection service.", C),
        ["mbamtray"] = ("Malwarebytes tray icon.", S),
        ["AvastSvc"] = ("Avast antivirus service.", C),
        ["AvastUI"] = ("Avast antivirus window.", S),
        ["IncrediBuild"] = ("IncrediBuild distributed build agent.", S),
        ["Pulse"] = ("This app.", S),
        // ---- Linux ----
        ["systemd"] = ("The Linux init system: starts and supervises everything.", E),
        ["init"] = ("The first process: starts and supervises everything else.", E),
        ["kthreadd"] = ("Starts the kernel's own worker threads.", E),
        ["systemd-journald"] = ("System log collector.", E),
        ["systemd-logind"] = ("Tracks user logins, sessions and power buttons.", E),
        ["systemd-udevd"] = ("Detects hardware being plugged in and loads drivers.", E),
        ["systemd-resolved"] = ("Looks up website names (DNS).", E),
        ["systemd-oomd"] = ("Ends apps before the system runs completely out of memory.", C),
        ["dbus-daemon"] = ("D-Bus: lets desktop apps talk to each other.", E),
        ["dbus-broker"] = ("D-Bus: lets desktop apps talk to each other.", E),
        ["NetworkManager"] = ("Manages your network connections.", E),
        ["wpa_supplicant"] = ("Connects to Wi‑Fi networks.", E),
        ["polkitd"] = ("Decides which actions need your password.", E),
        ["Xorg"] = ("X11 display server: draws your desktop.", E),
        ["Xwayland"] = ("Runs X11 apps on a Wayland desktop.", E),
        ["gnome-shell"] = ("GNOME desktop shell.", E),
        ["mutter"] = ("GNOME window manager.", E),
        ["kwin_wayland"] = ("KDE window manager / compositor.", E),
        ["kwin_x11"] = ("KDE window manager / compositor.", E),
        ["plasmashell"] = ("KDE Plasma desktop shell (panel, widgets).", C),
        ["gdm"] = ("GNOME login screen.", E),
        ["sddm"] = ("KDE login screen.", E),
        ["lightdm"] = ("Login screen.", E),
        ["pipewire"] = ("PipeWire: sound and screen sharing.", C),
        ["pipewire-pulse"] = ("PipeWire's PulseAudio compatibility (app sound).", C),
        ["wireplumber"] = ("PipeWire session manager (picks audio devices).", C),
        ["pulseaudio"] = ("PulseAudio sound server.", C),
        ["gvfsd"] = ("GNOME virtual file system (network drives, trash, phones).", C),
        ["tracker-miner-fs-3"] = ("GNOME file indexer for search. Can use disk after big changes.", S),
        ["baloo_file"] = ("KDE file indexer for search. Can use disk after big changes.", S),
        ["packagekitd"] = ("Software updates and app installs in the background.", C),
        ["snapd"] = ("Snap package service.", C),
        ["flatpak-session-helper"] = ("Flatpak app helper.", C),
        ["cupsd"] = ("Printing service.", C),
        ["avahi-daemon"] = ("Finds printers and devices on your network.", C),
        ["sshd"] = ("SSH server: lets you log in remotely.", C),
        ["cron"] = ("Runs scheduled tasks.", C),
        ["gamemoded"] = ("Feral GameMode: boosts performance while games run.", S),
        ["gamescope"] = ("Gamescope game compositor (Steam Deck style).", C),
        ["sober"] = ("Sober: runs Roblox on Linux.", S),
        ["wineserver"] = ("Wine/Proton server for Windows games.", C),
        ["wine64-preloader"] = ("Wine/Proton: runs a Windows program.", S),
        ["code"] = ("Visual Studio Code.", S),
        ["discord"] = ("Discord chat and voice.", S),
        ["spotify"] = ("Spotify music player.", S),
    };

    public static (string What, Safety S)? Lookup(string exe)
    {
        var key = exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe[..^4] : exe;
        if (Db.TryGetValue(key, out var v)) return v;
        // Linux kernel threads have names like kworker/3:1, ksoftirqd/0, rcu_preempt, migration/2
        if (key.StartsWith("kworker") || key.StartsWith("ksoftirqd") || key.StartsWith("migration/") || key.StartsWith("rcu_") ||
            key.StartsWith("cpuhp/") || key.StartsWith("irq/") || key.StartsWith("kswapd") || key.StartsWith("jbd2/") || key.StartsWith("idle_inject"))
            return ("Linux kernel thread: internal kernel work (drivers, memory, scheduling).", E);
        return null;
    }
}
