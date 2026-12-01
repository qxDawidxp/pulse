using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace Pulse.UI;

/// <summary>Small always-on-top bar: CPU, RAM, GPU, GPU temperature and ping. Drag to move, right-click to close.</summary>
public sealed class OverlayWindow : Window
{
    readonly TextBlock _cpu = V(Palette.Bone), _ram = V(Palette.Violet), _gpu = V(Palette.Green), _temp = V(Palette.Green), _ping = V(Palette.White);

    static TextBlock V(IBrush b) => new() { Foreground = b, Margin = new Thickness(0, 0, 14, 0), Text = "–" };
    static TextBlock L(string t) => new() { Text = t, Foreground = Palette.Sub };

    public OverlayWindow()
    {
        Title = "Pulse overlay";
        SystemDecorations = SystemDecorations.None;
        Topmost = true;
        ShowInTaskbar = false;
        ShowActivated = false;
        CanResize = false;
        SizeToContent = SizeToContent.WidthAndHeight;
        Background = Brushes.Transparent;
        TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
        FontFamily = new FontFamily("Cascadia Mono, Consolas, DejaVu Sans Mono, monospace");
        FontSize = 13;
        Content = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#E6050505")),
            BorderBrush = new SolidColorBrush(Color.Parse("#553A332C")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(12, 6),
            Cursor = new Cursor(StandardCursorType.SizeAll),
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Children = { L("CPU "), _cpu, L("RAM "), _ram, L("GPU "), _gpu, _temp, L("PING "), _ping },
            },
        };
        ToolTip.SetTip(this, Pulse.L.T("Drag to move · right-click to close"));
        PointerPressed += (_, e) =>
        {
            var pt = e.GetCurrentPoint(this);
            if (pt.Properties.IsLeftButtonPressed) BeginMoveDrag(e);
            else if (pt.Properties.IsRightButtonPressed) Close();
        };
    }

    public void Update(Snapshot s)
    {
        _cpu.Text = $"{s.Cpu,3:0}%";
        _ram.Text = $"{s.RamUsedPct,3:0}%";
        _ram.Foreground = s.RamUsedPct >= 85 ? Palette.Red : s.RamUsedPct >= 75 ? Palette.Amber : Palette.Violet;
        _gpu.Text = $"{s.Gpu,3:0}%";
        double? t = s.Nv != null ? s.Nv.TempC : s.CpuTempC;
        _temp.IsVisible = t != null;
        if (t is double tc)
        {
            _temp.Text = $"{tc:0}°C";
            _temp.Foreground = tc >= 83 ? Palette.Red : tc >= 75 ? Palette.Amber : Palette.Green;
        }
        _ping.Text = s.Ping.Count == 0 ? "…" : s.Ping.Last < 0 ? "lost" : $"{s.Ping.Last:0}ms";
        _ping.Foreground = s.Ping.Last < 0 || s.Ping.Last >= 120 ? Palette.Red : s.Ping.Last >= 70 ? Palette.Amber : Palette.White;
    }
}
