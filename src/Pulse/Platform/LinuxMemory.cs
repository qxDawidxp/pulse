using System.Runtime.InteropServices;

namespace Pulse;

/// <summary>RAM cleaner on Linux: /proc/sys/vm/drop_caches and compact_memory. Both need root.</summary>
internal sealed partial class LinuxPlatform
{
    [DllImport("libc")] static extern void sync();

    public List<MemArea> MemoryAreas() => new()
    {
        new() { Id = "pagecache", Default = true, NeedsAdmin = true, Name = L.T("Page cache"),
            Description = L.T("Recently read files the kernel keeps in RAM. Changed data is saved to disk first, so nothing is lost.") },
        new() { Id = "slab", Default = true, NeedsAdmin = true, Name = L.T("Dentries and inodes"),
            Description = L.T("The kernel's cache of folder listings and file details.") },
        new() { Id = "compact", Default = false, NeedsAdmin = true, Name = L.T("Compact memory"),
            Description = L.T("Moves memory around so large blocks are free again. Can help games that use huge pages. Takes a moment of CPU.") },
    };

    public MemStats MemoryStats()
    {
        var kv = new Dictionary<string, long>();
        foreach (var line in ReadLines("/proc/meminfo"))
        {
            int c = line.IndexOf(':');
            if (c < 0) continue;
            var parts = line[(c + 1)..].Trim().Split(' ');
            if (long.TryParse(parts[0], out long v)) kv[line[..c]] = v * 1024;
        }
        long Get(string k) => kv.TryGetValue(k, out var v) ? v : 0;
        return new MemStats
        {
            PhysTotal = Get("MemTotal"),
            PhysUsed = Get("MemTotal") - Get("MemAvailable"),
            CommitTotal = Get("SwapTotal"),
            CommitUsed = Get("SwapTotal") - Get("SwapFree"),
            Cache = Get("Cached") + Get("Buffers"),
            Modified = Get("Dirty"),
        };
    }

    public string? CleanMemory(ICollection<string> areas, ISet<int> skip)
    {
        if (!IsAdmin) return L.T("Cleaning memory needs root. Start Pulse with sudo, or run: sync; echo 3 | sudo tee /proc/sys/vm/drop_caches");
        try
        {
            sync();
            bool pc = areas.Contains("pagecache"), slab = areas.Contains("slab");
            if (pc || slab) File.WriteAllText("/proc/sys/vm/drop_caches", pc && slab ? "3" : pc ? "1" : "2");
            if (areas.Contains("compact") && File.Exists("/proc/sys/vm/compact_memory")) File.WriteAllText("/proc/sys/vm/compact_memory", "1");
            return null;
        }
        catch (Exception ex)
        {
            Log.Error(ex);
            return ex.Message;
        }
    }
}
