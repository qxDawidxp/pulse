using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Media;
using Microsoft.Win32;

namespace PCPulse;

// ============================================================ drive scanner

public sealed class DirNode
{
    public string Name = "";
    public DirNode? Parent;
    public long Size;          // everything inside, including sub-folders
    public long FileBytes;     // files directly in this folder
    public int FileCount;      // files directly in this folder
    public long TotalFiles;    // files inside, including sub-folders
    public List<DirNode> Children = new();

    public string FullPath
    {
        get
        {
            var parts = new Stack<string>();
            for (var n = this; n != null; n = n.Parent) parts.Push(n.Name);
            return System.IO.Path.Combine(parts.ToArray());
        }
    }
}

public sealed record BigFile(string Path, long Size, DateTime Modified);

public sealed class ScanResult
{
    public DirNode Root = new();
    public List<BigFile> BigFiles = new();
    public List<(string Ext, long Size, long Count)> Types = new();
    public long Files, Dirs, Skipped;
    public TimeSpan Elapsed;
}

/// <summary>Walks a whole drive in parallel and builds a folder-size tree, like WizTree/WinDirStat.</summary>
public sealed class StorageScanner
{
    const int TopFiles = 300;
    const FileAttributes CloudOnly = (FileAttributes)0x400000 | (FileAttributes)0x40000; // RECALL_ON_DATA_ACCESS | RECALL_ON_OPEN

    long _files, _dirs, _bytes, _skipped;
    public long Files => Interlocked.Read(ref _files);
    public long Bytes => Interlocked.Read(ref _bytes);
    public volatile string Current = "";

    readonly ConcurrentDictionary<string, long[]> _types = new(StringComparer.OrdinalIgnoreCase);
    readonly object _bigLock = new();
    readonly PriorityQueue<BigFile, long> _big = new();
    long _bigMin;

    static readonly EnumerationOptions Opts = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        AttributesToSkip = 0, // include hidden + system files (pagefile, hiberfil, etc.)
        ReturnSpecialDirectories = false,
        BufferSize = 64 * 1024,
    };

    readonly struct Entry
    {
        public readonly string Name;
        public readonly bool IsDir;
        public readonly long Length;
        public readonly FileAttributes Attr;
        public readonly DateTime Modified;
        public Entry(ref FileSystemEntry e)
        {
            Name = e.FileName.ToString();
            IsDir = e.IsDirectory;
            Length = e.IsDirectory ? 0 : e.Length;
            Attr = e.Attributes;
            Modified = e.LastWriteTimeUtc.LocalDateTime;
        }
    }

    public ScanResult Scan(string root, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var node = new DirNode { Name = root };
        Walk(node, root, 0, ct);
        var r = new ScanResult
        {
            Root = node,
            Files = _files,
            Dirs = _dirs,
            Skipped = _skipped,
            Elapsed = sw.Elapsed,
        };
        lock (_bigLock)
        {
            var list = new List<BigFile>();
            while (_big.Count > 0) list.Add(_big.Dequeue());
            list.Reverse();
            r.BigFiles = list;
        }
        r.Types = _types.Select(kv => (kv.Key, kv.Value[0], kv.Value[1])).OrderByDescending(t => t.Item2).ToList();
        return r;
    }

    void Walk(DirNode node, string path, int depth, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return;
        Interlocked.Increment(ref _dirs);
        if (depth <= 3) Current = path;

        var subdirs = new List<(DirNode Node, string Path)>();
        try
        {
            var en = new FileSystemEnumerable<Entry>(path, (ref FileSystemEntry e) => new Entry(ref e), Opts);
            foreach (var e in en)
            {
                if (e.IsDir)
                {
                    if ((e.Attr & FileAttributes.ReparsePoint) != 0) continue; // junctions / symlinks: avoid double counting and loops
                    var child = new DirNode { Name = e.Name, Parent = node };
                    node.Children.Add(child);
                    subdirs.Add((child, System.IO.Path.Join(path, e.Name)));
                    continue;
                }
                if ((e.Attr & CloudOnly) != 0) continue; // OneDrive "online-only" files take no disk space
                node.FileBytes += e.Length;
                node.FileCount++;
                Interlocked.Increment(ref _files);
                Interlocked.Add(ref _bytes, e.Length);

                string ext = System.IO.Path.GetExtension(e.Name);
                if (ext.Length == 0 || ext.Length > 12) ext = "(no extension)";
                var t = _types.GetOrAdd(ext, _ => new long[2]);
                Interlocked.Add(ref t[0], e.Length);
                Interlocked.Increment(ref t[1]);

                if (e.Length > Volatile.Read(ref _bigMin)) AddBig(System.IO.Path.Join(path, e.Name), e.Length, e.Modified);
            }
        }
        catch
        {
            Interlocked.Increment(ref _skipped);
        }

        if (depth <= 2 && subdirs.Count > 1)
            Parallel.ForEach(subdirs, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Environment.ProcessorCount },
                s => Walk(s.Node, s.Path, depth + 1, ct));
        else
            foreach (var s in subdirs) Walk(s.Node, s.Path, depth + 1, ct);

        node.Size = node.FileBytes;
        node.TotalFiles = node.FileCount;
        foreach (var c in node.Children)
        {
            node.Size += c.Size;
            node.TotalFiles += c.TotalFiles;
        }
        node.Children.Sort((a, b) => b.Size.CompareTo(a.Size));
    }

    void AddBig(string path, long size, DateTime modified)
    {
        lock (_bigLock)
        {
            _big.Enqueue(new BigFile(path, size, modified), size);
            if (_big.Count > TopFiles) _big.Dequeue();
            if (_big.Count == TopFiles) Volatile.Write(ref _bigMin, _big.Peek().Size);
        }
    }

    /// <summary>Quick size of one folder (used for app folders and cleanup items).</summary>
    public static (long Bytes, long Files) FolderSize(string path, CancellationToken ct = default)
    {
        long bytes = 0, files = 0;
        if (!Directory.Exists(path)) return (0, 0);
        var opts = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        try
        {
            var en = new FileSystemEnumerable<(long, bool)>(path, (ref FileSystemEntry e) => (e.Length, (e.Attributes & CloudOnly) != 0), opts)
            {
                ShouldIncludePredicate = (ref FileSystemEntry e) => !e.IsDirectory,
            };
            foreach (var (len, cloud) in en)
            {
                if (ct.IsCancellationRequested) break;
                if (cloud) continue;
                bytes += len;
                files++;
            }
        }
        catch { }
        return (bytes, files);
    }
}

