using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia.Media.Imaging;

namespace Pulse;

internal sealed partial class LinuxPlatform : IPlatform
{
    [DllImport("libc")] static extern uint geteuid();

    public string Name => "Linux";
    public bool IsAdmin { get; } = SafeEuid() == 0;
    public string AdminWord => "root";
    public string SystemWord => "system";
    public PingMonitor Ping { get; } = new();

    static uint SafeEuid() { try { return geteuid(); } catch { return 1000; } }

    public IReadOnlyCollection<string> Protected { get; } = new HashSet<string>
    {
        "systemd", "init", "kthreadd", "Xorg", "Xwayland", "gnome-shell", "kwin_wayland", "kwin_x11", "dbus-daemon",
        "dbus-broker", "NetworkManager", "systemd-logind", "systemd-journald", "gdm", "sddm", "lightdm", "pipewire", "wireplumber",
    };

    const double ClkTck = 100;
    static readonly long PageSize = Environment.SystemPageSize;
    readonly int _nCpu = Environment.ProcessorCount;
    readonly uint _myUid = SafeEuid();
    readonly Nvml _nv = new();
    readonly byte[] _buf = new byte[64 * 1024];
    readonly Stopwatch _sw = Stopwatch.StartNew();
    TimeSpan _prevT;
    readonly double _bootTime;

    sealed class PrevProc { public long StartTicks, CpuTicks, MajFlt, Io; }
    sealed class ProcMeta { public string Exe = "", Display = ""; public string? Path; public bool IsSystem; public uint Uid; }

    Dictionary<int, PrevProc> _prev = new();
    readonly Dictionary<(int, long), ProcMeta> _meta = new();
    long _prevBusy, _prevTotal, _prevSwapIn, _prevRx, _prevTx;
    readonly Dictionary<string, (long Sectors, long IoMs)> _prevDisk = new();
    string? _cpuTempPath;
    readonly string? _amdBusy, _amdVramUsed, _amdVramTotal;

    public LinuxPlatform()
    {
        foreach (var line in ReadLines("/proc/stat"))
            if (line.StartsWith("btime ")) double.TryParse(line[6..], NumberStyles.Float, CultureInfo.InvariantCulture, out _bootTime);
        _cpuTempPath = FindCpuTemp();
        try
        {
            foreach (var card in Directory.GetDirectories("/sys/class/drm", "card?"))
            {
                var busy = Path.Combine(card, "device", "gpu_busy_percent");
                if (!File.Exists(busy)) continue;
                _amdBusy = busy;
                _amdVramUsed = Path.Combine(card, "device", "mem_info_vram_used");
                _amdVramTotal = Path.Combine(card, "device", "mem_info_vram_total");
                break;
            }
        }
        catch { }
        Sample(); // prime the deltas
    }

    // ------------------------------------------------------------------ small fast file reads

    /// <summary>Reads a small /proc file into the shared buffer without allocating. Returns the length or -1.</summary>
    int Read(string path)
    {
        try
        {
            using var h = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            int total = 0, n;
            while (total < _buf.Length && (n = RandomAccess.Read(h, _buf.AsSpan(total), total)) > 0) total += n;
            return total;
        }
        catch { return -1; }
    }

    string? ReadText(string path)
    {
        int n = Read(path);
        return n < 0 ? null : Encoding.UTF8.GetString(_buf, 0, n);
    }

    static IEnumerable<string> ReadLines(string path)
    {
        try { return File.ReadLines(path).ToList(); } catch { return Array.Empty<string>(); }
    }

    static long ParseLong(ReadOnlySpan<byte> s)
    {
        long v = 0;
        foreach (var c in s)
        {
            if (c < '0' || c > '9') break;
            v = v * 10 + (c - '0');
        }
        return v;
    }

