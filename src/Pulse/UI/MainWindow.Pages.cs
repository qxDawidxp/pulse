using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace Pulse.UI;

public partial class MainWindow
{
    // ===================================================== lag doctor

    List<Finding> _findings = new();

    void UpdateDoctor()
    {
        if (_last == null) return;
        _findings = LagDoctor.Analyze(_plat, _hist, _game, _apps, _powerPlan, _specs);
        AttachStartup(_findings);
        var offset = FindingsScroll.Offset;
        FindingsList.ItemsSource = _findings;
        FindingsScroll.Offset = offset;

        int crit = _findings.Count(f => f.Severity == Sev.Critical), warn = _findings.Count(f => f.Severity == Sev.Warning);
        var top = _findings.FirstOrDefault(f => f.Severity <= Sev.Warning);
        string gname = _game?.Display ?? L.T("your game");
        if (top != null)
        {
            VerdictTitle.Text = (top.Severity == Sev.Critical ? L.T("Most likely cause:") : L.T("Worth checking:")) + " " + top.Title;
            VerdictText.Text = L.F($"Found: {crit} problems, {warn} things worth checking. Start at the top, since the list is sorted by impact.");
            VerdictBorder.Background = top.Severity == Sev.Critical ? Palette.BadBg : Palette.WarnBg;
            VerdictBorder.BorderBrush = top.Severity == Sev.Critical ? Palette.BadLine : Palette.WarnLine;
        }
        else
        {
            VerdictTitle.Text = L.T("No PC problems found");
            VerdictText.Text = L.F($"If {gname} still lags, it's most likely the game server, a very heavy game/place, or your internet, not your PC.");
            VerdictBorder.Background = Palette.GoodBg;
            VerdictBorder.BorderBrush = Palette.GoodLine;
        }
        if (_game == null) GameLine.Text = L.T("No game detected. Start your game, or pick it from the Game list above.");
        else
        {
            string mem = Fmt.Bytes(_game.Mem), vram = Fmt.Bytes(_game.Vram);
            GameLine.Text = L.F($"{_game.Display} right now:  CPU {_game.Cpu:0}%  ·  RAM {mem}  ·  GPU {_game.Gpu:0}%  ·  VRAM {vram}  ·  swapping {_game.Faults:0}/s");
        }
        UpdateCommunityLine();
    }

    void Rescan_Click(object? sender, RoutedEventArgs e) => UpdateDoctor();

    async void CopyReport_Click(object? sender, RoutedEventArgs e)
    {
        if (_last == null || Clipboard == null) return;
        if (_findings.Count == 0) UpdateDoctor();
        await Clipboard.SetTextAsync(LagDoctor.Report(_findings, _last, _game));
        VerdictText.Text = L.T("Report copied. Paste it anywhere with Ctrl+V.");
    }