// ============================================================ installed apps & games

public sealed class InstalledApp : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    void N(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));

    public string Name { get; init; } = "";
    public string Publisher { get; init; } = "";
    public string Version { get; init; } = "";
    public string Source { get; init; } = "";          // App, Steam, Epic
    public string? Folder { get; init; }
    public string? IconPath { get; init; }
    public string? UninstallCommand { get; init; }
    public string? SteamAppId { get; init; }
    public DateTime? Installed { get; init; }
    public ImageSource? Icon { get; set; }

    long _size;
    public long Size { get => _size; set { _size = value; N(nameof(Size)); N(nameof(SizeText)); } }
    bool _measured;
    public bool Measured { get => _measured; set { _measured = value; N(nameof(SizeText)); } }
    public string SizeText => _size <= 0 ? (Measured ? "–" : "…") : Fmt.Bytes(_size) + (Measured || Source != "App" ? "" : "*");
    public string InstalledText => Installed?.ToString("d MMM yyyy") ?? "";
    public string FolderText => Folder ?? "";
}

public static class InstalledApps
{
    const string UninstallKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall";
    const string UninstallKey32 = @"Software\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall";

    public static List<InstalledApp> Load()
    {
        var apps = new List<InstalledApp>();
        apps.AddRange(Registry_(Registry.LocalMachine, UninstallKey));
        apps.AddRange(Registry_(Registry.LocalMachine, UninstallKey32));
        apps.AddRange(Registry_(Registry.CurrentUser, UninstallKey));
        var steam = Steam();
        var epic = Epic();

        // Drop registry duplicates of Steam/Epic games (they report no size) and duplicate registry entries.
        var gameFolders = new HashSet<string>(steam.Concat(epic).Where(a => a.Folder != null).Select(a => Norm(a.Folder!)), StringComparer.OrdinalIgnoreCase);
        var result = new List<InstalledApp>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var a in apps)
        {
            if (a.Folder != null && gameFolders.Contains(Norm(a.Folder))) continue;
            if (!seen.Add(a.Name + "|" + a.Version)) continue;
            result.Add(a);
        }
        result.AddRange(steam);
        result.AddRange(epic);
        return result;
    }

    static string Norm(string p) => p.TrimEnd('\\', '/');

    static IEnumerable<InstalledApp> Registry_(RegistryKey hive, string path)
    {
        var list = new List<InstalledApp>();
        try
        {
            using var root = hive.OpenSubKey(path);
            if (root == null) return list;
            foreach (var keyName in root.GetSubKeyNames())
            {
                if (keyName.StartsWith("Steam App ", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    using var k = root.OpenSubKey(keyName);
                    if (k == null) continue;
                    string? name = k.GetValue("DisplayName") as string;
                    if (string.IsNullOrWhiteSpace(name)) continue;
                    if (k.GetValue("SystemComponent") is int sc && sc == 1) continue;
                    if (k.GetValue("ParentKeyName") != null) continue;
                    var rt = k.GetValue("ReleaseType") as string;
                    if (rt != null && (rt.Contains("Update") || rt.Contains("Hotfix"))) continue;

                    string? icon = (k.GetValue("DisplayIcon") as string)?.Split(',')[0].Trim('"', ' ');
                    string? uninst = k.GetValue("UninstallString") as string;
                    string? folder = (k.GetValue("InstallLocation") as string)?.Trim('"', ' ');
                    if (string.IsNullOrEmpty(folder) || !Directory.Exists(folder) || IsSharedRoot(folder))
                        folder = GuessFolder(icon) ?? GuessFolder(StartupManager.ExePath(uninst ?? ""));
                    long kb = k.GetValue("EstimatedSize") is int es ? es : 0;
                    DateTime? date = null;
                    if (k.GetValue("InstallDate") is string ds && DateTime.TryParseExact(ds, "yyyyMMdd", null, System.Globalization.DateTimeStyles.None, out var dt)) date = dt;

                    list.Add(new InstalledApp
                    {
                        Name = name.Trim(),
                        Publisher = (k.GetValue("Publisher") as string ?? "").Trim(),
                        Version = k.GetValue("DisplayVersion") as string ?? "",
                        Source = "App",
                        Folder = folder,
                        IconPath = icon != null && icon.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || icon?.EndsWith(".ico", StringComparison.OrdinalIgnoreCase) == true ? icon : null,
                        UninstallCommand = (k.GetValue("UninstallString") as string),
                        Installed = date,
                        Size = kb * 1024,
                    });
                }
                catch { }
            }
        }
        catch { }
        return list;
    }

    static readonly string[] SharedRoots =
    {
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
        System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
    };

    /// <summary>True for folders shared by many apps (Program Files, AppData, a drive root, Windows…).</summary>
    static bool IsSharedRoot(string folder)
    {
        try
        {
            var f = System.IO.Path.GetFullPath(folder).TrimEnd('\\');
            if (f.Length <= 3) return true; // C:
            string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (f.StartsWith(win, StringComparison.OrdinalIgnoreCase)) return true;
            if (f.Equals(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), StringComparison.OrdinalIgnoreCase)) return true;
            return SharedRoots.Any(r => r.Length > 0 && f.Equals(r.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase));
        }
        catch { return true; }
    }

    /// <summary>
    /// When one app's folder contains another's (Steam ⊃ Steam games, Epic ⊃ Unreal Engine), take the inner
    /// ones out of the outer total so nothing is counted twice.
    /// </summary>
    public static void RemoveNestedSizes(List<InstalledApp> apps)
    {
        var withFolder = apps.Where(a => a.Folder != null && a.Measured && a.Size > 0)
                             .Select(a => (App: a, Path: Norm(System.IO.Path.GetFullPath(a.Folder!)) + "\\", Size: a.Size))
                             .ToList();
        foreach (var outer in withFolder)
        {
            var inside = withFolder.Where(o => o.App != outer.App && o.Path.Length > outer.Path.Length &&
                                               o.Path.StartsWith(outer.Path, StringComparison.OrdinalIgnoreCase))
                                   .OrderBy(o => o.Path.Length).ToList();
            long nested = 0;
            var counted = new List<string>();
            foreach (var i in inside)
            {
                if (counted.Any(c => i.Path.StartsWith(c, StringComparison.OrdinalIgnoreCase))) continue; // already inside a counted one
                counted.Add(i.Path);
                nested += i.Size;
            }
            if (nested > 0) outer.App.Size = Math.Max(0, outer.Size - nested);
        }
    }

    /// <summary>The app's own folder from an exe path, but never a shared root like Program Files or System32.</summary>
    static string? GuessFolder(string? exe)
    {
        if (string.IsNullOrWhiteSpace(exe)) return null;
        try
        {
            exe = Environment.ExpandEnvironmentVariables(exe);
            var dir = System.IO.Path.GetDirectoryName(exe);
            if (dir == null || !Directory.Exists(dir)) return null;
            string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (dir.StartsWith(win, StringComparison.OrdinalIgnoreCase)) return null;
            if (dir.Contains(@"\Package Cache\", StringComparison.OrdinalIgnoreCase) || dir.Contains(@"\Installer", StringComparison.OrdinalIgnoreCase)) return null;
            foreach (var r in SharedRoots.OrderByDescending(r => r.Length))
            {
                if (string.IsNullOrEmpty(r) || !dir.StartsWith(r + "\\", StringComparison.OrdinalIgnoreCase)) continue;
                // keep only the first folder level under the root, e.g. Program Files\Discord
                var rest = dir[(r.Length + 1)..];
                var first = rest.Split('\\')[0];
                return System.IO.Path.Combine(r, first);
            }
            return System.IO.Path.GetPathRoot(dir)?.Length == dir.Length ? null : dir;
        }
        catch { return null; }
    }

    static List<InstalledApp> Steam()
    {
        var list = new List<InstalledApp>();
        try
        {
            string? steam = Registry.CurrentUser.OpenSubKey(@"Software\Valve\Steam")?.GetValue("SteamPath") as string;
            if (steam == null) return list;
            steam = steam.Replace('/', '\\');
            var vdf = System.IO.Path.Combine(steam, "steamapps", "libraryfolders.vdf");
            var libs = new List<string> { steam };
            if (File.Exists(vdf))
                foreach (Match m in Regex.Matches(File.ReadAllText(vdf), "\"path\"\\s+\"([^\"]+)\""))
                    libs.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
            foreach (var lib in libs.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var apps = System.IO.Path.Combine(lib, "steamapps");
                if (!Directory.Exists(apps)) continue;
                foreach (var acf in Directory.GetFiles(apps, "appmanifest_*.acf"))
                {
                    string txt = File.ReadAllText(acf);
                    string V(string key) => Regex.Match(txt, $"\"{key}\"\\s+\"([^\"]*)\"").Groups[1].Value;
                    string name = V("name"), dir = V("installdir"), id = V("appid");
                    if (name.Length == 0 || dir.Length == 0) continue;
                    long.TryParse(V("SizeOnDisk"), out long size);
                    DateTime? updated = long.TryParse(V("LastUpdated"), out long lu) && lu > 0 ? DateTimeOffset.FromUnixTimeSeconds(lu).LocalDateTime : null;
                    string folder = System.IO.Path.Combine(apps, "common", dir);
                    list.Add(new InstalledApp
                    {
                        Name = name,
                        Publisher = "Steam",
                        Source = "Steam",
                        Folder = Directory.Exists(folder) ? folder : null,
                        SteamAppId = id,
                        Installed = updated,
                        Size = size,
                        IconPath = System.IO.Path.Combine(steam, "steam.exe"),
                    });
                }
            }
        }
        catch { }
        return list;
    }

    static List<InstalledApp> Epic()
    {
        var list = new List<InstalledApp>();
        try
        {
            var dir = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), @"Epic\EpicGamesLauncher\Data\Manifests");
            if (!Directory.Exists(dir)) return list;
            foreach (var f in Directory.GetFiles(dir, "*.item"))
            {
                try
                {
                    using var doc = JsonDocument.Parse(File.ReadAllText(f));
                    var r = doc.RootElement;
                    string name = r.TryGetProperty("DisplayName", out var n) ? n.GetString() ?? "" : "";
                    string folder = r.TryGetProperty("InstallLocation", out var l) ? l.GetString() ?? "" : "";
                    long size = r.TryGetProperty("InstallSize", out var s) && s.TryGetInt64(out var sz) ? sz : 0;
                    string exe = r.TryGetProperty("LaunchExecutable", out var e) ? e.GetString() ?? "" : "";
                    if (name.Length == 0) continue;
                    list.Add(new InstalledApp
                    {
                        Name = name,
                        Publisher = "Epic Games",
                        Source = "Epic",
                        Folder = Directory.Exists(folder) ? folder : null,
                        Size = size,
                        IconPath = folder.Length > 0 && exe.Length > 0 ? System.IO.Path.Combine(folder, exe) : null,
                    });
                }
                catch { }
            }
        }
        catch { }
        return list;
    }

    /// <summary>Starts the app's own uninstaller (MSI installs get the proper uninstall switch).</summary>
    public static string? Uninstall(InstalledApp a)
    {
        try
        {
            if (a.Source == "Steam" && a.SteamAppId != null)
            {
                Process.Start(new ProcessStartInfo($"steam://uninstall/{a.SteamAppId}") { UseShellExecute = true });
                return null;
            }
            if (a.Source == "Epic") return "Epic games are uninstalled from the Epic Games Launcher (Library → ⋯ → Uninstall).";
            var cmd = a.UninstallCommand;
            if (string.IsNullOrWhiteSpace(cmd)) return "This app didn't register an uninstaller. Use Windows Settings → Apps.";
            var msi = Regex.Match(cmd, @"msiexec(\.exe)?\s+/[IX]\s*(\{[0-9A-Fa-f-]+\})", RegexOptions.IgnoreCase);
            if (msi.Success)
            {
                Process.Start(new ProcessStartInfo("msiexec.exe", $"/x {msi.Groups[2].Value}") { UseShellExecute = true });
                return null;
            }
            Process.Start(new ProcessStartInfo("cmd.exe", $"/c \"{cmd}\"") { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden });
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }
}