    static double ReadDouble(string? path)
    {
        try { return path != null && double.TryParse(File.ReadAllText(path).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0; }
        catch { return 0; }
    }

    // ------------------------------------------------------------------ sampling

    public Snapshot Sample()
    {
        var s = new Snapshot { Time = DateTime.Now };
        var now = _sw.Elapsed;
        double dt = Math.Max(0.05, (now - _prevT).TotalSeconds);
        _prevT = now;

        // CPU total from /proc/stat
        var stat = ReadText("/proc/stat");
        if (stat != null)
        {
            var first = stat.AsSpan(0, stat.IndexOf('\n'));
            var parts = first.ToString().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            long user = long.Parse(parts[1]), nice = long.Parse(parts[2]), sys = long.Parse(parts[3]), idle = long.Parse(parts[4]);
            long iowait = parts.Length > 5 ? long.Parse(parts[5]) : 0, irq = parts.Length > 6 ? long.Parse(parts[6]) : 0, soft = parts.Length > 7 ? long.Parse(parts[7]) : 0, steal = parts.Length > 8 ? long.Parse(parts[8]) : 0;
            long busy = user + nice + sys + irq + soft + steal, total = busy + idle + iowait;
            if (_prevTotal > 0 && total > _prevTotal) s.Cpu = Math.Clamp(100.0 * (busy - _prevBusy) / (total - _prevTotal), 0, 100);
            _prevBusy = busy;
            _prevTotal = total;
        }
        (s.CpuGHz, s.CpuPerf) = CpuFreq();
        if (_cpuTempPath != null) s.CpuTempC = ReadDouble(_cpuTempPath) / 1000;

        // Memory
        long memTotal = 0, memAvail = 0, commitLimit = 0, committed = 0, kernel = 0;
        foreach (var line in ReadLines("/proc/meminfo"))
        {
            if (line.StartsWith("SUnreclaim:") || line.StartsWith("KernelStack:") || line.StartsWith("PageTables:")) kernel += Kb(line);
            if (line.StartsWith("MemTotal:")) memTotal = Kb(line);
            else if (line.StartsWith("MemAvailable:")) memAvail = Kb(line);
            else if (line.StartsWith("CommitLimit:")) commitLimit = Kb(line);
            else if (line.StartsWith("Committed_AS:")) committed = Kb(line);
        }
        s.RamTotal = (ulong)memTotal;
        s.RamAvail = (ulong)memAvail;
        s.KernelMem = kernel;
        s.CommitLimit = (ulong)commitLimit;
        s.CommitUsed = (ulong)committed;
        foreach (var line in ReadLines("/proc/vmstat"))
            if (line.StartsWith("pswpin "))
            {
                long v = long.Parse(line[7..]);
                if (_prevSwapIn > 0) s.PagesIn = Math.Max(0, (v - _prevSwapIn) / dt);
                _prevSwapIn = v;
            }

        // Disk activity
        double maxActive = 0, bytes = 0;
        foreach (var line in ReadLines("/proc/diskstats"))
        {
            var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 13) continue;
            string name = f[2];
            if (name.StartsWith("loop") || name.StartsWith("ram") || name.StartsWith("zram") || name.StartsWith("dm-") || name.StartsWith("sr") || name.StartsWith("md")) continue;
            if (!Directory.Exists("/sys/block/" + name)) continue; // partitions aren't listed there
            long sectors = long.Parse(f[5]) + long.Parse(f[9]), ioMs = long.Parse(f[12]);
            if (_prevDisk.TryGetValue(name, out var p))
            {
                maxActive = Math.Max(maxActive, (ioMs - p.IoMs) / (dt * 1000) * 100);
                bytes += (sectors - p.Sectors) * 512.0 / dt;
            }
            _prevDisk[name] = (sectors, ioMs);
        }
        s.DiskActive = Math.Clamp(maxActive, 0, 100);
        s.DiskBytes = Math.Max(0, bytes);

        // Network
        long rx = 0, tx = 0;
        foreach (var line in ReadLines("/proc/net/dev").Skip(2))
        {
            int c = line.IndexOf(':');
            if (c < 0 || line[..c].Trim() == "lo") continue;
            var f = line[(c + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (f.Length < 9) continue;
            rx += long.Parse(f[0]);
            tx += long.Parse(f[8]);
        }
        if (_prevRx > 0) { s.NetRx = Math.Max(0, (rx - _prevRx) / dt); s.NetTx = Math.Max(0, (tx - _prevTx) / dt); }
        _prevRx = rx;
        _prevTx = tx;

        // GPU
        s.Nv = _nv.Read();
        Dictionary<int, (double Sm, double Enc)> gpuUse = new();
        Dictionary<int, long> gpuMem = new();
        if (s.Nv != null)
        {
            s.Gpu = s.Nv.Util;
            s.GpuName = s.Nv.Name;
            s.VramUsed = (long)s.Nv.VramUsed;
            s.VramTotal = (long)s.Nv.VramTotal;
            gpuUse = _nv.ProcessUtil();
            gpuMem = _nv.ProcessMemory();
        }
        else if (_amdBusy != null)
        {
            s.Gpu = ReadDouble(_amdBusy);
            s.VramUsed = (long)ReadDouble(_amdVramUsed);
            s.VramTotal = (long)ReadDouble(_amdVramTotal);
            s.GpuName = "AMD GPU";
        }

        // Processes
        var next = new Dictionary<int, PrevProc>(_prev.Count + 16);
        Span<long> fld = stackalloc long[22];
        var alive = new HashSet<(int, long)>();
        foreach (var dir in Directory.EnumerateDirectories("/proc"))
        {
            var name = Path.GetFileName(dir.AsSpan());
            if (name.Length == 0 || name[0] < '0' || name[0] > '9' || !int.TryParse(name, out int pid)) continue;
            int n = Read($"/proc/{pid}/stat");
            if (n <= 0) continue;
            var span = _buf.AsSpan(0, n);
            int lp = span.IndexOf((byte)'('), rp = span.LastIndexOf((byte)')');
            if (lp < 0 || rp < lp) continue;
            string comm = Encoding.UTF8.GetString(span.Slice(lp + 1, rp - lp - 1));
            var rest = span[(rp + 2)..];
            // fields after the name: 0 state, 1 ppid, 9 majflt, 11 utime, 12 stime, 17 threads, 19 starttime, 21 rss
            fld.Clear();
            int fi = 0, start = 0;
            for (int i = 0; i <= rest.Length && fi < 22; i++)
            {
                if (i == rest.Length || rest[i] == ' ')
                {
                    if (fi > 0) fld[fi] = ParseLong(rest[start..i]);
                    fi++;
                    start = i + 1;
                }
            }
            int ppid = (int)fld[1];
            long cpuTicks = fld[11] + fld[12], startTicks = fld[19], majflt = fld[9];
            int threads = (int)fld[17];
            long rssPages = fld[21];

            long priv = rssPages * PageSize;
            int m = Read($"/proc/{pid}/statm");
            if (m > 0)
            {
                var sm = _buf.AsSpan(0, m);
                int a = sm.IndexOf((byte)' ');
                var afterSize = sm[(a + 1)..];
                int b = afterSize.IndexOf((byte)' ');
                long resident = ParseLong(afterSize[..b]);
                long shared = ParseLong(afterSize[(b + 1)..]);
                priv = Math.Max(0, resident - shared) * PageSize;
                rssPages = resident;
            }

            long io = -1;
            int ioLen = Read($"/proc/{pid}/io");
            if (ioLen > 0) io = ParseIo(_buf.AsSpan(0, ioLen));

            alive.Add((pid, startTicks));
            var meta = Meta(pid, startTicks, comm, ppid);
            var pi = new ProcInfo
            {
                Pid = pid, ParentPid = ppid, Threads = threads, Exe = meta.Exe, Display = meta.Display, Path = meta.Path,
                PrivateWs = priv, WorkingSet = rssPages * PageSize, StartTicks = startTicks, IsSystem = meta.IsSystem,
            };
            if (_prev.TryGetValue(pid, out var p) && p.StartTicks == startTicks)
            {
                pi.Cpu = Math.Max(0, (cpuTicks - p.CpuTicks) / ClkTck / dt / _nCpu * 100);
                pi.HardFaults = Math.Max(0, (majflt - p.MajFlt) / dt);
                if (io >= 0 && p.Io >= 0) pi.IoBytes = Math.Max(0, (io - p.Io) / dt);
            }
            if (gpuUse.TryGetValue(pid, out var gu)) { pi.Gpu = gu.Sm; pi.GpuEncode = gu.Enc; }
            pi.Vram = gpuMem.GetValueOrDefault(pid);
            next[pid] = new PrevProc { StartTicks = startTicks, CpuTicks = cpuTicks, MajFlt = majflt, Io = io };
            s.ThreadCount += threads;
            s.Procs.Add(pi);
        }
        _prev = next;
        if (_meta.Count > alive.Count * 2)
            foreach (var k in _meta.Keys.Where(k => !alive.Contains(k)).ToList()) _meta.Remove(k);

        s.ProcessCount = s.Procs.Count;
        var up = ReadText("/proc/uptime");
        if (up != null && double.TryParse(up.Split(' ')[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var secs)) s.Uptime = TimeSpan.FromSeconds(secs);
        s.Ping = Ping.Stats();
        return s;
    }

    HardwareInfo? _hw;

    public HardwareInfo Hardware(Snapshot s)
    {
        if (_hw != null) return _hw;
        string os = "Linux", cpu = "";
        foreach (var line in ReadLines("/etc/os-release"))
            if (line.StartsWith("PRETTY_NAME=")) { os = line[12..].Trim('"'); break; }
        foreach (var line in ReadLines("/proc/cpuinfo"))
            if (line.StartsWith("model name")) { cpu = line[(line.IndexOf(':') + 1)..].Trim(); break; }
        return _hw = new HardwareInfo(os, cpu, s.GpuName, (int)Math.Round(s.RamTotal / Fmt.GB), (int)Math.Round(s.VramTotal / Fmt.GB));
    }

    static long Kb(string line)
    {
        var p = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return p.Length >= 2 && long.TryParse(p[1], out var v) ? v * 1024 : 0;
    }

    static long ParseIo(ReadOnlySpan<byte> s)
    {
        long total = 0;
        int i = s.IndexOf("read_bytes: "u8);
        if (i >= 0) total += ParseLong(s[(i + 12)..]);
        i = s.IndexOf("write_bytes: "u8);
        if (i >= 0) total += ParseLong(s[(i + 13)..]);
        return total;
    }

    (double GHz, double Perf) CpuFreq()
    {
        try
        {
            double cur = 0, max = 0;
            int n = 0;
            for (int i = 0; i < _nCpu; i++)
            {
                var c = ReadDouble($"/sys/devices/system/cpu/cpu{i}/cpufreq/scaling_cur_freq");
                if (c <= 0) continue;
                cur += c;
                max = Math.Max(max, ReadDouble($"/sys/devices/system/cpu/cpu{i}/cpufreq/cpuinfo_max_freq"));
                n++;
            }
            if (n == 0) return (0, 0);
            cur /= n;
            return (cur / 1e6, max > 0 ? cur / max * 100 : 0);
        }
        catch { return (0, 0); }
    }

    static string? FindCpuTemp()
    {
        try
        {
            foreach (var hw in Directory.GetDirectories("/sys/class/hwmon"))
            {
                var name = File.ReadAllText(Path.Combine(hw, "name")).Trim();
                if (name is "coretemp" or "k10temp" or "zenpower" or "cpu_thermal")
                {
                    var t = Path.Combine(hw, "temp1_input");
                    if (File.Exists(t)) return t;
                }
            }
        }
        catch { }
        return null;
    }

    ProcMeta Meta(int pid, long start, string comm, int ppid)
    {
        if (_meta.TryGetValue((pid, start), out var m)) return m;
        m = new ProcMeta { Exe = comm, Display = comm };
        bool kernelThread = pid == 2 || ppid == 2;
        if (!kernelThread)
        {
            try
            {
                var target = new FileInfo($"/proc/{pid}/exe").LinkTarget;
                if (target != null)
                {
                    target = target.Replace(" (deleted)", "");
                    m.Path = target;
                    m.Exe = Path.GetFileName(target);
                    if (m.Exe.Contains("wine") || m.Exe.Contains("preloader"))
                    {
                        // Windows game under Wine/Proton: show the .exe name instead of wine
                        var cmd = File.ReadAllText($"/proc/{pid}/cmdline").Split('\0')[0];
                        var exe = cmd.Split('/', '\\').LastOrDefault();
                        if (!string.IsNullOrEmpty(exe)) m.Exe = exe;
                    }
                }
            }
            catch { }
        }
        foreach (var line in ReadLines($"/proc/{pid}/status"))
            if (line.StartsWith("Uid:"))
            {
                var f = line.Split('\t', ' ', StringSplitOptions.RemoveEmptyEntries);
                if (f.Length > 1) uint.TryParse(f[1], out m.Uid);
                break;
            }
        m.IsSystem = kernelThread || (m.Uid != _myUid && m.Uid < 1000);
        m.Display = DesktopName(m.Exe) ?? m.Exe;
        _meta[(pid, start)] = m;
        return m;
    }

    public int ForegroundPid() => 0;

    // ------------------------------------------------------------------ .desktop files (names + icons)

    Dictionary<string, (string Name, string? Icon)>? _desktop;

    static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);

    Dictionary<string, (string Name, string? Icon)> Desktop()
    {
        if (_desktop != null) return _desktop;
        var d = new Dictionary<string, (string, string?)>(StringComparer.OrdinalIgnoreCase);
        var dirs = new[]
        {
            "/usr/share/applications", "/usr/local/share/applications", Path.Combine(Home, ".local/share/applications"),
            "/var/lib/flatpak/exports/share/applications", Path.Combine(Home, ".local/share/flatpak/exports/share/applications"),
            "/var/lib/snapd/desktop/applications",
        };
        foreach (var dir in dirs)
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.EnumerateFiles(dir, "*.desktop"))
            {
                try
                {
                    string? name = null, exec = null, icon = null, wm = null;
                    foreach (var line in File.ReadLines(file))
                    {
                        if (line.StartsWith('[') && line != "[Desktop Entry]") break;
                        if (name == null && line.StartsWith("Name=")) name = line[5..];
                        else if (exec == null && line.StartsWith("Exec=")) exec = line[5..];
                        else if (icon == null && line.StartsWith("Icon=")) icon = line[5..];
                        else if (wm == null && line.StartsWith("StartupWMClass=")) wm = line[15..];
                    }
                    if (name == null || exec == null) continue;
                    var tokens = exec.Split(' ', StringSplitOptions.RemoveEmptyEntries).Where(t => !t.Contains('=') && t != "env").ToList();
                    if (tokens.Count == 0) continue;
                    var bin = Path.GetFileName(tokens[0].Trim('"'));
                    if (bin == "flatpak" && tokens.Count > 1) bin = tokens.LastOrDefault(t => t.Contains('.') && !t.StartsWith('-')) ?? bin;
                    d.TryAdd(bin, (name, icon));
                    if (wm != null) d.TryAdd(wm, (name, icon));
                    d.TryAdd(Path.GetFileNameWithoutExtension(file), (name, icon));
                }
                catch { }
            }
        }
        return _desktop = d;
    }

