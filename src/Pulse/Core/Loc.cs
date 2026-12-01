using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace Pulse;

/// <summary>
/// Translations. The English text itself is the key, so code reads naturally:
///   L.T("Overview")                    plain text
///   L.F($"Only {free} free ({pct}%)")  interpolated text: looked up as "Only {0} free ({1}%)"
/// Missing translations fall back to English. Files: Assets/Lang/&lt;code&gt;.json, { "English": "Translated" }.
/// </summary>
public static class L
{
    public static readonly (string Code, string Name)[] Languages =
    {
        ("en", "English"), ("pl", "Polski"), ("es", "Español"), ("fr", "Français"),
    };

    static Dictionary<string, string> _map = new();
    public static string Code { get; private set; } = "en";

    /// <summary>Loads a language ("auto" = the system's language if Pulse has it).</summary>
    public static void Load(string? setting)
    {
        string code = string.IsNullOrEmpty(setting) || setting == "auto" ? SystemLanguage() : setting;
        if (!Languages.Any(l => l.Code == code)) code = "en";
        Code = code;
        _map = new Dictionary<string, string>();
        if (code == "en") return;
        try
        {
            using var s = typeof(L).Assembly.GetManifestResourceStream($"lang/{code}.json");
            if (s == null) return;
            using var doc = JsonDocument.Parse(s);
            foreach (var p in doc.RootElement.EnumerateObject())
                if (p.Value.ValueKind == JsonValueKind.String) _map[p.Name] = p.Value.GetString()!;
        }
        catch (Exception ex) { Log.Error(ex); }
    }

    public static string T(string en) => _map.TryGetValue(en, out var t) ? t : en;

    public static bool Has(string en) => _map.ContainsKey(en);

    public static string F(Handler h)
    {
        var template = h.Template;
        var fmt = _map.TryGetValue(template, out var t) ? t : template;
        try { return string.Format(CultureInfo.InvariantCulture, fmt, h.Args); }
        catch { return string.Format(CultureInfo.InvariantCulture, template, h.Args); }
    }

    /// <summary>Turns $"text {value} more" into the template "text {0} more" plus the formatted values.</summary>
    [InterpolatedStringHandler]
    public ref struct Handler
    {
        readonly StringBuilder _sb;
        readonly List<object?> _args;

        public Handler(int literalLength, int formattedCount)
        {
            _sb = new StringBuilder(literalLength + formattedCount * 4);
            _args = new List<object?>(formattedCount);
        }

        public void AppendLiteral(string s) => _sb.Append(s.Replace("{", "{{").Replace("}", "}}"));

        public void AppendFormatted<T>(T value) => AppendFormatted(value, null);

        public void AppendFormatted<T>(T value, string? format)
        {
            _sb.Append('{').Append(_args.Count).Append('}');
            _args.Add(value is IFormattable f ? f.ToString(format, CultureInfo.InvariantCulture) : value?.ToString());
        }

        public void AppendFormatted<T>(T value, int alignment, string? format = null)
        {
            _sb.Append('{').Append(_args.Count).Append('}');
            var s = value is IFormattable f ? f.ToString(format, CultureInfo.InvariantCulture) : value?.ToString() ?? "";
            _args.Add(alignment >= 0 ? s.PadLeft(alignment) : s.PadRight(-alignment));
        }

        public string Template => _sb.ToString();
        public object?[] Args => _args.ToArray();
    }

    [DllImport("kernel32.dll")] static extern ushort GetUserDefaultUILanguage();

    static string SystemLanguage()
    {
        try
        {
            if (OperatingSystem.IsWindows())
                return (GetUserDefaultUILanguage() & 0x3FF) switch { 0x15 => "pl", 0x0A => "es", 0x0C => "fr", _ => "en" };
            var lang = Environment.GetEnvironmentVariable("LC_ALL") ?? Environment.GetEnvironmentVariable("LC_MESSAGES") ?? Environment.GetEnvironmentVariable("LANG") ?? "";
            return lang.Length >= 2 ? lang[..2].ToLowerInvariant() : "en";
        }
        catch { return "en"; }
    }
}
