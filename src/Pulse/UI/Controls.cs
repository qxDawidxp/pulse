using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Shapes;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace Pulse.UI;

/// <summary>Small live line graph of the last 60 samples.</summary>
public sealed class Sparkline : Control
{
    static readonly IPen GridPen = new ImmutablePen(new ImmutableSolidColorBrush(Color.FromArgb(22, 255, 255, 255)), 1);
    double[] _data = Array.Empty<double>();
    double _max = 100;
    IPen _pen = GridPen;
    IBrush? _fill;
    public int Capacity { get; set; } = 60;

    public void SetStroke(Color c)
    {
        _pen = new ImmutablePen(new ImmutableSolidColorBrush(c), 1.8, lineJoin: PenLineJoin.Round);
        _fill = new LinearGradientBrush
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
            GradientStops = { new GradientStop(Color.FromArgb(70, c.R, c.G, c.B), 0), new GradientStop(Color.FromArgb(0, c.R, c.G, c.B), 1) },
        }.ToImmutable();
    }

    public void SetData(double[] data, double max)
    {
        _data = data;
        _max = max <= 0 ? 1 : max;
        InvalidateVisual();
    }

    public override void Render(DrawingContext ctx)
    {
        double w = Bounds.Width, h = Bounds.Height;
        if (w < 2 || h < 2) return;
        for (int i = 1; i <= 3; i++)
        {
            double y = Math.Round(h * i / 4) + 0.5;
            ctx.DrawLine(GridPen, new Point(0, y), new Point(w, y));
        }
        int n = Math.Min(_data.Length, Capacity);
        if (n < 2) return;
        int start = _data.Length - n;
        double step = w / (Capacity - 1), x0 = w - (n - 1) * step;
        Point Pt(int i) => new(x0 + i * step, h - 1 - Math.Clamp(_data[start + i] / _max, 0, 1) * (h - 2));

        var area = new StreamGeometry();
        using (var c = area.Open())
        {
            c.BeginFigure(new Point(x0, h), true);
            for (int i = 0; i < n; i++) c.LineTo(Pt(i));
            c.LineTo(new Point(x0 + (n - 1) * step, h));
            c.EndFigure(true);
        }
        var line = new StreamGeometry();
        using (var c = line.Open())
        {
            c.BeginFigure(Pt(0), false);
            for (int i = 1; i < n; i++) c.LineTo(Pt(i));
            c.EndFigure(false);
        }
        if (_fill != null) ctx.DrawGeometry(_fill, null, area);
        ctx.DrawGeometry(null, _pen, line);
    }
}

/// <summary>One of the six cards on the Overview page.</summary>
public sealed class MetricCard : Border
{
    protected override Type StyleKeyOverride => typeof(Border); // pick up the Border.card style
    readonly Ellipse _dot = new() { Width = 8, Height = 8, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
    readonly TextBlock _title = new() { Foreground = Palette.Sub, FontWeight = FontWeight.SemiBold, LetterSpacing = 1, TextTrimming = TextTrimming.CharacterEllipsis };
    readonly TextBlock _badgeText = new() { FontSize = 11, FontWeight = FontWeight.Bold, Foreground = new SolidColorBrush(Color.Parse("#0E0D0C")) };
    readonly Border _badge;
    readonly TextBlock _value = new() { FontSize = 30, FontWeight = FontWeight.SemiBold, Margin = new Thickness(0, 4, 0, 0), Text = "–" };
    readonly TextBlock _sub = new() { Foreground = Palette.Sub, TextWrapping = TextWrapping.Wrap, LineHeight = 19 };
    readonly Sparkline _graph = new() { MinHeight = 36, Margin = new Thickness(0, 10, 0, 0) };

    public MetricCard()
    {
        Classes.Add("card");
        Margin = new Thickness(6);
        Padding = new Thickness(16, 14);
        _badge = new Border { CornerRadius = new CornerRadius(4), Padding = new Thickness(6, 1), IsVisible = false, VerticalAlignment = VerticalAlignment.Center, Child = _badgeText };
        var head = new DockPanel();
        DockPanel.SetDock(_badge, Dock.Right);
        head.Children.Add(_dot);
        head.Children.Add(_badge);
        head.Children.Add(_title);
        var grid = new Grid { RowDefinitions = RowDefinitions.Parse("Auto,Auto,Auto,*") };
        Grid.SetRow(_value, 1);
        Grid.SetRow(_sub, 2);
        Grid.SetRow(_graph, 3);
        grid.Children.Add(head);
        grid.Children.Add(_value);
        grid.Children.Add(_sub);
        grid.Children.Add(_graph);
        Child = grid;
    }

    public void Setup(string title, IBrush accent)
    {
        _title.Text = title;
        _dot.Fill = accent;
        if (accent is ISolidColorBrush s) _graph.SetStroke(s.Color);
    }

    public void SetTitle(string t) => _title.Text = t;

    public void Update(string value, string sub, double[] history, double max, string? badge = null, IBrush? badgeBrush = null)
    {
        if (_value.Text != value) _value.Text = value;
        if (_sub.Text != sub) _sub.Text = sub;
        _graph.SetData(history, max);
        _badge.IsVisible = badge != null;
        if (badge != null)
        {
            _badgeText.Text = badge;
            _badge.Background = badgeBrush ?? Palette.Amber;
        }
    }
}

/// <summary>Simple modal message boxes (Avalonia has none built in).</summary>
public static class Dialog
{
    public static Task<bool> Confirm(Window owner, string title, string message, string? ok = null, bool danger = false, string? cancel = null) =>
        Show(owner, title, message, ok ?? L.T("OK"), cancel ?? L.T("Cancel"), danger);

