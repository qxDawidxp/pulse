using System.Text;
using System.Text.RegularExpressions;

namespace Pulse;

/// <summary>Everything the My PC page shows. Collected once in the background (it takes ~100 ms) and cached.</summary>
public sealed class PcSpecs
{
    public string Cpu { get; set; } = "";
    public int Cores { get; set; }
    public int Threads { get; set; }
    public double MaxGhz { get; set; }
    public string Board { get; set; } = "";
    public string Bios { get; set; } = "";
    public string Os { get; set; } = "";
    public long RamTotal { get; set; }
    public int RamSlots { get; set; }
    public bool RamNeedsRoot { get; set; }
    public List<RamStick> Ram { get; } = new();
    public List<GpuSpec> Gpus { get; } = new();
    public List<DisplaySpec> Displays { get; } = new();
    public List<DiskSpec> Disks { get; } = new();
    public List<Tweak> Tweaks { get; } = new();

    /// <summary>RAM sticks seem rated faster than they run (XMP/EXPO off). Returns the rated speed or 0.</summary>
    public int RatedRamSpeed()
    {
        if (Ram.Count == 0) return 0;
        int running = Ram.Min(r => r.RunningSpeed);
        int rated = Ram.Max(r => r.RatedFromPart);
        return rated > running + 150 ? rated : 0;
    }

    public DiskSpec? DiskFor(string? path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        return Disks.Where(d => d.Mounts.Any(m => path.StartsWith(m, StringComparison.OrdinalIgnoreCase)))
                    .OrderByDescending(d => d.Mounts.Max(m => path.StartsWith(m, StringComparison.OrdinalIgnoreCase) ? m.Length : 0))
                    .FirstOrDefault();
    }

    public string Text(string? gpuLive)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"CPU: {Cpu} ({Cores}C/{Threads}T{(MaxGhz > 0 ? $", {MaxGhz:0.0} GHz" : "")})");
        foreach (var g in Gpus) sb.AppendLine($"GPU: {g.Name}{(g.Vram > 0 ? $" ({Fmt.Bytes(g.Vram)})" : "")}{(g.Driver.Length > 0 ? $", driver {g.Driver}" : "")}");
        string sticks = Ram.Count > 0 ? $" ({Ram.Count}x {Fmt.Bytes(Ram[0].Size)} {Ram[0].Type} @ {Ram.Min(r => r.RunningSpeed)} MT/s)" : "";
        sb.AppendLine($"RAM: {Fmt.Bytes(RamTotal)}{sticks}");
        if (Board.Length > 0) sb.AppendLine($"Board: {Board}");
        foreach (var d in Displays) sb.AppendLine($"Display: {d.Name} {d.Width}x{d.Height} @ {d.Hz} Hz (max {d.MaxHz} Hz)");
        foreach (var d in Disks) sb.AppendLine($"Drive: {string.Join(" ", d.Mounts)} {d.Model} · {d.Kind} · {Fmt.Bytes(d.Size)}");
        sb.AppendLine($"OS: {Os}");
        return sb.ToString().TrimEnd();
    }
}

public sealed class RamStick
{
    public string Slot { get; init; } = "";
    public long Size { get; init; }
    public string Type { get; init; } = "";
    public int Speed { get; init; }             // what the stick reports (JEDEC)
    public int RunningSpeed { get; init; }      // what it runs at now
    public string Maker { get; init; } = "";
    public string Part { get; init; } = "";

    /// <summary>Best guess at the speed printed on the box, read from the part number (most kits encode it).</summary>
    public int RatedFromPart
    {
        get
        {
            int best = Speed;
            foreach (Match m in Regex.Matches(Part, @"(?<!\d)(\d{4})(?!\d)"))
                if (int.TryParse(m.Value, out int v) && v is >= 1600 and <= 9600 && v % 2 == 0 && v > best) best = v;
            // Kingston "KF432C16…" = DDR4-3200, "KF560C40…" = DDR5-6000; Crucial "BL8G32C16…" / "CP16G56C46…" = 3200 / 5600
            var k = Regex.Match(Part, @"^(?:KF|KHX)\d(\d{2})C\d{2}|^(?:BL|CP|CT)\d+G(\d{2})C\d{2}", RegexOptions.IgnoreCase);
            if (k.Success && int.TryParse(k.Groups[1].Success ? k.Groups[1].Value : k.Groups[2].Value, out int kv))
            {
                int mt = kv * 100;
                if (mt is >= 1600 and <= 9600 && mt > best) best = mt;
            }
            return best;
        }
    }
    public string Text => $"{Slot}: {Fmt.Bytes(Size)} {Type} {RunningSpeed} MT/s · {Maker} {Part}".Trim();
}

