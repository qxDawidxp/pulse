using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;

namespace PCPulse;

public partial class MainWindow : Window
{
    static readonly HashSet<string> ProtectedExes = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Registry", "Memory Compression", "Secure System", "smss.exe", "csrss.exe", "wininit.exe",
        "winlogon.exe", "services.exe", "lsass.exe", "lsaiso.exe", "svchost.exe", "dwm.exe", "fontdrvhost.exe",
        "MsMpEng.exe", "sihost.exe",
    };

    // Never pre-ticked by "Select suggested" (people usually want these while gaming, or closing them is disruptive).
    static readonly HashSet<string> NeverSuggest = new(StringComparer.OrdinalIgnoreCase)
    {
        "Discord.exe", "claude.exe", "explorer.exe", "PCPulse.exe", "steam.exe", "nvcontainer.exe", "NVIDIA app.exe",
    };

    static readonly Dictionary<string, string> BoostNotes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude.exe"] = "Closing this also closes your Claude chats",
        ["Discord.exe"] = "You'll drop out of any voice call",
        ["steam.exe"] = "Steam games need Steam running",
        ["steamwebhelper.exe"] = "Part of Steam. Closing it can break the Steam window",
        ["brave.exe"] = "Your tabs can be restored next time",
        ["chrome.exe"] = "Your tabs can be restored next time",
        ["msedge.exe"] = "Your tabs can be restored next time",
        ["firefox.exe"] = "Your tabs can be restored next time",
    };

    readonly Sampler _sampler;
    readonly CancellationTokenSource _cts = new();
    readonly Settings _settings = Settings.Load();
    readonly List<Snapshot> _hist = new();
    readonly bool _isAdmin = new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator);

    Snapshot? _last;
    List<AppGroup> _apps = new();
    AppGroup? _game;
    string? _autoGameExe;
    int _tick;

    readonly ObservableCollection<ProcRow> _rows = new();
    readonly Dictionary<string, ProcRow> _rowMap = new();
    readonly ListCollectionView _rowView;

    readonly ObservableCollection<BoostItem> _boost = new();
    readonly Dictionary<string, BoostItem> _boostMap = new(StringComparer.OrdinalIgnoreCase);

    string? _powerPlan;
    OverlayWindow? _overlay;
    bool _suppressGameCombo;
    string _page = "Overview";

    public MainWindow()
    {
        InitializeComponent();
        _sampler = new Sampler();
        _sampler.Ping.Host = _settings.PingHost;

        CardCpu.Setup("CPU", Theme.Blue);
        CardRam.Setup("MEMORY (RAM)", Theme.Purple);
        CardGpu.Setup("GPU", Theme.Green);
        CardDisk.Setup("DISK", Theme.Amber);
        CardNet.Setup("NETWORK", Theme.Teal);
        CardPing.Setup("PING (INTERNET)", Theme.Pink);

        ProcGrid.ItemsSource = _rows;
        _rowView = (ListCollectionView)CollectionViewSource.GetDefaultView(_rows);
        _rowView.Filter = RowFilter;
        _rowView.SortDescriptions.Add(new SortDescription(nameof(ProcRow.Cpu), ListSortDirection.Descending));
        _rowView.IsLiveSorting = true;
        SyncLiveSorting();

        BoostList.ItemsSource = _boost;
        FillGameCombo();

        SideStatus.Text = _isAdmin
            ? "Running as admin."
            : "Running without admin. A few system apps can't be closed from here.";
        AdminBtn.Visibility = _isAdmin ? Visibility.Collapsed : Visibility.Visible;

        SourceInitialized += (_, _) => DarkTitleBar();
        Loaded += async (_, _) =>
        {
            _ = SelfTestAsync();
            await LoopAsync();
        };
        Closing += (_, _) =>
        {
            _cts.Cancel();
            _overlay?.Close();
            _settings.Save();
        };
    }

    /// <summary>Developer aid: PCPulse.exe --shot out.png --page Doctor --after 12 saves a screenshot and exits.</summary>
    async Task SelfTestAsync()
    {
        var args = Environment.GetCommandLineArgs();
        string? Arg(string name)
        {
            int i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        }
        var shot = Arg("--shot");
        if (shot == null) return;
        var page = Arg("--page") ?? "Overview";
        var after = int.TryParse(Arg("--after"), out var a) ? a : 8;
        var nav = new Dictionary<string, RadioButton>
        {
            ["Overview"] = NavOverview, ["Processes"] = NavProcesses, ["Doctor"] = NavDoctor, ["Boost"] = NavBoost, ["Storage"] = NavStorage, ["Startup"] = NavStartup,
        };
        await Task.Delay(1500);
        if (nav.TryGetValue(page, out var rb)) rb.IsChecked = true;
        var sub = Arg("--sub");
        if (sub == "Explore") StTabExplore.IsChecked = true;
        if (sub == "Clean") StTabClean.IsChecked = true;
        if (Arg("--scan") is { } scanDrive)
        {
            ScanDrive.SelectedItem = (ScanDrive.ItemsSource as List<DriveRow>)?.FirstOrDefault(d => d.Letter.StartsWith(scanDrive, StringComparison.OrdinalIgnoreCase));
            await StartScanAsync();
        }
        await Task.Delay(after * 1000);
        if (page == "Doctor") UpdateDoctor();
        await Task.Delay(300);
        var root = (FrameworkElement)Content;
        var dpi = VisualTreeHelper.GetDpi(this);
        var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(
            (int)(root.ActualWidth * dpi.DpiScaleX), (int)(root.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        rtb.Render(root);
        var enc = new System.Windows.Media.Imaging.PngBitmapEncoder();
        enc.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
        using (var fs = File.Create(shot)) enc.Save(fs);
        Close();
    }

    void DarkTitleBar()
    {
        try
        {
            var hwnd = new WindowInteropHelper(this).Handle;
            int on = 1;
            Native.DwmSetWindowAttribute(hwnd, 20, ref on, 4);
            int caption = 0x00030303; // BGR of #030303
            Native.DwmSetWindowAttribute(hwnd, 35, ref caption, 4);
        }
        catch { }
    }

    // ===================================================== sampling loop

    async Task LoopAsync()
    {
        _ = Task.Run(() => _sampler.Ping.RunAsync(_cts.Token));
        _ = RefreshPowerPlanAsync();
        while (!_cts.IsCancellationRequested)
        {
            var sw = Stopwatch.StartNew();
            Snapshot? s = null;
            try { s = await Task.Run(_sampler.Sample); }
            catch (Exception ex) { Debug.WriteLine(ex); }
            if (s != null) OnSnapshot(s);
            int wait = 1000 - (int)sw.ElapsedMilliseconds;
            if (wait > 30)
            {
                try { await Task.Delay(wait, _cts.Token); }
                catch { break; }
            }
        }
    }

    void OnSnapshot(Snapshot s)
    {
        _last = s;
        _hist.Add(s);
        if (_hist.Count > 90) _hist.RemoveAt(0);
        _apps = AppGroup.Build(s);
        _game = PickGame();

        UpdateOverview(s);
        if (_overlay != null) _overlay.Update(s);

        switch (_page)
        {
            case "Processes": UpdateProcesses(); break;
            case "Doctor" when _tick % 3 == 0: UpdateDoctor(); break;
            case "Boost" when _tick % 2 == 0: UpdateBoost(false); break;
        }
        if (_tick % 30 == 29) _ = RefreshPowerPlanAsync();
        _tick++;
    }

    AppGroup? PickGame()
    {
        if (!string.IsNullOrEmpty(_settings.GameExe))
            return _apps.FirstOrDefault(a => a.Exe.Equals(_settings.GameExe, StringComparison.OrdinalIgnoreCase));
        if (_autoGameExe != null)
        {
            var g = _apps.FirstOrDefault(a => a.Exe.Equals(_autoGameExe, StringComparison.OrdinalIgnoreCase));
            if (g != null) return g;
            _autoGameExe = null;
        }
        Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out int fg);
        var d = GameDetect.Detect(_apps, fg);
        _autoGameExe = d?.Exe;
        return d;
    }

    // ===================================================== overview

    void UpdateOverview(Snapshot s)
    {
        var h = _hist;
        CardCpu.Update($"{s.Cpu:0}%",
            $"{(s.CpuGHz > 0 ? $"{s.CpuGHz:0.00} GHz · " : "")}{s.ProcessCount} processes\n{s.ThreadCount:N0} threads · {s.HandleCount:N0} handles",
            h.Select(x => x.Cpu), 100,
            s.Cpu >= 90 ? "MAXED" : null, Theme.Red);

        double used = (s.RamTotal - s.RamAvail) / Fmt.GB;
        CardRam.Update($"{used:0.0} / {s.RamTotal / Fmt.GB:0.0} GB",
            $"{s.RamUsedPct:0}% used · {Fmt.Bytes(s.RamAvail)} free\nSwapping {s.PagesIn:0} pages/s · committed {s.CommitUsed / Fmt.GB:0} / {s.CommitLimit / Fmt.GB:0} GB",
            h.Select(x => x.RamUsedPct), 100,
            s.RamUsedPct >= 85 ? "LOW" : s.RamUsedPct >= 75 ? "HIGH" : null,
            s.RamUsedPct >= 85 ? Theme.Red : Theme.Amber);

        var nv = s.Nv;
        if (nv != null)
        {
            CardGpu.SetTitle("GPU · " + nv.Name.Replace("NVIDIA ", "").Replace("GeForce ", ""));
            CardGpu.Update($"{s.Gpu:0}%",
                $"{nv.TempC}°C · {nv.PowerW:0} W · {nv.ClockMHz} MHz{(nv.HasFan ? $" · fan {nv.FanPct}%" : "")}\nVRAM {Fmt.Bytes(nv.VramUsed)} / {Fmt.Bytes(nv.VramTotal)}",
                h.Select(x => x.Gpu), 100,
                nv.TempC >= 83 ? "HOT" : null, Theme.Red);
        }
        else
        {
            CardGpu.Update($"{s.Gpu:0}%", $"3D {s.Gpu3D:0}% · video encode {s.GpuEncode:0}%\nVRAM {Fmt.Bytes(s.VramUsedPdh)}", h.Select(x => x.Gpu), 100);
        }

        CardDisk.Update($"{s.DiskActive:0}%", $"{Fmt.Rate(s.DiskBytes)} read + write\nactive time", h.Select(x => x.DiskActive), 100,
            s.DiskActive >= 90 ? "BUSY" : null, Theme.Amber);

        double netMax = Math.Max(256 * Fmt.KB, h.Max(x => Math.Max(x.NetRx, x.NetTx))) * 1.15;
        CardNet.Update($"↓ {Fmt.Rate(s.NetRx)}", $"↑ {Fmt.Rate(s.NetTx)}\n{s.NetRx * 8 / 1e6:0.0} Mbps down · {s.NetTx * 8 / 1e6:0.0} Mbps up",
            h.Select(x => x.NetRx), netMax);

        var p = s.Ping;
        var pingHist = h.Select(x => Math.Max(0, x.Ping.Last)).ToList();
        CardPing.Update(p.Count == 0 ? "…" : p.Last < 0 ? "timeout" : $"{p.Last:0} ms",
            p.Count == 0 ? $"Measuring ping to {p.Host}…" : $"avg {p.Avg:0} ms · jitter {p.Jitter:0} ms · loss {p.LossPct:0}%\nto {p.Host} (Cloudflare)",
            pingHist, Math.Max(60, pingHist.DefaultIfEmpty(0).Max() * 1.2),
            p.LossPct >= 3 ? "LOSS" : p.Avg >= 120 ? "SLOW" : null, Theme.Red);

        OverviewSub.Text = $"Up for {Fmt.Uptime(s.Uptime)} · updates every second" +
                           (_game != null ? $" · game: {_game.Display}" : "");

        var top = _apps.Where(a => !a.IsWindows).OrderByDescending(a => a.Score).Take(8).ToList();
        foreach (var a in top) a.Icon = IconCache.Get(a.Path);
        TopApps.ItemsSource = top;
    }

    // ===================================================== processes

    void UpdateProcesses()
    {
        if (_last == null) return;
        bool grouped = GroupCheck.IsChecked == true;
        var seen = new HashSet<string>();
        if (grouped)
        {
            foreach (var g in _apps)
            {
                string key = "g:" + g.Exe;
                if (_rowMap.TryGetValue(key, out var row)) row.From(g);
                else AddRow(new ProcRow { Key = key }, r => r.From(g));
                seen.Add(key);
            }
        }
        else
        {
            foreach (var p in _last.Procs)
            {
                string key = $"p:{p.Pid}:{p.CreateTime}";
                if (_rowMap.TryGetValue(key, out var row)) row.From(p);
                else AddRow(new ProcRow { Key = key }, r => r.From(p));
                seen.Add(key);
            }
        }
        foreach (var key in _rowMap.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            _rows.Remove(_rowMap[key]);
            _rowMap.Remove(key);
        }

        if (!ProcStatusLocked)
            ProcStatus.Text = $"{_last.ProcessCount} processes · {_apps.Count} apps · CPU {_last.Cpu:0}% · RAM {_last.RamUsedPct:0}% · GPU {_last.Gpu:0}%   " +
                              "·   Right-click an app for more options. 'Swapping' = waiting on the disk because RAM is full.";
    }

    bool ProcStatusLocked => _procStatusUntil > DateTime.Now;
    DateTime _procStatusUntil;

    void ProcMessage(string text)
    {
        ProcStatus.Text = text;
        _procStatusUntil = DateTime.Now.AddSeconds(6);
    }

    // Fill the row before adding it, so the filter sees its real values.
    void AddRow(ProcRow r, Action<ProcRow> fill)
    {
        fill(r);
        _rowMap[r.Key] = r;
        _rows.Add(r);
    }

    bool RowFilter(object o)
    {
        var r = (ProcRow)o;
        if (ShowWindowsCheck.IsChecked != true && r.IsWindows) return false;
        var q = SearchBox.Text.Trim();
        if (q.Length > 0 && r.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0 && r.Exe.IndexOf(q, StringComparison.OrdinalIgnoreCase) < 0)
            return false;
        return true;
    }

    void SyncLiveSorting()
    {
        _rowView.LiveSortingProperties.Clear();
        foreach (var sd in _rowView.SortDescriptions) _rowView.LiveSortingProperties.Add(sd.PropertyName);
    }

    void ProcGrid_Sorting(object sender, DataGridSortingEventArgs e)
    {
        // Numbers make more sense biggest-first on the first click.
        if (e.Column.SortDirection == null && e.Column.SortMemberPath != "Name" && e.Column.SortMemberPath != "Kind")
        {
            e.Handled = true;
            foreach (var c in ProcGrid.Columns) c.SortDirection = null;
            e.Column.SortDirection = ListSortDirection.Descending;
            _rowView.SortDescriptions.Clear();
            _rowView.SortDescriptions.Add(new SortDescription(e.Column.SortMemberPath, ListSortDirection.Descending));
        }
        Dispatcher.BeginInvoke(SyncLiveSorting);
    }

    void Search_Changed(object sender, TextChangedEventArgs e)
    {
        SearchHint.Visibility = SearchBox.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _rowView.Refresh();
    }

    void ProcFilter_Changed(object sender, RoutedEventArgs e) => _rowView.Refresh();

    void Group_Changed(object sender, RoutedEventArgs e)
    {
        _rows.Clear();
        _rowMap.Clear();
        UpdateProcesses();
    }

    void Grid_PreviewRightDown(object sender, MouseButtonEventArgs e)
    {
        var d = e.OriginalSource as DependencyObject;
        while (d != null && d is not DataGridRow) d = VisualTreeHelper.GetParent(d);
        if (d is DataGridRow row) row.IsSelected = true;
    }

    void EndTask_Click(object sender, RoutedEventArgs e)
    {
        if (ProcGrid.SelectedItem is not ProcRow r)
        {
            ProcMessage("Select an app in the list first.");
            return;
        }
        if (ProtectedExes.Contains(r.Exe))
        {
            MessageBox.Show($"{r.Name} is a core part of Windows. Ending it would crash Windows or sign you out, so PC Pulse won't do it.",
                "Can't end this one", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        string msg = r.Pids.Count > 1 ? $"End all {r.Pids.Count} processes of {r.Name}?" : $"End {r.Name}?";
        if (r.Exe.Equals("claude.exe", StringComparison.OrdinalIgnoreCase)) msg += "\n\nThis is the Claude app. Your open Claude chats will close too.";
        msg += "\n\nAny unsaved work in it will be lost.";
        if (MessageBox.Show(msg, "End task", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;

        var (ok, fail, err) = KillPids(r.Pids);
        ProcMessage(fail == 0
            ? $"Ended {r.Name} ({ok} process{(ok == 1 ? "" : "es")})."
            : $"Ended {ok}, couldn't end {fail}: {err}{(_isAdmin ? "" : " Try 'Restart as admin'.")}");
    }

    static (int ok, int fail, string err) KillPids(IEnumerable<int> pids)
    {
        int ok = 0, fail = 0;
        string err = "";
        foreach (var pid in pids.ToList())
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                p.Kill();
                ok++;
            }
            catch (ArgumentException) { /* already gone */ }
            catch (Exception ex)
            {
                fail++;
                err = ex.Message;
            }
        }
        return (ok, fail, err);
    }

    void Priority_Click(object sender, RoutedEventArgs e)
    {
        if (ProcGrid.SelectedItem is not ProcRow r) return;
        var cls = Enum.Parse<ProcessPriorityClass>((string)((FrameworkElement)sender).Tag);
        var (ok, fail, err) = SetPriority(r.Pids, cls);
        ProcMessage(fail == 0 ? $"Set {r.Name} to {cls} priority." : $"Changed {ok}, failed {fail}: {err}");
    }

    static (int ok, int fail, string err) SetPriority(IEnumerable<int> pids, ProcessPriorityClass cls)
    {
        int ok = 0, fail = 0;
        string err = "";
        foreach (var pid in pids.ToList())
        {
            try
            {
                using var p = Process.GetProcessById(pid);
                p.PriorityClass = cls;
                ok++;
            }
            catch (ArgumentException) { }
            catch (Exception ex)
            {
                fail++;
                err = ex.Message;
            }
        }
        return (ok, fail, err);
    }

    void OpenLocation_Click(object sender, RoutedEventArgs e)
    {
        if (ProcGrid.SelectedItem is not ProcRow { Path: { } path }) { ProcMessage("Windows doesn't show the location of this process."); return; }
        Process.Start("explorer.exe", $"/select,\"{path}\"");
    }

    void SearchOnline_Click(object sender, RoutedEventArgs e)
    {
        if (ProcGrid.SelectedItem is not ProcRow r) return;
        var q = Uri.EscapeDataString($"what is {r.Exe}");
        Process.Start(new ProcessStartInfo($"https://duckduckgo.com/?q={q}") { UseShellExecute = true });
    }

    // ===================================================== lag doctor

    void UpdateDoctor()
    {
        if (_last == null) return;
        var findings = LagDoctor.Analyze(_hist, _game, _apps, _powerPlan);
        double offset = FindingsScroll.VerticalOffset;
        FindingsList.ItemsSource = findings;
        FindingsScroll.ScrollToVerticalOffset(offset);

        int crit = findings.Count(f => f.Severity == Sev.Critical);
        int warn = findings.Count(f => f.Severity == Sev.Warning);
        var top = findings.FirstOrDefault(f => f.Severity <= Sev.Warning);
        string gname = _game?.Display ?? "your game";
        if (top != null)
        {
            VerdictTitle.Text = (top.Severity == Sev.Critical ? "Most likely cause: " : "Worth checking: ") + top.Title;
            VerdictText.Text = $"{Plural(crit, "problem")} and {Plural(warn, "thing")} worth checking found. Start at the top, since the list is sorted by impact.";
            VerdictBorder.Background = top.Severity == Sev.Critical ? Theme.BadBg : Theme.WarnBg;
            VerdictBorder.BorderBrush = top.Severity == Sev.Critical ? Theme.BadLine : Theme.WarnLine;
        }
        else
        {
            VerdictTitle.Text = "No PC problems found";
            VerdictText.Text = $"If {gname} still lags, it's most likely the game server, a very heavy game/place, or your internet, not your PC.";
            VerdictBorder.Background = Theme.GoodBg;
            VerdictBorder.BorderBrush = Theme.GoodLine;
        }

        GameLine.Text = _game == null
            ? "No game detected. Start your game, or pick it from the Game list above."
            : $"{_game.Display} right now:  CPU {_game.Cpu:0}%  ·  RAM {Fmt.Bytes(_game.Mem)}  ·  GPU {_game.Gpu:0}%  ·  VRAM {Fmt.Bytes(_game.Vram)}  ·  swapping {_game.Faults:0}/s";
    }

    static string Plural(int n, string word) => n == 0 ? $"No {word}s" : n == 1 ? $"1 {word}" : $"{n} {word}s";

    void Rescan_Click(object sender, RoutedEventArgs e) => UpdateDoctor();

    void FindingAction_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not Finding f) return;
        switch (f.ActionKey)
        {
            case "boost": NavBoost.IsChecked = true; break;
            case "processes": NavProcesses.IsChecked = true; break;
            case "storage": NavStorage.IsChecked = true; break;
            case "kill" when f.Target is { } t:
                if (MessageBox.Show($"End {t.Display}?\n\nIt frees the leaked memory right away. You can start it again afterwards (it may also restart by itself).",
                        "End app", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
                ulong before = Native.AvailableRam();
                var (ok, fail, err) = KillPids(t.Pids);
                MessageBox.Show(fail == 0
                        ? $"Ended {t.Display}. Free RAM was {Fmt.Bytes(before)} and will update on the Overview in a moment."
                        : $"Couldn't end {t.Display}: {err}" + (_isAdmin ? "" : "\n\nTry 'Restart as admin' in the sidebar."),
                    "End app", MessageBoxButton.OK, fail == 0 ? MessageBoxImage.Information : MessageBoxImage.Warning);
                break;
        }
    }

    sealed record GameChoice(string? Exe, string Label)
    {
        public override string ToString() => Label;
    }

    void FillGameCombo()
    {
        _suppressGameCombo = true;
        var items = new List<GameChoice> { new(null, "Auto-detect") };
        var apps = _apps.Where(a => !a.IsWindows && !GameDetect.NotGames.Contains(a.Exe) || GameDetect.Known.Contains(a.Exe))
                        .OrderByDescending(a => a.Gpu).ThenBy(a => a.Display).ToList();
        foreach (var a in apps) items.Add(new GameChoice(a.Exe, $"{a.Display}  ({a.Exe})"));
        if (_settings.GameExe != null && items.All(i => !string.Equals(i.Exe, _settings.GameExe, StringComparison.OrdinalIgnoreCase)))
            items.Add(new GameChoice(_settings.GameExe, $"{_settings.GameExe} (not running)"));
        GameCombo.ItemsSource = items;
        GameCombo.SelectedItem = items.FirstOrDefault(i => string.Equals(i.Exe, _settings.GameExe, StringComparison.OrdinalIgnoreCase)) ?? items[0];
        _suppressGameCombo = false;
    }

    void GameCombo_DropDownOpened(object? sender, EventArgs e) => FillGameCombo();

    void GameCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressGameCombo || GameCombo.SelectedItem is not GameChoice c) return;
        _settings.GameExe = c.Exe;
        _settings.Save();
        _autoGameExe = null;
        _game = PickGame();
        UpdateDoctor();
    }

    // ===================================================== game boost

    void UpdateBoost(bool resort)
    {
        var apps = _apps.Where(a => !a.IsWindows && !a.Exe.Equals("PCPulse.exe", StringComparison.OrdinalIgnoreCase)
                                    && !a.Exe.Equals("explorer.exe", StringComparison.OrdinalIgnoreCase)
                                    && (_game == null || !a.Exe.Equals(_game.Exe, StringComparison.OrdinalIgnoreCase)))
                        .ToList();
        if (resort)
        {
            foreach (var b in _boost) b.PropertyChanged -= Boost_PropertyChanged;
            _boost.Clear();
            _boostMap.Clear();
            foreach (var a in apps.OrderByDescending(a => a.Mem)) AddBoostItem(a);
        }
        else
        {
            var alive = new HashSet<string>(apps.Select(a => a.Exe), StringComparer.OrdinalIgnoreCase);
            foreach (var a in apps)
            {
                if (_boostMap.TryGetValue(a.Exe, out var item)) item.Set(a);
                else AddBoostItem(a);
            }
            foreach (var gone in _boostMap.Keys.Where(k => !alive.Contains(k)).ToList())
            {
                _boostMap[gone].PropertyChanged -= Boost_PropertyChanged;
                _boost.Remove(_boostMap[gone]);
                _boostMap.Remove(gone);
            }
        }
        UpdateBoostTotal();

        if (_game != null)
        {
            BoostGame.Text = _game.Display;
            BoostGameStats.Text = $"CPU {_game.Cpu:0}% · RAM {Fmt.Bytes(_game.Mem)} · GPU {_game.Gpu:0}%";
        }
        else
        {
            BoostGame.Text = "No game detected";
            BoostGameStats.Text = "Start your game (or pick it on the Lag Doctor tab).";
        }
    }

    void AddBoostItem(AppGroup a)
    {
        var item = new BoostItem
        {
            Exe = a.Exe,
            Name = a.Display,
            Icon = IconCache.Get(a.Path),
            Note = BoostNotes.GetValueOrDefault(a.Exe, ""),
            Checked = _settings.BoostApps.Contains(a.Exe, StringComparer.OrdinalIgnoreCase),
        };
        item.Set(a);
        item.PropertyChanged += Boost_PropertyChanged;
        _boostMap[a.Exe] = item;
        _boost.Add(item);
    }

    void Boost_PropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(BoostItem.Checked) || sender is not BoostItem b) return;
        _settings.BoostApps.RemoveAll(x => x.Equals(b.Exe, StringComparison.OrdinalIgnoreCase));
        if (b.Checked) _settings.BoostApps.Add(b.Exe);
        _settings.Save();
        UpdateBoostTotal();
    }

    void UpdateBoostTotal()
    {
        var sel = _boost.Where(b => b.Checked).ToList();
        BoostTotal.Text = sel.Count == 0 ? "Nothing selected" : $"{sel.Count} selected · frees about {Fmt.Bytes(sel.Sum(b => b.Mem))}";
    }

    void BoostSuggest_Click(object sender, RoutedEventArgs e)
    {
        foreach (var b in _boost)
            if (!NeverSuggest.Contains(b.Exe) && (b.Mem >= 400 * Fmt.MB || LagDoctor.Recorders.Contains(b.Exe)))
                b.Checked = true;
    }

    void BoostClear_Click(object sender, RoutedEventArgs e)
    {
        foreach (var b in _boost) b.Checked = false;
    }

    void BoostRefresh_Click(object sender, RoutedEventArgs e) => UpdateBoost(true);

    async void BoostClose_Click(object sender, RoutedEventArgs e)
    {
        var sel = _boost.Where(b => b.Checked).ToList();
        if (sel.Count == 0)
        {
            MessageBox.Show("Tick at least one app first.", "Game Boost", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        string list = string.Join("\n", sel.Select(b => $"  •  {b.Name}  ({Fmt.Bytes(b.Mem)})"));
        string extra = sel.Any(b => b.Exe.Equals("claude.exe", StringComparison.OrdinalIgnoreCase))
            ? "\n\nNote: this includes the Claude app, so your Claude chats will close." : "";
        if (MessageBox.Show($"Close these apps?\n\n{list}{extra}\n\nAny unsaved work in them will be lost.", "Close apps",
                MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return;

        ulong before = Native.AvailableRam();
        var exes = sel.Select(b => b.Exe).ToList();
        var result = await Task.Run(() =>
        {
            int ok = 0, fail = 0;
            string err = "";
            foreach (var exe in exes)
            {
                string name = exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? exe[..^4] : exe;
                foreach (var p in Process.GetProcessesByName(name))
                {
                    try { p.Kill(); ok++; }
                    catch (Exception ex) { fail++; err = ex.Message; }
                    finally { p.Dispose(); }
                }
            }
            return (ok, fail, err);
        });
        await Task.Delay(2000);
        ulong after = Native.AvailableRam();
        double freed = Math.Max(0, (double)after - before);

        BoostResultCard.Visibility = Visibility.Visible;
        BoostResult.Text = $"Closed {sel.Count} app{(sel.Count == 1 ? "" : "s")} ({result.ok} processes).\n" +
                           $"Free RAM: {Fmt.Bytes(before)} → {Fmt.Bytes(after)} (+{Fmt.Bytes(freed)})." +
                           (result.fail > 0 ? $"\n{result.fail} process(es) couldn't be closed: {result.err}" : "");
        UpdateBoost(true);
    }

    void GamePriority_Click(object sender, RoutedEventArgs e)
    {
        BoostResultCard.Visibility = Visibility.Visible;
        if (_game == null)
        {
            BoostResult.Text = "No game detected. Start your game first.";
            return;
        }
        var (ok, fail, err) = SetPriority(_game.Pids, ProcessPriorityClass.High);
        BoostResult.Text = fail == 0
            ? $"{_game.Display} now has high CPU priority."
            : $"Couldn't change {_game.Display}'s priority ({err}). Some games' anti-cheat blocks this, which is fine.";
    }

    async Task RefreshPowerPlanAsync()
    {
        var plans = await Task.Run(PowerPlans.List);
        var active = plans.FirstOrDefault(p => p.Active);
        _powerPlan = active?.Name;
        if (_page == "Boost") ShowPowerPlans(plans);
    }

    void ShowPowerPlans(List<PowerPlan> plans)
    {
        var active = plans.FirstOrDefault(p => p.Active);
        PowerCurrent.Text = active == null ? "Couldn't read the power plan." : $"Current: {active.Name}";
        if (!PowerCombo.IsDropDownOpen)
        {
            PowerCombo.ItemsSource = plans;
            PowerCombo.SelectedItem = active;
        }
        AddHpBtn.Visibility = plans.Any(p => p.Name.Contains("High performance", StringComparison.OrdinalIgnoreCase) ||
                                             p.Name.Contains("Ultimate", StringComparison.OrdinalIgnoreCase))
            ? Visibility.Collapsed : Visibility.Visible;
    }

    async void PowerApply_Click(object sender, RoutedEventArgs e)
    {
        if (PowerCombo.SelectedItem is not PowerPlan p) return;
        bool ok = await Task.Run(() => PowerPlans.SetActive(p.Guid));
        BoostResultCard.Visibility = Visibility.Visible;
        BoostResult.Text = ok ? $"Power plan set to {p.Name}." : "Windows didn't accept that power plan.";
        ShowPowerPlans(await Task.Run(PowerPlans.List));
    }

    async void PowerAddHp_Click(object sender, RoutedEventArgs e)
    {
        bool ok = await Task.Run(PowerPlans.AddHighPerformance);
        BoostResultCard.Visibility = Visibility.Visible;
        BoostResult.Text = ok ? "Added the High performance plan. Pick it in the list and click Apply." : "Windows didn't allow adding the plan.";
        ShowPowerPlans(await Task.Run(PowerPlans.List));
    }

    // ===================================================== startup

    void LoadStartup()
    {
        var items = StartupManager.Load(_isAdmin);
        foreach (var it in items) it.Icon = IconCache.Get(StartupManager.ExePath(it.Command));
        StartupGrid.ItemsSource = items;
        int on = items.Count(i => i.Enabled);
        StartupStatus.Text = $"{on} of {items.Count} startup apps are on." +
                             (_isAdmin ? "" : " Greyed-out items are for all users and need 'Restart as admin' to change.");
    }

    void StartupToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox cb || cb.DataContext is not StartupItem it) return;
        bool want = cb.IsChecked == true;
        var err = StartupManager.SetEnabled(it, want);
        if (err != null)
        {
            cb.IsChecked = it.Enabled;
            MessageBox.Show(err, "Startup apps", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        StartupStatus.Text = $"{it.Name} will {(want ? "start" : "no longer start")} when you sign in.";
    }

    void StartupRefresh_Click(object sender, RoutedEventArgs e) => LoadStartup();

    // ===================================================== navigation & misc

    void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || sender is not FrameworkElement fe) return;
        ShowPage((string)fe.Tag);
    }

    async void ShowPage(string page)
    {
        _page = page;
        PageOverview.Visibility = page == "Overview" ? Visibility.Visible : Visibility.Collapsed;
        PageProcesses.Visibility = page == "Processes" ? Visibility.Visible : Visibility.Collapsed;
        PageDoctor.Visibility = page == "Doctor" ? Visibility.Visible : Visibility.Collapsed;
        PageBoost.Visibility = page == "Boost" ? Visibility.Visible : Visibility.Collapsed;
        PageStorage.Visibility = page == "Storage" ? Visibility.Visible : Visibility.Collapsed;
        PageStartup.Visibility = page == "Startup" ? Visibility.Visible : Visibility.Collapsed;

        switch (page)
        {
            case "Processes": UpdateProcesses(); break;
            case "Doctor": UpdateDoctor(); break;
            case "Boost":
                UpdateBoost(true);
                ShowPowerPlans(await Task.Run(PowerPlans.List));
                break;
            case "Storage": ShowStorage(); break;
            case "Startup": LoadStartup(); break;
        }
    }

    void GoDoctor_Click(object sender, RoutedEventArgs e) => NavDoctor.IsChecked = true;

    void Overlay_Click(object sender, RoutedEventArgs e)
    {
        if (_overlay != null)
        {
            _overlay.Close();
            return;
        }
        _overlay = new OverlayWindow();
        if (_settings.OverlayLeft is double l && _settings.OverlayTop is double t)
        {
            _overlay.Left = l;
            _overlay.Top = t;
        }
        else
        {
            _overlay.WindowStartupLocation = WindowStartupLocation.Manual;
            _overlay.Left = SystemParameters.WorkArea.Left + 12;
            _overlay.Top = SystemParameters.WorkArea.Top + 12;
        }
        _overlay.Closed += (_, _) =>
        {
            _settings.OverlayLeft = _overlay?.Left;
            _settings.OverlayTop = _overlay?.Top;
            _settings.Save();
            _overlay = null;
        };
        if (_last != null) _overlay.Update(_last);
        _overlay.Show();
    }

    void Admin_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Process.Start(new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = true, Verb = "runas" });
            Application.Current.Shutdown();
        }
        catch
        {
            // User clicked "No" on the Windows prompt.
        }
    }
}
