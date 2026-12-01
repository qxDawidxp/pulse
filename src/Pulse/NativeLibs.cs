using System.Reflection;
using System.Runtime.InteropServices;

namespace Pulse;

/// <summary>
/// Unpacks the Skia/HarfBuzz native libraries embedded in the exe (once per version) and points
/// .NET at them, so Pulse ships as a single file.
/// </summary>
internal static class NativeLibs
{
    static string? _dir;

    public static void Setup()
    {
        var asm = typeof(NativeLibs).Assembly;
        var names = asm.GetManifestResourceNames().Where(n => n.StartsWith("native/", StringComparison.Ordinal)).ToList();
        if (names.Count == 0) return; // normal dev build: libraries sit next to the exe

        string version = asm.GetName().Version?.ToString() ?? "0";
        string root = OperatingSystem.IsWindows()
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Pulse", "native", version)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".cache", "pulse", "native", version);
        try
        {
            Directory.CreateDirectory(root);
            foreach (var n in names)
            {
                var target = Path.Combine(root, n["native/".Length..]);
                using var s = asm.GetManifestResourceStream(n)!;
                if (File.Exists(target) && new FileInfo(target).Length == s.Length) continue;
                var tmp = target + ".tmp" + Environment.ProcessId;
                using (var f = File.Create(tmp)) s.CopyTo(f);
                File.Move(tmp, target, true);
            }
            _dir = root;
        }
        catch (Exception ex)
        {
            Log.Error(ex);
            return;
        }

        foreach (var a in AppDomain.CurrentDomain.GetAssemblies()) Hook(a);
        AppDomain.CurrentDomain.AssemblyLoad += (_, e) => Hook(e.LoadedAssembly);
        Hook(typeof(SkiaSharp.SKColor).Assembly);
        Hook(typeof(HarfBuzzSharp.Blob).Assembly);
    }

    static readonly HashSet<string> Hooked = new();

    static void Hook(Assembly a)
    {
        var n = a.GetName().Name;
        if (n is not ("SkiaSharp" or "HarfBuzzSharp")) return;
        lock (Hooked)
            if (!Hooked.Add(n)) return;
        try { NativeLibrary.SetDllImportResolver(a, Resolve); } catch { }
    }

    static IntPtr Resolve(string name, Assembly asm, DllImportSearchPath? path)
    {
        if (_dir == null) return IntPtr.Zero;
        string file = OperatingSystem.IsWindows() ? name + ".dll" : name + ".so";
        if (!file.StartsWith("lib", StringComparison.Ordinal)) file = "lib" + file;
        var full = Path.Combine(_dir, file);
        return File.Exists(full) && NativeLibrary.TryLoad(full, out var h) ? h : IntPtr.Zero;
    }
}