    string? DesktopName(string exe) => Desktop().TryGetValue(exe, out var e) ? e.Name : null;

    readonly Dictionary<string, Bitmap?> _icons = new();

    public Bitmap? Icon(string? path, string exe)
    {
        string key = exe.Length > 0 ? exe : path ?? "";
        if (key.Length == 0) return null;
        if (_icons.TryGetValue(key, out var bmp)) return bmp;
        bmp = null;
        try
        {
            string? iconName = Desktop().TryGetValue(exe, out var e) ? e.Icon : null;
            var file = ResolveIcon(iconName);
            if (file != null)
            {
                using var fs = File.OpenRead(file);
                bmp = Bitmap.DecodeToWidth(fs, 32);
            }
        }
        catch { }
        _icons[key] = bmp;
        return bmp;
    }

    static string? ResolveIcon(string? icon)
    {
        if (string.IsNullOrEmpty(icon)) return null;
        if (icon.StartsWith('/')) return icon.EndsWith(".png") && File.Exists(icon) ? icon : null;
        var roots = new[]
        {
            "/usr/share/icons/hicolor", Path.Combine(Home, ".local/share/icons/hicolor"),
            "/var/lib/flatpak/exports/share/icons/hicolor", Path.Combine(Home, ".local/share/flatpak/exports/share/icons/hicolor"),
        };
        foreach (var size in new[] { "48x48", "64x64", "32x32", "128x128", "256x256" })
            foreach (var r in roots)
            {
                var p = Path.Combine(r, size, "apps", icon + ".png");
                if (File.Exists(p)) return p;
            }
        var pix = Path.Combine("/usr/share/pixmaps", icon + ".png");
        return File.Exists(pix) ? pix : null;
    }

