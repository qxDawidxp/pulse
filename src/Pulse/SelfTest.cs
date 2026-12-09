using System.Diagnostics;
using System.Text;

namespace Pulse;

/// <summary>
/// Pulse --selftest [--out file]: exercises the platform backend without opening a window and prints a
/// report. Used by the release build to prove each platform works on a real machine.
/// </summary>
internal static class SelfTest
{
    /// <summary>Pulse --community-test --out file: sends a throwaway report to the community server, reads stats, deletes it.</summary>
    public static int CommunityTest()
    {
        var sb = new StringBuilder();
        var plat = IPlatform.Create();
        plat.Sample();
        Thread.Sleep(1000);
        var s = plat.Sample();
        var hw = plat.Hardware(s);
        sb.AppendLine($"hardware: {hw}");
        string id = "ffffffff-0000-4000-8000-" + Guid.NewGuid().ToString("N")[..12];
        var r = new SessionReport
        {
            InstallId = id, Os = hw.Os, Cpu = hw.Cpu, Gpu = hw.Gpu, RamGb = hw.RamGb, VramGb = hw.VramGb,
            Game = "PulseSelfTest.exe", GameName = "Pulse self-test", Minutes = 5, CpuAvg = 10, GpuAvg = 20, RamPeak = 70,
            Verdict = "smooth", AppVersion = Updater.Current.ToString(),
        };
        sb.AppendLine("preview:\n" + r.Preview());
        bool sent = Community.SendAsync(r).GetAwaiter().GetResult();
        sb.AppendLine($"sent: {sent}");
        var stats = Community.StatsAsync(r.Game, hw.Gpu, hw.RamGb).GetAwaiter().GetResult();
        sb.AppendLine($"stats reachable: {stats != null} (1 PC is below the privacy threshold, so groups should be empty: {stats?.Everyone == null})");
        var deleted = Community.DeleteAsync(id).GetAwaiter().GetResult();
        sb.AppendLine($"deleted: {deleted}");
        if (Program.Arg("--out") is { } outFile) File.WriteAllText(outFile, sb.ToString());
        return sent && stats != null && deleted == 1 ? 0 : 1;
    }

    /// <summary>Pulse --update-test --out file: checks GitHub and installs a newer release without any window.</summary>
    public static int UpdateTest()
    {
        var sb = new StringBuilder($"current {Updater.Current}, exe {Environment.ProcessPath}\n");
        var (info, err) = Updater.CheckAsync().GetAwaiter().GetResult();
        sb.AppendLine(err != null ? $"check error: {err}" : info == null ? "up to date" : $"found {info.Version}: asset={info.AssetName} sums={(info.SumsUrl != null)}");
        int code = 0;
        if (info != null)
        {
            var e = Updater.InstallAsync(info, new Progress<double>()).GetAwaiter().GetResult();
            sb.AppendLine(e == null ? "installed OK (new version started)" : "install error: " + e);
            code = e == null ? 0 : 1;
        }
        if (Program.Arg("--out") is { } outFile) File.WriteAllText(outFile, sb.ToString());
        return code;
    }

