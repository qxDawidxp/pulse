using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace PCPulse;

public partial class MetricCard : UserControl
{
    public MetricCard() => InitializeComponent();

    public void Setup(string title, SolidColorBrush accent)
    {
        TitleText.Text = title;
        Dot.Fill = accent;
        Graph.SetStroke(accent);
    }

    public void SetTitle(string title) => TitleText.Text = title;

    public void Update(string value, string sub, IEnumerable<double> history, double max, string? badge = null, Brush? badgeBrush = null)
    {
        ValueText.Text = value;
        SubText.Text = sub;
        Graph.SetData(history, max);
        if (badge != null)
        {
            Badge.Visibility = Visibility.Visible;
            BadgeText.Text = badge;
            Badge.Background = badgeBrush ?? Theme.Amber;
        }
        else
        {
            Badge.Visibility = Visibility.Collapsed;
        }
    }
}
