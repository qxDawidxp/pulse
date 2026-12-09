using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace Pulse.UI;

/// <summary>Debloat page: every item explained (what it is, how safe it is to remove), one-click clean-up, undo per item.</summary>
public partial class MainWindow
{
    List<DebloatItem>? _debloat;
    bool _debloatBusy;

    async Task ShowDebloatAsync(bool reload)
    {
        if (_debloatBusy) return;
        if (_debloat == null || reload)
        {
            DebloatPanel.Children.Clear();
            DebloatStatus.Text = L.T("Checking your PC…");
            var items = await Task.Run(() =>
            {
                try { return _plat.DebloatItems(); }
                catch (Exception ex) { Log.Error(ex); return new List<DebloatItem>(); }
            });
            // apps Pulse removed stay listed so they can be reinstalled
            foreach (var it in items.Where(i => i.Kind == DebloatKind.App && !i.Present && _settings.DebloatRemoved.Contains(i.Id))) it.Present = true;
            _debloat = items;
        }
        BuildDebloat();
    }

    IEnumerable<DebloatItem> Visible => _debloat?.Where(i => i.Present) ?? Enumerable.Empty<DebloatItem>();

    bool Allowed(DebloatItem i) => i.CanChange && (!i.NeedsAdmin || _plat.IsAdmin);

    List<DebloatItem> RecommendedTodo() => Visible.Where(i => i.Recommended && !i.Clean && Allowed(i)).ToList();

    void BuildDebloat()
    {
        var p = DebloatPanel.Children;
        p.Clear();
        if (_debloat == null || _debloat.Count == 0)
        {
            DebloatStatus.Text = OperatingSystem.IsWindows() ? L.T("Couldn't check your PC.") : L.T("Debloat is for Windows. Linux doesn't come with this kind of junk.");
            return;
        }
        var todo = RecommendedTodo();
        long space = Visible.Where(i => !i.Clean && i.Recommended).Sum(i => i.Size);
        int adminOnly = Visible.Count(i => i.Recommended && !i.Clean && i.CanChange && i.NeedsAdmin && !_plat.IsAdmin);
        DebloatStatus.Text = todo.Count == 0
            ? L.T("Nothing recommended is left to clean up. Optional items are below if you want to go further.")
            : L.F($"{todo.Count} recommended things to clean up") + (space > 0 ? " · " + L.F($"{Fmt.Bytes(space)} of disk space") : "") + ".";

        // ---- top card: one click + admin
        var top = Card(L.T("CLEAN UP"));
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        var all = new Button { Content = L.F($"Clean up everything recommended ({todo.Count})"), Classes = { "accent" }, FontSize = 15, Padding = new Thickness(20, 9), IsEnabled = todo.Count > 0 };
        all.Click += async (_, _) => await CleanRecommendedAsync();
        row.Children.Add(all);
        if (_plat.IsAdmin && OperatingSystem.IsWindows())
        {
            var rp = new Button { Content = L.T("Create a restore point"), VerticalAlignment = VerticalAlignment.Center };
            ToolTip.SetTip(rp, L.T("A Windows snapshot you can go back to from System Restore if anything ever goes wrong."));
            rp.Click += async (_, _) => await RestorePointAsync(rp);
            row.Children.Add(rp);
        }
        top.Children.Add(row);
        Note(top, L.T("Only items marked SAFE TO REMOVE are in the one-click clean-up. Everything can be undone below: apps are reinstalled from the Microsoft Store, settings are switched back."), Palette.Sub);
        if (adminOnly > 0)
        {
            Note(top, L.F($"{adminOnly} of the recommended items need admin (telemetry, services, disk space). Restart as admin to include them."), Palette.Amber);
            top.Children.Add(Btn(L.T("Restart as admin"), RestartAsAdmin));
        }
        // legend
        var legend = new WrapPanel { Margin = new Thickness(0, 8, 0, 0), ItemSpacing = 14, LineSpacing = 6 };
        foreach (var lvl in new[] { DebloatLevel.Junk, DebloatLevel.Optional, DebloatLevel.Keep })
        {
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            sp.Children.Add(LevelPill(lvl));
            sp.Children.Add(new TextBlock
            {
                Classes = { "sub" }, FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center,
                Text = lvl switch
                {
                    DebloatLevel.Junk => L.T("does nothing useful for almost everyone"),
                    DebloatLevel.Optional => L.T("useful to some people"),
                    _ => L.T("shown so you know what it is"),
                },
            });
            legend.Children.Add(sp);
        }
        top.Children.Add(legend);
        p.Add(Wrap(top));

        // ---- startup pointer
        if (_startupCache is { } st)
        {
            int on = st.Count(i => i.Enabled);
            var sc = Card(L.T("APPS THAT START WITH WINDOWS"));
            Note(sc, L.F($"{on} apps start by themselves when you sign in. Each one takes RAM and slows down start-up. Turn off the ones you don't need right away."), Palette.Sub);
            sc.Children.Add(Btn(L.T("Open Startup apps"), () => NavStartup.IsChecked = true));
            p.Add(Wrap(sc));
        }
        else RefreshStartupCache();

        // ---- categories
        foreach (var group in Visible.GroupBy(i => i.Category))
        {
            var card = Card(group.Key);
            card.Spacing = 4;
            bool first = true;
            foreach (var it in group.OrderBy(i => i.Level).ThenBy(i => i.Clean))
            {
                if (!first) card.Children.Add(new Border { Height = 1, Background = new SolidColorBrush(Color.Parse("#2A2622")), Margin = new Thickness(0, 6) });
                first = false;
                card.Children.Add(DebloatRow(it));
            }
            p.Add(Wrap(card));
        }
    }