    // ------------------------------------------------------------------ process details

    Dictionary<uint, string>? _users;

    string UserName(uint uid)
    {
        if (_users == null)
        {
            _users = new Dictionary<uint, string>();
            foreach (var line in ReadLines("/etc/passwd"))
            {
                var f = line.Split(':');
                if (f.Length > 2 && uint.TryParse(f[2], out var u)) _users[u] = f[0];
            }
        }
        return _users.TryGetValue(uid, out var n) ? n : uid.ToString();
    }

    public ProcDetail Details(ProcInfo p, Snapshot s)
    {
        var d = new ProcDetail { Title = p.Display, Subtitle = p.Exe };
        string dir = $"/proc/{p.Pid}";
        var facts = new ProcFacts
        {
            Exe = p.Exe, Display = p.Display, Path = p.Path, IsSystem = p.IsSystem, Parent = Common.ParentExe(p, s),
            KernelThread = p.Path == null && (p.ParentPid == 2 || p.Pid == 2),
            InSystemFolder = p.Path != null && (p.Path.StartsWith("/usr/lib/") || p.Path.StartsWith("/usr/libexec/") || p.Path.StartsWith("/usr/sbin/") || p.Path.StartsWith("/sbin/")),
        };
        // systemd service this process belongs to (from its control group)
        foreach (var line in ReadLines(dir + "/cgroup"))
        {
            var unit = line.Split('/').LastOrDefault() ?? "";
            if (unit.EndsWith(".service") && !unit.StartsWith("user@") && !unit.StartsWith("app-")) facts.Services.Add(unit[..^8]);
        }
        if (p.Path != null) (facts.Package, facts.PackageSummary) = PackageFor(p.Path);

        var status = new Dictionary<string, string>();
        foreach (var line in ReadLines(dir + "/status"))
        {
            int c = line.IndexOf(':');
            if (c > 0) status[line[..c]] = line[(c + 1)..].Trim();
        }

        var proc = new DetailSection { Header = L.T("PROCESS") };
        proc.Add(L.T("PID"), p.Pid.ToString());
        proc.Add(L.T("Parent"), Common.ParentText(p, s));
        if (_bootTime > 0 && p.StartTicks > 0)
        {
            var started = DateTimeOffset.FromUnixTimeSeconds((long)(_bootTime + p.StartTicks / ClkTck)).LocalDateTime;
            string ago = Fmt.Span(DateTime.Now - started);
            proc.Add(L.T("Started"), $"{started:yyyy-MM-dd HH:mm}  (" + L.F($"{ago} ago") + ")");
        }
        if (status.TryGetValue("Uid", out var uidLine) && uint.TryParse(uidLine.Split('\t', ' ')[0], out var uid)) proc.Add(L.T("User"), UserName(uid));
        if (status.TryGetValue("State", out var state)) proc.Add(L.T("State"), state);
        try
        {
            using var sp = Process.GetProcessById(p.Pid);
            proc.Add(L.T("Priority"), L.T(sp.PriorityClass.ToString()));
            proc.Add(L.T("CPU time used"), Fmt.Span(sp.TotalProcessorTime));
        }
        catch { }
        int fds = -1;
        try { fds = Directory.GetFiles(dir + "/fd").Length; } catch { }
        if (fds >= 0) proc.Add(L.T("Open files"), fds.ToString("N0"));
        if (status.TryGetValue("VmHWM", out var hwm)) proc.Add(L.T("Peak memory"), hwm);
        if (status.TryGetValue("VmSwap", out var swap) && swap != "0 kB") proc.Add(L.T("Swapped out"), swap);
        d.Sections.Add(proc);

        if (facts.Services.Count > 0) proc.Add(L.T("Services"), string.Join(", ", facts.Services));
        if (facts.Package != null) proc.Add(L.T("Package"), facts.Package);
        var live = Common.LiveSection(p, L.T("Open files"));
        d.Sections.Add(live);

        var file = new DetailSection { Header = L.T("FILE") };
        file.Add(L.T("Path"), p.Path);
        try
        {
            if (p.Path != null && File.Exists(p.Path))
            {
                var fi = new FileInfo(p.Path);
                file.Add(L.T("File size"), Fmt.Bytes(fi.Length));
                file.Add(L.T("Modified"), fi.LastWriteTime.ToString("yyyy-MM-dd HH:mm"));
            }
        }
        catch { }
        try { file.Add(L.T("Command line"), File.ReadAllText(dir + "/cmdline").Replace('\0', ' ').Trim()); } catch { }
        try { file.Add(L.T("Working folder"), new DirectoryInfo(dir + "/cwd").LinkTarget); } catch { }
        if (p.Path?.Contains("/flatpak/") == true) file.Add(L.T("Packaged as"), "Flatpak");
        else if (p.Path?.StartsWith("/snap/") == true) file.Add(L.T("Packaged as"), "Snap");
        d.Sections.Add(file);

        if (facts.Package == null && DesktopName(p.Exe) is { } appName && !string.Equals(appName, p.Exe, StringComparison.OrdinalIgnoreCase))
            facts.Description = appName;
        Common.Explain(d, facts);
        Common.AddChildren(d, p, s);
        d.Connections.AddRange(Connections(p.Pid));
        return d;
    }