// ============================================================ cleanup

public sealed class CleanupItem : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    void N(string n) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));

    public string Name { get; init; } = "";
    public string Description { get; init; } = "";
    public string[] Paths { get; init; } = System.Array.Empty<string>();
    public bool CanClean { get; init; } = true;
    public bool IsRecycleBin { get; init; }
    public bool NeedsAdmin { get; init; }

    long _size = -1;
    public long Size { get => _size; set { _size = value; N(nameof(Size)); N(nameof(SizeText)); } }
    public string SizeText => _size < 0 ? "measuring…" : Fmt.Bytes(_size);
    public System.Windows.Visibility CleanVisibility => CanClean ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
    public string Tag2 => NeedsAdmin ? "needs admin" : "";
}

public static class Cleanup
{
    [StructLayout(LayoutKind.Sequential)]
    struct SHQUERYRBINFO { public int cbSize; public long i64Size; public long i64NumItems; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHQueryRecycleBin(string? root, ref SHQUERYRBINFO info);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern int SHEmptyRecycleBin(IntPtr hwnd, string? root, uint flags);

    public static List<CleanupItem> Items()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string localLow = System.IO.Path.Combine(System.IO.Path.GetDirectoryName(local)!, "LocalLow");
        string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        string user = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string Chromium(string vendor) => System.IO.Path.Combine(local, vendor, @"User Data\Default\Cache");

