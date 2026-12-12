using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;

namespace Pulse.UI;

public partial class MainWindow : Window
{
    readonly IPlatform _plat = IPlatform.Create();
    readonly Settings _settings = Settings.Load();
    readonly CancellationTokenSource _cts = new();
    readonly List<Snapshot> _hist = new();
    Snapshot? _last;
    List<AppGroup> _apps = new();
    AppGroup? _game;
    string? _autoGameExe;
    DateTime _autoGameActive;
    string? _powerPlan;
    int _tick;
    string _page = "Overview";
    OverlayWindow? _overlay;
    bool _quitting;

    public MainWindow()
    {
        InitializeComponent();
        Translator.Apply(this);
        if (ProcList.ContextMenu != null) Translator.Apply(ProcList.ContextMenu);
        _plat.Ping.Host = _settings.PingHost;
        // the exe may have been moved since "start with your PC" was turned on: point it at where Pulse is now
        if (!Program.Args.Contains("--shot") && _plat.StartsWithSystem) _plat.SetStartsWithSystem(true);

        CardCpu.Setup(L.T("CPU"), Palette.Bone);
        CardRam.Setup(L.T("MEMORY (RAM)"), Palette.Violet);
        CardGpu.Setup(L.T("GPU"), Palette.Green);
        CardDisk.Setup(L.T("DISK"), Palette.Amber);
        CardNet.Setup(L.T("NETWORK"), Palette.Steel);
        CardPing.Setup(L.T("PING (INTERNET)"), Palette.White);

        ProcList.ItemsSource = _rows;
        BoostList.ItemsSource = _boost;
        FillGameCombo();
        InitSettingsPage();

        bool canElevate = OperatingSystem.IsWindows() && !_plat.IsAdmin;
        AdminBtn.IsVisible = canElevate;
        NavDebloat.IsVisible = OperatingSystem.IsWindows();
        SetupLeanRendering();
        SideStatus.Text = _plat.IsAdmin
            ? (OperatingSystem.IsWindows() ? L.T("Running as admin.") : L.T("Running as root."))
            : OperatingSystem.IsWindows()
                ? L.T("Running without admin. A few system apps can't be closed from here.")
                : L.T("Running as your user. Some system processes can only be managed as root.");

        Opened += async (_, _) =>
        {
            if (Program.Args.Contains("--minimized")) WindowState = WindowState.Minimized;
            if (Program.Arg("--open") == "Settings") NavSettings.IsChecked = true;
            _ = SelfShotAsync();
            _ = CommunityStartupAsync();
            GlobalHotkey.Start(ToggleOverlay, () => CleanMemoryNow(L.T("by hotkey")));
            _ = Task.Delay(4000).ContinueWith(_ => LoadSpecsAsync(), TaskScheduler.FromCurrentSynchronizationContext());
            await LoopAsync();
        };
        Activated += (_, _) =>
        {
            if (_pendingUpdate is { } u && !_updateDialogOpen && !Backgrounded) _ = ShowUpdatePromptAsync(u);
        };
        Closing += (_, e) =>
        {
            if (_settings.CloseToTray && !_quitting)
            {
                e.Cancel = true;
                Hide();
                return;
            }
            _cts.Cancel();
            GlobalHotkey.Stop();
            _overlay?.Close();
            SaveOpenSession();
            _settings.Save();
        };
    }

    // ===================================================== sampling loop

    bool Backgrounded => WindowState == WindowState.Minimized || !IsVisible;

    async Task LoopAsync()
    {
        _ = Task.Run(() => _plat.Ping.RunAsync(_cts.Token));
        _ = RefreshPowerPlanAsync();
        _ = AutoUpdateLoopAsync();
        while (!_cts.IsCancellationRequested)
        {
            var sw = Stopwatch.StartNew();
            Snapshot? s = null;
            try { s = await Task.Run(_plat.Sample); }
            catch (Exception ex) { Log.Error(ex); }
            if (s != null) OnSnapshot(s);

            int interval = Backgrounded && _overlay == null ? 5000 : _settings.RefreshMs;
            _plat.Ping.IntervalMs = Math.Max(1000, interval);
            int wait = interval - (int)sw.ElapsedMilliseconds;
            try { await Task.Delay(Math.Max(50, wait), _cts.Token); }
            catch { break; }
        }
    }

