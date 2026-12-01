#:property PublishAot=false
#:property JsonSerializerIsReflectionEnabledByDefault=true
// Translation checker for Pulse.
//   dotnet run tools/langcheck.cs -- src/Pulse            -> checks every Assets/Lang/*.json
//   dotnet run tools/langcheck.cs -- src/Pulse --dump     -> prints every translatable English text
// Finds L.T("…"), L.F($"…") (holes become {0}, {1} … exactly like the app), the process guide,
// Game Boost notes and the fixed text in .axaml files. Exits 1 if anything is missing or broken.
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

var root = args.FirstOrDefault(a => !a.StartsWith("--")) ?? "src/Pulse";
bool dump = args.Contains("--dump");
var keys = new SortedSet<string>(StringComparer.Ordinal);

foreach (var file in Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories))
{
    if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") || file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}")) continue;
    var src = File.ReadAllText(file);
    for (int i = 0; (i = src.IndexOf("L.T(\"", i, StringComparison.Ordinal)) >= 0;)
    {
        i += 5;
        keys.Add(ReadPlain(src, ref i));
    }
    for (int i = 0; (i = src.IndexOf("L.F($\"", i, StringComparison.Ordinal)) >= 0;)
    {
        i += 6;
        keys.Add(ReadInterpolated(src, ref i));
    }
    // process guide entries and Lookup() results: ("text", E|C|S)
    foreach (Match m in Regex.Matches(src, @"\(""((?:[^""\\]|\\.)*)"",\s*(?:E|C|S|Knowledge\.Safety\.\w+)\)"))
        keys.Add(Unescape(m.Groups[1].Value));
    // Game Boost notes: ["exe"] = "text",
    if (file.EndsWith("MainWindow.Pages.cs"))
        foreach (Match m in Regex.Matches(src, @"\[""[^""]+""\]\s*=\s*""((?:[^""\\]|\\.)*)"","))
            keys.Add(Unescape(m.Groups[1].Value));
}
// values only known at run time
foreach (var k in new[] { "High", "AboveNormal", "Normal", "BelowNormal", "Idle", "RealTime", "Connected", "Listening", "Connecting", "Closing", "Waiting", "Closed" })
    keys.Add(k);

foreach (var file in Directory.EnumerateFiles(root, "*.axaml", SearchOption.AllDirectories))
{
    var src = File.ReadAllText(file);
    foreach (Match m in Regex.Matches(src, @"\b(?:Text|Content|Watermark|ToolTip\.Tip|PlaceholderText|Header)=""([^""{][^""]*)"""))
    {
        var v = System.Net.WebUtility.HtmlDecode(m.Groups[1].Value);
        if (v.EndsWith(" ▾") || v.EndsWith(" ▴")) v = v[..^2];
        if (!Regex.IsMatch(v, @"\p{L}{2,}") || v is "PULSE" or "Pulse") continue;
        keys.Add(v);
    }
    foreach (Match m in Regex.Matches(src, @"\{ui:Tr ([^}]+)\}")) keys.Add(m.Groups[1].Value.Trim('\''));
}
keys.RemoveWhere(k => string.IsNullOrWhiteSpace(k) || !Regex.IsMatch(k, @"\p{L}"));