        return new List<CleanupItem>
        {
            new() { Name = "Recycle Bin", Description = "Files you've deleted but not emptied yet.", IsRecycleBin = true },
            new() { Name = "Your temp files", Description = "Leftovers apps were supposed to delete. Files still in use are skipped.", Paths = new[] { System.IO.Path.GetTempPath() } },
            new() { Name = "Windows temp files", Description = "System temp folder.", Paths = new[] { System.IO.Path.Combine(win, "Temp") }, NeedsAdmin = true },
            new() { Name = "Shader caches (DirectX + NVIDIA)", Description = "Rebuilt automatically. Games may stutter briefly the first time you play after cleaning.",
                    Paths = new[] { System.IO.Path.Combine(local, "D3DSCache"), System.IO.Path.Combine(local, @"NVIDIA\DXCache"), System.IO.Path.Combine(local, @"NVIDIA\GLCache"), System.IO.Path.Combine(localLow, @"NVIDIA\PerDriverVersion\DXCache") } },
            new() { Name = "Crash dumps", Description = "Memory dumps saved when apps or Windows crashed.", Paths = new[] { System.IO.Path.Combine(local, "CrashDumps"), System.IO.Path.Combine(win, "Minidump") } },
            new() { Name = "Windows Update downloads", Description = "Update files that are already installed.", Paths = new[] { System.IO.Path.Combine(win, @"SoftwareDistribution\Download") }, NeedsAdmin = true },
            new() { Name = "Browser caches", Description = "Brave, Chrome and Edge caches. Close the browser first, or files in use are skipped. You stay logged in.",
                    Paths = new[] { Chromium(@"BraveSoftware\Brave-Browser"), Chromium(@"Google\Chrome"), Chromium(@"Microsoft\Edge") } },
            new() { Name = "Discord cache", Description = "Cached images and videos. Discord re-downloads what it needs. Close Discord first.",
                    Paths = new[] { System.IO.Path.Combine(roaming, @"discord\Cache"), System.IO.Path.Combine(roaming, @"discord\Code Cache") } },
            new() { Name = "Downloads folder", Description = "Not cleaned automatically. Open it and delete what you don't need.", Paths = new[] { System.IO.Path.Combine(user, "Downloads") }, CanClean = false },
            new() { Name = "Old Windows install (Windows.old)", Description = "Left behind after a big Windows update. Remove it with Windows' own Disk Cleanup → 'Previous Windows installations'.",
                    Paths = new[] { System.IO.Path.Combine(System.IO.Path.GetPathRoot(win)!, "Windows.old") }, CanClean = false },
        };
    }

