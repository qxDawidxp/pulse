using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Pulse.UI;

/// <summary>A stacked bar of where all the RAM goes, with a legend that explains each part.</summary>
public sealed class RamStrip : StackPanel
{
    static readonly IBrush Free = new SolidColorBrush(Color.Parse("#2A2622"));

    readonly Grid _bar = new() { Height = 12, ClipToBounds = true };
    readonly TextBlock _title = new() { FontWeight = FontWeight.SemiBold, FontSize = 13.5 };
    readonly WrapPanel _legend = new() { ItemSpacing = 16, LineSpacing = 4 };
    readonly (Border seg, TextBlock text)[] _parts;

    public RamStrip()
    {
        Spacing = 6;
        var bg = new Border { CornerRadius = new CornerRadius(4), ClipToBounds = true, Background = Free, Child = _bar };
        var defs = new (IBrush brush, string tip)[]
        {
            (Palette.Violet, L.T("Memory that belongs to one app. This is what the Memory column shows.")),
            (Palette.Steel, L.T("Windows' own background processes, like Memory Compression, the antivirus and services. Shown in the list when 'Show system processes' is ticked.")),
            (Palette.Bone, L.T("Memory no single process owns: program code and buffers shared between processes (browsers, Discord and Spotify use a lot), memory the graphics driver locks for the GPU, and the tables Windows uses to keep track of memory. Pulse works it out as what's left once everything else is counted, so the total is always exact.")),
            (Palette.Amber, L.T("The core of the operating system and your hardware drivers (graphics, network, mouse and RGB software). It can't be closed. Much more than 1 GB usually means a driver is using a lot.")),
            (Free, L.T("Ready for anything that needs it. Part of it holds recently used files so they open faster, and that part is handed over instantly.")),
        };
        _parts = new (Border, TextBlock)[defs.Length];
        for (int i = 0; i < defs.Length; i++)
        {
            _bar.ColumnDefinitions.Add(new ColumnDefinition(0, GridUnitType.Star));
            var seg = new Border { Background = defs[i].brush };
            ToolTip.SetTip(seg, defs[i].tip);
            Grid.SetColumn(seg, i);
            _bar.Children.Add(seg);
            var dot = new Border { Width = 10, Height = 10, CornerRadius = new CornerRadius(5), Background = defs[i].brush, VerticalAlignment = VerticalAlignment.Center };
            var t = new TextBlock { FontSize = 13, VerticalAlignment = VerticalAlignment.Center };
            var item = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { dot, t }, Background = Brushes.Transparent };
            ToolTip.SetTip(item, defs[i].tip);
            _legend.Children.Add(item);
            _parts[i] = (seg, t);
        }
        Children.Add(_title);
        Children.Add(bg);
        Children.Add(_legend);
    }

    public void Update(RamBreakdown b)
    {
        _title.Text = L.F($"Where your {Fmt.Bytes(b.Total)} of RAM goes: {Fmt.Bytes(b.Used)} in use");
        long[] v = { b.Apps, b.SystemProcs, b.Shared, b.Kernel, b.Available };
        string[] names =
        {
            L.T("Your apps"), OperatingSystem.IsWindows() ? L.T("Windows processes") : L.T("System processes"),
            L.T("Shared and other"), L.T("Kernel and drivers"), L.T("Free or cached"),
        };
        for (int i = 0; i < v.Length; i++)
        {
            _bar.ColumnDefinitions[i].Width = new GridLength(Math.Max(0, v[i]), GridUnitType.Star);
            _parts[i].text.Text = $"{names[i]} {Fmt.Bytes(v[i])}";
        }
    }
}
