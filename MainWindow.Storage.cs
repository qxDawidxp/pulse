using System.ComponentModel;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Threading;

namespace PCPulse;

public sealed class BigFileRow
{
    public string Path { get; init; } = "";
    public long Size { get; init; }
    public string Name => System.IO.Path.GetFileName(Path);
    public string Folder => System.IO.Path.GetDirectoryName(Path) ?? "";
    public string SizeText => Fmt.Bytes(Size);
}

public sealed class TypeRow
{
    public string Ext { get; init; } = "";
    public long Size { get; init; }
    public long Count { get; init; }
    public double BarWidth { get; init; }
    public string SizeText => Fmt.Bytes(Size);
}

public partial class MainWindow
{
    List<InstalledApp> _installed = new();
    ListCollectionView? _appView;
    bool _appsLoaded, _cleanLoaded;
    CancellationTokenSource? _scanCts;
    ScanResult? _scan;
    DirNode? _cur;
    string _storageTab = "Apps";

    void ShowStorage()
    {
        var drives = DriveRow.Load();
        DrivesList.ItemsSource = drives;
        if (_scanCts == null)
        {
            var prev = (ScanDrive.SelectedItem as DriveRow)?.Letter;
            ScanDrive.ItemsSource = drives;
            ScanDrive.SelectedItem = drives.FirstOrDefault(d => d.Letter == prev) ?? drives.FirstOrDefault();
        }
        ShowStorageTab(_storageTab);
    }