    static Border LevelPill(DebloatLevel lvl) => new()
    {
        CornerRadius = new CornerRadius(4), Padding = new Thickness(7, 1), VerticalAlignment = VerticalAlignment.Center,
        Background = lvl switch { DebloatLevel.Junk => Palette.Green, DebloatLevel.Optional => Palette.Amber, _ => Palette.Steel },
        Child = new TextBlock
        {
            Text = lvl switch { DebloatLevel.Junk => L.T("SAFE TO REMOVE"), DebloatLevel.Optional => L.T("IF YOU DON'T USE IT"), _ => L.T("BETTER TO KEEP") },
            FontSize = 11, FontWeight = FontWeight.Bold, Foreground = new SolidColorBrush(Color.Parse("#0E0D0C")),
        },
    };

    Control DebloatRow(DebloatItem it)
    {
        var g = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        var left = new StackPanel { Spacing = 3 };
        var head = new WrapPanel { ItemSpacing = 8, LineSpacing = 4 };
        head.Children.Add(new TextBlock { Text = it.Name, FontWeight = FontWeight.SemiBold, FontSize = 15, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap });
        head.Children.Add(LevelPill(it.Level));
        var state = new TextBlock { FontSize = 12.5, VerticalAlignment = VerticalAlignment.Center };
        head.Children.Add(state);
        left.Children.Add(head);
        left.Children.Add(new TextBlock { Text = it.What, Classes = { "sub" }, FontSize = 13, TextWrapping = TextWrapping.Wrap });
        left.Children.Add(new TextBlock
        {
            Text = it.Advice, FontSize = 13, TextWrapping = TextWrapping.Wrap,
            Foreground = it.Level switch { DebloatLevel.Junk => Palette.Green, DebloatLevel.Optional => Palette.Amber, _ => Palette.Steel },
        });
        g.Children.Add(left);

        var btn = new Button { MinWidth = 120, HorizontalContentAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(14, 0, 0, 0) };
        Grid.SetColumn(btn, 1);
        g.Children.Add(btn);

        void Refresh()
        {
            bool action = it.Kind == DebloatKind.Action;
            state.Text = it.Clean
                ? (it.Kind == DebloatKind.App ? L.T("Removed") : action ? L.T("Cleaned") : L.T("Turned off"))
                : it.Size > 0 ? Fmt.Bytes(it.Size) : "";
            state.Foreground = it.Clean ? Palette.Green : Palette.Sub;
            if (!it.CanChange) { btn.IsVisible = false; return; }
            btn.Content = it.Clean
                ? (it.Kind == DebloatKind.App ? L.T("Reinstall") : action ? L.T("Clean again") : L.T("Undo"))
                : it.Kind switch
                {
                    DebloatKind.App => L.T("Remove"),
                    DebloatKind.Service or DebloatKind.Task => L.T("Disable"),
                    DebloatKind.Action => L.T("Clean"),
                    _ => L.T("Turn off"),
                };
            btn.Classes.Set("accent", !it.Clean && it.Level == DebloatLevel.Junk);
            btn.IsEnabled = Allowed(it) && !_debloatBusy;
            ToolTip.SetTip(btn, it.NeedsAdmin && !_plat.IsAdmin ? L.F($"Needs {_plat.AdminWord}") : null);
        }
        Refresh();
        it.PropertyChanged += (_, _) => Refresh();

        btn.Click += async (_, _) =>
        {
            if (_debloatBusy) return;
            bool clean = !it.Clean || it.Kind == DebloatKind.Action;
            if (clean && it.Level == DebloatLevel.Keep &&
                !await Dialog.Confirm(this, it.Name, it.Advice + "\n\n" + L.T("Do it anyway?"), L.T("Yes, do it"), danger: true))
                return;
            _debloatBusy = true;
            btn.IsEnabled = false;
            var old = btn.Content;
            btn.Content = L.T("Working…");
            var err = await Task.Run(() => _plat.ApplyDebloat(it, clean));
            _debloatBusy = false;
            btn.Content = old;
            if (err != null) { Refresh(); await Dialog.Info(this, it.Name, err); return; }
            AfterApply(it, clean);
            DebloatStatus.Text = clean ? L.F($"Done: {it.Name}.") : it.Kind == DebloatKind.App ? L.F($"Opened the Microsoft Store so you can reinstall {it.Name}.") : L.F($"Undone: {it.Name}.");
        };
        return g;
    }