public sealed class GpuSpec
{
    public string Name { get; init; } = "";
    public long Vram { get; init; }
    public string Driver { get; init; } = "";
    public DateTime? DriverDate { get; init; }
}

public sealed class DisplaySpec
{
    public string Name { get; init; } = "";
    public int Width { get; init; }
    public int Height { get; init; }
    public int Hz { get; init; }
    public int MaxHz { get; init; }             // best refresh rate at this resolution
    public bool Primary { get; init; }
    public bool BelowMax => MaxHz > Hz + 2 && Hz > 0;
}

public sealed class DiskSpec
{
    public List<string> Mounts { get; } = new();
    public string Model { get; init; } = "";
    public string Kind { get; init; } = "";     // "NVMe SSD", "SSD", "HDD", "USB"
    public long Size { get; init; }
    public bool IsHdd => Kind == "HDD";
}

/// <summary>A gaming-related system setting Pulse can show (and usually change).</summary>
public sealed class Tweak : Notifier
{
    public string Id { get; init; } = "";
    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public bool? Recommended { get; init; }     // null = no strong opinion
    public bool CanChange { get; init; }
    public string Note { get; init; } = "";
    bool _on;
    public bool On { get => _on; set { _on = value; N(nameof(On)); N(nameof(Good)); } }
    public bool Good => Recommended == null || Recommended == _on;
}

/// <summary>Reads SMBIOS memory-device (type 17) entries: size, type, speeds, maker and part number of each RAM stick.</summary>
public static class Smbios
{
    public static (List<RamStick> Sticks, int Slots) Memory(byte[] t)
    {
        var sticks = new List<RamStick>();
        int slots = 0, i = 0;
        while (i + 4 <= t.Length)
        {
            int type = t[i], len = t[i + 1];
            if (len < 4 || i + len > t.Length) break;
            int s = i + len;                           // start of the strings
            int end = s;
            while (end + 1 < t.Length && !(t[end] == 0 && t[end + 1] == 0)) end++;
            var strings = new List<string>();
            if (end > s) foreach (var part in Encoding.ASCII.GetString(t, s, end - s).Split('\0')) strings.Add(part.Trim());
            string Str(int off) => off < len && t[i + off] > 0 && t[i + off] <= strings.Count ? strings[t[i + off] - 1] : "";
            ushort W(int off) => off + 1 < len ? BitConverter.ToUInt16(t, i + off) : (ushort)0;
            uint D(int off) => off + 3 < len ? BitConverter.ToUInt32(t, i + off) : 0;

            if (type == 17)
            {
                slots++;
                long size = 0;
                ushort sz = W(0x0C);
                if (sz == 0x7FFF) size = D(0x1C) * 1024L * 1024;
                else if (sz != 0 && sz != 0xFFFF) size = (sz & 0x8000) != 0 ? (sz & 0x7FFF) * 1024L : sz * 1024L * 1024;
                if (size > 0)
                {
                    int speed = W(0x15), conf = W(0x20);
                    if (speed == 0xFFFF) speed = (int)D(0x54);
                    if (conf == 0xFFFF) conf = (int)D(0x58);
                    string mt = (len > 0x12 ? t[i + 0x12] : 0) switch
                    {
                        0x18 => "DDR3", 0x1A => "DDR4", 0x1B => "LPDDR", 0x1C => "LPDDR2", 0x1D => "LPDDR3", 0x1E => "LPDDR4",
                        0x22 => "DDR5", 0x23 => "LPDDR5", _ => "",
                    };
                    // some firmware reports the clock (MHz) instead of the data rate (MT/s): DDR4 never runs below 1600, DDR5 below 3200
                    int min = mt == "DDR5" ? 3200 : mt == "DDR4" ? 1600 : 0;
                    if (speed > 0 && speed < min) speed *= 2;
                    if (conf > 0 && conf < min) conf *= 2;
                    string slot = Str(0x10);
                    sticks.Add(new RamStick
                    {
                        Slot = slot.Length > 0 ? slot : $"#{slots}", Size = size, Type = mt, Speed = speed,
                        RunningSpeed = conf > 0 ? conf : speed, Maker = Str(0x17), Part = Str(0x1A),
                    });
                }
            }
            if (type == 127) break;
            i = end + 2;
        }
        return (sticks, slots);
    }
}

