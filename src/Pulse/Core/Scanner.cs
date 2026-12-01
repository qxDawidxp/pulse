using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Enumeration;

namespace Pulse;

public sealed class DirNode
{
    public string Name = "";
    public DirNode? Parent;
    public long Size;          // everything inside, including sub-folders
    public long FileBytes;     // files directly in this folder
    public int FileCount;
    public long TotalFiles;
    public List<DirNode> Children = new();

    public string FullPath
    {
        get
        {
            var parts = new Stack<string>();
            for (var n = this; n != null; n = n.Parent) parts.Push(n.Name);
            return Path.Combine(parts.ToArray());
        }
    }
}

public sealed record BigFile(string Path, long Size);

public sealed class ScanResult
{
    public DirNode Root = new();
    public List<BigFile> BigFiles = new();
    public List<(string Ext, long Size, long Count)> Types = new();
    public long Files, Dirs;
    public TimeSpan Elapsed;
}

/// <summary>Walks a whole drive in parallel and builds a folder-size tree, like WizTree/WinDirStat.</summary>
public sealed class StorageScanner
{
    const int TopFiles = 300;
    const FileAttributes CloudOnly = (FileAttributes)0x400000 | (FileAttributes)0x40000; // OneDrive online-only files

    long _files, _dirs, _bytes;
    public long Files => Interlocked.Read(ref _files);
    public long Bytes => Interlocked.Read(ref _bytes);
    public volatile string Current = "";

    readonly ConcurrentDictionary<string, long[]> _types = new(StringComparer.OrdinalIgnoreCase);
    readonly object _bigLock = new();
    readonly PriorityQueue<BigFile, long> _big = new();
    long _bigMin;
    readonly HashSet<string> _skip;

    public StorageScanner(HashSet<string>? skip = null) => _skip = skip ?? new HashSet<string>();

    static readonly EnumerationOptions Opts = new()
    {
        IgnoreInaccessible = true,
        RecurseSubdirectories = false,
        AttributesToSkip = 0, // include hidden + system files (page file, hibernation file…)
        ReturnSpecialDirectories = false,
        BufferSize = 64 * 1024,
    };

    readonly struct Entry
    {
        public readonly string Name;
        public readonly bool IsDir;
        public readonly long Length;
        public readonly FileAttributes Attr;
        public Entry(ref FileSystemEntry e)
        {
            Name = e.FileName.ToString();
            IsDir = e.IsDirectory;
            Length = e.IsDirectory ? 0 : e.Length;
            Attr = e.Attributes;
        }
    }

    public ScanResult Scan(string root, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var node = new DirNode { Name = root };
        Walk(node, root, 0, ct);
        var r = new ScanResult { Root = node, Files = _files, Dirs = _dirs, Elapsed = sw.Elapsed };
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
                    if ((e.Attr & FileAttributes.ReparsePoint) != 0) continue; // junctions / symlinks
                    var full = Path.Join(path, e.Name);
                    if (_skip.Contains(full)) continue;
                    var child = new DirNode { Name = e.Name, Parent = node };
                    node.Children.Add(child);
                    subdirs.Add((child, full));
                    continue;
                }
                if ((e.Attr & CloudOnly) != 0 || (e.Attr & FileAttributes.ReparsePoint) != 0) continue;
                node.FileBytes += e.Length;
                node.FileCount++;
                Interlocked.Increment(ref _files);
                Interlocked.Add(ref _bytes, e.Length);

                string ext = Path.GetExtension(e.Name);
                if (ext.Length == 0 || ext.Length > 12) ext = "(no extension)";
                var t = _types.GetOrAdd(ext, _ => new long[2]);
                Interlocked.Add(ref t[0], e.Length);
                Interlocked.Increment(ref t[1]);

                if (e.Length > Volatile.Read(ref _bigMin)) AddBig(Path.Join(path, e.Name), e.Length);
            }
        }
        catch { }

        if (depth <= 2 && subdirs.Count > 1)
            Parallel.ForEach(subdirs, new ParallelOptions { CancellationToken = ct, MaxDegreeOfParallelism = Math.Max(2, Environment.ProcessorCount / 2) },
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
        node.Children.TrimExcess();
    }

    void AddBig(string path, long size)
    {
        lock (_bigLock)
        {
            _big.Enqueue(new BigFile(path, size), size);
            if (_big.Count > TopFiles) _big.Dequeue();
            if (_big.Count == TopFiles) Volatile.Write(ref _bigMin, _big.Peek().Size);
        }
    }

    /// <summary>Quick size of one folder (app folders, cleanup items).</summary>
    public static long FolderSize(string path, CancellationToken ct = default)
    {
        long bytes = 0;
        if (!Directory.Exists(path)) return 0;
        var opts = new EnumerationOptions { IgnoreInaccessible = true, RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        try
        {
            var en = new FileSystemEnumerable<long>(path, (ref FileSystemEntry e) => (e.Attributes & CloudOnly) != 0 ? 0 : e.Length, opts)
            {
                ShouldIncludePredicate = (ref FileSystemEntry e) => !e.IsDirectory,
            };
            foreach (var len in en)
            {
                if (ct.IsCancellationRequested) break;
                bytes += len;
            }
        }
        catch { }
        return bytes;
    }

    /// <summary>Deletes the contents of folders (not the folders). Locked files are skipped. Returns bytes freed.</summary>
    public static long DeleteContents(IEnumerable<string> roots)
    {
        long freed = 0;
        foreach (var root in roots)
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
                catch { }
            }
            foreach (var d in Directory.EnumerateDirectories(root, "*", opts).OrderByDescending(d => d.Length))
            {
                try { Directory.Delete(d, false); } catch { }
            }
        }
        return freed;
    }
}

/// <summary>One line in the folder explorer.</summary>
public sealed class DirRow
{
    public DirNode? Node { get; init; }
    public string Name { get; init; } = "";
    public long Size { get; init; }
    public long Files { get; init; }
    public double Pct { get; init; }
    public string SizeText => Fmt.Bytes(Size);
    public string PctText => $"{Pct:0.0}%";
    public string FilesText => Files.ToString("N0");
    public double BarWidth => Math.Max(1, Pct / 100 * 150);
    public string Glyph => Node == null ? "▤" : "▸";
}

public sealed class BigFileRow
{
    public string Path { get; init; } = "";
    public long Size { get; init; }
    public string Name => System.IO.Path.GetFileName(Path);
    public string Folder => System.IO.Path.GetDirectoryName(Path) ?? "";
    public string SizeText => Fmt.Bytes(Size);
}

public sealed class TypeRow
{
    public string Ext { get; init; } = "";
    public long Size { get; init; }
    public double BarWidth { get; init; }
    public string SizeText => Fmt.Bytes(Size);
}