    void OnSnapshot(Snapshot s)
    {
        _last = s;
        _hist.Add(s);
        if (_hist.Count > 90) _hist.RemoveAt(0);
        SlimHistory();
        _apps = AppGroup.Build(s);
        _game = PickGame();
        FeedSession(s);
        _overlay?.Update(s);
        MemoryTick(s);
        StartupGuardTick();
        LeanTick();
        _tick++;
        if (_tick % 60 == 59) _ = RefreshPowerPlanAsync();
        if (Backgrounded) return; // nobody is looking: skip all UI work

        UpdateOverview(s);
        switch (_page)
        {
            case "Processes": UpdateProcesses(); RefreshDetailIfDue(); break;
            case "Doctor" when _tick % 3 == 0: UpdateDoctor(); break;
            case "Boost" when _tick % 2 == 0: UpdateBoost(false); break;
        }
    }

    AppGroup? PickGame()
    {
        if (!string.IsNullOrEmpty(_settings.GameExe))
            return _apps.FirstOrDefault(a => a.Exe.Equals(_settings.GameExe, StringComparison.OrdinalIgnoreCase));
        int fg = _plat.ForegroundPid();
        if (_autoGameExe != null)
        {
            var g = _apps.FirstOrDefault(a => a.Exe.Equals(_autoGameExe, StringComparison.OrdinalIgnoreCase));
            // stay with the game through loading screens and alt-tabs, but drop it once it's been idle for a minute
            if (g != null && GameDetect.Active(g, fg)) _autoGameActive = DateTime.Now;
            if (g != null && DateTime.Now - _autoGameActive < TimeSpan.FromSeconds(60)) return g;
            _autoGameExe = null;
        }
        var d = GameDetect.Detect(_apps, fg);
        _autoGameExe = d?.Exe;
        if (d != null) _autoGameActive = DateTime.Now;
        return d;
    }

    static double[] H(List<Snapshot> h, Func<Snapshot, double> f)
    {
        var a = new double[h.Count];
        for (int i = 0; i < a.Length; i++) a[i] = f(h[i]);
        return a;
    }

    // ===================================================== overview