    public static int Run(string[] args)
    {
        var sb = new StringBuilder();
        int failures = 0;
        void Check(string what, bool ok, string detail)
        {
            sb.AppendLine($"{(ok ? "PASS" : "FAIL")}  {what}: {detail}");
            if (!ok) failures++;
        }
        try
        {
            var sw = Stopwatch.StartNew();
            var plat = IPlatform.Create();
            sb.AppendLine($"Pulse {Updater.Current} self-test on {plat.Name} ({Environment.OSVersion}), {Environment.ProcessorCount} CPUs, admin={plat.IsAdmin}");
            Snapshot s = plat.Sample();
            var times = new List<double>();
            for (int i = 0; i < 3; i++)
            {
                Thread.Sleep(1000);
                var t = Stopwatch.StartNew();
                s = plat.Sample();
                times.Add(t.Elapsed.TotalMilliseconds);
            }
            Check("sample", s.Procs.Count > 5, $"{s.ProcessCount} processes, {s.ThreadCount} threads, sample took {times.Average():0} ms");
            Check("cpu", s.Cpu >= 0 && s.Cpu <= 100, $"{s.Cpu:0.0}%  {s.CpuGHz:0.00} GHz  temp {(s.CpuTempC is double c ? $"{c:0}°C" : "n/a")}");
            Check("ram", s.RamTotal > 0 && s.RamAvail <= s.RamTotal, $"{(s.RamTotal - s.RamAvail) / Fmt.GB:0.0} / {s.RamTotal / Fmt.GB:0.0} GB, swapping {s.PagesIn:0}/s");
            Check("disk+net", s.DiskActive >= 0, $"disk {s.DiskActive:0}% {Fmt.Rate(s.DiskBytes)}, net ↓{Fmt.Rate(s.NetRx)} ↑{Fmt.Rate(s.NetTx)}");
            sb.AppendLine($"INFO  gpu: {(s.GpuName.Length > 0 ? s.GpuName : "none detected")} {s.Gpu:0}%  vram {Fmt.Bytes(s.VramUsed)}");
            sb.AppendLine($"INFO  uptime {Fmt.Span(s.Uptime)}");

            var apps = AppGroup.Build(s);
            sb.AppendLine("INFO  top apps: " + string.Join(", ", apps.OrderByDescending(a => a.Mem).Take(6).Select(a => $"{a.Display} {Fmt.Bytes(a.Mem)}")));
            var mine = s.Procs.FirstOrDefault(p => p.Pid == Environment.ProcessId);
            Check("self found", mine != null, mine != null ? $"{mine.Display} ({mine.Exe}) {Fmt.Bytes(mine.PrivateWs)}" : "missing");
            if (mine != null)
            {
                var d = plat.Details(mine, s);
                Check("details", d.Sections.Count >= 2, string.Join(" | ", d.Sections.Select(x => $"{x.Header}:{x.Lines.Count}")));
            }
            // how many processes get a real explanation instead of the "unknown" fallback
            var unknown = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
            int explained = 0;
            foreach (var p in s.Procs)
            {
                var d = plat.Details(p, s);
                if (d.Safety == L.T("Unknown. End it only if you know what it is.")) unknown.Add(p.Exe);
                else explained++;
            }
            sb.AppendLine($"INFO  process notes: {explained} of {s.Procs.Count} explained; unknown: {(unknown.Count == 0 ? "none" : string.Join(", ", unknown))}");

            var sw2 = Stopwatch.StartNew();
            var specs = plat.Specs(s);
            Check("specs", specs.Cpu.Length > 0 && specs.Threads > 0,
                $"{specs.Cores}C/{specs.Threads}T, {specs.Ram.Count} RAM sticks in {specs.RamSlots} slots, {specs.Gpus.Count} GPUs, {specs.Displays.Count} displays, {specs.Disks.Count} drives, {specs.Tweaks.Count} settings, took {sw2.ElapsedMilliseconds} ms");
            sb.AppendLine("INFO  " + specs.Text(null).Replace("\n", "\nINFO  "));
            foreach (var t in specs.Tweaks) sb.AppendLine($"INFO  setting {t.Id}: {(t.On ? "on" : "off")}{(t.Good ? "" : " (not recommended)")}");
            var checks = new List<Finding>();
            SpecChecks.Add(checks, specs, null);
            foreach (var chk in checks) sb.AppendLine($"INFO  check: {chk.Title}");
            var startEntries = plat.Startup();
            sb.AppendLine($"INFO  startup entries: {startEntries.Count} ({startEntries.Count(i => i.Match.StartsWith("appx:"))} Store apps), " +
                          $"matched to running apps: {string.Join(", ", apps.Where(a => !a.IsSystem && startEntries.Any(i => i.Launches(a))).Select(a => a.Display))}");

            var mem = plat.MemoryStats();
            Check("memory stats", mem.PhysTotal > 0 && mem.PhysUsed > 0,
                $"used {Fmt.Bytes(mem.PhysUsed)} of {Fmt.Bytes(mem.PhysTotal)}, commit/swap {Fmt.Bytes(mem.CommitUsed)} of {Fmt.Bytes(mem.CommitTotal)}, cache {Fmt.Bytes(mem.Cache)}, standby {(mem.Standby < 0 ? "n/a" : Fmt.Bytes(mem.Standby))}, modified {(mem.Modified < 0 ? "n/a" : Fmt.Bytes(mem.Modified))}");
            var memAreas = plat.MemoryAreas();
            var sw3 = Stopwatch.StartNew();
            var memErr = plat.CleanMemory(memAreas.Where(a => a.Default).Select(a => a.Id).ToList(), new HashSet<int>());
            Thread.Sleep(400);
            var mem2 = plat.MemoryStats();
            sb.AppendLine($"INFO  memory clean ({string.Join(",", memAreas.Where(a => a.Default).Select(a => a.Id))}): freed {Fmt.Bytes(Math.Max(0, mem.PhysUsed - mem2.PhysUsed))} in {sw3.ElapsedMilliseconds} ms{(memErr != null ? ", note: " + memErr : "")}");

            var sw4 = Stopwatch.StartNew();
            var deb = plat.DebloatItems();
            var present = deb.Where(d => d.Present).ToList();
            if (OperatingSystem.IsWindows())
                Check("debloat", present.Count >= 10, $"{present.Count} items on this PC, {present.Count(d => d.Clean)} already clean, {present.Count(d => d.Recommended && !d.Clean)} recommended to clean, took {sw4.ElapsedMilliseconds} ms");
            foreach (var d in present.Where(d => !d.Clean).Take(60)) sb.AppendLine($"INFO  debloat [{d.Level}] {d.Name}{(d.Size > 0 ? " " + Fmt.Bytes(d.Size) : "")}");
            sb.AppendLine("INFO  scheduled-task startup items: " + string.Join(", ", startEntries.Where(i => i.Key.StartsWith("Task|")).Select(i => $"{i.Name} ({(i.Enabled ? "on" : "off")})")));
            sb.AppendLine("INFO  store startup items: " + string.Join(", ", startEntries.Where(i => i.Key.StartsWith("Appx|")).Select(i => $"{i.Name} ({(i.Enabled ? "on" : "off")})")));

            var drives = plat.Drives();
            Check("drives", drives.Count > 0, string.Join(", ", drives.Select(d => $"{d.Title} {d.Detail}")));
            var installed = plat.InstalledApps();
            sb.AppendLine($"INFO  installed: {installed.Count} ({string.Join(", ", installed.GroupBy(a => a.Source).Select(g => $"{g.Key} {g.Count()}"))})");
            var startup = plat.Startup();
            sb.AppendLine($"INFO  startup items: {startup.Count}");
            var clean = plat.CleanupItems();
            sb.AppendLine("INFO  cleanup: " + string.Join(", ", clean.Select(c => $"{c.Name} {Fmt.Bytes(plat.Measure(c))}")));
            sb.AppendLine($"INFO  power plans: {string.Join(", ", plat.PowerPlans().Select(p => p.Name + (p.Active ? "*" : "")))}");

            if (drives.Count > 0)
            {
                var root = OperatingSystem.IsWindows() ? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) : "/usr";
                var t = Stopwatch.StartNew();
                var r = new StorageScanner(plat.ScanExclusions(root)).Scan(root, CancellationToken.None);
                Check("scanner", r.Files > 0, $"{root}: {r.Files:N0} files, {Fmt.Bytes(r.Root.Size)} in {t.Elapsed.TotalSeconds:0.0} s");
            }

            var findings = LagDoctor.Analyze(plat, new[] { s }, null, apps, null);
            Check("lag doctor", findings.Count > 0, string.Join(" | ", findings.Take(4).Select(f => $"[{f.SeverityLabel}] {f.Title}")));
            sb.AppendLine($"INFO  memory used by Pulse: {Fmt.Bytes(Environment.WorkingSet)}, total {sw.Elapsed.TotalSeconds:0.0} s");
        }
        catch (Exception ex)
        {
            sb.AppendLine("FAIL  crashed: " + ex);
            failures++;
        }
        sb.AppendLine(failures == 0 ? "RESULT: all checks passed" : $"RESULT: {failures} check(s) failed");

        var text = sb.ToString();
        Console.Out.Write(text);
        if (Program.Arg("--out") is { } outFile) File.WriteAllText(outFile, text);
        return failures == 0 ? 0 : 1;
    }
}