    void AfterApply(DebloatItem it, bool clean)
    {
        if (it.Kind == DebloatKind.App)
        {
            if (clean && !_settings.DebloatRemoved.Contains(it.Id)) _settings.DebloatRemoved.Add(it.Id);
            _settings.Save();
            if (!clean) return;   // reinstalling happens in the Store; the page re-checks next time it opens
        }
        if (it.Kind == DebloatKind.Action) { it.Size = 0; it.Clean = true; return; }
        if (it.Id == "hibernate" && clean) it.Size = 0;
        it.Clean = clean;
    }

    async Task CleanRecommendedAsync()
    {
        var todo = RecommendedTodo();
        if (todo.Count == 0 || _debloatBusy) return;
        string list = string.Join("\n", todo.Take(40).Select(i => "• " + i.Name)) + (todo.Count > 40 ? "\n…" : "");
        if (!await Dialog.Confirm(this, L.T("Clean up everything recommended?"),
                L.F($"Pulse will remove or turn off these {todo.Count} things:") + "\n\n" + list + "\n\n" + L.T("Each one can be undone on this page later."),
                L.T("Clean up")))
            return;
        _debloatBusy = true;
        var failed = new List<string>();
        int n = 0;
        foreach (var it in todo)
        {
            n++;
            DebloatStatus.Text = L.F($"Working on {it.Name} ({n} of {todo.Count})…");
            var err = await Task.Run(() => _plat.ApplyDebloat(it, true));
            if (err != null) failed.Add($"{it.Name}: {err.Split('\n')[0]}");
            else AfterApply(it, true);
        }
        _debloatBusy = false;
        foreach (var it in todo) it.Clean = it.Clean;   // refresh buttons
        BuildDebloat();
        DebloatStatus.Text = L.F($"Cleaned up {todo.Count - failed.Count} of {todo.Count}.") +
                             (todo.Any(i => i.Kind == DebloatKind.Setting) ? " " + L.T("Some changes show after you restart the PC.") : "");
        if (failed.Count > 0) await Dialog.Info(this, L.T("Some items couldn't be changed"), string.Join("\n", failed));
    }

    async Task RestorePointAsync(Button b)
    {
        b.IsEnabled = false;
        b.Content = L.T("Creating…");
        var (code, _, err) = await Task.Run(() => Shell.RunFull("powershell.exe",
            "-NoProfile -NonInteractive -Command \"Checkpoint-Computer -Description 'Before Pulse debloat' -RestorePointType MODIFY_SETTINGS -ErrorAction Stop\"", 300000));
        b.Content = L.T("Create a restore point");
        b.IsEnabled = true;
        await Dialog.Info(this, L.T("Restore point"), code == 0 && err.Trim().Length == 0
            ? L.T("Restore point created. If anything goes wrong, search Start for 'Create a restore point' → System Restore.")
            : L.T("Windows didn't create a restore point. System Restore may be turned off, or one was already made in the last 24 hours.") + "\n\n" + err.Trim().Split('\n')[0]);
    }

    void DebloatRefresh_Click(object? sender, RoutedEventArgs e) => _ = ShowDebloatAsync(true);
}