    public static async Task Info(Window owner, string title, string message) =>
        await Show(owner, title, message, L.T("OK"), null, false);

    static async Task<bool> Show(Window owner, string title, string message, string ok, string? cancel, bool danger)
    {
        bool result = false;
        var w = new Window
        {
            Title = title,
            Width = 460,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false,
            Background = new SolidColorBrush(Color.Parse("#0E0D0C")),
            Icon = owner.Icon,
        };
        var okBtn = new Button { Content = ok, MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center };
        okBtn.Classes.Add(danger ? "danger" : "accent");
        okBtn.Click += (_, _) => { result = true; w.Close(); };
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        if (cancel != null)
        {
            var c = new Button { Content = cancel, MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center };
            c.Click += (_, _) => w.Close();
            buttons.Children.Add(c);
        }
        buttons.Children.Add(okBtn);
        w.Content = new StackPanel
        {
            Margin = new Thickness(22, 20),
            Children =
            {
                new TextBlock { Text = title, FontFamily = (FontFamily)Application.Current!.FindResource("TitleFont")!, FontSize = 20, Margin = new Thickness(0, 0, 0, 10) },
                new SelectableTextBlock { Text = message, TextWrapping = TextWrapping.Wrap, LineHeight = 20 },
                buttons,
            },
        };
        await w.ShowDialog(owner);
        return result;
    }
}

/// <summary>"A new version is available" prompt with download progress.</summary>
public static class UpdatePrompt
{
    public enum Choice { Later, Skip, Installed }

    public static async Task<Choice> Show(Window owner, UpdateInfo info)
    {
        var choice = Choice.Later;
        var w = new Window
        {
            Title = L.T("Update available"),
            Width = 520,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Background = new SolidColorBrush(Color.Parse("#0E0D0C")),
            Icon = owner.Icon,
        };
        var status = new TextBlock { Foreground = Palette.Sub, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 10, 0, 0) };
        var bar = new ProgressBar { Minimum = 0, Maximum = 1, Height = 6, IsVisible = false, Margin = new Thickness(0, 10, 0, 0) };
        var update = new Button { Content = L.T("Update now") };
        update.Classes.Add("accent");
        var later = new Button { Content = L.T("Later") };
        var skip = new Button { Content = L.T("Skip this version") };
        later.Click += (_, _) => w.Close();
        skip.Click += (_, _) => { choice = Choice.Skip; w.Close(); };
        update.Click += async (_, _) =>
        {
            update.IsEnabled = later.IsEnabled = skip.IsEnabled = false;
            bar.IsVisible = true;
            status.Text = L.T("Downloading…");
            var err = await Updater.InstallAsync(info, new Progress<double>(p => { bar.Value = p; status.Text = L.T("Downloading…") + $" {p * 100:0}%"; }));
            if (err == null)
            {
                status.Text = L.T("Installed. Restarting Pulse…");
                choice = Choice.Installed;
                await Task.Delay(600);
                w.Close();
            }
            else
            {
                status.Text = err;
                later.IsEnabled = true;
                update.Content = L.T("Open download page");
                update.IsEnabled = true;
                update.Click += (_, _) => Shell.Start(OperatingSystem.IsWindows() ? info.PageUrl : "xdg-open", OperatingSystem.IsWindows() ? "" : info.PageUrl);
            }
        };
        var notes = info.Notes.Trim();
        w.Content = new StackPanel
        {
            Margin = new Thickness(22, 20),
            Children =
            {
                new TextBlock { Text = L.F($"Pulse {info.Version} is available"), FontFamily = (FontFamily)Application.Current!.FindResource("TitleFont")!, FontSize = 21 },
                new TextBlock { Text = L.F($"You have {Updater.Current}. Updating takes a few seconds and Pulse restarts by itself."), Foreground = Palette.Sub, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 6, 0, 12) },
                new TextBlock { Text = L.T("WHAT'S NEW"), Classes = { "cardtitle" } },
                new Border
                {
                    Classes = { "card" }, MaxHeight = 260, Padding = new Thickness(12),
                    Child = new ScrollViewer { Content = new SelectableTextBlock { Text = notes.Length > 0 ? notes : L.T("No notes for this release."), TextWrapping = TextWrapping.Wrap, LineHeight = 20 } },
                },
                bar,
                status,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0), Children = { skip, later, update } },
            },
        };
        await w.ShowDialog(owner);
        return choice;
    }
}
