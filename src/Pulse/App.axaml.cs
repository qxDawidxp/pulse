using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Pulse.UI;

namespace Pulse;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        foreach (var icon in TrayIcon.GetIcons(this) ?? new TrayIcons())
            if (icon.Menu != null)
                foreach (var item in icon.Menu.Items.OfType<NativeMenuItem>())
                    if (item.Header is string h) item.Header = L.T(h);
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var w = new MainWindow();
            desktop.MainWindow = w;
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            w.Closed += (_, _) => desktop.Shutdown();
        }
        base.OnFrameworkInitializationCompleted();
    }

    MainWindow? Main => (ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow as MainWindow;

    void Tray_Clicked(object? sender, EventArgs e) => Main?.ShowFromTray();
    void TrayShow_Click(object? sender, EventArgs e) => Main?.ShowFromTray();
    void TrayOverlay_Click(object? sender, EventArgs e) => Main?.ToggleOverlay();
    void TrayClean_Click(object? sender, EventArgs e) => Main?.CleanMemoryNow(L.T("from the tray"));
    void TrayQuit_Click(object? sender, EventArgs e) => Main?.QuitApp();
}
