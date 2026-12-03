using System.Runtime.InteropServices;

namespace Pulse;

/// <summary>
/// Where Pulse's own exe is right now. Environment.ProcessPath is fixed at start, so if the file is moved while
/// Pulse runs (e.g. from Downloads to the Desktop) restarting, updating and "start with your PC" would point at a
/// file that no longer exists. On Windows we keep a handle to our own file (sharing everything, so moving,
/// renaming and updating still work) and ask Windows for its current path; on Linux /proc/self/exe follows moves.
/// </summary>
internal static unsafe class SelfExe
{
    [DllImport("kernel32.dll")] static extern IntPtr CreateFileW(char* name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr template);
    [DllImport("kernel32.dll")] static extern uint GetFinalPathNameByHandleW(IntPtr h, char* buf, uint len, uint flags);

    static IntPtr _h = IntPtr.Zero;

    /// <summary>Call once at start-up, before the file has had a chance to move.</summary>
    public static void Hold()
    {
        if (!OperatingSystem.IsWindows() || Environment.ProcessPath is not { } p) return;
        fixed (char* n = p)
            // no access rights needed for GetFinalPathNameByHandle; FILE_SHARE_READ|WRITE|DELETE; OPEN_EXISTING
            _h = CreateFileW(n, 0, 0x1 | 0x2 | 0x4, IntPtr.Zero, 3, 0, IntPtr.Zero);
        if (_h == new IntPtr(-1)) _h = IntPtr.Zero;
    }

    public static string? Path
    {
        get
        {
            try
            {
                if (OperatingSystem.IsWindows() && _h != IntPtr.Zero)
                {
                    char* buf = stackalloc char[1024];
                    uint n = GetFinalPathNameByHandleW(_h, buf, 1024, 0);
                    if (n > 0 && n < 1024)
                    {
                        var s = new string(buf, 0, (int)n);
                        if (s.StartsWith(@"\\?\UNC\")) s = @"\\" + s[8..];
                        else if (s.StartsWith(@"\\?\")) s = s[4..];
                        if (File.Exists(s)) return s;
                    }
                }
                else if (OperatingSystem.IsLinux())
                {
                    var target = File.ResolveLinkTarget("/proc/self/exe", false)?.FullName;
                    if (target != null && File.Exists(target)) return target;
                }
            }
            catch (Exception ex) { Log.Error(ex); }
            return Environment.ProcessPath;
        }
    }
}
