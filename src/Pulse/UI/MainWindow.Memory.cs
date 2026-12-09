using System.Diagnostics;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace Pulse.UI;

/// <summary>RAM Cleaner page, auto-clean, the tray RAM % icon and the clean hotkey.</summary>
public partial class MainWindow
{
    bool _memBuilt, _cleaning;
    DateTime _lastClean = DateTime.Now;
    int _cleanCount;
    long _cleanTotal;
    readonly List<(ProgressBar bar, TextBlock text, Func<MemStats, (double frac, string text)?> get)> _memBars = new();
    TextBlock? _memResult;
    RamStrip? _memRam;
    Button? _memCleanBtn;
    int _trayPct = -1;
    WindowIcon? _trayOriginal;

    HashSet<string> MemAreasChosen(List<MemArea> all) =>
        (_settings.MemAreas ?? all.Where(a => a.Default).Select(a => a.Id).ToList()).ToHashSet();

    /// <summary>Cleans in the background. <paramref name="why"/> is shown with the result ("by hotkey", "automatic").</summary>
    public async void CleanMemoryNow(string? why = null)
    {
        if (_cleaning) return;
        _cleaning = true;
        if (_memCleanBtn != null) { _memCleanBtn.IsEnabled = false; _memCleanBtn.Content = L.T("Cleaning…"); }
        var skip = new HashSet<int>();
        if (_game != null) skip.UnionWith(_game.Pids);
        try { skip.Add(_plat.ForegroundPid()); } catch { }
        if (IsActive) skip.Remove(Environment.ProcessId);
        var areas = MemAreasChosen(_plat.MemoryAreas());

        var sw = Stopwatch.StartNew();
        var (freed, err) = await Task.Run(() =>
        {
            try
            {
                long before = _plat.MemoryStats().PhysUsed;
                var e = _plat.CleanMemory(areas, skip);
                Thread.Sleep(400);
                return (Math.Max(0, before - _plat.MemoryStats().PhysUsed), e);
            }
            catch (Exception ex) { Log.Error(ex); return (0L, ex.Message); }
        });
        _lastClean = DateTime.Now;
        _cleanCount++;
        _cleanTotal += freed;
        _cleaning = false;

        string msg = L.F($"Freed {Fmt.Bytes(freed)} in {sw.Elapsed.TotalSeconds:0.0} s") + (why != null ? $" ({why})" : "") + $"  ·  {_lastClean:HH:mm}";
        if (_memCleanBtn != null) { _memCleanBtn.IsEnabled = true; _memCleanBtn.Content = L.T("Clean memory"); }
        if (_memResult != null)
        {
            _memResult.Text = msg + (err != null ? "\n" + err : "") +
                              (_cleanCount > 1 ? "\n" + L.F($"{_cleanCount} cleans this session, {Fmt.Bytes(_cleanTotal)} freed in total.") : "");
            _memResult.Foreground = err != null ? Palette.Amber : Palette.Green;
        }
        SetTrayTip(msg);
        if (_page == "Memory") UpdateMemoryPage();
    }

    /// <summary>Called on every sample, even when Pulse is hidden: auto-clean and the tray number.</summary>
    void MemoryTick(Snapshot s)
    {
        double pct = s.RamTotal > 0 ? 100.0 * (s.RamTotal - s.RamAvail) / s.RamTotal : 0;
        if (!_cleaning)
        {
            var since = DateTime.Now - _lastClean;
            if (_settings.MemAutoPercent > 0 && pct >= _settings.MemAutoPercent && since > TimeSpan.FromMinutes(2))
                CleanMemoryNow(L.T("automatic, RAM was full"));
            else if (_settings.MemAutoMinutes > 0 && since >= TimeSpan.FromMinutes(_settings.MemAutoMinutes))
                CleanMemoryNow(L.T("automatic, on a timer"));
        }
        UpdateTrayIcon((int)Math.Round(pct));
        if (_page == "Memory" && !Backgrounded) UpdateMemoryPage();
    }

    static TrayIcon? Tray => Application.Current is { } app ? TrayIcon.GetIcons(app)?.FirstOrDefault() : null;

    void SetTrayTip(string text)
    {
        if (Tray is { } t) t.ToolTipText = "Pulse  ·  " + text;
    }

    void UpdateTrayIcon(int pct)
    {
        if (Tray is not { } tray) return;
        _trayOriginal ??= tray.Icon;
        if (!_settings.TrayRamPercent)
        {
            if (_trayPct != -1) { tray.Icon = _trayOriginal; _trayPct = -1; tray.ToolTipText = "Pulse"; }
            return;
        }
        pct = Math.Clamp(pct, 0, 99);
        if (pct == _trayPct) return;
        _trayPct = pct;
        try
        {
            tray.Icon = RenderPercentIcon(pct);
            tray.ToolTipText = L.F($"Pulse  ·  RAM {pct}% used");
        }
        catch (Exception ex) { Log.Error(ex); }
    }

