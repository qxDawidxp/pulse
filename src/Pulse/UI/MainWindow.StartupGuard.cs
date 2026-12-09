using Avalonia.Controls;
using Avalonia.Interactivity;

namespace Pulse.UI;

/// <summary>
/// "Don't start with Windows" from the Processes page, made permanent: Pulse remembers what you turned off and
/// switches it off again if the app quietly turns itself back on (checked at launch and every 30 minutes).
/// </summary>
public partial class MainWindow
{
    DateTime _lastGuard = DateTime.MinValue;

    /// <summary>Turns a startup entry on/off and remembers the choice. Returns a problem, or null.</summary>
    string? SetStartupKept(StartupItem it, bool enable)
    {
        var err = _plat.SetStartup(it, enable);
        if (err != null) return err;
        _settings.BlockedStartup.Remove(it.Key);
        if (!enable) _settings.BlockedStartup.Add(it.Key);
        _settings.Save();
        return null;
    }

    /// <summary>Switches off anything the user turned off that has been switched back on behind their back.</summary>
    void EnforceBlocked(List<StartupItem> items)
    {
        foreach (var it in items)
        {
            if (!it.Enabled || !it.CanChange || !_settings.BlockedStartup.Contains(it.Key)) continue;
            if (_plat.SetStartup(it, false) == null)
                Log.Error(new Exception($"Startup guard: {it.Name} had turned itself back on; switched it off again."));
        }
    }

    /// <summary>Runs from the sampling loop: re-checks blocked startup entries every 30 minutes.</summary>
    void StartupGuardTick()
    {
        if (_settings.BlockedStartup.Count == 0 || DateTime.Now - _lastGuard < TimeSpan.FromMinutes(30)) return;
        if (_lastGuard == DateTime.MinValue && _tick < 20) return;   // let Pulse settle after start-up first
        _lastGuard = DateTime.Now;
        RefreshStartupCache(true);
    }

    StartupItem? StartupFor(ProcRow r) =>
        r.IsSystem ? null : _startupCache?.FirstOrDefault(i => i.Launches(r.Exe, r.Path));

    void UpdateDetStartup()
    {
        if (Selected is not { } r) { DetStartupBox.IsVisible = false; return; }
        RefreshStartupCache();
        var it = StartupFor(r);
        DetStartupBox.IsVisible = it != null;
        if (it == null) return;
        DetStartup.Tag = it;
        DetStartup.IsChecked = it.Enabled;
        DetStartup.IsEnabled = it.CanChange;
        DetStartupNote.Text = (it.Enabled
                                  ? L.T("Untick to stop it starting by itself when you sign in. Pulse keeps it off, even if the app tries to turn it back on.")
                                  : L.T("It won't start by itself any more. You can still open it whenever you want."))
                              + "\n" + L.F($"Started by: {it.Where}")
                              + (it.CanChange ? "" : "\n" + L.T("Needs admin to change. Use 'Restart as admin' in the sidebar."));
    }

    async void DetStartup_Click(object? sender, RoutedEventArgs e)
    {
        if (DetStartup.Tag is not StartupItem it) return;
        bool want = DetStartup.IsChecked == true;
        var err = SetStartupKept(it, want);
        if (err != null)
        {
            DetStartup.IsChecked = it.Enabled;
            await Dialog.Info(this, L.T("Startup apps"), err);
            return;
        }
        UpdateDetStartup();
        ProcMessage(want ? L.F($"{it.Name} will start when you sign in.") : L.F($"{it.Name} will no longer start when you sign in."));
    }

    async void NoStartup_Click(object? sender, RoutedEventArgs e)
    {
        if (Selected is not { } r) return;
        if (_startupCache == null)
        {
            _startupCache = await Task.Run(_plat.Startup);
            _startupAt = DateTime.Now;
        }
        var it = StartupFor(r);
        if (it == null)
        {
            ProcMessage(L.F($"{r.Name} isn't started by any startup entry Pulse can find. It may be opened by another app or by a Windows service."));
            return;
        }
        if (!it.Enabled) { ProcMessage(L.F($"{r.Name} already doesn't start with Windows.")); return; }
        var err = SetStartupKept(it, false);
        if (err != null) { await Dialog.Info(this, L.T("Startup apps"), err); return; }
        UpdateDetStartup();
        ProcMessage(L.F($"{it.Name} will no longer start when you sign in."));
    }
}