    readonly Dictionary<string, (string?, string?)> _packages = new();

    /// <summary>Which system package installed this file, and its one-line description (apt, dnf or pacman).</summary>
    (string? Package, string? Summary) PackageFor(string path)
    {
        if (_packages.TryGetValue(path, out var cached)) return cached;
        (string?, string?) r = (null, null);
        var (c, o) = Shell.Run("dpkg", $"-S \"{path}\"", 3000);
        if (c == 0 && o.Contains(':'))
        {
            var pkg = o.Split('\n')[0].Split(':')[0].Split(',')[0].Trim();
            var (_, sum) = Shell.Run("dpkg-query", $"-W -f=${{binary:Summary}} {pkg}", 3000);
            r = (pkg, string.IsNullOrWhiteSpace(sum) ? null : sum.Trim());
        }
        else
        {
            (c, o) = Shell.Run("rpm", $"-qf --qf %{{NAME}}\\n%{{SUMMARY}} \"{path}\"", 3000);
            if (c == 0 && o.Length > 0)
            {
                var lines = o.Split('\n');
                r = (lines[0].Trim(), lines.Length > 1 ? lines[1].Trim() : null);
            }
            else
            {
                (c, o) = Shell.Run("pacman", $"-Qo \"{path}\"", 3000);
                var m = Regex.Match(o, @"is owned by (\S+)");
                if (c == 0 && m.Success)
                {
                    var pkg = m.Groups[1].Value;
                    var (_, info) = Shell.Run("pacman", $"-Qi {pkg}", 3000);
                    var desc = Regex.Match(info, @"^Description\s*:\s*(.+)$", RegexOptions.Multiline);
                    r = (pkg, desc.Success ? desc.Groups[1].Value.Trim() : null);
                }
            }
        }
        _packages[path] = r;
        return r;
    }