    static WindowIcon RenderPercentIcon(int pct)
    {
        var bg = pct >= 85 ? Color.Parse("#C8463E") : pct >= 70 ? Color.Parse("#D9A441") : Color.Parse("#8FB573");
        using var rtb = new RenderTargetBitmap(new PixelSize(32, 32), new Vector(96, 96));
        using (var ctx = rtb.CreateDrawingContext())
        {
            ctx.DrawRectangle(new SolidColorBrush(bg), null, new RoundedRect(new Rect(0, 0, 32, 32), 7));
            var ft = new FormattedText(pct.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Black), 23, new SolidColorBrush(Color.Parse("#14110F")));
            ctx.DrawText(ft, new Point((32 - ft.Width) / 2, (32 - ft.Height) / 2));
        }
        var ms = new MemoryStream();
        rtb.Save(ms);
        ms.Position = 0;
        return new WindowIcon(ms);
    }

    // ===================================================== page

    void ShowMemoryPage()
    {
        if (!_memBuilt) BuildMemoryPage();
        UpdateMemoryPage();
    }

    void UpdateMemoryPage()
    {
        if (!_memBuilt) return;
        if (_last != null) _memRam?.Update(RamBreakdown.From(_last));
        MemStats st;
        try { st = _plat.MemoryStats(); } catch { return; }
        foreach (var (bar, text, get) in _memBars)
        {
            var v = get(st);
            ((Control)bar.Parent!).IsVisible = v != null;
            if (v is not { } x) continue;
            bar.Value = Math.Clamp(x.frac, 0, 1);
            text.Text = x.text;
            bar.Foreground = x.frac >= 0.85 ? Palette.Red : x.frac >= 0.7 ? Palette.Amber : Palette.Violet;
        }
    }

    void BuildMemoryPage()
    {
        _memBuilt = true;
        var p = MemPanel.Children;
        var areas = _plat.MemoryAreas();
        bool win = OperatingSystem.IsWindows();

        // ---- live usage + clean button
        var use = Card(L.T("MEMORY"));
        _memRam = new RamStrip { Margin = new Thickness(0, 0, 0, 8) };
        use.Children.Add(_memRam);
        void Bar(string label, Func<MemStats, (double, string)?> get, bool thick = false)
        {
            var g = new Grid { ColumnDefinitions = new ColumnDefinitions("190,*,230") };
            g.Children.Add(new TextBlock { Text = label, Classes = { "sub" }, VerticalAlignment = VerticalAlignment.Center });
            var bar = new ProgressBar { Minimum = 0, Maximum = 1, Height = thick ? 12 : 7, VerticalAlignment = VerticalAlignment.Center, MinWidth = 120 };
            Grid.SetColumn(bar, 1);
            var t = new TextBlock { Margin = new Thickness(14, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center };
            Grid.SetColumn(t, 2);
            g.Children.Add(bar);
            g.Children.Add(t);
            use.Children.Add(g);
            _memBars.Add((bar, t, get));
        }
        string Of(long used, long total) => $"{Fmt.Bytes(used)} / {Fmt.Bytes(total)}  ({100.0 * used / Math.Max(1, total):0}%)";
        Bar(L.T("Physical memory (RAM)"), s => (s.PhysUsed / (double)Math.Max(1, s.PhysTotal), Of(s.PhysUsed, s.PhysTotal)), true);
        Bar(win ? L.T("Committed (RAM + page file)") : L.T("Swap"),
            s => s.CommitTotal > 0 ? (s.CommitUsed / (double)s.CommitTotal, Of(s.CommitUsed, s.CommitTotal)) : null);
        Bar(L.T("System cache"), s => (s.Cache / (double)Math.Max(1, s.PhysTotal), Fmt.Bytes(s.Cache)));
        if (win) Bar(L.T("Standby list"), s => s.Standby >= 0 ? (s.Standby / (double)Math.Max(1, s.PhysTotal), Fmt.Bytes(s.Standby)) : null);
        Bar(win ? L.T("Modified list") : L.T("Waiting to be written"), s => s.Modified >= 0 ? (s.Modified / (double)Math.Max(1, s.PhysTotal), Fmt.Bytes(s.Modified)) : null);

        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 14, Margin = new Thickness(0, 10, 0, 0) };
        _memCleanBtn = new Button { Content = L.T("Clean memory"), Classes = { "accent" }, FontSize = 15, Padding = new Thickness(22, 9) };
        _memCleanBtn.Click += (_, _) => CleanMemoryNow();
        row.Children.Add(_memCleanBtn);
        if (win && GlobalHotkey.Active)
            row.Children.Add(new TextBlock { Text = L.T("or press Ctrl+Shift+F1 anywhere, even in a game"), Classes = { "sub" }, VerticalAlignment = VerticalAlignment.Center });
        use.Children.Add(row);
        _memResult = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0) };
        use.Children.Add(_memResult);
        if (!_plat.IsAdmin)
        {
            Note(use, win
                ? L.T("Without admin Pulse can only trim your apps' memory. Restart as admin to also clean the system cache and standby list.")
                : L.T("Cleaning memory on Linux needs root. Start Pulse with sudo to use it."), Palette.Amber);
            if (win) use.Children.Add(Btn(L.T("Restart as admin"), RestartAsAdmin));
        }
        p.Add(Wrap(use));

        // ---- areas
        var what = Card(L.T("WHAT TO CLEAN"));
        what.Spacing = 12;
        var chosen = MemAreasChosen(areas);
        foreach (var a in areas)
        {
            var sp = new StackPanel { Spacing = 2 };
            var cb = new CheckBox { Content = a.Name, IsChecked = chosen.Contains(a.Id) };
            if (a.NeedsAdmin && !_plat.IsAdmin) { cb.IsEnabled = false; ToolTip.SetTip(cb, L.F($"Needs {_plat.AdminWord}")); }
            cb.Click += (_, _) =>
            {
                var set = MemAreasChosen(areas);
                if (cb.IsChecked == true) set.Add(a.Id); else set.Remove(a.Id);
                _settings.MemAreas = set.ToList();
                _settings.Save();
            };
            sp.Children.Add(cb);
            sp.Children.Add(new TextBlock { Text = a.Description, Classes = { "sub" }, FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(28, 0, 0, 0) });
            what.Children.Add(sp);
        }
        p.Add(Wrap(what));

        // ---- automatic
        var auto = Card(L.T("AUTOMATIC CLEANING"));
        auto.Spacing = 12;
        ComboBox Combo(string label, int[] values, Func<int, string> name, int current, Action<int> set)
        {
            var d = new DockPanel();
            var c = new ComboBox { Width = 190 };
            foreach (var v in values) c.Items.Add(new ComboBoxItem { Content = name(v), Tag = v });
            c.SelectedIndex = Math.Max(0, Array.IndexOf(values, current));
            c.SelectionChanged += (_, _) => { if (c.SelectedItem is ComboBoxItem { Tag: int v }) { set(v); _settings.Save(); } };
            DockPanel.SetDock(c, Dock.Right);
            d.Children.Add(c);
            d.Children.Add(new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
            auto.Children.Add(d);
            return c;
        }
        Combo(L.T("Clean when RAM use goes above"), new[] { 0, 75, 80, 85, 90, 95 }, v => v == 0 ? L.T("Off") : $"{v}%",
            _settings.MemAutoPercent, v => _settings.MemAutoPercent = v);
        Combo(L.T("Clean on a timer"), new[] { 0, 5, 10, 15, 30, 60 }, v => v == 0 ? L.T("Off") : L.F($"Every {v} minutes"),
            _settings.MemAutoMinutes, v => { _settings.MemAutoMinutes = v; _lastClean = DateTime.Now; });
        var tray = new CheckBox { Content = L.T("Show RAM use as a number in the tray icon"), IsChecked = _settings.TrayRamPercent };
        tray.Click += (_, _) =>
        {
            _settings.TrayRamPercent = tray.IsChecked == true;
            _settings.Save();
            if (_last != null) UpdateTrayIcon((int)Math.Round(100.0 * (_last.RamTotal - _last.RamAvail) / Math.Max(1, _last.RamTotal)));
        };
        auto.Children.Add(tray);
        Note(auto, L.T("Automatic cleaning keeps running while Pulse is minimized, or after you close the window if 'Closing the window keeps Pulse running in the tray' is on in Settings."), Palette.Sub);
        p.Add(Wrap(auto));

        // ---- honest note
        var tip = Card(L.T("GOOD TO KNOW"));
        Note(tip, L.T("Windows and Linux already use spare RAM as a cache and give it back when a program needs it, so 'used' RAM isn't wasted. Cleaning helps when RAM is nearly full, before starting a big game, or when a game stutters after long sessions. Cleaning every minute makes apps reload what they need and can cause brief hitches."), Palette.Sub);
        p.Add(Wrap(tip));
    }
}
