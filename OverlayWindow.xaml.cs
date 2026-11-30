using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace PCPulse;

public partial class OverlayWindow : Window
{
    public OverlayWindow()
    {
        InitializeComponent();
        MouseLeftButtonDown += (_, e) => { if (e.ButtonState == MouseButtonState.Pressed) DragMove(); };
        MouseRightButtonUp += (_, _) => Close();
    }

    public void Update(Snapshot s)
    {
        Cpu.Text = $"{s.Cpu,3:0}%";
        Ram.Text = $"{s.RamUsedPct,3:0}%";
        Ram.Foreground = s.RamUsedPct >= 85 ? Theme.Red : s.RamUsedPct >= 75 ? Theme.Amber : Theme.Purple;
        Gpu.Text = $"{s.Gpu,3:0}%";
        if (s.Nv != null)
        {
            Temp.Text = $"{s.Nv.TempC}°C";
            Temp.Foreground = s.Nv.TempC >= 83 ? Theme.Red : s.Nv.TempC >= 75 ? Theme.Amber : Theme.Green;
            Temp.Visibility = Visibility.Visible;
        }
        else
        {
            Temp.Visibility = Visibility.Collapsed;
        }
        Ping.Text = s.Ping.Count == 0 ? "…" : s.Ping.Last < 0 ? "lost" : $"{s.Ping.Last:0}ms";
        Ping.Foreground = s.Ping.Last < 0 || s.Ping.Last >= 120 ? Theme.Red : s.Ping.Last >= 70 ? Theme.Amber : Theme.Pink;
    }
}
