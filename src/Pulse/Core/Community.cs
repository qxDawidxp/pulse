using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Pulse;

/// <summary>One anonymous game-session summary. This is everything that is ever sent.</summary>
public sealed class SessionReport
{
    [JsonPropertyName("install_id")] public string InstallId { get; set; } = "";
    [JsonPropertyName("os")] public string Os { get; set; } = "";
    [JsonPropertyName("cpu")] public string Cpu { get; set; } = "";
    [JsonPropertyName("gpu")] public string Gpu { get; set; } = "";
    [JsonPropertyName("ram_gb")] public int RamGb { get; set; }
    [JsonPropertyName("vram_gb")] public int VramGb { get; set; }
    [JsonPropertyName("game")] public string Game { get; set; } = "";
    [JsonPropertyName("game_name")] public string GameName { get; set; } = "";
    [JsonPropertyName("minutes")] public int Minutes { get; set; }
    [JsonPropertyName("cpu_avg")] public double CpuAvg { get; set; }
    [JsonPropertyName("gpu_avg")] public double GpuAvg { get; set; }
    [JsonPropertyName("ram_peak")] public double RamPeak { get; set; }
    [JsonPropertyName("swap_avg")] public double SwapAvg { get; set; }
    [JsonPropertyName("ping_avg")] public double PingAvg { get; set; }
    [JsonPropertyName("verdict")] public string Verdict { get; set; } = "smooth";
    [JsonPropertyName("app_version")] public string AppVersion { get; set; } = "";

    /// <summary>Human-readable preview shown in Settings before anything is sent.</summary>
    public string Preview()
    {
        string result = Community.VerdictText(Verdict);
        return L.F($"System: {Os}") + "\n" + $"CPU: {Cpu}\nGPU: {Gpu} ({VramGb} GB)\nRAM: {RamGb} GB\n" +
               L.F($"Game: {GameName} ({Game}), {Minutes} min") + "\n" +
               L.F($"Average CPU {CpuAvg:0}%, GPU {GpuAvg:0}%, peak RAM {RamPeak:0}%, swapping {SwapAvg:0}/s, ping {PingAvg:0} ms") + "\n" +
               L.F($"Result: {result}") + "\n" + L.F($"Random install number: {InstallId}");
    }
}

public sealed record HardwareInfo(string Os, string Cpu, string Gpu, int RamGb, int VramGb);

public sealed class CommunityGroup
{
    public int Pcs, SmoothPct;
    public string? TopIssue;
}

public sealed class CommunityStats
{
    public CommunityGroup? SameGpu, SameRam, Everyone;
    /// <summary>Different PCs that have reported this game (null on older servers).</summary>
    public int? ReportedPcs;
    /// <summary>PCs needed before any stats are shown, so nobody can be singled out.</summary>
    public int MinGroup = 3;
}

/// <summary>Client for the opt-in community stats server (server/ in the repo, runs on Cloudflare).</summary>
public static class Community
{
    public const string Endpoint = "https://pulse-community.pulse-community.workers.dev";

    static HttpClient Http()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(15) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("Pulse/" + Updater.Current);
        return h;
    }

    public static string VerdictText(string v) => v switch
    {
        "smooth" => L.T("ran smoothly"),
        "ram" => L.T("RAM was the bottleneck"),
        "cpu" => L.T("CPU was the bottleneck"),
        "gpu" => L.T("graphics card was the bottleneck"),
        "thermal" => L.T("PC was overheating"),
        "network" => L.T("internet connection was the problem"),
        _ => v,
    };

    public static string IssueWord(string v) => v switch
    {
        "ram" => L.T("running out of RAM"),
        "cpu" => L.T("CPU maxed out"),
        "gpu" => L.T("graphics card maxed out"),
        "thermal" => L.T("overheating"),
        "network" => L.T("unstable internet"),
        _ => v,
    };

    public static async Task<bool> SendAsync(SessionReport r)
    {
        try
        {
            using var http = Http();
            var body = new StringContent(JsonSerializer.Serialize(r, SettingsJson.Default.SessionReport), Encoding.UTF8, "application/json");
            using var resp = await http.PostAsync(Endpoint + "/v1/report", body);
            // 4xx means the server will never accept this report, so don't keep retrying it.
            return resp.IsSuccessStatusCode || (int)resp.StatusCode is >= 400 and < 500;
        }
        catch
        {
            return false;
        }
    }

    public static async Task<CommunityStats?> StatsAsync(string game, string gpu, int ramGb)
    {
        try
        {
            using var http = Http();
            var url = $"{Endpoint}/v1/stats?game={Uri.EscapeDataString(game)}&gpu={Uri.EscapeDataString(gpu)}&ram={ramGb}";
            using var doc = JsonDocument.Parse(await http.GetStringAsync(url));
            CommunityGroup? G(string name)
            {
                if (!doc.RootElement.TryGetProperty(name, out var e) || e.ValueKind != JsonValueKind.Object) return null;
                return new CommunityGroup
                {
                    Pcs = e.TryGetProperty("pcs", out var p) ? p.GetInt32() : 0,
                    SmoothPct = e.TryGetProperty("smooth_pct", out var s) && s.ValueKind == JsonValueKind.Number ? (int)s.GetDouble() : 0,
                    TopIssue = e.TryGetProperty("top_issue", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null,
                };
            }
            return new CommunityStats
            {
                SameGpu = G("same_gpu"), SameRam = G("same_ram"), Everyone = G("everyone"),
                ReportedPcs = doc.RootElement.TryGetProperty("reported_pcs", out var rp) && rp.ValueKind == JsonValueKind.Number ? rp.GetInt32() : null,
                MinGroup = doc.RootElement.TryGetProperty("min_group", out var mg) && mg.ValueKind == JsonValueKind.Number ? mg.GetInt32() : 3,
            };
        }
        catch
        {
            return null;
        }
    }

    /// <summary>Sends feedback or an idea from the Feedback button. Returns null on success, else the problem.</summary>
    public static async Task<string?> FeedbackAsync(string kind, string text, string contact, string os, string version, string installId)
    {
        try
        {
            using var http = Http();
            static string J(string s) => JsonEncodedText.Encode(s).ToString();
            var json = $"{{\"kind\":\"{J(kind)}\",\"text\":\"{J(text)}\",\"contact\":\"{J(contact)}\",\"os\":\"{J(os)}\",\"app_version\":\"{J(version)}\",\"install_id\":\"{J(installId)}\"}}";
            using var resp = await http.PostAsync(Endpoint + "/v1/feedback", new StringContent(json, Encoding.UTF8, "application/json"));
            if (resp.IsSuccessStatusCode) return null;
            return (int)resp.StatusCode == 429 ? L.T("You've sent a lot of feedback today. Thanks! Please try again tomorrow.") : L.F($"The server said no ({(int)resp.StatusCode}).");
        }
        catch
        {
            return L.T("Couldn't reach the server. Check your internet connection and try again.");
        }
    }

    /// <summary>Deletes every report this install has sent. Returns how many were removed, or null if offline.</summary>
    public static async Task<int?> DeleteAsync(string installId)
    {
        try
        {
            using var http = Http();
            var body = new StringContent($"{{\"install_id\":\"{installId}\"}}", Encoding.UTF8, "application/json");
            using var resp = await http.PostAsync(Endpoint + "/v1/delete", body);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            return doc.RootElement.GetProperty("deleted").GetInt32();
        }
        catch
        {
            return null;
        }
    }
}

