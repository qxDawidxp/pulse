using System.Runtime.InteropServices;

namespace Pulse.UI;

/// <summary>
/// System-wide hotkeys on Windows: Ctrl+Shift+O toggles the overlay and Ctrl+Shift+F1 cleans memory, from inside a game.
/// Runs a tiny message loop on its own thread; costs nothing while idle.
/// </summary>
internal static unsafe class GlobalHotkey
{
    [StructLayout(LayoutKind.Sequential)]
    struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public int x, y, priv; }

    [DllImport("user32.dll")] static extern int RegisterHotKey(IntPtr hwnd, int id, uint mods, uint vk);
    [DllImport("user32.dll")] static extern int UnregisterHotKey(IntPtr hwnd, int id);
    [DllImport("user32.dll")] static extern int GetMessageW(MSG* msg, IntPtr hwnd, uint min, uint max);
    [DllImport("user32.dll")] static extern int PostThreadMessageW(uint thread, uint msg, IntPtr w, IntPtr l);
    [DllImport("kernel32.dll")] static extern uint GetCurrentThreadId();

    static uint _thread;
    public static bool Active { get; private set; }

    public static void Start(Action overlay, Action clean)
    {
        if (!OperatingSystem.IsWindows() || _thread != 0) return;
        var t = new Thread(() =>
        {
            _thread = GetCurrentThreadId();
            // MOD_CONTROL | MOD_SHIFT | MOD_NOREPEAT, 'O'
            if (RegisterHotKey(IntPtr.Zero, 1, 0x0002 | 0x0004 | 0x4000, 0x4F) == 0) { _thread = 0; return; }
            // MOD_CONTROL | MOD_SHIFT | MOD_NOREPEAT, F1 (fine if another app already owns it)
            RegisterHotKey(IntPtr.Zero, 2, 0x0002 | 0x0004 | 0x4000, 0x70);
            Active = true;
            MSG m;
            while (GetMessageW(&m, IntPtr.Zero, 0, 0) > 0)
                if (m.message == 0x0312)   // WM_HOTKEY
                    Avalonia.Threading.Dispatcher.UIThread.Post(m.wParam == 2 ? clean : overlay);
            UnregisterHotKey(IntPtr.Zero, 1);
            UnregisterHotKey(IntPtr.Zero, 2);
            Active = false;
        }) { IsBackground = true, Name = "hotkey" };
        t.Start();
    }

    public static void Stop()
    {
        if (_thread != 0) PostThreadMessageW(_thread, 0x0012, IntPtr.Zero, IntPtr.Zero);   // WM_QUIT
        _thread = 0;
    }
}
