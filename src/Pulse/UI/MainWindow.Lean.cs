using System.Runtime;

namespace Pulse.UI;

/// <summary>
/// Keeps Pulse itself light: small render caches, no full process lists in old history, and when the window is
/// hidden or minimized it gives its memory back to Windows (games get it instead).
/// </summary>
public partial class MainWindow
{
    DateTime _lastTrim = DateTime.MinValue;
    bool _wasBackgrounded;
    DateTime _hiddenAt;

    static void SetupLeanRendering()
    {
        try
        {
            // Skia's defaults are sized for image-heavy apps; Pulse draws text and a few charts.
            SkiaSharp.SKGraphics.SetResourceCacheTotalByteLimit(12L * 1024 * 1024);
            SkiaSharp.SKGraphics.SetFontCacheLimit(3L * 1024 * 1024);
        }
        catch (Exception ex) { Log.Error(ex); }
    }

    /// <summary>History keeps 90 samples for the charts, but only Lag Doctor's last ~10 s need the per-process lists.</summary>
    void SlimHistory()
    {
        int i = _hist.Count - 13;
        if (i >= 0 && _hist[i].Procs.Count > 0) _hist[i].Procs = new List<ProcInfo>(0);
    }

    /// <summary>Called every sample. Trims once just after the window is hidden, then every 2 minutes while it stays hidden.</summary>
    void LeanTick()
    {
        bool bg = Backgrounded && _overlay == null;
        if (!bg) { _wasBackgrounded = false; return; }
        bool justHidden = !_wasBackgrounded;
        _wasBackgrounded = true;
        if (justHidden) _hiddenAt = DateTime.Now;
        if (!justHidden && DateTime.Now - _lastTrim < TimeSpan.FromMinutes(2)) return;
        _lastTrim = DateTime.Now;
        // a whole-drive scan keeps one entry per folder (tens of MB): let it go after 5 minutes in the background
        if (_scan != null && _scanCts == null && DateTime.Now - _hiddenAt > TimeSpan.FromMinutes(5))
        {
            _scan = null;
            _cur = null;
            DirList.ItemsSource = null;
            BigList.ItemsSource = null;
            TypesList.ItemsSource = null;
            CrumbText.Text = "";
            ScanStatus.Text = L.T("The last scan was cleared to save memory while Pulse was in the background. Scan again to see it.");
        }
        TrimSelf();
    }

    static void TrimSelf()
    {
        try
        {
            SkiaSharp.SKGraphics.PurgeAllCaches();
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Aggressive, true, true);
            if (OperatingSystem.IsWindows())
            {
                // hand unused pages back to Windows; they come back from RAM/standby instantly when the window opens
                var h = Win.OpenProcess(WinMem.PROCESS_SET_QUOTA | Win.QUERY_LIMITED, 0, Environment.ProcessId);
                if (h != IntPtr.Zero) { WinMem.K32EmptyWorkingSet(h); Win.CloseHandle(h); }
            }
        }
        catch (Exception ex) { Log.Error(ex); }
    }
}