    static List<string> Connections(int pid)
    {
        var list = new List<string>();
        try
        {
            var inodes = new HashSet<string>();
            foreach (var fd in Directory.EnumerateFiles($"/proc/{pid}/fd"))
            {
                try
                {
                    var t = new FileInfo(fd).LinkTarget;
                    if (t != null && t.StartsWith("socket:[")) inodes.Add(t[8..^1]);
                }
                catch { }
            }
            if (inodes.Count == 0) return list;
            foreach (var (file, proto) in new[] { ("tcp", "TCP"), ("tcp6", "TCP"), ("udp", "UDP"), ("udp6", "UDP") })
                foreach (var line in ReadLines($"/proc/{pid}/net/{file}").Skip(1))
                {
                    var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (f.Length < 10 || !inodes.Contains(f[9])) continue;
                    var (_, lport) = Endpoint(f[1]);
                    var (raddr, rport) = Endpoint(f[2]);
                    if (proto == "TCP" && f[3] == "0A") list.Add(L.F($"TCP  listening on port {lport}"));
                    else if (proto == "UDP") list.Add(rport == 0 ? L.F($"UDP  port {lport}") : $"UDP  {raddr}:{rport}");
                    else list.Add($"TCP  {raddr}:{rport}  ·  " + (f[3] == "01" ? L.T("Connected") : L.T("Closing")));
                }
        }
        catch { }
        return list;
    }

    static (IPAddress, int) Endpoint(string hex)
    {
        var parts = hex.Split(':');
        int port = int.Parse(parts[1], NumberStyles.HexNumber);
        var a = parts[0];
        byte[] bytes = new byte[a.Length / 2];
        // /proc stores each 32-bit word in host (little-endian) order
        for (int w = 0; w < a.Length / 8; w++)
            for (int b = 0; b < 4; b++)
                bytes[w * 4 + b] = byte.Parse(a.AsSpan(w * 8 + (3 - b) * 2, 2), NumberStyles.HexNumber);
        return (new IPAddress(bytes), port);
    }

    // ------------------------------------------------------------------ startup (XDG autostart)

    static readonly string UserAutostart = Path.Combine(Home, ".config", "autostart");

