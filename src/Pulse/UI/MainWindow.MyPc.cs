using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace Pulse.UI;

public partial class MainWindow
{
    PcSpecs? _specs;
    Task? _specsTask;
    List<StartupItem>? _startupCache;
    DateTime _startupAt;

    /// <summary>Collects specs in the background. Cheap (~100 ms), but never on the UI thread.</summary>
    Task LoadSpecsAsync()
    {
        if (_specsTask is { IsCompleted: false }) return _specsTask;
        var s = _last;
        if (s == null) return Task.CompletedTask;
        return _specsTask = Task.Run(() =>
        {
            try { return _plat.Specs(s); }
            catch (Exception ex) { Log.Error(ex); return null; }
        }).ContinueWith(t =>
        {
            if (t.Result != null) _specs = t.Result;
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    /// <summary>Startup entries for Lag Doctor's "starts automatically" switch; refreshed at most once a minute.</summary>
    void RefreshStartupCache(bool force = false)
    {
        if (!force && _startupCache != null && DateTime.Now - _startupAt < TimeSpan.FromMinutes(1)) return;
        _startupAt = DateTime.Now;
        Task.Run(() =>
        {
            try { return _plat.Startup(); }
            catch { return null; }
        }).ContinueWith(t =>
        {
            if (t.Result == null) return;
            _startupCache = t.Result;
            EnforceBlocked(t.Result);
            if (_page == "Doctor") UpdateDoctor();
            if (_page == "Processes") UpdateDetStartup();
            if (_page == "Debloat" && _debloat != null && !_debloatBusy) BuildDebloat();
        }, TaskScheduler.FromCurrentSynchronizationContext());
    }

    void AttachStartup(List<Finding> findings)
    {
        RefreshStartupCache();
        if (_startupCache == null) return;
        foreach (var f in findings)
            if (f.Target is { IsSystem: false } t)
                f.Startup = _startupCache.FirstOrDefault(i => i.Launches(t));
    }

    async void FindingStartup_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox { Tag: Finding { Startup: { } it } } cb) return;
        bool want = cb.IsChecked == true;
        var err = SetStartupKept(it, want);
        if (err != null)
        {
            it.Enabled = !want;
            cb.IsChecked = !want;
            await Dialog.Info(this, L.T("Startup apps"), err);
            return;
        }
        VerdictText.Text = want ? L.F($"{it.Name} will start when you sign in.") : L.F($"{it.Name} will no longer start when you sign in.");
    }

    // ===================================================== My PC page

    async Task ShowMyPcAsync(bool reload)
    {
        if (reload) _specs = null;
        if (_specs == null)
        {
            MyPcStatus.Text = L.T("Loading…");
            MyPcPanel.Children.Clear();
            await LoadSpecsAsync();
        }
        if (_specs == null) { MyPcStatus.Text = L.T("Couldn't read your PC's details."); return; }
        MyPcStatus.Text = "";
        BuildMyPc(_specs);
    }

    void SpecsRefresh_Click(object? sender, RoutedEventArgs e) => _ = ShowMyPcAsync(true);

    async void CopySpecs_Click(object? sender, RoutedEventArgs e)
    {
        if (_specs == null) await LoadSpecsAsync();
        if (_specs == null || Clipboard == null) return;
        await Clipboard.SetTextAsync(_specs.Text(_last?.GpuName));
        MyPcStatus.Text = L.T("Specs copied. Paste them anywhere with Ctrl+V.");
    }

    void BuildMyPc(PcSpecs sp)
    {
        var p = MyPcPanel.Children;
        p.Clear();

        // ---- system
        var sys = Card(L.T("SYSTEM"));
        Row(sys, L.T("Processor"), sp.Cpu);
        Row(sys, L.T("Cores"), L.F($"{sp.Cores} cores, {sp.Threads} threads") + (sp.MaxGhz > 0 ? L.F($" · {sp.MaxGhz:0.0} GHz") : ""));
        Row(sys, L.T("Motherboard"), sp.Board);
        Row(sys, "BIOS", sp.Bios);
        Row(sys, L.T("System"), sp.Os);
        p.Add(Wrap(sys));

        // ---- memory
        var mem = Card(L.T("MEMORY (RAM)"));
        string slots = sp.RamSlots > 0 ? L.F($"{sp.Ram.Count} of {sp.RamSlots} slots used") : "";
        Row(mem, L.T("Total"), Fmt.Bytes(sp.RamTotal) + (slots.Length > 0 ? "  ·  " + slots : ""));
        foreach (var r in sp.Ram)
            Row(mem, r.Slot, $"{Fmt.Bytes(r.Size)} {r.Type}  ·  {r.RunningSpeed} MT/s  ·  {r.Maker} {r.Part}".Trim());
        if (sp.RamNeedsRoot) Note(mem, L.T("Run Pulse as root to see each RAM stick and its speed."), Palette.Sub);
        int rated = sp.RatedRamSpeed();
        if (rated > 0)
            Note(mem, L.F($"Running at {sp.Ram.Min(r => r.RunningSpeed)} MT/s but rated for about {rated}. Turn on XMP / EXPO in the BIOS for free performance."), Palette.Amber);
        else if (sp.Ram.Count > 0)
            Note(mem, L.T("RAM is running at its rated speed."), Palette.Green);
        if (sp.Ram.Count == 1 && sp.RamSlots >= 2)
            Note(mem, L.T("Single stick = single-channel memory. A second matching stick can add 10–30% FPS in CPU-heavy games."), Palette.Amber);
        p.Add(Wrap(mem));

        // ---- graphics
        var gfx = Card(L.T("GRAPHICS"));
        foreach (var g in sp.Gpus)
        {
            string age = g.DriverDate is { } dd ? "  ·  " + L.F($"driver from {dd:d MMM yyyy}") : "";
            Row(gfx, g.Name, (g.Vram > 0 ? Fmt.Bytes(g.Vram) + " VRAM  ·  " : "") + (g.Driver.Length > 0 ? L.F($"driver {g.Driver}") : "") + age);
        }
        if (sp.Gpus.Count == 0) Row(gfx, L.T("GPU"), _last?.GpuName ?? "");
        p.Add(Wrap(gfx));

        // ---- displays
        if (sp.Displays.Count > 0)
        {
            var disp = Card(L.T("DISPLAYS"));
            foreach (var d in sp.Displays)
            {
                var line = Row(disp, d.Name, $"{d.Width}×{d.Height}  ·  {d.Hz} Hz" + (d.MaxHz > d.Hz ? "  ·  " + L.F($"supports up to {d.MaxHz} Hz") : ""));
                if (d.BelowMax) line.Foreground = Palette.Amber;
            }
            if (sp.Displays.Any(d => d.BelowMax))
            {
                Note(disp, L.T("A monitor is running below its best refresh rate, so games look less smooth than they could."), Palette.Amber);
                if (OperatingSystem.IsWindows())
                    disp.Children.Add(Btn(L.T("Display settings"), () => Shell.Start("ms-settings:display-advanced")));
            }
            p.Add(Wrap(disp));
        }

        // ---- drives
        if (sp.Disks.Count > 0)
        {
            var dr = Card(L.T("DRIVES"));
            foreach (var d in sp.Disks)
            {
                var line = Row(dr, string.Join("  ", d.Mounts.Select(m => m.TrimEnd('\\'))), $"{d.Model}  ·  {d.Kind}  ·  {Fmt.Bytes(d.Size)}");
                if (d.IsHdd) line.Foreground = Palette.Amber;
            }
            if (sp.Disks.Any(d => d.IsHdd))
                Note(dr, L.T("Hard drives (HDD) are slow to load. Keep the games you play most on an SSD to avoid stutter and long loading."), Palette.Sub);
            p.Add(Wrap(dr));
        }

        // ---- tweaks
        if (sp.Tweaks.Count > 0)
        {
            var tw = Card(L.T("GAMING SETTINGS"));
            tw.Spacing = 14;
            foreach (var t in sp.Tweaks) tw.Children.Add(TweakRow(t));
            p.Add(Wrap(tw));
        }
    }

    Control TweakRow(Tweak t)
    {
        var panel = new StackPanel { Spacing = 3 };
        var head = new DockPanel();
        if (t.Recommended is bool rec)
        {
            var pill = new Border
            {
                CornerRadius = new CornerRadius(4), Padding = new Thickness(7, 1), VerticalAlignment = VerticalAlignment.Center,
                Background = t.Good ? Palette.Green : Palette.Amber, Margin = new Thickness(10, 0, 0, 0),
                Child = new TextBlock
                {
                    Text = rec ? L.T("RECOMMENDED: ON") : L.T("RECOMMENDED: OFF"),
                    FontSize = 11, FontWeight = FontWeight.Bold, Foreground = new SolidColorBrush(Color.Parse("#0E0D0C")),
                },
            };
            DockPanel.SetDock(pill, Dock.Right);
            head.Children.Add(pill);
            t.PropertyChanged += (_, _) => pill.Background = t.Good ? Palette.Green : Palette.Amber;
        }
        var cb = new CheckBox { Content = t.Name, IsChecked = t.On, IsEnabled = t.CanChange };
        cb.Click += async (_, _) =>
        {
            bool want = cb.IsChecked == true;
            var err = _plat.SetTweak(t, want);
            if (err != null)
            {
                cb.IsChecked = !want;
                await Dialog.Info(this, t.Name, err);
            }
        };
        head.Children.Add(cb);
        panel.Children.Add(head);
        panel.Children.Add(new TextBlock { Text = t.Description, Classes = { "sub" }, FontSize = 13, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(28, 0, 0, 0) });
        if (t.Note.Length > 0)
            panel.Children.Add(new TextBlock { Text = t.Note, Classes = { "sub" }, FontSize = 12, FontStyle = FontStyle.Italic, Margin = new Thickness(28, 0, 0, 0) });
        return panel;
    }

    // ---- small builders

    static StackPanel Card(string title)
    {
        var s = new StackPanel { Spacing = 7 };
        s.Children.Add(new TextBlock { Text = title, Classes = { "cardtitle" }, Margin = new Thickness(0, 0, 0, 3) });
        return s;
    }

    static Border Wrap(Control c) => new() { Classes = { "card" }, Child = c };

    static SelectableTextBlock Row(StackPanel card, string key, string value)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("190,*") };
        g.Children.Add(new TextBlock { Text = key, Classes = { "sub" }, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 0, 12, 0) });
        var v = new SelectableTextBlock { Text = string.IsNullOrWhiteSpace(value) ? "–" : value, TextWrapping = TextWrapping.Wrap };
        Grid.SetColumn(v, 1);
        g.Children.Add(v);
        card.Children.Add(g);
        return v;
    }

    static void Note(StackPanel card, string text, IBrush brush) =>
        card.Children.Add(new TextBlock { Text = text, Foreground = brush, TextWrapping = TextWrapping.Wrap, FontSize = 13.5, Margin = new Thickness(0, 4, 0, 0) });

    static Button Btn(string text, Action click)
    {
        var b = new Button { Content = text, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 6, 0, 0) };
        b.Click += (_, _) => click();
        return b;
    }
}
