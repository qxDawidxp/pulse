using Avalonia;
using Avalonia.Media;

namespace Pulse;

internal static class Program
{
    public static string[] Args = Array.Empty<string>();

    [STAThread]
    public static int Main(string[] args)
    {
        Args = args;
        SelfExe.Hold();
        Updater.CleanupOldVersion();
        L.Load(args.Contains("--selftest") ? "en" : Settings.Load().Language);
        if (args.Contains("--selftest")) return SelfTest.Run(args);
        if (args.Contains("--update-test")) return SelfTest.UpdateTest();
        if (args.Contains("--community-test")) return SelfTest.CommunityTest();
        if (args.Contains("--where-test"))   // test hook: reports the exe's current path after the file was moved
        {
            Thread.Sleep(4000);
            if (Arg("--out") is { } f) File.WriteAllText(f, $"start: {Environment.ProcessPath}\nnow:   {SelfExe.Path}\n");
            return 0;
        }
        NativeLibs.Setup();
        try
        {
            return BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        catch (Exception ex)
        {
            Log.Error(ex);
            throw;
        }
    }

    public static string? Arg(string name)
    {
        int i = Array.IndexOf(Args, name);
        return i >= 0 && i + 1 < Args.Length ? Args[i + 1] : null;
    }

    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<App>()
            .UsePlatformDetect()
            // Software rendering: the UI redraws about once a second, so a GPU context would only cost memory.
            .With(new Win32PlatformOptions { RenderingMode = new[] { Win32RenderingMode.Software } })
            .With(new X11PlatformOptions { RenderingMode = new[] { X11RenderingMode.Software } })
            .With(new FontManagerOptions { DefaultFamilyName = "avares://Pulse/Assets/Fonts#Rajdhani" })
            .LogToTrace();
}

internal static class Log
{
    public static string Dir
    {
        get
        {
            var d = OperatingSystem.IsWindows()
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Pulse")
                : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "pulse");
            Directory.CreateDirectory(d);
            return d;
        }
    }

    public static void Error(Exception ex)
    {
        try { File.AppendAllText(Path.Combine(Dir, "errors.log"), $"[{DateTime.Now:u}] {ex}\n\n"); } catch { }
    }
}