    void StorageTab_Checked(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || sender is not FrameworkElement fe) return;
        ShowStorageTab((string)fe.Tag);
    }

    void ShowStorageTab(string tab)
    {
        _storageTab = tab;
        StApps.Visibility = tab == "Apps" ? Visibility.Visible : Visibility.Collapsed;
        StExplore.Visibility = tab == "Explore" ? Visibility.Visible : Visibility.Collapsed;
        StClean.Visibility = tab == "Clean" ? Visibility.Visible : Visibility.Collapsed;
        if (tab == "Apps" && !_appsLoaded) _ = LoadAppsAsync();
        if (tab == "Clean" && !_cleanLoaded) _ = LoadCleanupAsync();
    }

    // ------------------------------------------------ apps & games

    async Task LoadAppsAsync()
    {
        _appsLoaded = true;
        AppStatus.Text = "Finding installed apps and games…";
        var apps = await Task.Run(InstalledApps.Load);
        foreach (var a in apps) a.Icon = IconCache.Get(a.IconPath);
        _installed = apps;
        AppGrid.ItemsSource = apps;
        _appView = (ListCollectionView)CollectionViewSource.GetDefaultView(apps);
        _appView.Filter = AppFilter;
        _appView.SortDescriptions.Add(new SortDescription(nameof(InstalledApp.Size), ListSortDirection.Descending));
        UpdateAppStatus(measuring: true);

        // Installers often report wrong sizes (or none), so measure each app's real folder.
        var toMeasure = apps.Where(a => a.Folder != null).ToList();
        int done = 0;
        await Task.Run(() => Parallel.ForEach(toMeasure, new ParallelOptions { MaxDegreeOfParallelism = 4 }, a =>
        {
            var (bytes, _) = StorageScanner.FolderSize(a.Folder!);
            Dispatcher.BeginInvoke(() =>
            {
                if (bytes > 0) a.Size = bytes;
                a.Measured = true;
                done++;
                if (done % 10 == 0) AppStatus.Text = $"Measuring real folder sizes… {done} of {toMeasure.Count}";
            });
        }));
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.Background);
        foreach (var a in apps.Where(a => a.Folder == null)) a.Measured = a.Size > 0;
        InstalledApps.RemoveNestedSizes(apps);
        _appView.Refresh(); // re-sort once with the real sizes
        if (_appView.Count > 0) AppGrid.ScrollIntoView(_appView.GetItemAt(0));
        UpdateAppStatus(measuring: false);
    }

    void UpdateAppStatus(bool measuring)
    {
        var visible = _installed.Where(AppFilter).ToList();
        long total = visible.Sum(a => a.Size);
        int games = _installed.Count(IsGame);
        AppStatus.Text = $"{visible.Count} items · {Fmt.Bytes(total)} total · {games} games found (Steam, Epic, Roblox)" +
                         (measuring ? " · measuring real folder sizes…" : "") +
                         "   ·   * = size reported by the installer (its folder couldn't be found). Microsoft Store apps aren't listed.";
    }

    static bool IsGame(InstalledApp a) =>
        a.Source != "App" || a.Name.Contains("Roblox", StringComparison.OrdinalIgnoreCase) || a.Name.Contains("Minecraft", StringComparison.OrdinalIgnoreCase);

    bool AppFilter(object o)
    {
        var a = (InstalledApp)o;
        if (AppKind.SelectedIndex == 1 && !IsGame(a)) return false;
        if (AppKind.SelectedIndex == 2 && IsGame(a)) return false;
        var q = AppSearch.Text.Trim();
        return q.Length == 0 || a.Name.Contains(q, StringComparison.OrdinalIgnoreCase) || a.Publisher.Contains(q, StringComparison.OrdinalIgnoreCase);
    }

    void AppFilter_Changed(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded) return;
        AppSearchHint.Visibility = AppSearch.Text.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        _appView?.Refresh();
        if (_appView != null) UpdateAppStatus(false);
    }

    void AppOpen_Click(object sender, RoutedEventArgs e)
    {
        if (AppGrid.SelectedItem is not InstalledApp a) return;
        if (a.Folder == null)
        {
            AppStatus.Text = $"{a.Name} didn't tell Windows where it's installed.";
            return;
        }
        Process.Start("explorer.exe", $"\"{a.Folder}\"");
    }

    void AppUninstall_Click(object sender, RoutedEventArgs e)
    {
        if (AppGrid.SelectedItem is not InstalledApp a)
        {
            AppStatus.Text = "Select an app or game first.";
            return;
        }
        if (MessageBox.Show($"Uninstall {a.Name} ({a.SizeText})?\n\nThis starts its own uninstaller, so follow its steps.",
                "Uninstall", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        var err = InstalledApps.Uninstall(a);
        AppStatus.Text = err ?? $"Started the uninstaller for {a.Name}. Press 'Apps & games' again afterwards to refresh.";
        if (err == null) _appsLoaded = false;
    }

    // ------------------------------------------------ explore drive

    void Scan_Click(object sender, RoutedEventArgs e)
    {
        if (_scanCts != null)
        {
            _scanCts.Cancel();
            return;
        }
        _ = StartScanAsync();
    }

    async Task StartScanAsync()
    {
        if (ScanDrive.SelectedItem is not DriveRow drive) return;
        var cts = _scanCts = new CancellationTokenSource();
        var scanner = new StorageScanner();
        ScanBtn.Content = "Stop";
        ScanDrive.IsEnabled = false;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += (_, _) => ScanStatus.Text = $"Scanning…  {scanner.Files:N0} files  ·  {Fmt.Bytes(scanner.Bytes)}  ·  {scanner.Current}";
        timer.Start();
        try
        {
            var r = await Task.Run(() => scanner.Scan(drive.Letter, cts.Token));
            if (cts.IsCancellationRequested)
            {
                ScanStatus.Text = "Scan stopped.";
                return;
            }
            _scan = r;
            long hidden = drive.Used - r.Root.Size;
            ScanStatus.Text = $"{Fmt.Bytes(r.Root.Size)} in {r.Files:N0} files and {r.Dirs:N0} folders  ·  took {r.Elapsed.TotalSeconds:0.0} s" +
                              (hidden > Fmt.GB ? $"  ·  {Fmt.Bytes(hidden)} more is in places Windows hides from apps (restore points, system files){(_isAdmin ? "" : ". Run as admin to see more")}" : "");
            ScanStatus.ToolTip = ScanStatus.Text;
            ShowDir(r.Root);
            BigGrid.ItemsSource = r.BigFiles.Select(b => new BigFileRow { Path = b.Path, Size = b.Size }).ToList();
            var top = r.Types.Take(14).ToList();
            double max = top.Count > 0 ? top[0].Size : 1;
            TypesList.ItemsSource = top.Select(t => new TypeRow { Ext = t.Ext, Size = t.Size, Count = t.Count, BarWidth = Math.Max(2, t.Size / max * 140) }).ToList();
        }
        catch (Exception ex)
        {
            ScanStatus.Text = "Scan failed: " + ex.Message;
        }
        finally
        {
            timer.Stop();
            _scanCts = null;
            ScanBtn.Content = "Scan drive";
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
            rows.Add(new DirRow { Name = $"Files directly in this folder ({node.FileCount:N0})", Size = node.FileBytes, Files = node.FileCount, Pct = 100.0 * node.FileBytes / total });
        rows.Sort((a, b) => b.Size.CompareTo(a.Size));
        DirGrid.ItemsSource = rows;
        CrumbText.Text = $"{node.FullPath}   —   {Fmt.Bytes(node.Size)}";
        UpBtn.IsEnabled = node.Parent != null;
    }

    void DirGrid_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (DirGrid.SelectedItem is DirRow { Node: { } n } && n.Children.Count + n.FileCount > 0) ShowDir(n);
    }

    void DirUp_Click(object sender, RoutedEventArgs e)
    {
        if (_cur?.Parent != null) ShowDir(_cur.Parent);
    }

    void DirOpen_Click(object sender, RoutedEventArgs e)
    {
        string? path = DirGrid.SelectedItem is DirRow { Node: { } n } ? n.FullPath : _cur?.FullPath;
        if (path != null) Process.Start("explorer.exe", $"\"{path}\"");
    }

    void BigFile_DoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (BigGrid.SelectedItem is BigFileRow b) Process.Start("explorer.exe", $"/select,\"{b.Path}\"");
    }

    // ------------------------------------------------ cleanup

    async Task LoadCleanupAsync()
    {
        _cleanLoaded = true;
        var items = Cleanup.Items();
        CleanList.ItemsSource = items;
        CleanStatus.Text = "Measuring…";
        foreach (var it in items)
        {
            long size = await Task.Run(() => Cleanup.Measure(it));
            it.Size = size;
        }
        long cleanable = items.Where(i => i.CanClean).Sum(i => Math.Max(0, i.Size));
        CleanStatus.Text = $"{Fmt.Bytes(cleanable)} can be cleaned safely" + (_isAdmin ? "." : ". Items marked 'needs admin' only clean partly without admin rights.");
    }

    void CleanRefresh_Click(object sender, RoutedEventArgs e) => _ = LoadCleanupAsync();

    void CleanOpen_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not CleanupItem it) return;
        if (it.IsRecycleBin)
        {
            Process.Start("explorer.exe", "shell:RecycleBinFolder");
            return;
        }
        var path = it.Paths.FirstOrDefault(Directory.Exists);
        if (path == null)
        {
            CleanStatus.Text = $"{it.Name}: nothing there on this PC.";
            return;
        }
        Process.Start("explorer.exe", $"\"{path}\"");
    }

    async void CleanItem_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not CleanupItem it) return;
        if (it.Size == 0)
        {
            CleanStatus.Text = $"{it.Name} is already empty.";
            return;
        }
        string what = it.IsRecycleBin ? $"Empty the Recycle Bin ({it.SizeText})?" : $"Permanently delete {it.SizeText} of {it.Name.ToLower()}?";
        if (MessageBox.Show($"{what}\n\nThis can't be undone. Files that are in use are skipped.", "Cleanup",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        CleanStatus.Text = $"Cleaning {it.Name}…";
        long freed = await Task.Run(() => Cleanup.Clean(it));
        it.Size = await Task.Run(() => Cleanup.Measure(it));
        CleanStatus.Text = $"Freed {Fmt.Bytes(freed)} from {it.Name}." + (it.Size > 0 ? $" {it.SizeText} was in use or protected and was left alone." : "");
        DrivesList.ItemsSource = DriveRow.Load();
    }
}
