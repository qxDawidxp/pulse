using Avalonia.Interactivity;

namespace Pulse.UI;

/// <summary>Opt-in anonymous community stats: session tracking, consent, sending and showing results.</summary>
public partial class MainWindow
{
    readonly SessionTracker _session = new();
    SessionReport? _lastReport;
    CommunityStats? _cstats;
    string? _cstatsGame;
    DateTime _cstatsAt;
    bool _cfetching;

    bool Sharing => _settings.CommunityConsent == true;

    void FeedSession(Snapshot s)
    {
        var done = _session.Feed(s, _game);
        if (done != null) _ = SubmitAsync(done);
    }

    void Fill(SessionReport r)
    {
        if (_last == null) return;
        var hw = _plat.Hardware(_last);
        r.Os = hw.Os;
        r.Cpu = hw.Cpu;
        r.Gpu = hw.Gpu;
        r.RamGb = hw.RamGb;
        r.VramGb = hw.VramGb;
        // The random install number only exists once the user has opted in.
        r.InstallId = Sharing ? _settings.InstallId ??= Guid.NewGuid().ToString() : L.T("(created only if you turn sharing on)");
    }

    async Task SubmitAsync(SessionReport r)
    {
        Fill(r);
        _lastReport = r;
        if (!Sharing) return;
        _settings.PendingReports.Add(r);
        if (_settings.PendingReports.Count > 20) _settings.PendingReports.RemoveAt(0);
        _settings.Save();
        await FlushPendingAsync();
    }

    async Task FlushPendingAsync()
    {
        if (!Sharing) return;
        foreach (var r in _settings.PendingReports.ToList())
        {
            if (!await Community.SendAsync(r)) break; // offline: keep the rest for later
            _settings.PendingReports.Remove(r);
            _settings.SharedSessions++;
        }
        _settings.Save();
    }

    /// <summary>Called when Pulse closes: a game still running counts as a finished session, sent next time.</summary>
    void SaveOpenSession()
    {
        var r = _session.Finish();
        if (r == null || !Sharing) return;
        Fill(r);
        _settings.PendingReports.Add(r);
    }

    async Task CommunityStartupAsync()
    {
        if (Program.Arg("--shot") != null) return;
        try { await Task.Delay(TimeSpan.FromSeconds(20), _cts.Token); } catch { return; }
        if (_settings.CommunityConsent == null)
        {
            if (!IsVisible || WindowState == Avalonia.Controls.WindowState.Minimized) return; // ask next time it's open
            bool yes = await Dialog.Confirm(this, L.T("Help other players?"),
                L.T("Pulse can share an anonymous summary of how your games run: your system, CPU, GPU and RAM model, the game, and how smoothly it ran. No name, account or IP address is stored.") + "\n\n" +
                L.T("In return, Lag Doctor shows how each game runs on PCs like yours, for example \"87% of PCs with an RTX 3060 run Roblox smoothly\".") + "\n\n" +
                L.T("You can see exactly what's sent, turn it off or delete your data any time in Settings."),
                L.T("Yes, share anonymously"), cancel: L.T("No thanks"));
            _settings.CommunityConsent = yes;
            if (yes) _settings.InstallId ??= Guid.NewGuid().ToString();
            _settings.Save();
        }
        await FlushPendingAsync();
    }

    void UpdateCommunityLine()
    {
        if (_game == null) { CommunityLine.IsVisible = false; return; }
        CommunityLine.IsVisible = true;
        if (!Sharing)
        {
            CommunityLine.Text = L.F($"Turn on Community stats in Settings to see how {_game.Display} runs on PCs like yours.");
            return;
        }
        if (_cstatsGame != _game.Exe || DateTime.Now - _cstatsAt > TimeSpan.FromMinutes(30)) _ = FetchCommunityAsync(_game);
        if (_cstatsGame != _game.Exe) { CommunityLine.Text = L.T("Looking up how this game runs on PCs like yours…"); return; }
        CommunityLine.Text = CommunityText(_game.Display, _cstats);
    }

    async Task FetchCommunityAsync(AppGroup game)
    {
        if (_cfetching || _last == null) return;
        _cfetching = true;
        try
        {
            var hw = _plat.Hardware(_last);
            var stats = await Community.StatsAsync(game.Exe, hw.Gpu, hw.RamGb);
            _cstats = stats;
            _cstatsGame = game.Exe;
            _cstatsAt = DateTime.Now;
            if (_page == "Doctor" && _game?.Exe == game.Exe) CommunityLine.Text = CommunityText(game.Display, stats);
        }
        finally { _cfetching = false; }
    }