/// <summary>Follows one game session while it runs and boils it down to a SessionReport when it ends.</summary>
public sealed class SessionTracker
{
    string? _exe, _name;
    DateTime _start, _lastSeen;
    int _n;
    double _cpu, _gpu, _ramPeak, _swap, _ping;
    int _pingN;
    readonly Dictionary<string, int> _issues = new();

    /// <summary>Feed every snapshot. Returns a finished session when the game has closed.</summary>
    public SessionReport? Feed(Snapshot s, AppGroup? game)
    {
        if (game != null && _exe != null && !game.Exe.Equals(_exe, StringComparison.OrdinalIgnoreCase))
        {
            var done = Finish();
            Start(game, s);
            return done;
        }
        if (game == null)
            return _exe != null && s.Time - _lastSeen > TimeSpan.FromSeconds(15) ? Finish() : null;
        if (_exe == null) Start(game, s);

        _lastSeen = s.Time;
        _n++;
        _cpu += s.Cpu;
        _gpu += s.Gpu;
        _ramPeak = Math.Max(_ramPeak, s.RamUsedPct);
        _swap += s.PagesIn;
        if (s.Ping.Last >= 0) { _ping += s.Ping.Last; _pingN++; }

        string? issue =
            s.Nv != null && (s.Nv.Throttle & (0x20 | 0x40 | 0x8)) != 0 && s.Gpu > 40 ? "thermal" :
            s.RamUsedPct >= 92 || (s.RamUsedPct >= 85 && s.PagesIn > 150) || game.Faults > 100 ? "ram" :
            s.Cpu >= 92 ? "cpu" :
            s.Gpu >= 97 ? "gpu" :
            s.Ping.Count >= 5 && (s.Ping.LossPct >= 3 || s.Ping.Avg >= 150) ? "network" : null;
        if (issue != null) _issues[issue] = _issues.GetValueOrDefault(issue) + 1;
        return null;
    }

    void Start(AppGroup game, Snapshot s)
    {
        _exe = game.Exe;
        _name = game.Display;
        _start = _lastSeen = s.Time;
        _n = 0;
        _cpu = _gpu = _ramPeak = _swap = _ping = 0;
        _pingN = 0;
        _issues.Clear();
    }

    /// <summary>Ends the current session (also called when Pulse closes). Null if it was too short to mean anything.</summary>
    public SessionReport? Finish()
    {
        if (_exe == null) return null;
        var minutes = (int)(_lastSeen - _start).TotalMinutes;
        SessionReport? r = null;
        if (minutes >= 3 && _n > 0)
        {
            var worst = _issues.OrderByDescending(kv => kv.Value).FirstOrDefault();
            r = new SessionReport
            {
                Game = _exe, GameName = _name ?? _exe, Minutes = minutes,
                CpuAvg = Math.Round(_cpu / _n), GpuAvg = Math.Round(_gpu / _n), RamPeak = Math.Round(_ramPeak),
                SwapAvg = Math.Round(_swap / _n), PingAvg = _pingN > 0 ? Math.Round(_ping / _pingN) : 0,
                // a problem only counts if it showed up for at least a fifth of the session
                Verdict = worst.Key != null && worst.Value >= _n * 0.2 ? worst.Key : "smooth",
                AppVersion = Updater.Current.ToString(),
            };
        }
        _exe = null;
        return r;
    }
}