if (dump)
{
    var json = JsonSerializer.Serialize(keys, new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
    int o = Array.IndexOf(args, "--out");
    if (o >= 0 && o + 1 < args.Length) File.WriteAllText(args[o + 1], json, new UTF8Encoding(false));
    else { Console.OutputEncoding = Encoding.UTF8; Console.WriteLine(json); }
    return 0;
}

int problems = 0;
foreach (var langFile in Directory.EnumerateFiles(Path.Combine(root, "Assets", "Lang"), "*.json").OrderBy(f => f))
{
    var map = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(langFile))!;
    var missing = keys.Where(k => !map.ContainsKey(k)).ToList();
    var unused = map.Keys.Where(k => !keys.Contains(k)).ToList();
    var badHoles = map.Where(kv => keys.Contains(kv.Key) && !Holes(kv.Key).SetEquals(Holes(kv.Value))).Select(kv => kv.Key).ToList();
    var badBraces = map.Where(kv => !BracesOk(kv.Value)).Select(kv => kv.Key).ToList();
    Console.WriteLine($"{Path.GetFileName(langFile)}: {map.Count} entries, {keys.Count} needed, {missing.Count} missing, {unused.Count} unused, {badHoles.Count} placeholder mismatches, {badBraces.Count} brace errors");
    foreach (var k in missing.Take(400)) Console.WriteLine("  MISSING: " + k.Replace("\n", "\\n"));
    foreach (var k in badHoles) Console.WriteLine("  PLACEHOLDERS: " + k.Replace("\n", "\\n"));
    foreach (var k in badBraces) Console.WriteLine("  BRACES: " + k.Replace("\n", "\\n"));
    foreach (var k in unused.Take(50)) Console.WriteLine("  unused: " + k.Replace("\n", "\\n"));
    problems += missing.Count + badHoles.Count + badBraces.Count;
}
Console.WriteLine(problems == 0 ? "ALL TRANSLATIONS COMPLETE" : $"{problems} problem(s)");
return problems == 0 ? 0 : 1;

static HashSet<string> Holes(string s) => Regex.Matches(s, @"(?<!\{)\{(\d+)\}(?!\})").Select(m => m.Groups[1].Value).ToHashSet();

static bool BracesOk(string s)
{
    // every single { must start a {n} placeholder; literal braces must be doubled
    var stripped = Regex.Replace(s, @"\{\d+\}", "").Replace("{{", "").Replace("}}", "");
    return !stripped.Contains('{') && !stripped.Contains('}');
}

static string Unescape(string s) => s.Replace("\\\"", "\"").Replace("\\n", "\n").Replace("\\t", "\t").Replace("\\\\", "\\");

static string ReadPlain(string src, ref int i)
{
    var sb = new StringBuilder();
    while (i < src.Length && src[i] != '"')
    {
        if (src[i] == '\\' && i + 1 < src.Length) { sb.Append(Esc(src[i + 1])); i += 2; continue; }
        sb.Append(src[i++]);
    }
    i++;
    return sb.ToString();
}

static string ReadInterpolated(string src, ref int i)
{
    var sb = new StringBuilder();
    int hole = 0;
    while (i < src.Length && src[i] != '"')
    {
        char c = src[i];
        if (c == '\\' && i + 1 < src.Length) { sb.Append(Esc(src[i + 1])); i += 2; continue; }
        if (c == '{' && i + 1 < src.Length && src[i + 1] == '{') { sb.Append("{{"); i += 2; continue; }
        if (c == '}' && i + 1 < src.Length && src[i + 1] == '}') { sb.Append("}}"); i += 2; continue; }
        if (c == '{') { i++; SkipHole(src, ref i); sb.Append('{').Append(hole++).Append('}'); continue; }
        sb.Append(c);
        i++;
    }
    i++;
    return sb.ToString();
}

// Skips an interpolation hole up to its closing brace, stepping over nested strings, chars and brackets.
static void SkipHole(string src, ref int i)
{
    int depth = 0;
    while (i < src.Length)
    {
        char c = src[i];
        if (c == '"' ) { i++; while (i < src.Length && src[i] != '"') i += src[i] == '\\' ? 2 : 1; i++; continue; }
        if (c == '$' && i + 1 < src.Length && src[i + 1] == '"') { i += 2; ReadInterpolated(src, ref i); continue; }
        if (c == '\'') { i++; while (i < src.Length && src[i] != '\'') i += src[i] == '\\' ? 2 : 1; i++; continue; }
        if (c is '(' or '[' or '{') depth++;
        else if (c is ')' or ']') depth--;
        else if (c == '}') { if (depth == 0) { i++; return; } depth--; }
        i++;
    }
}

static string Esc(char c) => c switch { 'n' => "\n", 't' => "\t", '"' => "\"", '\\' => "\\", '\'' => "'", _ => c.ToString() };
