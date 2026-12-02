using System.Globalization;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace Pulse;

/// <summary>My PC page on Windows: hardware details, monitors, drives and the gaming-related settings.</summary>
internal sealed unsafe partial class WinPlatform
{
    public PcSpecs Specs(Snapshot s)
    {
        var sp = new PcSpecs { Threads = Environment.ProcessorCount, RamTotal = (long)s.RamTotal };
        var hw = Hardware(s);
        sp.Os = hw.Os;
        Try(() =>
        {
            using var cv = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion");
            if (cv?.GetValue("CurrentBuildNumber") is string b) sp.Os += $" (build {b}.{cv.GetValue("UBR")})";
            using var p = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            sp.Cpu = (p?.GetValue("ProcessorNameString") as string ?? hw.Cpu).Trim();
            if (p?.GetValue("~MHz") is int mhz) sp.MaxGhz = mhz / 1000.0;
            using var bios = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            string V(string n) => (bios?.GetValue(n) as string ?? "").Trim();
            sp.Board = $"{V("BaseBoardManufacturer")} {V("BaseBoardProduct")}".Trim();
            sp.Bios = $"{V("BIOSVersion")} ({V("BIOSReleaseDate")})".Replace(" ()", "").Trim();
        });
        Try(() => sp.Cores = CountCores());
        Try(() =>
        {
            uint size = WinSpec.GetSystemFirmwareTable(0x52534D42, 0, null, 0);
            if (size < 8) return;
            var buf = new byte[size];
            fixed (byte* b = buf) WinSpec.GetSystemFirmwareTable(0x52534D42, 0, b, size);
            var (sticks, slots) = Smbios.Memory(buf[8..]);   // 8-byte RawSMBIOSData header
            sp.Ram.AddRange(sticks);
            sp.RamSlots = slots;
        });
        Try(() => Gpus(sp, s));
        Try(() => Displays(sp));
        Try(() => Disks(sp));
        Try(() => Tweaks(sp));
        return sp;
    }

    static void Try(Action a)
    {
        try { a(); }
        catch (Exception ex) { Log.Error(ex); }
    }

    static int CountCores()
    {
        uint len = 0;
        WinSpec.GetLogicalProcessorInformationEx(0, null, ref len);
        if (len == 0) return 0;
        var buf = new byte[len];
        int n = 0;
        fixed (byte* b = buf)
        {
            if (WinSpec.GetLogicalProcessorInformationEx(0, b, ref len) == 0) return 0;
            for (uint off = 0; off < len; off += *(uint*)(b + off + 4)) n++;
        }
        return n;
    }

    static void Gpus(PcSpecs sp, Snapshot s)
    {
        using var cls = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
        if (cls == null) return;
        foreach (var sub in cls.GetSubKeyNames().Where(n => n.Length == 4 && n.All(char.IsDigit)))
        {
            try
            {
                using var k = cls.OpenSubKey(sub);
                string name = k?.GetValue("DriverDesc") as string ?? "";
                if (name.Length == 0 || name.Contains("Basic Render", StringComparison.OrdinalIgnoreCase) || name.Contains("Basic Display", StringComparison.OrdinalIgnoreCase)
                    || name.Contains("Remote Display", StringComparison.OrdinalIgnoreCase) || name.Contains("Virtual", StringComparison.OrdinalIgnoreCase)) continue;
                if (sp.Gpus.Any(g => g.Name == name)) continue;
                string ver = k!.GetValue("DriverVersion") as string ?? "";
                if (name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) && ver.Split('.') is { Length: 4 } v
                    && int.TryParse(v[2], out int c) && int.TryParse(v[3], out int d))
                    ver = $"{((c % 10) * 10000 + d) / 100.0:0.00} ({ver})";
                DateTime? date = DateTime.TryParseExact(k.GetValue("DriverDate") as string ?? "", "M-d-yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt) ? dt : null;
                long vram = k.GetValue("HardwareInformation.qwMemorySize") switch
                {
                    long l => l,
                    byte[] bb when bb.Length >= 8 => BitConverter.ToInt64(bb),
                    _ => k.GetValue("HardwareInformation.MemorySize") switch { int i => (uint)i, byte[] bb when bb.Length >= 4 => BitConverter.ToUInt32(bb), _ => 0 },
                };
                if (vram == 0 && s.GpuName.Length > 0 && name.Contains(s.GpuName.Replace("NVIDIA ", ""), StringComparison.OrdinalIgnoreCase)) vram = s.VramTotal;
                sp.Gpus.Add(new GpuSpec { Name = name, Driver = ver, DriverDate = date, Vram = vram });
            }
            catch { }
        }
    }