    string CommunityText(string game, CommunityStats? s)
    {
        if (s == null) return L.T("Couldn't reach the community stats server right now.");
        var hw = _last != null ? _plat.Hardware(_last) : null;
        string gpu = (hw?.Gpu ?? "").Replace("NVIDIA ", "").Replace("GeForce ", "").Replace("AMD ", "");
        int ram = hw?.RamGb ?? 0;
        (CommunityGroup? g, string who) =
            s.SameGpu != null ? (s.SameGpu, L.F($"PCs with your {gpu}")) :
            s.SameRam != null ? (s.SameRam, L.F($"PCs with about {ram} GB of RAM")) :
            s.Everyone != null ? (s.Everyone, L.T("all Pulse users")) : (null, "");
        if (g == null)
            return s.ReportedPcs is int n
                ? L.F($"Community: {n} of the {s.MinGroup} PCs needed have shared {game} so far. Stats appear once {s.MinGroup} different PCs have, so nobody can be singled out.")
                  + (_settings.SharedSessions > 0 ? " " + L.F($"Your PC has shared {_settings.SharedSessions} sessions.") : "")
                : L.F($"Community: not enough PCs have shared {game} yet. Stats appear once {s.MinGroup} different PCs have, so nobody can be singled out.");
        string issue = g.TopIssue != null ? Community.IssueWord(g.TopIssue) : "";
        return L.F($"Community: on {who}, {game} runs smoothly {g.SmoothPct}% of the time ({g.Pcs} PCs).") +
               (g.TopIssue != null ? " " + L.F($"Most common problem: {issue}.") : "");
    }

    // ----------------------------------------------------- settings card

    void RefreshCommunitySettings()
    {
        _settingsLoading = true;
        CommunityCheck.IsChecked = Sharing;
        _settingsLoading = false;
        var sample = _lastReport ?? new SessionReport
        {
            Game = _game?.Exe ?? "RobloxPlayerBeta.exe", GameName = _game?.Display ?? "Roblox", Minutes = 42,
            CpuAvg = 23, GpuAvg = 61, RamPeak = 88, SwapAvg = 140, PingAvg = 24, Verdict = "ram", AppVersion = Updater.Current.ToString(),
        };
        if (_lastReport == null) Fill(sample);
        CommunityPreview.Text = (_lastReport == null ? L.T("(example, filled in with your PC)") : L.T("(your last session)")) + "\n" + sample.Preview();
        int pending = _settings.PendingReports.Count;
        CommunityStatus.Text = Sharing
            ? L.T("Sharing is on.") + (pending > 0 ? " " + L.F($"{pending} report(s) waiting to send.") : "")
            : _settings.CommunityConsent == false ? L.T("Sharing is off. Nothing is sent.") : L.T("You haven't chosen yet. Nothing is sent until you turn this on.");
    }

    void Community_Changed(object? sender, RoutedEventArgs e)
    {
        if (_settingsLoading) return;
        _settings.CommunityConsent = CommunityCheck.IsChecked == true;
        if (Sharing) _settings.InstallId ??= Guid.NewGuid().ToString();
        else _settings.PendingReports.Clear();
        _settings.Save();
        _cstatsGame = null;
        RefreshCommunitySettings();
        if (Sharing) _ = FlushPendingAsync();
    }

    async void CommunityDelete_Click(object? sender, RoutedEventArgs e)
    {
        if (_settings.InstallId == null) { CommunityStatus.Text = L.T("Nothing has been sent from this PC."); return; }
        if (!await Dialog.Confirm(this, L.T("Delete my data"), L.T("Delete every report this PC has sent to the community stats server?"), L.T("Delete"), danger: true)) return;
        CommunityStatus.Text = L.T("Deleting…");
        var n = await Community.DeleteAsync(_settings.InstallId);
        if (n == null) { CommunityStatus.Text = L.T("Couldn't reach the server. Try again later."); return; }
        _settings.PendingReports.Clear();
        _settings.InstallId = Sharing ? Guid.NewGuid().ToString() : null; // future reports can't be linked to the deleted ones
        _settings.Save();
        CommunityStatus.Text = L.F($"Deleted {n} report(s).");
    }
}