    async void FindingAction_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is not Finding f) return;
        switch (f.ActionKey)
        {
            case "boost": NavBoost.IsChecked = true; break;
            case "processes": NavProcesses.IsChecked = true; break;
            case "storage": NavStorage.IsChecked = true; break;
            case "mypc": NavMyPc.IsChecked = true; break;
            case "display": Shell.Start("ms-settings:display-advanced"); break;
            case "kill" when f.Target is { } t:
                if (!await Dialog.Confirm(this, L.T("End app"), L.F($"End {t.Display}?") + "\n\n" + L.T("It frees the leaked memory right away. You can start it again afterwards (it may also restart by itself)."), L.T("End it"), danger: true)) return;
                var (_, fail, err) = Shell.Kill(t.Pids);
                await Dialog.Info(this, L.T("End app"), fail == 0 ? L.F($"Ended {t.Display}.") : L.F($"Couldn't end {t.Display}: {err}"));
                break;
        }
    }

    sealed class GameChoice
    {
        public string? Exe { get; init; }
        public string Label { get; init; } = "";
        public override string ToString() => Label;
    }

    bool _suppressGameCombo;

    void FillGameCombo()
    {
        _suppressGameCombo = true;
        var items = new List<GameChoice> { new() { Exe = null, Label = L.T("Auto-detect") } };
        foreach (var a in _apps.Where(a => (!a.IsSystem && !GameDetect.NotGames.Contains(a.Exe)) || GameDetect.Known.Contains(a.Exe))
                               .OrderByDescending(a => a.Gpu).ThenBy(a => a.Display))
            items.Add(new GameChoice { Exe = a.Exe, Label = $"{a.Display}  ({a.Exe})" });
        if (_settings.GameExe != null && items.All(i => !string.Equals(i.Exe, _settings.GameExe, StringComparison.OrdinalIgnoreCase)))
            items.Add(new GameChoice { Exe = _settings.GameExe, Label = _settings.GameExe + " " + L.T("(not running)") });
        GameCombo.ItemsSource = items;
        GameCombo.SelectedItem = items.FirstOrDefault(i => string.Equals(i.Exe, _settings.GameExe, StringComparison.OrdinalIgnoreCase)) ?? items[0];
        _suppressGameCombo = false;
    }

    void GameCombo_DropDownOpened(object? sender, EventArgs e) => FillGameCombo();

    void GameCombo_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressGameCombo || GameCombo.SelectedItem is not GameChoice c) return;
        _settings.GameExe = c.Exe;
        _settings.Save();
        _autoGameExe = null;
        _game = PickGame();
        UpdateDoctor();
    }

    // ===================================================== game boost

    static readonly HashSet<string> NeverSuggest = new(StringComparer.OrdinalIgnoreCase)
    {
        "Discord.exe", "Discord", "discord", "claude.exe", "claude", "explorer.exe", "Pulse.exe", "Pulse", "steam.exe", "steam", "nvcontainer.exe",
    };

    static readonly Dictionary<string, string> BoostNotes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["claude.exe"] = "Closing this also closes your Claude chats",
        ["Discord.exe"] = "You'll drop out of any voice call",
        ["Discord"] = "You'll drop out of any voice call",
        ["steam.exe"] = "Steam games need Steam running",
        ["steam"] = "Steam games need Steam running",
        ["steamwebhelper.exe"] = "Part of Steam. Closing it can break the Steam window",
        ["brave.exe"] = "Your tabs can be restored next time",
        ["chrome.exe"] = "Your tabs can be restored next time",
        ["msedge.exe"] = "Your tabs can be restored next time",
        ["firefox.exe"] = "Your tabs can be restored next time",
        ["firefox"] = "Your tabs can be restored next time",
    };

    readonly ObservableCollection<BoostItem> _boost = new();
    readonly Dictionary<string, BoostItem> _boostMap = new(StringComparer.OrdinalIgnoreCase);

    void UpdateBoost(bool resort)
    {
        var apps = _apps.Where(a => !a.IsSystem && !a.Exe.StartsWith("Pulse", StringComparison.OrdinalIgnoreCase)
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
        BoostGame.Text = _game?.Display ?? L.T("No game detected");
        if (_game != null)
        {
            string mem = Fmt.Bytes(_game.Mem);
            BoostGameStats.Text = L.F($"CPU {_game.Cpu:0}% · RAM {mem} · GPU {_game.Gpu:0}%");
        }
        else BoostGameStats.Text = L.T("Start your game (or pick it on the Lag Doctor tab).");
    }

    void AddBoostItem(AppGroup a)
    {
        var item = new BoostItem
        {
            Exe = a.Exe,
            Name = a.Display,
            Icon = _plat.Icon(a.Path, a.Exe),
            Note = BoostNotes.TryGetValue(a.Exe, out var note) ? L.T(note) : "",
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
        string frees = Fmt.Bytes(sel.Sum(b => b.Mem));
        BoostTotal.Text = sel.Count == 0 ? L.T("Nothing selected") : L.F($"{sel.Count} selected · frees about {frees}");
    }

    void BoostSuggest_Click(object? sender, RoutedEventArgs e)
    {
        foreach (var b in _boost)
            if (!NeverSuggest.Contains(b.Exe) && (b.Mem >= 400 * Fmt.MB || LagDoctor.Recorders.Contains(b.Exe))) b.Checked = true;
    }

    void BoostClear_Click(object? sender, RoutedEventArgs e)
    {
        foreach (var b in _boost) b.Checked = false;
    }

    void BoostRefresh_Click(object? sender, RoutedEventArgs e) => UpdateBoost(true);

    async void BoostClose_Click(object? sender, RoutedEventArgs e)
    {
        var sel = _boost.Where(b => b.Checked).ToList();
        if (sel.Count == 0) { await Dialog.Info(this, L.T("Game Boost"), L.T("Tick at least one app first.")); return; }
        string list = string.Join("\n", sel.Select(b => $"  •  {b.Name}  ({Fmt.Bytes(b.Mem)})"));
        string extra = sel.Any(b => b.Exe.StartsWith("claude", StringComparison.OrdinalIgnoreCase)) ? "\n\n" + L.T("This includes the Claude app, so your Claude chats will close.") : "";
        if (!await Dialog.Confirm(this, L.T("Close apps"), L.T("Close these apps?") + $"\n\n{list}{extra}\n\n" + L.T("Any unsaved work in them will be lost."), L.T("Close them"), danger: true)) return;

        ulong before = _last?.RamAvail ?? 0;
        var pids = _apps.Where(a => sel.Any(b => b.Exe.Equals(a.Exe, StringComparison.OrdinalIgnoreCase))).SelectMany(a => a.Pids).ToList();
        var (ok, fail, err) = await Task.Run(() => Shell.Kill(pids));
        await Task.Delay(2500);
        ulong after = _last?.RamAvail ?? 0;
        BoostResultCard.IsVisible = true;
        string b4 = Fmt.Bytes(before), af = Fmt.Bytes(after);
        BoostResult.Text = L.F($"Closed {sel.Count} apps ({ok} processes).") + "\n" + L.F($"Free RAM: {b4} → {af}") +
                           (after > before ? $" (+{Fmt.Bytes(after - before)})." : ".") +
                           (fail > 0 ? "\n" + L.F($"{fail} process(es) couldn't be closed: {err}") : "");
        UpdateBoost(true);
    }

    void GamePriority_Click(object? sender, RoutedEventArgs e)
    {
        BoostResultCard.IsVisible = true;
        if (_game == null) { BoostResult.Text = L.T("No game detected. Start your game first."); return; }
        var (_, fail, err) = Shell.SetPriority(_game.Pids, ProcessPriorityClass.High);
        BoostResult.Text = fail == 0
            ? L.F($"{_game.Display} now has high CPU priority.")
            : L.F($"Couldn't change {_game.Display}'s priority ({err}).") + " " + (OperatingSystem.IsLinux() ? L.T("On Linux this needs root.") : L.T("Some games' anti-cheat blocks this, which is fine."));
    }

    async Task RefreshPowerPlanAsync()
    {
        var plans = await Task.Run(_plat.PowerPlans);
        _powerPlan = plans.FirstOrDefault(p => p.Active)?.Name;
    }

    async Task ShowPowerPlansAsync()
    {
        var plans = await Task.Run(_plat.PowerPlans);
        var active = plans.FirstOrDefault(p => p.Active);
        _powerPlan = active?.Name;
        bool linux = OperatingSystem.IsLinux();
        PowerTitle.Text = linux ? L.T("POWER PROFILE") : L.T("POWER PLAN");
        string current = active?.Name ?? L.T("unknown");
        PowerCurrent.Text = plans.Count == 0
            ? (linux ? L.T("Power profiles aren't available (install power-profiles-daemon).") : L.T("Couldn't read the power plan."))
            : L.F($"Current: {current}");
        PowerCombo.ItemsSource = plans;
        PowerCombo.SelectedItem = active;
        AddHpBtn.IsVisible = !linux && plans.Count > 0 && !plans.Any(p => p.Name.Contains("High performance", StringComparison.OrdinalIgnoreCase) || p.Name.Contains("Ultimate", StringComparison.OrdinalIgnoreCase));
        if (linux) PowerNote.Text = L.T("'performance' keeps the CPU at full speed for games. 'power-saver' limits it.");
    }

    async void PowerApply_Click(object? sender, RoutedEventArgs e)
    {
        if (PowerCombo.SelectedItem is not PowerPlan p) return;
        var err = await Task.Run(() => _plat.SetPowerPlan(p));
        BoostResultCard.IsVisible = true;
        BoostResult.Text = err ?? L.F($"Power plan set to {p.Name}.");
        await ShowPowerPlansAsync();
    }

    async void PowerAddHp_Click(object? sender, RoutedEventArgs e)
    {
        var err = await Task.Run(_plat.AddPerformancePlan);
        BoostResultCard.IsVisible = true;
        BoostResult.Text = err ?? L.T("Added the High performance plan. Pick it in the list and click Apply.");
        await ShowPowerPlansAsync();
    }

    // ===================================================== storage

    List<InstalledApp> _installed = new();
    bool _appsLoaded, _cleanLoaded;
    CancellationTokenSource? _scanCts;
    ScanResult? _scan;
    DirNode? _cur;
    string _storageTab = "Apps";
    string _appSort = "Size";
    bool _appSortDesc = true;

    void ShowStorage()
    {
        var drives = _plat.Drives();
        DrivesList.ItemsSource = drives;
        if (_scanCts == null)
        {
            var prev = (ScanDrive.SelectedItem as DriveRow)?.Root;
            ScanDrive.ItemsSource = drives;
            ScanDrive.SelectedItem = drives.FirstOrDefault(d => d.Root == prev) ?? drives.FirstOrDefault();
        }
        ShowStorageTab(_storageTab);
    }

    void StorageTab_Changed(object? sender, RoutedEventArgs e)
    {
        if (sender is RadioButton { IsChecked: true, Tag: string tab } && IsLoaded) ShowStorageTab(tab);
    }

    void ShowStorageTab(string tab)
    {
        _storageTab = tab;
        StApps.IsVisible = tab == "Apps";
        StExplore.IsVisible = tab == "Explore";
        StClean.IsVisible = tab == "Clean";
        if (tab == "Apps" && !_appsLoaded) _ = LoadAppsAsync();
        if (tab == "Clean" && !_cleanLoaded) _ = LoadCleanupAsync();
    }

    async Task LoadAppsAsync()
    {
        _appsLoaded = true;
        AppStatus.Text = L.T("Finding installed apps and games…");
        var apps = await Task.Run(_plat.InstalledApps);
        foreach (var a in apps) a.Icon = _plat.Icon(a.IconPath, "");
        _installed = apps;
        ApplyAppView();
        UpdateAppStatus(true);

        // Installers often report wrong sizes (or none), so measure each app's real folder.
        var toMeasure = apps.Where(a => a.Folder != null && !a.Measured).ToList();
        await Task.Run(() => Parallel.ForEach(toMeasure, new ParallelOptions { MaxDegreeOfParallelism = 3 }, a =>
        {
            long bytes = StorageScanner.FolderSize(a.Folder!);
            Dispatcher.UIThread.Post(() => { if (bytes > 0) a.Size = bytes; a.Measured = true; });
        }));
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        foreach (var a in apps.Where(a => a.Folder == null)) a.Measured = a.Size > 0;
        Common.RemoveNestedSizes(apps);
        ApplyAppView();
        UpdateAppStatus(false);
    }

    void ApplyAppView()
    {
        var q = AppSearch.Text?.Trim() ?? "";
        int kind = AppKind.SelectedIndex;
        IEnumerable<InstalledApp> v = _installed.Where(a =>
            (kind != 1 || a.IsGame) && (kind != 2 || (!a.IsGame && a.Source != "Package")) && (kind != 3 || a.Source == "Package") &&
            (q.Length == 0 || a.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || a.Publisher.Contains(q, StringComparison.OrdinalIgnoreCase)));
        Func<InstalledApp, object?> key = _appSort switch
        {
            "Name" => a => a.Name.ToLowerInvariant(),
            "Source" => a => a.Source,
            "Installed" => a => a.Installed ?? DateTime.MinValue,
            "Folder" => a => a.FolderText,
            _ => a => a.Size,
        };
        AppList.ItemsSource = (_appSortDesc ? v.OrderByDescending(key) : v.OrderBy(key)).ToList();
    }

    void UpdateAppStatus(bool measuring)
    {
        var visible = (AppList.ItemsSource as List<InstalledApp>) ?? new();
        string total = Fmt.Bytes(visible.Sum(a => a.Size));
        int games = _installed.Count(a => a.IsGame);
        AppStatus.Text = L.F($"{visible.Count} items · {total} total · {games} games found") +
                         (measuring ? " · " + L.T("measuring real folder sizes…") : "") + "   ·   " +
                         (OperatingSystem.IsWindows() ? L.T("* = size reported by the installer (its folder couldn't be found). Microsoft Store apps aren't listed.")
                                                      : L.T("System packages under 5 MB are hidden."));
    }

    void AppSearch_Changed(object? sender, TextChangedEventArgs e) => AppFilter_Changed(sender, e);
    void AppKind_Changed(object? sender, SelectionChangedEventArgs e) => AppFilter_Changed(sender, e);

    void AppFilter_Changed(object? sender, EventArgs e)
    {
        if (!IsLoaded) return;
        ApplyAppView();
        UpdateAppStatus(false);
    }

    void AppSort_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button b || b.Tag is not string key) return;
        if (_appSort == key) _appSortDesc = !_appSortDesc;
        else { _appSort = key; _appSortDesc = key is "Size" or "Installed"; }
        foreach (var c in ((Grid)b.Parent!).Children.OfType<Button>())
        {
            var label = (c.Content as string ?? "").TrimEnd(' ', '▾', '▴');
            c.Content = c == b ? label + (_appSortDesc ? " ▾" : " ▴") : label;
            c.Classes.Set("sorted", c == b);
        }
        ApplyAppView();
    }

    void AppOpen_Click(object? sender, RoutedEventArgs e)
    {
        if (AppList.SelectedItem is not InstalledApp a) return;
        if (a.Folder == null) { AppStatus.Text = L.F($"{a.Name} didn't say where it's installed."); return; }
        _plat.OpenFolder(a.Folder);
    }

    async void AppUninstall_Click(object? sender, RoutedEventArgs e)
    {
        if (AppList.SelectedItem is not InstalledApp a) { AppStatus.Text = L.T("Select an app or game first."); return; }
        if (!await Dialog.Confirm(this, L.T("Uninstall"), L.F($"Uninstall {a.Name} ({a.SizeText})?") + "\n\n" + L.T("This starts its own uninstaller, so follow its steps."), L.T("Uninstall"), danger: true)) return;
        var msg = _plat.Uninstall(a, out var clip);
        if (clip != null && Clipboard != null) await Clipboard.SetTextAsync(clip);
        AppStatus.Text = msg ?? L.F($"Started the uninstaller for {a.Name}. Switch tabs and back to refresh the list.");
        _appsLoaded = false;
    }

    void Scan_Click(object? sender, RoutedEventArgs e)
    {
        if (_scanCts != null) { _scanCts.Cancel(); return; }
        _ = StartScanAsync();
    }

    async Task StartScanAsync()
    {
        if (ScanDrive.SelectedItem is not DriveRow drive) return;
        var cts = _scanCts = new CancellationTokenSource();
        var scanner = new StorageScanner(_plat.ScanExclusions(drive.Root));
        ScanBtn.Content = L.T("Stop");
        ScanDrive.IsEnabled = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        timer.Tick += (_, _) =>
        {
            string files = scanner.Files.ToString("N0"), size = Fmt.Bytes(scanner.Bytes);
            ScanStatus.Text = L.F($"Scanning…  {files} files  ·  {size}") + "  ·  " + scanner.Current;
        };
        timer.Start();
        try
        {
            _scan = null;
            _cur = null;
            var r = await Task.Run(() => scanner.Scan(drive.Root, cts.Token));
            if (cts.IsCancellationRequested) { ScanStatus.Text = L.T("Scan stopped."); return; }
            _scan = r;
            long hidden = drive.Used - r.Root.Size;
            string size = Fmt.Bytes(r.Root.Size), files = r.Files.ToString("N0"), dirs = r.Dirs.ToString("N0"), hid = Fmt.Bytes(hidden);
            ScanStatus.Text = L.F($"{size} in {files} files and {dirs} folders  ·  took {r.Elapsed.TotalSeconds:0.0} s") +
                              (hidden > Fmt.GB ? "  ·  " + L.F($"{hid} more is in places the system hides from apps") + (_plat.IsAdmin ? "" : " " + (OperatingSystem.IsWindows() ? L.T("(run as admin to see more)") : L.T("(run as root to see more)"))) : "");
            ToolTip.SetTip(ScanStatus, ScanStatus.Text);
            ShowDir(r.Root);
            BigList.ItemsSource = r.BigFiles.Select(b => new BigFileRow { Path = b.Path, Size = b.Size }).ToList();
            var top = r.Types.Take(14).ToList();
            double max = top.Count > 0 ? top[0].Size : 1;
            TypesList.ItemsSource = top.Select(t => new TypeRow { Ext = t.Ext == "(no extension)" ? L.T("(no extension)") : t.Ext, Size = t.Size, BarWidth = Math.Max(2, t.Size / max * 140) }).ToList();
        }
        catch (Exception ex) { ScanStatus.Text = L.T("Scan failed:") + " " + ex.Message; }
        finally
        {
            timer.Stop();
            _scanCts = null;
            ScanBtn.Content = L.T("Scan drive");
            ScanDrive.IsEnabled = true;
        }
    }

    void ShowDir(DirNode node)
    {
        _cur = node;
        double total = Math.Max(1, node.Size);
        var rows = node.Children.Where(c => c.Size > 0)
            .Select(c => new DirRow { Node = c, Name = c.Name, Size = c.Size, Files = c.TotalFiles, Pct = 100.0 * c.Size / total })
            .ToList();
        if (node.FileBytes > 0)
        {
            string count = node.FileCount.ToString("N0");
            rows.Add(new DirRow { Name = L.F($"Files directly in this folder ({count})"), Size = node.FileBytes, Files = node.FileCount, Pct = 100.0 * node.FileBytes / total });
        }
        rows.Sort((a, b) => b.Size.CompareTo(a.Size));
        DirList.ItemsSource = rows;
        CrumbText.Text = $"{node.FullPath}   —   {Fmt.Bytes(node.Size)}";
        UpBtn.IsEnabled = node.Parent != null;
    }

    void DirList_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DirList.SelectedItem is DirRow { Node: { } n } && n.Children.Count + n.FileCount > 0) ShowDir(n);
    }

    void DirUp_Click(object? sender, RoutedEventArgs e)
    {
        if (_cur?.Parent != null) ShowDir(_cur.Parent);
    }

    void DirOpen_Click(object? sender, RoutedEventArgs e)
    {
        string? path = DirList.SelectedItem is DirRow { Node: { } n } ? n.FullPath : _cur?.FullPath;
        if (path != null) _plat.OpenFolder(path);
    }

    void BigFile_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (BigList.SelectedItem is BigFileRow b) _plat.RevealFile(b.Path);
    }

    async Task LoadCleanupAsync()
    {
        _cleanLoaded = true;
        var items = _plat.CleanupItems();
        CleanList.ItemsSource = items;
        CleanStatus.Text = L.T("Measuring…");
        foreach (var it in items) it.Size = await Task.Run(() => _plat.Measure(it));
        string cleanable = Fmt.Bytes(items.Where(i => i.CanClean).Sum(i => Math.Max(0, i.Size)));
        CleanStatus.Text = L.F($"{cleanable} can be cleaned safely.") + (_plat.IsAdmin ? "" : " " + (OperatingSystem.IsWindows()
            ? L.T("Items marked 'needs admin' only clean partly without admin rights.")
            : L.T("Items marked 'needs root' only clean partly without root rights.")));
    }

    void CleanRefresh_Click(object? sender, RoutedEventArgs e) => _ = LoadCleanupAsync();

    void CleanOpen_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is not CleanupItem it) return;
        if (it.IsTrash && OperatingSystem.IsWindows()) { Shell.Start("explorer.exe", "shell:RecycleBinFolder"); return; }
        var path = it.Paths.FirstOrDefault(Directory.Exists);
        if (path == null) { CleanStatus.Text = L.F($"{it.Name}: nothing there on this PC."); return; }
        _plat.OpenFolder(path);
    }

    async void CleanItem_Click(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.Tag is not CleanupItem it) return;
        if (it.Size == 0) { CleanStatus.Text = L.F($"{it.Name} is already empty."); return; }
        string what = it.IsTrash ? L.F($"Empty the {it.Name} ({it.SizeText})?") : L.F($"Permanently delete {it.SizeText}: {it.Name}?");
        if (!await Dialog.Confirm(this, L.T("Cleanup"), what + "\n\n" + L.T("This can't be undone. Files that are in use are skipped."), L.T("Delete"), danger: true)) return;
        CleanStatus.Text = L.F($"Cleaning {it.Name}…");
        long freed = await Task.Run(() => _plat.Clean(it));
        it.Size = await Task.Run(() => _plat.Measure(it));
        string fr = Fmt.Bytes(freed);
        CleanStatus.Text = L.F($"Freed {fr} from {it.Name}.") + (it.Size > 0 ? " " + L.F($"{it.SizeText} was in use or protected and was left alone.") : "");
        DrivesList.ItemsSource = _plat.Drives();
    }

    // ===================================================== startup

    async Task LoadStartupAsync()
    {
        StartupStatus.Text = L.T("Loading…");
        var items = await Task.Run(_plat.Startup);
        EnforceBlocked(items);
        _startupCache = items;
        _startupAt = DateTime.Now;
        StartupList.ItemsSource = items;
        int on = items.Count(i => i.Enabled);
        StartupStatus.Text = L.F($"{on} of {items.Count} startup apps are on.") +
                             (items.Any(i => !i.CanChange) ? " " + (OperatingSystem.IsWindows() ? L.T("Greyed-out items are for all users and need admin to change.") : L.T("Greyed-out items are for all users and need root to change.")) : "");
    }

    async void StartupToggle_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not CheckBox cb || cb.DataContext is not StartupItem it) return;
        bool want = cb.IsChecked == true;
        var err = SetStartupKept(it, want);
        if (err != null)
        {
            cb.IsChecked = it.Enabled;
            await Dialog.Info(this, L.T("Startup apps"), err);
            return;
        }
        StartupStatus.Text = want ? L.F($"{it.Name} will start when you sign in.") : L.F($"{it.Name} will no longer start when you sign in.");
    }

    void StartupRefresh_Click(object? sender, RoutedEventArgs e) => _ = LoadStartupAsync();

    // ===================================================== settings

    bool _settingsLoading;

    void InitSettingsPage()
    {
        _settingsLoading = true;
        foreach (var obj in RefreshCombo.Items)
            if (obj is ComboBoxItem { Tag: string t } item && int.Parse(t) == _settings.RefreshMs) RefreshCombo.SelectedItem = item;
        if (RefreshCombo.SelectedItem == null) RefreshCombo.SelectedIndex = 1;
        CloseToTrayCheck.IsChecked = _settings.CloseToTray;
        AutoUpdateCheck.IsChecked = _settings.AutoUpdate;
        PingHostBox.Text = _settings.PingHost;
        StartWithOsCheck.Content = OperatingSystem.IsWindows() ? L.T("Start Pulse when I sign in to Windows (starts minimized)") : L.T("Start Pulse when I log in (starts minimized)");

        var langs = new List<ComboBoxItem> { new() { Content = L.T("Automatic (system language)"), Tag = "auto" } };
        langs.AddRange(L.Languages.Select(l => new ComboBoxItem { Content = l.Name, Tag = l.Code }));
        LangCombo.ItemsSource = langs;
        LangCombo.SelectedItem = langs.FirstOrDefault(i => (string)i.Tag! == _settings.Language) ?? langs[0];
        _settingsLoading = false;
    }

    void RefreshSettingsPage()
    {
        _settingsLoading = true;
        StartWithOsCheck.IsChecked = _plat.StartsWithSystem;
        _settingsLoading = false;
        string ram = Fmt.Bytes(Environment.WorkingSet);
        AboutText.Text = $"Pulse {Updater.Current} · {_plat.Name} · " + (Environment.Is64BitProcess ? L.T("64-bit") : L.T("32-bit")) + "\n" +
                         L.F($"Pulse itself is using {ram} of RAM.") + "\n" +
                         L.F($"Settings are stored in {Log.Dir}");
        RefreshCommunitySettings();
        if (string.IsNullOrEmpty(UpdateStatus.Text))
            UpdateStatus.Text = _settings.LastUpdateCheck > DateTime.MinValue ? L.F($"Last checked {_settings.LastUpdateCheck:yyyy-MM-dd HH:mm}.") : L.T("Not checked yet.");
    }

    void LangCombo_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (_settingsLoading || LangCombo.SelectedItem is not ComboBoxItem { Tag: string code } || code == _settings.Language) return;
        _settings.Language = code;
        _settings.Save();
        // The whole window is rebuilt in the new language by restarting Pulse.
        try
        {
            Process.Start(new ProcessStartInfo(SelfExe.Path!, "--open Settings") { UseShellExecute = false })?.Dispose();
            QuitApp();
        }
        catch (Exception ex) { Log.Error(ex); }
    }

    void RefreshCombo_Changed(object? sender, SelectionChangedEventArgs e)
    {
        if (_settingsLoading || RefreshCombo.SelectedItem is not ComboBoxItem { Tag: string t }) return;
        _settings.RefreshMs = int.Parse(t);
        _settings.Save();
    }

    async void StartWithOs_Changed(object? sender, RoutedEventArgs e)
    {
        if (_settingsLoading) return;
        var err = _plat.SetStartsWithSystem(StartWithOsCheck.IsChecked == true);
        if (err != null) await Dialog.Info(this, L.T("Settings"), err);
    }

    void CloseToTray_Changed(object? sender, RoutedEventArgs e)
    {
        if (_settingsLoading) return;
        _settings.CloseToTray = CloseToTrayCheck.IsChecked == true;
        _settings.Save();
    }

    void AutoUpdate_Changed(object? sender, RoutedEventArgs e)
    {
        if (_settingsLoading) return;
        _settings.AutoUpdate = AutoUpdateCheck.IsChecked == true;
        _settings.Save();
    }

    void PingHost_Click(object? sender, RoutedEventArgs e)
    {
        var host = PingHostBox.Text?.Trim();
        if (string.IsNullOrEmpty(host)) return;
        _settings.PingHost = host;
        _plat.Ping.Host = host;
        _settings.Save();
    }

    async void CheckUpdates_Click(object? sender, RoutedEventArgs e) => await CheckForUpdateAsync(manual: true);
    void OpenGithub_Click(object? sender, RoutedEventArgs e) => _plat.OpenUrl($"https://github.com/{Updater.Repo}");
    void OpenDataFolder_Click(object? sender, RoutedEventArgs e) => _plat.OpenFolder(Log.Dir);
}