/// <summary>Lag Doctor checks that come from the hardware and system settings rather than live numbers.</summary>
public static class SpecChecks
{
    public static void Add(List<Finding> f, PcSpecs? sp, AppGroup? game)
    {
        if (sp == null) return;
        foreach (var d in sp.Displays.Where(d => d.BelowMax))
            f.Add(new Finding
            {
                Severity = Sev.Warning,
                Title = L.F($"{d.Name} is running at {d.Hz} Hz, but it can do {d.MaxHz} Hz"),
                Detail = L.F($"Your monitor supports {d.MaxHz} Hz at {d.Width}x{d.Height}, but it's set to {d.Hz} Hz, so games look less smooth than they could. Change it in display settings (Advanced display → refresh rate). With some cables (old HDMI) the higher rate needs DisplayPort."),
                ActionLabel = OperatingSystem.IsWindows() ? L.T("Display settings") : null,
                ActionKey = OperatingSystem.IsWindows() ? "display" : null,
            });

        int rated = sp.RatedRamSpeed();
        if (rated > 0)
        {
            int running = sp.Ram.Min(r => r.RunningSpeed);
            f.Add(new Finding
            {
                Severity = Sev.Warning,
                Title = L.T("RAM is probably running below its rated speed"),
                Detail = L.F($"Your RAM runs at {running} MT/s, but its part number ({sp.Ram[0].Part}) suggests it's rated for {rated}. Turning on XMP (Intel) or EXPO/DOCP (AMD) in the BIOS usually gives free FPS in CPU-heavy games like Roblox, Minecraft and shooters."),
                ActionLabel = L.T("My PC"), ActionKey = "mypc",
            });
        }
        if (sp.Ram.Count == 1 && sp.RamSlots >= 2)
            f.Add(new Finding
            {
                Severity = Sev.Info,
                Title = L.T("Only one RAM stick (single channel)"),
                Detail = L.F($"One {Fmt.Bytes(sp.Ram[0].Size)} stick runs in single-channel mode, which can cost 10–30% FPS in CPU-heavy games. A second matching stick doubles memory bandwidth."),
            });

        if (game?.Path != null && sp.DiskFor(game.Path) is { IsHdd: true } hdd)
            f.Add(new Finding
            {
                Severity = Sev.Warning,
                Title = L.F($"{game.Display} is installed on a hard drive"),
                Detail = L.F($"It's on {hdd.Model}, a spinning hard drive. Hard drives load new areas and textures slowly, which shows up as stutter and long loading. Moving the game to an SSD fixes that."),
            });

        foreach (var g in sp.Gpus)
            // only real vendor drivers: "Microsoft Basic Display Adapter" and VM adapters carry ancient inbox dates
            if (g.DriverDate is { } dd && (DateTime.Now - dd).TotalDays > 240
                && System.Text.RegularExpressions.Regex.IsMatch(g.Name, @"NVIDIA|GeForce|Quadro|RTX|AMD|Radeon|Intel", System.Text.RegularExpressions.RegexOptions.IgnoreCase))
            {
                int months = (int)((DateTime.Now - dd).TotalDays / 30.4);
                f.Add(new Finding
                {
                    Severity = Sev.Info,
                    Title = L.F($"Your graphics driver is {months} months old"),
                    Detail = L.F($"{g.Name} driver {g.Driver}. New drivers often fix stutter and crashes and add optimisations for recent games. Get the latest from NVIDIA, AMD or Intel."),
                });
                break;
            }

        foreach (var t in sp.Tweaks.Where(t => !t.Good && t.Id is "gamemode" or "dvr" or "governor"))
            f.Add(new Finding
            {
                Severity = Sev.Info,
                Title = t.Id switch
                {
                    "gamemode" => L.T("Windows Game Mode is off"),
                    "dvr" => L.T("Windows is recording gameplay in the background"),
                    _ => L.T("CPU is set to save power"),
                },
                Detail = t.Description,
                ActionLabel = L.T("My PC"), ActionKey = "mypc",
            });
    }
}
