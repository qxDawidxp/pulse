using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;

namespace Pulse;

public sealed class UpdateInfo
{
    public Version Version = new(0, 0);
    public string Tag = "";
    public string Notes = "";
    public string? AssetUrl;
    public string? AssetName;
    public string? SumsUrl;
    public string PageUrl = "";
}

/// <summary>
/// Checks GitHub Releases for a newer Pulse, downloads it, checks its SHA-256 against the release's
/// SHA256SUMS.txt and swaps it in place of the running exe.
/// </summary>
public static class Updater
{
    public const string Repo = "qxDawidxp/pulse";

    public static Version Current
    {
        get
        {
            var v = typeof(Updater).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "0.0.0";
            v = v.Split('+', '-')[0];
            return Version.TryParse(v, out var ver) ? ver : new Version(0, 0);
        }
    }

    public static string AssetName =>
        OperatingSystem.IsWindows() ? "Pulse-windows-x64.exe" : "Pulse-linux-x64";

    static HttpClient Http()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd("Pulse-Updater/" + Current);
        h.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return h;
    }

    /// <summary>
    /// Each GitHub release lists only its own changes, so someone jumping from 2.3 to 2.5 would miss 2.4. Gather the notes
    /// of every release newer than this one (newest first) for the "What's new" box.
    /// </summary>
    static async Task AddSkippedNotesAsync(HttpClient http, UpdateInfo info)
    {
        try
        {
            using var doc = JsonDocument.Parse(await http.GetStringAsync($"https://api.github.com/repos/{Repo}/releases?per_page=30"));
            var parts = new List<string>();
            foreach (var rel in doc.RootElement.EnumerateArray())
            {
                if (rel.TryGetProperty("draft", out var d) && d.GetBoolean()) continue;
                if (rel.TryGetProperty("prerelease", out var pre) && pre.GetBoolean()) continue;
                var t = rel.GetProperty("tag_name").GetString() ?? "";
                if (!Version.TryParse(t.TrimStart('v', 'V'), out var v) || v <= Current || v > info.Version) continue;
                var body = rel.TryGetProperty("body", out var b) ? (b.GetString() ?? "").Trim() : "";
                if (body.Length > 0) parts.Add(body);
            }
            if (parts.Count > 1) info.Notes = string.Join("\n\n", parts);
        }
        catch { /* keep the latest release's notes */ }
    }

    /// <summary>Returns a newer release (or null when up to date), or an error if GitHub couldn't be reached.</summary>
    public static async Task<(UpdateInfo? Info, string? Error)> CheckAsync()
    {
        try
        {
            using var http = Http();
            var json = await http.GetStringAsync($"https://api.github.com/repos/{Repo}/releases/latest");
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            var tag = r.GetProperty("tag_name").GetString() ?? "";
            if (!Version.TryParse(tag.TrimStart('v', 'V'), out var ver) || ver <= Current) return (null, null);
            var info = new UpdateInfo
            {
                Version = ver,
                Tag = tag,
                Notes = r.TryGetProperty("body", out var b) ? b.GetString() ?? "" : "",
                PageUrl = r.TryGetProperty("html_url", out var u) ? u.GetString() ?? "" : $"https://github.com/{Repo}/releases/latest",
            };
            await AddSkippedNotesAsync(http, info);
            foreach (var a in r.GetProperty("assets").EnumerateArray())
            {
                var name = a.GetProperty("name").GetString();
                var url = a.GetProperty("browser_download_url").GetString();
                if (name == AssetName) { info.AssetName = name; info.AssetUrl = url; }
                if (name == "SHA256SUMS.txt") info.SumsUrl = url;
            }
            return (info, null);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return (null, null); // no releases published yet
        }
        catch (Exception ex)
        {
            return (null, ex is HttpRequestException ? L.T("offline or GitHub unreachable") : ex.Message);
        }
    }

    /// <summary>Downloads, verifies and installs. Returns null on success (the app should then exit), else an error.</summary>
    public static async Task<string?> InstallAsync(UpdateInfo info, IProgress<double> progress)
    {
        if (info.AssetUrl == null) return L.T("This release has no download for your system yet.");
        var exe = SelfExe.Path;
        if (exe == null) return L.T("Couldn't find where Pulse is running from.");
        string dir = Path.GetDirectoryName(exe)!;
        string tmp = Path.Combine(dir, Path.GetFileName(exe) + ".download");
        try
        {
            using (File.Create(tmp)) { }
        }
        catch
        {
            return L.F($"Pulse can't write to {dir}. Download the new version from the website instead.");
        }

        try
        {
            using var http = Http();
            http.Timeout = TimeSpan.FromMinutes(10);
            string? expected = null;
            if (info.SumsUrl != null)
            {
                var sums = await http.GetStringAsync(info.SumsUrl);
                foreach (var line in sums.Split('\n'))
                {
                    var parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
                    if (parts.Length == 2 && parts[1].TrimStart('*') == info.AssetName) expected = parts[0].ToLowerInvariant();
                }
            }
            if (expected == null) return L.T("The release is missing its checksum file, so Pulse won't install it automatically.");

            using (var resp = await http.GetAsync(info.AssetUrl, HttpCompletionOption.ResponseHeadersRead))
            {
                resp.EnsureSuccessStatusCode();
                long total = resp.Content.Headers.ContentLength ?? 0;
                await using var src = await resp.Content.ReadAsStreamAsync();
                await using var dst = File.Create(tmp);
                var buf = new byte[81920];
                long done = 0;
                int n;
                while ((n = await src.ReadAsync(buf)) > 0)
                {
                    await dst.WriteAsync(buf.AsMemory(0, n));
                    done += n;
                    if (total > 0) progress.Report((double)done / total);
                }
            }

            string actual;
            await using (var fs = File.OpenRead(tmp)) actual = Convert.ToHexString(await SHA256.HashDataAsync(fs)).ToLowerInvariant();
            if (actual != expected)
            {
                File.Delete(tmp);
                return L.T("The download didn't match its checksum, so it was thrown away. Try again later.");
            }

            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(tmp, (UnixFileMode)0b111_101_101);
            // A running exe can't be overwritten on Windows, but it can be renamed out of the way.
            string old = exe + ".old";
            if (File.Exists(old)) File.Delete(old);
            File.Move(exe, old);
            File.Move(tmp, exe);
            Process.Start(new ProcessStartInfo(exe, "--updated") { UseShellExecute = false })?.Dispose();
            return null;
        }
        catch (Exception ex)
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            return L.T("Update failed:") + " " + ex.Message;
        }
    }

    /// <summary>Removes the previous version left behind by an update.</summary>
    public static void CleanupOldVersion()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (exe == null) return;
            var old = exe + ".old";
            if (File.Exists(old))
            {
                for (int i = 0; i < 10; i++)
                {
                    try { File.Delete(old); break; } catch { Thread.Sleep(300); }
                }
            }
        }
        catch { }
    }
}