    void UpdateOverview(Snapshot s)
    {
        if (_page != "Overview") return;
        var h = _hist;
        string clock = s.CpuGHz > 0 ? $"{s.CpuGHz:0.00} GHz · " : "";
        string temp = s.CpuTempC is double ct ? $" · {ct:0}°C" : "";
        string threads = s.ThreadCount.ToString("N0"), handles = s.HandleCount.ToString("N0");
        CardCpu.Update($"{s.Cpu:0}%", clock + L.F($"{s.ProcessCount} processes") + temp + "\n" + L.F($"{threads} threads") + (s.HandleCount > 0 ? " · " + L.F($"{handles} handles") : ""),
            H(h, x => x.Cpu), 100, s.Cpu >= 90 ? L.T("MAXED") : null, Palette.Red);

        double used = (s.RamTotal - s.RamAvail) / Fmt.GB;
        string free = Fmt.Bytes(s.RamAvail);
        CardRam.Update($"{used:0.0} / {s.RamTotal / Fmt.GB:0.0} GB",
            L.F($"{s.RamUsedPct:0}% used · {free} free") + "\n" + L.F($"Swapping {s.PagesIn:0} pages/s · committed {s.CommitUsed / Fmt.GB:0} / {s.CommitLimit / Fmt.GB:0} GB"),
            H(h, x => x.RamUsedPct), 100,
            s.RamUsedPct >= 85 ? L.T("LOW") : s.RamUsedPct >= 75 ? L.T("HIGH") : null, s.RamUsedPct >= 85 ? Palette.Red : Palette.Amber);

        var nv = s.Nv;
        if (s.GpuName.Length > 0) CardGpu.SetTitle(L.T("GPU") + " · " + s.GpuName.Replace("NVIDIA ", "").Replace("GeForce ", "").ToUpperInvariant());
        string gpuSub = nv != null
            ? $"{nv.TempC}°C · {nv.PowerW:0} W · {nv.ClockMHz} MHz" + (nv.HasFan ? " · " + L.F($"fan {nv.FanPct}%") : "") + $"\nVRAM {Fmt.Bytes(nv.VramUsed)} / {Fmt.Bytes(nv.VramTotal)}"
            : s.VramTotal > 0 ? $"VRAM {Fmt.Bytes(s.VramUsed)} / {Fmt.Bytes(s.VramTotal)}" : s.VramUsed > 0 ? $"VRAM {Fmt.Bytes(s.VramUsed)}" : L.T("No GPU details available");
        CardGpu.Update($"{s.Gpu:0}%", gpuSub, H(h, x => x.Gpu), 100, nv != null && nv.TempC >= 83 ? L.T("HOT") : null, Palette.Red);

        string rate = Fmt.Rate(s.DiskBytes);
        CardDisk.Update($"{s.DiskActive:0}%", L.F($"{rate} read + write") + "\n" + L.T("active time"), H(h, x => x.DiskActive), 100, s.DiskActive >= 90 ? L.T("BUSY") : null, Palette.Amber);

        double netMax = Math.Max(256 * Fmt.KB, h.Max(x => Math.Max(x.NetRx, x.NetTx))) * 1.15;
        CardNet.Update($"↓ {Fmt.Rate(s.NetRx)}", $"↑ {Fmt.Rate(s.NetTx)}\n" + L.F($"{s.NetRx * 8 / 1e6:0.0} Mbps down · {s.NetTx * 8 / 1e6:0.0} Mbps up"), H(h, x => x.NetRx), netMax);

        var p = s.Ping;
        var ph = H(h, x => Math.Max(0, x.Ping.Last));
        CardPing.Update(p.Count == 0 ? "…" : p.Last < 0 ? L.T("timeout") : $"{p.Last:0} ms",
            p.Count == 0 ? L.F($"Measuring ping to {p.Host}…") : L.F($"avg {p.Avg:0} ms · jitter {p.Jitter:0} ms · loss {p.LossPct:0}%") + "\n" + L.F($"to {p.Host}"),
            ph, Math.Max(60, (ph.Length > 0 ? ph.Max() : 0) * 1.2), p.LossPct >= 3 ? L.T("LOSS") : p.Avg >= 120 ? L.T("SLOW") : null, Palette.Red);

        string up = Fmt.Span(s.Uptime);
        OverviewSub.Text = L.F($"Up for {up}") + $" · {_plat.Name}" + (_game != null ? " · " + L.F($"game: {_game.Display}") : "");
        var top = _apps.Where(a => !a.IsSystem).OrderByDescending(a => a.Score).Take(8).ToList();
        foreach (var a in top) a.Icon = _plat.Icon(a.Path, a.Exe);
        TopApps.ItemsSource = top;
    }

    // ===================================================== processes

    readonly ObservableCollection<ProcRow> _rows = new();
    readonly Dictionary<string, ProcRow> _rowMap = new();
    RamStrip? _procRam;
    string _sortKey = "Cpu";
    bool _sortDesc = true;

