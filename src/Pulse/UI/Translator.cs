using Avalonia.Controls;
using Avalonia.LogicalTree;
using Avalonia.Markup.Xaml;

namespace Pulse.UI;

/// <summary>
/// Translates the fixed English text written in the .axaml files (labels, buttons, tooltips, watermarks)
/// once, right after the window is built. Text set from code is translated where it's set (L.T / L.F).
/// </summary>
public static class Translator
{
    public static void Apply(Control root)
    {
        if (L.Code == "en") return;
        One(root);
        foreach (var c in root.GetLogicalDescendants().OfType<Control>()) One(c);
    }

    static string? Tr(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        string stem = s, suffix = "";
        if (s.EndsWith(" ▾") || s.EndsWith(" ▴")) { stem = s[..^2]; suffix = s[^2..]; }
        return L.Has(stem) ? L.T(stem) + suffix : null;
    }

    static void One(Control c)
    {
        switch (c)
        {
            case TextBlock tb when tb.Inlines is not { Count: > 0 }:
                if (Tr(tb.Text) is { } t1) tb.Text = t1;
                break;
            case MenuItem mi:
                if (mi.Header is string h && Tr(h) is { } t2) mi.Header = t2;
                break;
            case ContentControl cc when cc.Content is string s:
                if (Tr(s) is { } t3) cc.Content = t3;
                break;
            case TextBox box:
                if (Tr(box.Watermark) is { } t4) box.Watermark = t4;
                break;
            case ComboBox combo:
                if (Tr(combo.PlaceholderText) is { } t5) combo.PlaceholderText = t5;
                break;
        }
        if (ToolTip.GetTip(c) is string tip && Tr(tip) is { } tt) ToolTip.SetTip(c, tt);
    }
}

/// <summary>{ui:Tr 'Text'} in XAML templates, for text that's created after the window (list items).</summary>
public sealed class TrExtension : MarkupExtension
{
    public TrExtension() { }
    public TrExtension(string text) => Text = text;
    public string Text { get; set; } = "";
    public override object ProvideValue(IServiceProvider serviceProvider) => L.T(Text);
}