    public List<StartupItem> Startup()
    {
        var byFile = new Dictionary<string, StartupItem>();
        foreach (var (dir, user) in new[] { ("/etc/xdg/autostart", false), (UserAutostart, true) })
        {
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.GetFiles(dir, "*.desktop"))
            {
                var kv = ParseDesktop(file);
                bool enabled = !(kv.GetValueOrDefault("Hidden") == "true" || kv.GetValueOrDefault("X-GNOME-Autostart-enabled") == "false");
                var name = Path.GetFileName(file);
                byFile[name] = new StartupItem
                {
                    Name = kv.GetValueOrDefault("Name", Path.GetFileNameWithoutExtension(file)),
                    Command = kv.GetValueOrDefault("Exec", ""),
                    Match = kv.GetValueOrDefault("Exec", "").Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault(t => !t.Contains("=") && t != "env") ?? "",
                    Where = user ? L.T("Just you") : L.T("All users"),
                    Key = file,
                    Extra = name,
                    CanChange = true,
                    Enabled = enabled,
                };
            }
        }
        var list = byFile.Values.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var it in list)
        {
            var bin = Path.GetFileName(it.Command.Split(' ', StringSplitOptions.RemoveEmptyEntries).FirstOrDefault() ?? "");
            it.Icon = Icon(null, bin);
        }
        return list;
    }

    static Dictionary<string, string> ParseDesktop(string file)
    {
        var d = new Dictionary<string, string>();
        try
        {
            foreach (var line in File.ReadLines(file))
            {
                if (line.StartsWith('[') && line != "[Desktop Entry]") break;
                int eq = line.IndexOf('=');
                if (eq > 0) d.TryAdd(line[..eq].Trim(), line[(eq + 1)..].Trim());
            }
        }
        catch { }
        return d;
    }

    /// <summary>Writes/edits a per-user copy in ~/.config/autostart (overrides the system entry, no root needed).</summary>
    public string? SetStartup(StartupItem it, bool enable)
    {
        try
        {
            Directory.CreateDirectory(UserAutostart);
            var target = Path.Combine(UserAutostart, it.Extra);
            var lines = File.ReadAllLines(File.Exists(target) ? target : it.Key).ToList();
            lines.RemoveAll(l => l.StartsWith("Hidden=") || l.StartsWith("X-GNOME-Autostart-enabled="));
            int at = lines.FindIndex(l => l == "[Desktop Entry]") + 1;
            lines.Insert(Math.Max(at, 1), enable ? "X-GNOME-Autostart-enabled=true" : "Hidden=true");
            File.WriteAllLines(target, lines);
            it.Enabled = enable;
            return null;
        }
        catch (Exception ex) { return ex.Message; }
    }

    static string SelfAutostart => Path.Combine(UserAutostart, "pulse.desktop");
    public bool StartsWithSystem => File.Exists(SelfAutostart);

    public string? SetStartsWithSystem(bool on)
    {
        try
        {
            if (!on) { File.Delete(SelfAutostart); return null; }
            Directory.CreateDirectory(UserAutostart);
            File.WriteAllText(SelfAutostart, $"[Desktop Entry]\nType=Application\nName=Pulse\nExec=\"{SelfExe.Path}\" --minimized\nX-GNOME-Autostart-enabled=true\n");
            return null;
        }
        catch (Exception ex) { return ex.Message; }
    }

    // ------------------------------------------------------------------ installed apps

    static string? SteamRoot()
    {
        foreach (var p in new[] { ".steam/steam", ".local/share/Steam", ".var/app/com.valvesoftware.Steam/.local/share/Steam" })
        {
            var full = Path.Combine(Home, p);
            if (Directory.Exists(Path.Combine(full, "steamapps"))) return full;
        }
        return null;
    }

    public List<InstalledApp> InstalledApps()
    {
        var list = new List<InstalledApp>();
        list.AddRange(Common.SteamGames(SteamRoot()));

        // Flatpak apps (measured from their install folder)
        var (fc, fout) = Shell.Run("flatpak", "list --app --columns=name,application,version,installation");
        if (fc == 0)
            foreach (var line in fout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var f = line.Split('\t');
                if (f.Length < 4) continue;
                var root = f[3].Trim() == "user" ? Path.Combine(Home, ".local/share/flatpak/app") : "/var/lib/flatpak/app";
                list.Add(new InstalledApp { Name = f[0], Publisher = f[1], Version = f[2], Source = "Flatpak", Id = f[1], Folder = Path.Combine(root, f[1]), UninstallCommand = $"flatpak uninstall {f[1]}" });
            }

        // Snaps (size of the compressed .snap image)
        var (sc, sout) = Shell.Run("snap", "list");
        if (sc == 0)
            foreach (var line in sout.Split('\n', StringSplitOptions.RemoveEmptyEntries).Skip(1))
            {
                var f = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (f.Length < 4 || line.Contains(" base") || line.Contains("snapd") || f[0].StartsWith("core") || f[0].StartsWith("gnome-") || f[0].StartsWith("gtk-")) continue;
                long size = 0;
                try { size = new FileInfo($"/var/lib/snapd/snaps/{f[0]}_{f[2]}.snap").Length; } catch { }
                list.Add(new InstalledApp { Name = f[0], Publisher = f.Length > 4 ? f[4] : "", Version = f[1], Source = "Snap", Id = f[0], Size = size, Measured = true, UninstallCommand = $"sudo snap remove {f[0]}" });
            }

        // System packages (only the bigger ones, otherwise there are thousands)
        const long Min = 5L * 1024 * 1024;
        var (dc, dout) = Shell.Run("dpkg-query", "-W -f=${Package}\\t${Installed-Size}\\t${Version}\\t${binary:Summary}\\n", 15000);
        if (dc == 0)
            foreach (var line in dout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var f = line.Split('\t');
                if (f.Length < 3 || !long.TryParse(f[1], out var kb) || kb * 1024 < Min) continue;
                list.Add(new InstalledApp { Name = f[0], Publisher = f.Length > 3 ? f[3] : "", Version = f[2], Source = "Package", Id = f[0], Size = kb * 1024, Measured = true, UninstallCommand = $"sudo apt remove {f[0]}" });
            }
        else
        {
            var (rc, rout) = Shell.Run("rpm", "-qa --qf %{NAME}\\t%{SIZE}\\t%{VERSION}\\t%{SUMMARY}\\n", 15000);
            if (rc == 0)
                foreach (var line in rout.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    var f = line.Split('\t');
                    if (f.Length < 3 || !long.TryParse(f[1], out var b) || b < Min) continue;
                    list.Add(new InstalledApp { Name = f[0], Publisher = f.Length > 3 ? f[3] : "", Version = f[2], Source = "Package", Id = f[0], Size = b, Measured = true, UninstallCommand = $"sudo dnf remove {f[0]}" });
                }
            else
            {
                var (pc, pout) = Shell.Run("pacman", "-Qi", 20000);
                if (pc == 0)
                    foreach (var block in pout.Split("\n\n", StringSplitOptions.RemoveEmptyEntries))
                    {
                        string name = Regex.Match(block, @"^Name\s*:\s*(.+)$", RegexOptions.Multiline).Groups[1].Value.Trim();
                        string ver = Regex.Match(block, @"^Version\s*:\s*(.+)$", RegexOptions.Multiline).Groups[1].Value.Trim();
                        string desc = Regex.Match(block, @"^Description\s*:\s*(.+)$", RegexOptions.Multiline).Groups[1].Value.Trim();
                        var sz = Regex.Match(block, @"^Installed Size\s*:\s*([\d.,]+)\s*(\w+)", RegexOptions.Multiline);
                        if (name.Length == 0 || !sz.Success) continue;
                        double v = double.Parse(sz.Groups[1].Value.Replace(',', '.'), CultureInfo.InvariantCulture);
                        long bytes = (long)(v * sz.Groups[2].Value switch { "KiB" => 1024, "MiB" => 1024 * 1024, "GiB" => 1024.0 * 1024 * 1024, _ => 1 });
                        if (bytes < Min) continue;
                        list.Add(new InstalledApp { Name = name, Publisher = desc, Version = ver, Source = "Package", Id = name, Size = bytes, Measured = true, UninstallCommand = $"sudo pacman -R {name}" });
                    }
            }
        }
        return list;
    }

    public string? Uninstall(InstalledApp a, out string? clipboard)
    {
        clipboard = null;
        if (a.Source == "Steam" && a.Id != null) { Shell.Start("xdg-open", $"steam://uninstall/{a.Id}"); return null; }
        if (a.UninstallCommand != null)
        {
            clipboard = a.UninstallCommand;
            string command = a.UninstallCommand;
            return L.F($"Copied the uninstall command to your clipboard. Paste it into a terminal:  {command}");
        }
        return L.T("Pulse doesn't know how to uninstall this one.");
    }

    // ------------------------------------------------------------------ cleanup

    public List<CleanupItem> CleanupItems()
    {
        var steam = SteamRoot();
        var items = new List<CleanupItem>
        {
            new() { Name = L.T("Trash"), Description = L.T("Files you've deleted but not emptied yet."), IsTrash = true, Paths = new[] { Path.Combine(Home, ".local/share/Trash/files"), Path.Combine(Home, ".local/share/Trash/info") } },
            new() { Name = L.T("Your cache folder (~/.cache)"), Description = L.T("Browser caches, thumbnails and app caches. Apps rebuild what they need. Close browsers first."), Paths = new[] { Path.Combine(Home, ".cache") } },
        };
        if (steam != null)
            items.Add(new() { Name = L.T("Steam shader caches"), Description = L.T("Pre-compiled shaders. Steam rebuilds them, so games may stutter briefly on first launch."), Paths = new[] { Path.Combine(steam, "steamapps/shadercache") } });
        items.Add(new() { Name = L.T("Package download cache"), Description = L.T("Installer files kept after updates (apt / pacman / dnf)."), Paths = new[] { "/var/cache/apt/archives", "/var/cache/pacman/pkg", "/var/cache/dnf" }, NeedsAdmin = true, AdminTag = L.T("needs root") });
        items.Add(new() { Name = L.T("Crash reports"), Description = L.T("Saved crash reports."), Paths = new[] { "/var/crash", Path.Combine(Home, ".local/share/apport") }, NeedsAdmin = true, AdminTag = L.T("needs root") });
        items.Add(new() { Name = L.T("System logs"), Description = L.T("Not cleaned here. To shrink them run:  sudo journalctl --vacuum-size=200M"), Paths = new[] { "/var/log/journal" }, CanClean = false });
        items.Add(new() { Name = L.T("Downloads folder"), Description = L.T("Not cleaned automatically. Open it and delete what you don't need."), Paths = new[] { Path.Combine(Home, "Downloads") }, CanClean = false });
        return items;
    }

    public long Measure(CleanupItem item) => item.Paths.Sum(p => StorageScanner.FolderSize(p));

    public long Clean(CleanupItem item) => StorageScanner.DeleteContents(item.Paths);

    // ------------------------------------------------------------------ power profiles

    public List<PowerPlan> PowerPlans()
    {
        var list = new List<PowerPlan>();
        var (c, o) = Shell.Run("powerprofilesctl", "list");
        if (c != 0) return list;
        foreach (Match m in Regex.Matches(o, @"^(\*)?\s*([\w-]+):\s*$", RegexOptions.Multiline))
            list.Add(new PowerPlan(m.Groups[2].Value, m.Groups[2].Value, m.Groups[1].Success));
        return list;
    }

    public string? SetPowerPlan(PowerPlan p) => Shell.Run("powerprofilesctl", "set " + p.Id).Code == 0 ? null : "The power profile couldn't be changed.";
    public string? AddPerformancePlan() => "Not needed on Linux.";

    // ------------------------------------------------------------------ drives & shell

    static readonly HashSet<string> RealFs = new() { "ext2", "ext3", "ext4", "btrfs", "xfs", "zfs", "f2fs", "ntfs", "ntfs3", "fuseblk", "vfat", "exfat", "bcachefs", "jfs", "reiserfs" };

    public List<DriveRow> Drives()
    {
        var rows = new List<DriveRow>();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady || !RealFs.Contains(d.DriveFormat) || d.TotalSize < 2L * 1024 * 1024 * 1024) continue;
                    var mp = d.Name;
                    if (mp.StartsWith("/boot") || mp.StartsWith("/snap") || mp.StartsWith("/var/lib/docker") || mp.StartsWith("/run") || mp.StartsWith("/proc") || mp.StartsWith("/sys")) continue;
                    // one row per filesystem (btrfs subvolumes show up several times)
                    if (rows.Any(r => r.Total == d.TotalSize && Math.Abs(r.Free - d.AvailableFreeSpace) < 64 * 1024 * 1024)) continue;
                    rows.Add(new DriveRow { Root = mp, Label = mp == "/" ? L.T("System (/)") : mp, Total = d.TotalSize, Free = d.AvailableFreeSpace });
                }
                catch { }
            }
        }
        catch { }
        return rows;
    }

    /// <summary>Other filesystems mounted inside the scanned folder (and virtual ones like /proc) are skipped.</summary>
    public HashSet<string> ScanExclusions(string root)
    {
        var skip = new HashSet<string> { "/proc", "/sys", "/dev", "/run" };
        try
        {
            var rootInfo = new DriveInfo(root);
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (d.Name == root || !d.Name.StartsWith(root.TrimEnd('/') + "/")) continue;
                    bool sameFs = d.IsReady && RealFs.Contains(d.DriveFormat) && d.TotalSize == rootInfo.TotalSize;
                    if (!sameFs) skip.Add(d.Name.TrimEnd('/'));
                }
                catch { skip.Add(d.Name.TrimEnd('/')); }
            }
        }
        catch { }
        return skip;
    }

    public string? RestartAsAdmin() => "";

    public List<DebloatItem> DebloatItems() => new();
    public string? ApplyDebloat(DebloatItem item, bool clean) => L.T("Pulse can't change this one.");
    public void OpenFolder(string path) => Shell.Start("xdg-open", $"\"{path}\"");

    public void RevealFile(string path)
    {
        var (code, _) = Shell.Run("dbus-send", $"--session --dest=org.freedesktop.FileManager1 --type=method_call /org/freedesktop/FileManager1 org.freedesktop.FileManager1.ShowItems array:string:\"file://{path}\" string:\"\"", 3000);
        if (code != 0) OpenFolder(Path.GetDirectoryName(path) ?? "/");
    }

    public void OpenUrl(string url) => Shell.Start("xdg-open", url);
}
