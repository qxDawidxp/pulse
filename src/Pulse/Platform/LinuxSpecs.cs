using System.Text.RegularExpressions;

namespace Pulse;

/// <summary>My PC page on Linux: /proc, /sys, xrandr. RAM stick details need root (the SMBIOS table is root-only).</summary>
internal sealed partial class LinuxPlatform
{
    static string Txt(string path)
    {
        try { return File.ReadAllText(path).Trim(); } catch { return ""; }
    }

    public PcSpecs Specs(Snapshot s)
    {
        var sp = new PcSpecs { Threads = Environment.ProcessorCount, RamTotal = (long)s.RamTotal };
        var hw = Hardware(s);
        sp.Os = $"{hw.Os} (kernel {Environment.OSVersion.Version})";
        sp.Cpu = hw.Cpu;
        Safe(() =>
        {
            var cores = new HashSet<string>();
            string phys = "0";
            foreach (var line in ReadLines("/proc/cpuinfo"))
            {
                if (line.StartsWith("physical id")) phys = line[(line.IndexOf(':') + 1)..].Trim();
                else if (line.StartsWith("core id")) cores.Add(phys + ":" + line[(line.IndexOf(':') + 1)..].Trim());
            }
            sp.Cores = cores.Count > 0 ? cores.Count : Environment.ProcessorCount;
            if (long.TryParse(Txt("/sys/devices/system/cpu/cpu0/cpufreq/cpuinfo_max_freq"), out long khz)) sp.MaxGhz = khz / 1e6;
        });
        sp.Board = $"{Txt("/sys/class/dmi/id/board_vendor")} {Txt("/sys/class/dmi/id/board_name")}".Trim();
        string bv = Txt("/sys/class/dmi/id/bios_version"), bd = Txt("/sys/class/dmi/id/bios_date");
        sp.Bios = bd.Length > 0 ? $"{bv} ({bd})" : bv;
        Safe(() =>
        {
            if (File.Exists("/sys/firmware/dmi/tables/DMI"))
            {
                var (sticks, slots) = Smbios.Memory(File.ReadAllBytes("/sys/firmware/dmi/tables/DMI"));
                sp.Ram.AddRange(sticks);
                sp.RamSlots = slots;
            }
        });
        sp.RamNeedsRoot = sp.Ram.Count == 0 && !IsAdmin;
        Safe(() => LinuxGpus(sp, s));
        Safe(() => LinuxDisplays(sp));
        Safe(() => LinuxDisks(sp));
        Safe(() => LinuxTweaks(sp));
        return sp;
    }

    static void Safe(Action a)
    {
        try { a(); }
        catch (Exception ex) { Log.Error(ex); }
    }

    static void LinuxGpus(PcSpecs sp, Snapshot s)
    {
        string nvVer = Txt("/sys/module/nvidia/version");
        if (s.GpuName.Length > 0)
            sp.Gpus.Add(new GpuSpec { Name = s.GpuName, Vram = s.VramTotal, Driver = nvVer.Length > 0 ? "NVIDIA " + nvVer : "" });
        foreach (var card in Directory.Exists("/sys/class/drm") ? Directory.GetDirectories("/sys/class/drm", "card?") : Array.Empty<string>())
        {
            string vendor = Txt(card + "/device/vendor");
            string name = vendor switch { "0x1002" => "AMD Radeon", "0x8086" => "Intel graphics", "0x10de" => "NVIDIA", _ => "" };
            if (name.Length == 0 || sp.Gpus.Any(g => g.Name.StartsWith(name.Split(' ')[0], StringComparison.OrdinalIgnoreCase))) continue;
            string driver = "";
            try { driver = Path.GetFileName(new DirectoryInfo(card + "/device/driver").ResolveLinkTarget(true)?.FullName ?? ""); } catch { }
            long.TryParse(Txt(card + "/device/mem_info_vram_total"), out long vram);
            sp.Gpus.Add(new GpuSpec { Name = name, Vram = vram, Driver = driver });
        }
    }