    void UpdateProcesses()
    {
        if (_last == null) return;
        bool grouped = GroupCheck.IsChecked == true;
        bool showSys = ShowSystemCheck.IsChecked == true;
        string q = SearchBox.Text?.Trim() ?? "";
        var seen = new HashSet<string>();
        var visible = new List<ProcRow>();

        void Take(ProcRow r)
        {
            seen.Add(r.Key);
            if (r.Icon == null && r.Path != null) r.Icon = _plat.Icon(r.Path, r.Exe);
            if (!showSys && r.IsSystem) return;
            if (q.Length > 0 && !r.Name.Contains(q, StringComparison.OrdinalIgnoreCase) && !r.Exe.Contains(q, StringComparison.OrdinalIgnoreCase)) return;
            visible.Add(r);
        }

        if (grouped)
            foreach (var g in _apps)
            {
                var key = "g:" + g.Exe;
                if (!_rowMap.TryGetValue(key, out var r)) _rowMap[key] = r = new ProcRow { Key = key };
                r.From(g);
                Take(r);
            }
        else
            foreach (var p in _last.Procs)
            {
                var key = $"p:{p.Pid}:{p.StartTicks}";
                if (!_rowMap.TryGetValue(key, out var r)) _rowMap[key] = r = new ProcRow { Key = key };
                r.From(p);
                Take(r);
            }
        // memory and CPU that no process owns get their own rows, so the list adds up to the whole PC
        var rb = RamBreakdown.From(_last);
        _procRam ??= new RamStrip();
        if (ProcRamHost.Content == null) ProcRamHost.Content = _procRam;
        _procRam.Update(rb);
        void Special(string key, string name, string sub, string explain, double cpu, long mem)
        {
            if (!_rowMap.TryGetValue(key, out var r)) _rowMap[key] = r = new ProcRow { Key = key };
            r.Special(name, sub, explain, cpu, mem);
            Take(r);
        }
        bool win = OperatingSystem.IsWindows();
        Special("x:kernel", win ? L.T("Windows kernel and drivers") : L.T("Linux kernel and drivers"), L.T("not a process"),
            L.T("The core of the operating system and your hardware drivers: graphics, network, sound, mouse, keyboard and RGB software. It can't be closed. Much more than 1 GB usually means a driver is holding a lot of memory, often from peripheral or RGB software."),
            0, rb.Kernel);
        Special("x:shared", L.T("Shared memory and other"), L.T("not a process"),
            L.T("Memory no single process owns, so it isn't in any row's Memory column. Most of it is program code and buffers shared between processes: browsers and apps like Discord, Spotify or Steam run many processes that share memory, and closing them frees it. The rest is memory the graphics driver locks for the GPU and the tables Windows uses to keep track of memory. Pulse works it out as what's left once everything else is counted."),
            0, rb.Shared);
        if (win)
            Special("x:interrupts", L.T("Hardware interrupts"), L.T("not a process"),
                L.T("CPU time spent answering hardware: the mouse, keyboard, network card, USB and sound devices. A few percent is normal; constantly high values usually point to a faulty driver or device."),
                rb.Interrupts, 0);
        foreach (var k in _rowMap.Keys.Where(k => !seen.Contains(k)).ToList()) _rowMap.Remove(k);

        Comparison<ProcRow> cmp = _sortKey switch
        {
            "Name" => (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase),
            "Kind" => (a, b) => string.Compare(a.Kind, b.Kind, StringComparison.Ordinal),
            _ => (a, b) => a.SortValue(_sortKey).CompareTo(b.SortValue(_sortKey)),
        };
        // Name breaks ties so the many apps sitting at 0% keep a fixed order instead of shuffling every refresh.
        visible.Sort((a, b) =>
        {
            int c = _sortDesc ? cmp(b, a) : cmp(a, b);
            if (c == 0) c = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            return c != 0 ? c : string.CompareOrdinal(a.Key, b.Key);
        });
        // While the mouse is over the list (or its menu is open) nothing moves, so you can click what you aimed at.
        bool paused = ProcList.IsPointerOver || ProcList.ContextMenu?.IsOpen == true;
        if (paused)
        {
            var still = new HashSet<ProcRow>(visible);
            var current = new HashSet<ProcRow>(_rows);
            visible = _rows.Where(still.Contains).Concat(visible.Where(r => !current.Contains(r))).ToList();
        }
        // Re-ordering the list can drop the selection, so hold on to it.
        var sel = Selected;
        _syncing = true;
        SyncOrder(_rows, visible);
        if (sel != null && _rows.Contains(sel) && !ReferenceEquals(ProcList.SelectedItem, sel)) ProcList.SelectedItem = sel;
        _syncing = false;
        if (sel != null && !_rows.Contains(sel)) ProcList_SelectionChanged(null, null!);

        if (_procStatusUntil < DateTime.Now)
            ProcStatus.Text = L.F($"{_last.ProcessCount} processes · {_apps.Count} apps · CPU {_last.Cpu:0}% · RAM {_last.RamUsedPct:0}% · GPU {_last.Gpu:0}%") + "   ·   " +
                              (paused ? L.T("Order paused while your mouse is over the list")
                                      : L.T("Click an app for details · right-click for options · 'Swapping' = waiting on the disk because RAM is full"));
    }

    /// <summary>Makes the collection match the wanted order with the fewest changes (keeps selection and scroll).</summary>
    static void SyncOrder<T>(ObservableCollection<T> col, List<T> want) where T : class
    {
        var wantSet = new HashSet<T>(want);
        for (int i = col.Count - 1; i >= 0; i--)
            if (!wantSet.Contains(col[i])) col.RemoveAt(i);
        for (int i = 0; i < want.Count; i++)
        {
            if (i < col.Count && ReferenceEquals(col[i], want[i])) continue;
            int at = -1;
            for (int j = i + 1; j < col.Count; j++)
                if (ReferenceEquals(col[j], want[i])) { at = j; break; }
            if (at >= 0) col.Move(at, i);
            else col.Insert(i, want[i]);
        }
    }