    static void Displays(PcSpecs sp)
    {
        if (WinSpec.GetDisplayConfigBufferSizes(2, out uint np, out uint nm) != 0 || np == 0) return;
        var paths = new byte[np * 72];
        var modes = new byte[nm * 64];
        fixed (byte* pp = paths, pm = modes)
        {
            if (WinSpec.QueryDisplayConfig(2, ref np, pp, ref nm, pm, IntPtr.Zero) != 0) return;
            var src = stackalloc byte[84];
            var tgt = stackalloc byte[420];
            var dm = stackalloc byte[220];
            for (int i = 0; i < np; i++)
            {
                byte* p = pp + i * 72;
                // source name -> \\.\DISPLAYn for EnumDisplaySettings
                new Span<byte>(src, 84).Clear();
                *(int*)src = 1; *(int*)(src + 4) = 84;
                *(long*)(src + 8) = *(long*)p; *(uint*)(src + 16) = *(uint*)(p + 8);
                if (WinSpec.DisplayConfigGetDeviceInfo(src) != 0) continue;
                string gdi = new string((char*)(src + 20));
                // target name -> the monitor's own name from its EDID
                new Span<byte>(tgt, 420).Clear();
                *(int*)tgt = 2; *(int*)(tgt + 4) = 420;
                *(long*)(tgt + 8) = *(long*)(p + 20); *(uint*)(tgt + 16) = *(uint*)(p + 28);
                string name = WinSpec.DisplayConfigGetDeviceInfo(tgt) == 0 ? new string((char*)(tgt + 36)) : "";
                if (name.Length == 0) name = gdi.Replace(@"\\.\", "");

                new Span<byte>(dm, 220).Clear();
                *(short*)(dm + 68) = 220;
                fixed (char* g = gdi)
                {
                    if (WinSpec.EnumDisplaySettingsW(g, -1, dm) == 0) continue;
                    int w = *(int*)(dm + 172), h = *(int*)(dm + 176), hz = *(int*)(dm + 184), max = hz;
                    for (int m = 0; WinSpec.EnumDisplaySettingsW(g, m, dm) != 0 && m < 2000; m++)
                        if (*(int*)(dm + 172) == w && *(int*)(dm + 176) == h) max = Math.Max(max, *(int*)(dm + 184));
                    sp.Displays.Add(new DisplaySpec { Name = name, Width = w, Height = h, Hz = hz, MaxHz = max });
                }
            }
        }
    }

    static void Disks(PcSpecs sp)
    {
        var byDisk = new Dictionary<int, DiskSpec>();
        var num = stackalloc int[3];
        var q = stackalloc int[3];             // STORAGE_PROPERTY_QUERY { PropertyId, QueryType, extra }
        var desc = stackalloc byte[1024];
        var seek = stackalloc byte[12];
        var geo = stackalloc byte[256];
        foreach (var d in DriveInfo.GetDrives().Where(d => d.DriveType is DriveType.Fixed or DriveType.Removable && d.IsReady))
        {
            string letter = d.Name[..2];
            IntPtr h = WinSpec.Open(@"\\.\" + letter);
            if (h == new IntPtr(-1)) continue;
            try
            {
                if (WinSpec.DeviceIoControl(h, 0x2D1080, null, 0, num, 12, out _, IntPtr.Zero) == 0) continue;
                int diskNo = num[1];
                if (byDisk.TryGetValue(diskNo, out var have)) { have.Mounts.Add(d.Name); continue; }

                q[0] = q[1] = q[2] = 0;
                new Span<byte>(desc, 1024).Clear();
                string model = "";
                int bus = 0;
                if (WinSpec.DeviceIoControl(h, 0x2D1400, q, 12, desc, 1024, out _, IntPtr.Zero) != 0)
                {
                    string vendor = AnsiAt(desc, 12), product = AnsiAt(desc, 16);
                    model = (vendor.Length > 0 && !product.StartsWith(vendor, StringComparison.OrdinalIgnoreCase) && vendor != "ATA" ? vendor + " " : "") + product;
                    bus = *(int*)(desc + 28);
                }
                q[0] = 7;                               // StorageDeviceSeekPenaltyProperty
                new Span<byte>(seek, 12).Clear();
                bool hdd = WinSpec.DeviceIoControl(h, 0x2D1400, q, 12, seek, 12, out _, IntPtr.Zero) != 0 && seek[8] != 0;
                long size = d.TotalSize;
                IntPtr ph = WinSpec.Open(@"\\.\PhysicalDrive" + diskNo);
                if (ph != new IntPtr(-1))
                {
                    if (WinSpec.DeviceIoControl(ph, 0x700A0, null, 0, geo, 256, out _, IntPtr.Zero) != 0) size = *(long*)(geo + 24);
                    Win.CloseHandle(ph);
                }
                var spec = new DiskSpec
                {
                    Model = model.Length > 0 ? model : L.F($"Drive {letter}"), Size = size,
                    Kind = bus == 7 ? "USB" : bus == 17 ? "NVMe SSD" : hdd ? "HDD" : "SSD",
                };
                spec.Mounts.Add(d.Name);
                byDisk[diskNo] = spec;
            }
            finally { Win.CloseHandle(h); }
        }
        sp.Disks.AddRange(byDisk.Values.OrderBy(x => x.Mounts[0]));
    }

    static string AnsiAt(byte* desc, int off)
    {
        int o = *(int*)(desc + off);
        return o > 0 && o < 1024 ? Marshal.PtrToStringAnsi((IntPtr)(desc + o))?.Trim() ?? "" : "";
    }

    // ------------------------------------------------------------------ gaming tweaks

    const string GameBarKey = @"Software\Microsoft\GameBar";
    const string DvrKey = @"Software\Microsoft\Windows\CurrentVersion\GameDVR";

    void Tweaks(PcSpecs sp)
    {
        using (var gb = Registry.CurrentUser.OpenSubKey(GameBarKey))
            sp.Tweaks.Add(new Tweak
            {
                Id = "gamemode", Name = L.T("Game Mode"), Recommended = true, CanChange = true,
                Description = L.T("Gives the game priority and stops Windows Update from installing drivers or showing restart pop-ups while you play."),
                On = gb?.GetValue("AutoGameModeEnabled") is not int gm || gm != 0,
            });
        using (var dvr = Registry.CurrentUser.OpenSubKey(DvrKey))
            sp.Tweaks.Add(new Tweak
            {
                Id = "dvr", Name = L.T("Background recording (Xbox Game Bar)"), Recommended = false, CanChange = true,
                Description = L.T("Keeps the last few minutes of gameplay so you can save a clip. It uses the video encoder and RAM the whole time. Turn it off if you don't use it, or if you already record with Medal or ShadowPlay."),
                On = dvr?.GetValue("HistoricalCaptureEnabled") is int hc && hc != 0 && !(dvr.GetValue("AppCaptureEnabled") is int ac && ac == 0),
            });
        var mouse = stackalloc int[3];
        WinSpec.SystemParametersInfoW(0x0003, 0, mouse, 0);
        sp.Tweaks.Add(new Tweak
        {
            Id = "mouseaccel", Name = L.T("Enhance pointer precision (mouse acceleration)"), Recommended = false, CanChange = true,
            Description = L.T("Makes the cursor travel further when you move the mouse fast. Most players turn it off so aim feels the same at every speed."),
            On = mouse[2] != 0,
        });
        var sk = stackalloc uint[2];
        sk[0] = 8;
        WinSpec.SystemParametersInfoW(0x003A, 8, sk, 0);
        sp.Tweaks.Add(new Tweak
        {
            Id = "stickykeys", Name = L.T("Sticky Keys shortcut (press Shift 5 times)"), Recommended = false, CanChange = true,
            Description = L.T("Pressing Shift five times pops up the Sticky Keys box and throws you out of the game. Turning the shortcut off stops that. Sticky Keys itself still works from Settings."),
            On = (sk[1] & 0x4) != 0,
        });
        using (var gd = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers"))
            sp.Tweaks.Add(new Tweak
            {
                Id = "hags", Name = L.T("Hardware-accelerated GPU scheduling"), Recommended = null, CanChange = IsAdmin,
                Description = L.T("Lets the graphics card manage its own memory. Needed for DLSS Frame Generation; for most games it makes little difference."),
                Note = IsAdmin ? L.T("Takes effect after a restart.") : L.T("Needs admin to change. Takes effect after a restart."),
                On = gd?.GetValue("HwSchMode") is int hs && hs == 2,
            });
    }

    public string? SetTweak(Tweak t, bool on)
    {
        try
        {
            switch (t.Id)
            {
                case "gamemode":
                    using (var k = Registry.CurrentUser.CreateSubKey(GameBarKey, true))
                    {
                        k.SetValue("AutoGameModeEnabled", on ? 1 : 0, RegistryValueKind.DWord);
                        k.SetValue("AllowAutoGameMode", on ? 1 : 0, RegistryValueKind.DWord);
                    }
                    break;
                case "dvr":
                    using (var k = Registry.CurrentUser.CreateSubKey(DvrKey, true))
                    {
                        k.SetValue("HistoricalCaptureEnabled", on ? 1 : 0, RegistryValueKind.DWord);
                        if (on) k.SetValue("AppCaptureEnabled", 1, RegistryValueKind.DWord);
                    }
                    break;
                case "mouseaccel":
                {
                    var m = stackalloc int[3];
                    m[0] = on ? 6 : 0; m[1] = on ? 10 : 0; m[2] = on ? 1 : 0;
                    if (WinSpec.SystemParametersInfoW(0x0004, 0, m, 3) == 0) return L.T("Windows refused the change.");
                    break;
                }
                case "stickykeys":
                {
                    var sk = stackalloc uint[2];
                    sk[0] = 8;
                    WinSpec.SystemParametersInfoW(0x003A, 8, sk, 0);
                    sk[1] = on ? sk[1] | 0x4 : sk[1] & ~0x4u;
                    if (WinSpec.SystemParametersInfoW(0x003B, 8, sk, 3) == 0) return L.T("Windows refused the change.");
                    break;
                }
                case "hags":
                    using (var k = Registry.LocalMachine.CreateSubKey(@"SYSTEM\CurrentControlSet\Control\GraphicsDrivers", true))
                        k.SetValue("HwSchMode", on ? 2 : 1, RegistryValueKind.DWord);
                    break;
                default: return L.T("Pulse can't change this one.");
            }
            t.On = on;
            return null;
        }
        catch (UnauthorizedAccessException) { return L.T("Windows needs admin rights to change this one. Use 'Restart as admin' in the sidebar."); }
        catch (Exception ex) { return ex.Message; }
    }
}

internal static unsafe class WinSpec
{
    [DllImport("kernel32.dll")] public static extern uint GetSystemFirmwareTable(uint provider, uint id, byte* buf, uint size);
    [DllImport("kernel32.dll")] public static extern int GetLogicalProcessorInformationEx(int relation, byte* buf, ref uint len);
    [DllImport("user32.dll")] public static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")] public static extern int QueryDisplayConfig(uint flags, ref uint paths, byte* pathArray, ref uint modes, byte* modeArray, IntPtr topology);
    [DllImport("user32.dll")] public static extern int DisplayConfigGetDeviceInfo(byte* packet);
    [DllImport("user32.dll")] public static extern int EnumDisplaySettingsW(char* device, int mode, byte* devmode);
    [DllImport("user32.dll")] public static extern int SystemParametersInfoW(uint action, uint param, void* pv, uint winIni);
    [DllImport("kernel32.dll")] static extern IntPtr CreateFileW(char* name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr template);
    public static IntPtr Open(string name) { fixed (char* n = name) return CreateFileW(n, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero); }
    [DllImport("kernel32.dll")] public static extern int DeviceIoControl(IntPtr h, uint code, void* inBuf, int inLen, void* outBuf, int outLen, out int ret, IntPtr overlapped);
}