    static void LinuxDisplays(PcSpecs sp)
    {
        if (Environment.GetEnvironmentVariable("DISPLAY") == null) return;
        var (code, output) = Shell.Run("xrandr", "--query", 4000);
        if (code != 0) return;
        string? name = null;
        int w = 0, h = 0, hz = 0, max = 0;
        void Flush()
        {
            if (name != null && w > 0) sp.Displays.Add(new DisplaySpec { Name = name, Width = w, Height = h, Hz = hz, MaxHz = Math.Max(max, hz) });
            name = null; w = h = hz = max = 0;
        }
        foreach (var line in output.Split('\n'))
        {
            var c = Regex.Match(line, @"^(\S+) connected(?: primary)? (\d+)x(\d+)\+");
            if (c.Success) { Flush(); name = c.Groups[1].Value; w = int.Parse(c.Groups[2].Value); h = int.Parse(c.Groups[3].Value); continue; }
            if (!line.StartsWith(' ')) { if (line.Length > 0) Flush(); continue; }
            var m = Regex.Match(line, @"^\s+(\d+)x(\d+)\S*\s+(.*)$");
            if (name == null || !m.Success || int.Parse(m.Groups[1].Value) != w || int.Parse(m.Groups[2].Value) != h) continue;
            foreach (var tok in m.Groups[3].Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!double.TryParse(tok.TrimEnd('*', '+'), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double r)) continue;
                int ri = (int)Math.Round(r);
                max = Math.Max(max, ri);
                if (tok.Contains('*')) hz = ri;
            }
        }
        Flush();
    }

    static string DiskOf(string dev)
    {
        // /dev/nvme0n1p2 -> nvme0n1, /dev/dm-0 -> its first slave's disk
        string name = Path.GetFileName(dev);
        if (name.StartsWith("dm-") && Directory.Exists($"/sys/block/{name}/slaves"))
        {
            var slave = Directory.GetDirectories($"/sys/block/{name}/slaves").FirstOrDefault();
            if (slave != null) name = Path.GetFileName(slave);
        }
        if (Directory.Exists("/sys/block/" + name)) return name;
        try
        {
            var target = new DirectoryInfo("/sys/class/block/" + name).ResolveLinkTarget(true)?.FullName;
            if (target != null) return Path.GetFileName(Path.GetDirectoryName(target)!) ?? name;
        }
        catch { }
        return name;
    }

    static void LinuxDisks(PcSpecs sp)
    {
        var fs = new HashSet<string> { "ext4", "ext3", "btrfs", "xfs", "f2fs", "ntfs", "ntfs3", "fuseblk", "vfat", "exfat", "bcachefs", "zfs" };
        var byDisk = new Dictionary<string, DiskSpec>();
        foreach (var line in ReadLines("/proc/mounts"))
        {
            var p = line.Split(' ');
            if (p.Length < 3 || !p[0].StartsWith("/dev/") || !fs.Contains(p[2])) continue;
            string mount = p[1].Replace("\\040", " ");
            if (mount.StartsWith("/boot") || mount.StartsWith("/snap") || mount.StartsWith("/var/snap")) continue;
            string disk = DiskOf(p[0]);
            if (disk.StartsWith("loop")) continue;
            if (!byDisk.TryGetValue(disk, out var d))
            {
                string model = Txt($"/sys/block/{disk}/device/model");
                bool usb = false;
                try { usb = new DirectoryInfo($"/sys/block/{disk}").ResolveLinkTarget(true)?.FullName.Contains("/usb") == true; } catch { }
                long.TryParse(Txt($"/sys/block/{disk}/size"), out long sectors);
                d = new DiskSpec
                {
                    Model = model.Length > 0 ? model : disk, Size = sectors * 512,
                    Kind = usb ? "USB" : disk.StartsWith("nvme") ? "NVMe SSD" : Txt($"/sys/block/{disk}/queue/rotational") == "1" ? "HDD" : "SSD",
                };
                byDisk[disk] = d;
            }
            if (!d.Mounts.Contains(mount)) d.Mounts.Add(mount);
        }
        sp.Disks.AddRange(byDisk.Values.OrderBy(x => x.Mounts.Min()));
    }

    void LinuxTweaks(PcSpecs sp)
    {
        bool gm = new[] { "/usr/bin/gamemoded", "/usr/games/gamemoded", "/usr/libexec/gamemoded" }.Any(File.Exists);
        sp.Tweaks.Add(new Tweak
        {
            Id = "gamemoded", Name = L.T("Feral GameMode installed"), Recommended = true, CanChange = false, On = gm,
            Description = L.T("Switches the CPU to full speed and raises the game's priority while it runs. Install the 'gamemode' package, then add 'gamemoderun %command%' to a Steam game's launch options."),
        });
        string gov = Txt("/sys/devices/system/cpu/cpu0/cpufreq/scaling_governor");
        if (gov.Length > 0)
            sp.Tweaks.Add(new Tweak
            {
                Id = "governor", Name = L.F($"CPU governor: {gov}"), Recommended = null, CanChange = false, On = gov == "performance",
                Description = L.T("How the kernel picks CPU speed. 'performance' always runs at full speed; 'schedutil' and 'powersave' (with intel_pstate/amd-pstate) ramp up when needed and are fine for gaming."),
            });
        if (int.TryParse(Txt("/proc/sys/vm/swappiness"), out int sw))
            sp.Tweaks.Add(new Tweak
            {
                Id = "swappiness", Name = L.F($"Swappiness: {sw}"), Recommended = null, CanChange = false, On = sw <= 20,
                Description = L.T("How eagerly Linux moves memory to swap. Lower values (10–20) keep games in RAM longer. Change with: sudo sysctl vm.swappiness=10"),
            });
    }

    public string? SetTweak(Tweak t, bool on) => L.T("Pulse can't change this one.");
}