    DateTime _procStatusUntil;

    void ProcMessage(string text)
    {
        ProcStatus.Text = text;
        _procStatusUntil = DateTime.Now.AddSeconds(6);
    }

    void Sort_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string key) return;
        if (_sortKey == key) _sortDesc = !_sortDesc;
        else { _sortKey = key; _sortDesc = key is not ("Name" or "Kind"); }
        foreach (var c in ((Grid)b.Parent!).Children.OfType<Button>())
        {
            var label = (c.Content as string ?? "").TrimEnd(' ', '▾', '▴');
            c.Content = c == b ? label + (_sortDesc ? " ▾" : " ▴") : label;
            c.Classes.Set("sorted", c == b);
        }
        UpdateProcesses();
    }

    void Search_Changed(object? sender, TextChangedEventArgs e) => UpdateProcesses();
    void ProcFilter_Changed(object? sender, RoutedEventArgs e) => UpdateProcesses();

    void Group_Changed(object? sender, RoutedEventArgs e)
    {
        _rows.Clear();
        _rowMap.Clear();
        UpdateProcesses();
    }

    ProcRow? Selected => ProcList.SelectedItem as ProcRow;

    async void EndTask_Click(object? sender, RoutedEventArgs e) => await EndSelected(false);
    async void EndTree_Click(object? sender, RoutedEventArgs e) => await EndSelected(true);

    async Task EndSelected(bool tree)
    {
        if (Selected is not { } r) { ProcMessage(L.T("Select an app in the list first.")); return; }
        if (r.IsSpecial) { ProcMessage(L.T("That isn't a process, so it can't be ended.")); return; }
        if (_plat.Protected.Contains(r.Exe))
        {
            await Dialog.Info(this, L.T("Can't end this one"), L.F($"{r.Name} is a core part of the system. Ending it would crash the system or sign you out, so Pulse won't do it."));
            return;
        }
        string msg = (r.Pids.Count > 1 ? L.F($"End all {r.Pids.Count} processes of {r.Name}?") : L.F($"End {r.Name}?")) +
                     (tree ? " " + L.T("Everything it started will be ended too.") : "") +
                     (r.Exe.StartsWith("claude", StringComparison.OrdinalIgnoreCase) ? "\n\n" + L.T("This is the Claude app. Your open Claude chats will close too.") : "") +
                     "\n\n" + L.T("Any unsaved work in it will be lost.");
        if (!await Dialog.Confirm(this, tree ? L.T("End process tree") : L.T("End task"), msg, L.T("End it"), danger: true)) return;
        var (ok, fail, err) = Shell.Kill(r.Pids, tree);
        ProcMessage(fail == 0 ? L.F($"Ended {r.Name} ({ok} processes).") : L.F($"Ended {ok}, couldn't end {fail}: {err}"));
    }

    void Priority_Click(object? sender, RoutedEventArgs e)
    {
        if (Selected is { } r && (sender as Control)?.Tag is string tag) ApplyPriority(r, tag);
    }

    void DetPriority_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (DetPriority.SelectedItem is ComboBoxItem { Tag: string tag } && Selected is { } r)
        {
            ApplyPriority(r, tag);
            DetPriority.SelectedIndex = -1;
        }
    }

    void ApplyPriority(ProcRow r, string tag)
    {
        if (r.IsSpecial) { ProcMessage(L.T("That isn't a process, so it has no priority.")); return; }
        var cls = Enum.Parse<ProcessPriorityClass>(tag);
        var (ok, fail, err) = Shell.SetPriority(r.Pids, cls);
        string level = L.T(cls.ToString());
        ProcMessage(fail == 0 ? L.F($"Set {r.Name} to {level} priority.") : L.F($"Changed {ok}, failed {fail}: {err}") + (OperatingSystem.IsLinux() && !_plat.IsAdmin ? " " + L.T("(raising priority on Linux needs root)") : ""));
    }

    void OpenLocation_Click(object? sender, RoutedEventArgs e)
    {
        if (Selected?.Path is { } p) _plat.RevealFile(p);
        else ProcMessage(L.T("The system doesn't show where this process lives."));
    }

    async void CopyPath_Click(object? sender, RoutedEventArgs e)
    {
        if (Selected?.Path is { } p && Clipboard != null) { await Clipboard.SetTextAsync(p); ProcMessage(L.T("Path copied.")); }
    }

    void SearchOnline_Click(object? sender, RoutedEventArgs e)
    {
        if (Selected is { } r) _plat.OpenUrl($"https://duckduckgo.com/?q={Uri.EscapeDataString("what is " + r.Exe)}");
    }

    // ----------------------------------------------------- detail panel

    bool _detailBusy;
    int _detailTick;

    bool _syncing;

    void ProcList_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncing) return;
        DetailPanel.IsVisible = Selected != null;
        ProcList.Classes.Set("compact", Selected != null);
        ProcHeader.Classes.Set("compact", Selected != null);
        _detailTick = 0;
        if (Selected != null) _ = RefreshDetailAsync();
        UpdateDetStartup();
    }

    void DetailClose_Click(object? sender, RoutedEventArgs e) => ProcList.SelectedItem = null;

    void RefreshDetailIfDue()
    {
        if (DetailPanel.IsVisible && ++_detailTick % 2 == 0) _ = RefreshDetailAsync();
    }

    async Task RefreshDetailAsync()
    {
        if (_detailBusy || _last == null || Selected is not { } r) return;
        DetActions.IsVisible = !r.IsSpecial;
        if (r.IsSpecial)
        {
            DetIcon.Source = null;
            DetTitle.Text = r.Name;
            DetSub.Text = L.T("Not a process") + " · " + (r.Mem > 0 ? Fmt.Bytes(r.Mem) : L.F($"{r.Cpu:0.0}% CPU"));
            DetWhat.Text = r.Explain;
            DetSafety.Text = L.T("Nothing to end here. It's part of how the PC works.");
            DetSafety.Foreground = Palette.Sub;
            DetSections.ItemsSource = null;
            DetConnTitle.Text = "";
            DetConns.ItemsSource = null;
            return;
        }
        // show the main process of the app (the one using the most memory)
        var main = _last.Procs.Where(p => r.Pids.Contains(p.Pid)).OrderByDescending(p => p.PrivateWs).FirstOrDefault();
        if (main == null) return;
        _detailBusy = true;
        var snap = _last;
        try
        {
            var d = await Task.Run(() => _plat.Details(main, snap));
            if (Selected != r) return;
            DetIcon.Source = r.Icon;
            DetTitle.Text = r.Name;
            DetSub.Text = r.Pids.Count > 1 ? $"{r.Exe} · " + L.F($"{r.Pids.Count} processes (showing the biggest, PID {main.Pid})") : $"{r.Exe} · PID {main.Pid}";
            DetWhat.Text = d.WhatIsIt;
            DetSafety.Text = d.Safety;
            DetSafety.Foreground = d.SafetyBrush;
            if (r.Pids.Count > 1)
            {
                var all = new DetailSection { Header = L.F($"ALL {r.Pids.Count} PROCESSES") };
                foreach (var p in snap.Procs.Where(p => r.Pids.Contains(p.Pid)).OrderByDescending(p => p.PrivateWs).Take(20))
                    all.Add($"PID {p.Pid}", $"{Fmt.Bytes(p.PrivateWs)} · " + L.F($"{p.Cpu:0.0}% CPU") + (p.Gpu >= 1 ? " · " + L.F($"{p.Gpu:0}% GPU") : ""));
                d.Sections.Add(all);
            }
            DetSections.ItemsSource = d.Sections;
            DetConnTitle.Text = d.Connections.Count == 0 ? L.T("NETWORK CONNECTIONS: NONE") : L.F($"NETWORK CONNECTIONS ({d.Connections.Count})");
            DetConns.ItemsSource = d.Connections.Take(40).ToList();
        }
        catch (Exception ex) { Log.Error(ex); }
        finally { _detailBusy = false; }
    }

    // ===================================================== navigation, keys, tray, overlay

    void Nav_Changed(object? sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { IsChecked: true, Tag: string page } && IsLoaded) ShowPage(page);
    }

    async void ShowPage(string page)
    {
        _page = page;
        PageOverview.IsVisible = page == "Overview";
        PageProcesses.IsVisible = page == "Processes";
        PageDoctor.IsVisible = page == "Doctor";
        PageBoost.IsVisible = page == "Boost";
        PageMyPc.IsVisible = page == "MyPc";
        PageMemory.IsVisible = page == "Memory";
        PageDebloat.IsVisible = page == "Debloat";
        PageStorage.IsVisible = page == "Storage";
        PageStartup.IsVisible = page == "Startup";
        PageSettings.IsVisible = page == "Settings";
        switch (page)
        {
            case "Overview": if (_last != null) UpdateOverview(_last); break;
            case "Processes": UpdateProcesses(); break;
            case "Doctor": UpdateDoctor(); break;
            case "Boost": UpdateBoost(true); await ShowPowerPlansAsync(); break;
            case "MyPc": await ShowMyPcAsync(false); break;
            case "Memory": ShowMemoryPage(); break;
            case "Debloat": await ShowDebloatAsync(false); break;
            case "Storage": ShowStorage(); break;
            case "Startup": await LoadStartupAsync(); break;
            case "Settings": RefreshSettingsPage(); break;
        }
    }

    void GoDoctor_Click(object? sender, RoutedEventArgs e) => NavDoctor.IsChecked = true;

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        RadioButton[] nav = { NavOverview, NavProcesses, NavDoctor, NavBoost, NavMemory, NavMyPc, NavStorage, NavStartup, NavDebloat, NavSettings };
        if (ctrl && e.Key >= Key.D1 && e.Key <= Key.D9) { nav[e.Key - Key.D1].IsChecked = true; e.Handled = true; }
        else if (ctrl && e.Key == Key.D0) { NavSettings.IsChecked = true; e.Handled = true; }
        else if (ctrl && e.Key == Key.F) { NavProcesses.IsChecked = true; SearchBox.Focus(); e.Handled = true; }
        else if (ctrl && e.Key == Key.O) { ToggleOverlay(); e.Handled = true; }
        else if (e.Key == Key.Delete && _page == "Processes" && Selected != null && !(SearchBox.IsFocused)) { _ = EndSelected(false); e.Handled = true; }
        else if (e.Key == Key.Escape && _page == "Processes" && Selected != null) { ProcList.SelectedItem = null; e.Handled = true; }
        else if (e.Key == Key.F5)
        {
            if (_page == "Doctor") UpdateDoctor();
            else if (_page == "Startup") _ = LoadStartupAsync();
            else if (_page == "Boost") UpdateBoost(true);
            else if (_page == "MyPc") _ = ShowMyPcAsync(true);
            else if (_page == "Debloat") _ = ShowDebloatAsync(true);
            e.Handled = true;
        }
    }

    public void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    public void QuitApp()
    {
        _quitting = true;
        Close();
    }

    void Overlay_Click(object? sender, RoutedEventArgs e) => ToggleOverlay();

    public void ToggleOverlay()
    {
        if (_overlay != null) { _overlay.Close(); return; }
        _overlay = new OverlayWindow();
        if (_settings.OverlayX is double x && _settings.OverlayY is double y) _overlay.Position = new PixelPoint((int)x, (int)y);
        else _overlay.Position = new PixelPoint(16, 16);
        _overlay.Closed += (_, _) =>
        {
            if (_overlay != null) { _settings.OverlayX = _overlay.Position.X; _settings.OverlayY = _overlay.Position.Y; }
            _settings.Save();
            _overlay = null;
        };
        if (_last != null) _overlay.Update(_last);
        _overlay.Show();
    }

    void Admin_Click(object? sender, RoutedEventArgs e) => RestartAsAdmin();

    async void Feedback_Click(object? sender, RoutedEventArgs e)
    {
        string os = _last != null ? _plat.Hardware(_last).Os : Environment.OSVersion.ToString();
        _settings.InstallId ??= Guid.NewGuid().ToString();
        _settings.Save();
        await FeedbackWindow.Show(this, os, _settings.InstallId);
    }

    async void RestartAsAdmin()
    {
        var err = _plat.RestartAsAdmin();
        if (err == null) { QuitApp(); return; }
        if (err.Length > 0) await Dialog.Info(this, L.T("Restart as admin"), err);
    }

    // ===================================================== updates

    async Task AutoUpdateLoopAsync()
    {
        if (Program.Arg("--shot") != null) return;
        // check right away every time Pulse opens (just long enough for the window to draw), then every 3 hours
        try { await Task.Delay(TimeSpan.FromSeconds(1.5), _cts.Token); } catch { return; }
        while (!_cts.IsCancellationRequested)
        {
            if (_settings.AutoUpdate) await CheckForUpdateAsync(manual: false);
            try { await Task.Delay(TimeSpan.FromHours(3), _cts.Token); } catch { return; }
        }
    }

    bool _updateDialogOpen;

    async Task CheckForUpdateAsync(bool manual)
    {
        if (_updateDialogOpen) return;
        UpdateStatus.Text = L.T("Checking…");
        var (info, error) = await Updater.CheckAsync();
        if (error != null)
        {
            UpdateStatus.Text = L.F($"Couldn't check for updates ({error}).");
            return;
        }
        _settings.LastUpdateCheck = DateTime.Now;
        _settings.Save();
        if (info == null)
        {
            UpdateStatus.Text = L.F($"You're up to date (Pulse {Updater.Current}). Last checked {DateTime.Now:HH:mm}.");
            return;
        }
        UpdateStatus.Text = L.F($"Pulse {info.Version} is available.");
        if (!manual && _settings.SkippedVersion == info.Version.ToString()) return;
        if (!manual && Backgrounded)
        {
            // Pulse is in the tray or minimized (e.g. started with Windows): ask the moment the window is opened
            _pendingUpdate = info;
            SetTrayTip(L.F($"Pulse {info.Version} is available. Open Pulse to update."));
            return;
        }
        await ShowUpdatePromptAsync(info);
    }

    UpdateInfo? _pendingUpdate;

    async Task ShowUpdatePromptAsync(UpdateInfo info)
    {
        if (_updateDialogOpen) return;
        _pendingUpdate = null;
        _updateDialogOpen = true;
        var choice = await UpdatePrompt.Show(this, info);
        _updateDialogOpen = false;
        if (choice == UpdatePrompt.Choice.Skip) { _settings.SkippedVersion = info.Version.ToString(); _settings.Save(); }
        if (choice == UpdatePrompt.Choice.Installed) QuitAfterUpdate();
    }

    void QuitAfterUpdate()
    {
        _quitting = true;
        _settings.Save();
        Close();
    }

    // ===================================================== screenshot self-test

    /// <summary>Pulse --shot file.png --page Storage [--sub Clean] [--after 8]: saves a picture of a page and exits (used by CI).</summary>
    async Task SelfShotAsync()
    {
        var shot = Program.Arg("--shot");
        if (shot == null) return;
        var page = Program.Arg("--page") ?? "Overview";
        int after = int.TryParse(Program.Arg("--after"), out var a) ? a : 6;
        await Task.Delay(1500);
        RadioButton? rb = page switch
        {
            "Processes" => NavProcesses, "Doctor" => NavDoctor, "Boost" => NavBoost, "Storage" => NavStorage, "MyPc" => NavMyPc, "Memory" => NavMemory, "Debloat" => NavDebloat,
            "Startup" => NavStartup, "Settings" => NavSettings, _ => NavOverview,
        };
        rb.IsChecked = true;
        if (Program.Arg("--sub") == "Clean") StTabClean.IsChecked = true;
        if (Program.Arg("--sub") == "Explore") StTabExplore.IsChecked = true;
        if (Program.Args.Contains("--select-first"))
        {
            await Task.Delay(2500);
            if (_rows.Count > 0) ProcList.SelectedItem = _rows.FirstOrDefault(r => r.Pids.Contains(Environment.ProcessId)) ?? _rows[0];
        }
        if (Program.Arg("--scan") is { } drive)
        {
            ScanDrive.SelectedItem = (ScanDrive.ItemsSource as List<DriveRow>)?.FirstOrDefault(d => d.Root.StartsWith(drive, StringComparison.OrdinalIgnoreCase));
            await StartScanAsync();
        }
        await Task.Delay(after * 1000);
        if (page == "Doctor") UpdateDoctor();
        await Task.Delay(400);
        var size = new PixelSize((int)Bounds.Width, (int)Bounds.Height);
        using var rtb = new RenderTargetBitmap(size);
        rtb.Render(this);
        rtb.Save(shot);
        if (Program.Arg("--mem") is { } memFile)
            File.WriteAllText(memFile, $"working set {Fmt.Bytes(Environment.WorkingSet)}, private {Fmt.Bytes(Process.GetCurrentProcess().PrivateMemorySize64)}");
        QuitApp();
    }
}