    public static long Measure(CleanupItem item)
    {
        if (item.IsRecycleBin)
        {
            var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
            return SHQueryRecycleBin(null, ref info) == 0 ? info.i64Size : 0;
        }
        return item.Paths.Sum(p => StorageScanner.FolderSize(p).Bytes);
    }

    /// <summary>Deletes the contents (not the folder itself). Locked files are skipped. Returns bytes freed.</summary>
    public static long Clean(CleanupItem item)
    {
        if (item.IsRecycleBin)
        {
            long before = Measure(item);
            SHEmptyRecycleBin(IntPtr.Zero, null, 0x1 | 0x2 | 0x4); // no confirmation, no progress UI, no sound (we confirm ourselves)
            return before;
        }
        long freed = 0;
        foreach (var root in item.Paths)
        {
            if (!Directory.Exists(root)) continue;
            var opts = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
            foreach (var f in Directory.EnumerateFiles(root, "*", opts))
            {
                try
                {
                    var fi = new FileInfo(f);
                    long len = fi.Length;
                    if (fi.IsReadOnly) fi.IsReadOnly = false;
                    fi.Delete();
                    freed += len;
                }
                catch { /* in use or protected */ }
            }
            foreach (var d in Directory.EnumerateDirectories(root, "*", opts).OrderByDescending(d => d.Length))
            {
                try { Directory.Delete(d, false); } catch { }
            }
        }
        return freed;
    }
}

