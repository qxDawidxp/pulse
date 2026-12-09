namespace Pulse;

/// <summary>
/// Where every byte of RAM goes, so the numbers add up to what the PC has. The Memory column only counts each app's
/// private memory; this adds Windows' own processes, memory shared between processes, and the kernel and drivers.
/// </summary>
public sealed class RamBreakdown
{
    public long Total, Used, Apps, SystemProcs, Shared, Kernel, Available;
    /// <summary>CPU time not charged to any process (hardware interrupts, DPCs), in percent of the whole CPU.</summary>
    public double Interrupts;

    public static RamBreakdown From(Snapshot s)
    {
        var b = new RamBreakdown { Total = (long)s.RamTotal, Available = (long)s.RamAvail };
        b.Used = Math.Max(0, b.Total - b.Available);
        foreach (var p in s.Procs)
        {
            if (p.IsSystem) b.SystemProcs += p.PrivateWs;
            else b.Apps += p.PrivateWs;
        }
        b.Kernel = (long)(s.KernelMem + s.KernelPaged + s.DriverMem);
        // whatever is in use but not owned by one process: shared program code, shared buffers between an app's
        // processes (browsers, Discord, Spotify), page tables and memory drivers lock for hardware
        b.Shared = Math.Max(0, b.Used - b.Apps - b.SystemProcs - b.Kernel);
        // the parts are measured a moment apart; never let them add up to more than what's in use
        long over = b.Apps + b.SystemProcs + b.Kernel - b.Used;
        if (over > 0) b.SystemProcs = Math.Max(0, b.SystemProcs - over);
        b.Interrupts = s.Interrupts;
        return b;
    }
}
