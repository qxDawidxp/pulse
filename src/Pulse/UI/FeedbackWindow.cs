using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Pulse.UI;

/// <summary>Small "Feedback & ideas" form. Sends to the Pulse community server (Cloudflare); nothing else is attached.</summary>
public static class FeedbackWindow
{
    public static async Task Show(Window owner, string os, string installId)
    {
        var w = new Window
        {
            Title = L.T("Feedback & ideas"), Width = 480, SizeToContent = SizeToContent.Height, CanResize = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
            Background = new SolidColorBrush(Color.Parse("#0E0D0C")), Icon = owner.Icon,
        };
        var kind = new ComboBox { Width = 200 };
        kind.Items.Add(new ComboBoxItem { Content = L.T("An idea"), Tag = "idea" });
        kind.Items.Add(new ComboBoxItem { Content = L.T("Something's broken"), Tag = "bug" });
        kind.Items.Add(new ComboBoxItem { Content = L.T("Something else"), Tag = "other" });
        kind.SelectedIndex = 0;
        var text = new TextBox
        {
            AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 150, MaxLength = 2000,
            Watermark = L.T("What would make Pulse better? What went wrong?"),
        };
        var contact = new TextBox { MaxLength = 120, Watermark = L.T("Discord name or email (optional, only if you want a reply)") };
        var status = new TextBlock { Classes = { "sub" }, TextWrapping = TextWrapping.Wrap, FontSize = 12.5 };
        var send = new Button { Content = L.T("Send"), MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center, Classes = { "accent" } };
        var cancel = new Button { Content = L.T("Cancel"), MinWidth = 90, HorizontalContentAlignment = HorizontalAlignment.Center };
        cancel.Click += (_, _) => w.Close();
        send.Click += async (_, _) =>
        {
            var t = text.Text?.Trim() ?? "";
            if (t.Length < 3) { status.Text = L.T("Write a few words first."); status.Foreground = Palette.Amber; return; }
            send.IsEnabled = false;
            status.Text = L.T("Sending…");
            status.Foreground = Palette.Sub;
            var err = await Community.FeedbackAsync((kind.SelectedItem as ComboBoxItem)?.Tag as string ?? "other", t, contact.Text?.Trim() ?? "",
                os, Updater.Current.ToString(), installId);
            if (err == null)
            {
                status.Text = L.T("Thanks! Your message was sent.");
                status.Foreground = Palette.Green;
                text.Text = "";
                await Task.Delay(1200);
                w.Close();
                return;
            }
            send.IsEnabled = true;
            status.Text = err;
            status.Foreground = Palette.Amber;
        };
        w.Content = new StackPanel
        {
            Margin = new Thickness(22, 20),
            Spacing = 10,
            Children =
            {
                new TextBlock { Text = L.T("Feedback & ideas"), FontFamily = (FontFamily)Application.Current!.FindResource("TitleFont")!, FontSize = 20 },
                new TextBlock
                {
                    Text = L.T("Tell the Pulse developer what you'd like added or what isn't working. Only what you type here is sent, plus your Pulse version and Windows/Linux version."),
                    TextWrapping = TextWrapping.Wrap, Classes = { "sub" }, FontSize = 13,
                },
                kind, text, contact, status,
                new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right, Children = { cancel, send } },
            },
        };
        await w.ShowDialog(owner);
    }
}