public sealed class DriveRow
{
    public string Letter { get; init; } = "";
    public string Label { get; init; } = "";
    public long Total { get; init; }
    public long Free { get; init; }
    public long Used => Total - Free;
    public double UsedPct => Total == 0 ? 0 : 100.0 * Used / Total;
    public string Title => Label.Length > 0 ? $"{Label} ({Letter.TrimEnd('\\')})" : $"Drive {Letter.TrimEnd('\\')}";
    public string Detail => $"{Fmt.Bytes(Free)} free of {Fmt.Bytes(Total)}";
    public double BarWidth => Math.Max(2, UsedPct / 100 * 230);
    public Brush BarBrush => UsedPct >= 90 ? Theme.Red : UsedPct >= 80 ? Theme.Amber : Theme.Blue;
    public override string ToString() => Title;

    public static List<DriveRow> Load() =>
        DriveInfo.GetDrives()
            .Where(d => d.IsReady && (d.DriveType == DriveType.Fixed || d.DriveType == DriveType.Removable))
            .Select(d => new DriveRow { Letter = d.Name, Label = d.VolumeLabel, Total = d.TotalSize, Free = d.AvailableFreeSpace })
            .ToList();
}

/// <summary>One line in the folder explorer.</summary>
public sealed class DirRow
{
    public DirNode? Node { get; init; }
    public string Name { get; init; } = "";
    public long Size { get; init; }
    public long Files { get; init; }
    public double Pct { get; init; }
    public bool IsFiles => Node == null;
    public string SizeText => Fmt.Bytes(Size);
    public string PctText => $"{Pct:0.0}%";
    public string FilesText => Files.ToString("N0");
    public double BarWidth => Math.Max(1, Pct / 100 * 160);
    public string Glyph => IsFiles ? "\uE8A5" : "\uE8B7";
}
