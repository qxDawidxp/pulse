using System.Net;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace Pulse;

/// <summary>
/// Debloat page on Windows: preinstalled apps, ads, telemetry, background extras, services and disk space.
/// Everything is per item, explained, and can be undone (apps are reinstalled from the Microsoft Store).
/// </summary>
internal sealed unsafe partial class WinPlatform
{
    const string CDM = @"Software\Microsoft\Windows\CurrentVersion\ContentDeliveryManager";
    const string ADV = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Advanced";
    const string Packages = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
    const string HiberFile = @"C:\hiberfil.sys";

    static RegValue U(string path, string name, int on, int? off, bool adminOnly = false) => new("HKCU", path, name, on, off, adminOnly);
    static RegValue M(string path, string name, int on, int? off) => new("HKLM", path, name, on, off);

    static bool ValueNeedsAdmin(RegValue v) => v.Hive == "HKLM" || v.Path.StartsWith(@"Software\Policies", StringComparison.OrdinalIgnoreCase);

    List<DebloatItem> Catalog()
    {
        string apps = L.T("PREINSTALLED APPS"), ads = L.T("ADS AND SUGGESTIONS"), priv = L.T("PRIVACY AND TRACKING"),
               bg = L.T("BACKGROUND EXTRAS"), svc = L.T("SERVICES"), disk = L.T("DISK SPACE");
        var list = new List<DebloatItem>();

        void App(string id, DebloatLevel lvl, string name, string what, string advice, params string[] pkgs) =>
            list.Add(new DebloatItem { Id = id, Category = apps, Kind = DebloatKind.App, Level = lvl, Recommended = lvl == DebloatLevel.Junk,
                Name = name, What = what, Advice = advice, Packages = pkgs, NeedsAdmin = false, CanChange = lvl != DebloatLevel.Keep });
        void Set(string id, string cat, DebloatLevel lvl, string name, string what, string advice, params RegValue[] vals) =>
            list.Add(new DebloatItem { Id = id, Category = cat, Kind = DebloatKind.Setting, Level = lvl, Recommended = lvl == DebloatLevel.Junk,
                Name = name, What = what, Advice = advice, Values = vals, NeedsAdmin = vals.Any(v => ValueNeedsAdmin(v) && !v.AdminOnly) });
        void Svc(string id, DebloatLevel lvl, string def, string name, string what, string advice, params string[] names) =>
            list.Add(new DebloatItem { Id = id, Category = svc, Kind = DebloatKind.Service, Level = lvl, Recommended = lvl == DebloatLevel.Junk,
                Name = name, What = what, Advice = advice, Services = names, ServiceDefault = def, NeedsAdmin = true });

        // ------------------------------------------------------------------ apps
        App("news", DebloatLevel.Junk, L.T("Microsoft News"), L.T("A news feed app from MSN."),
            L.T("Safe to remove. News is just as easy to read in your browser."), "Microsoft.BingNews");
        App("weather", DebloatLevel.Junk, L.T("Weather"), L.T("The MSN Weather app."),
            L.T("Safe to remove. You can still check the weather in your browser."), "Microsoft.BingWeather");
        App("bingsearch", DebloatLevel.Junk, L.T("Bing Search"), L.T("Adds Bing web results and ads to the Start menu search."),
            L.T("Safe to remove. Start still finds your apps, files and settings, just without web results."), "Microsoft.BingSearch");
        App("widgets", DebloatLevel.Junk, L.T("Widgets (news and weather board)"), L.T("The news panel on the taskbar. It keeps several hidden Edge processes running in the background."),
            L.T("Safe to remove. Frees RAM and stops the news feed popping up when you hover over the corner."), "MicrosoftWindows.Client.WebExperience");
        App("gethelp", DebloatLevel.Junk, L.T("Get Help"), L.T("Microsoft's support chat app."),
            L.T("Safe to remove. Troubleshooters keep working, and the same help is on Microsoft's website."), "Microsoft.GetHelp");
        App("tips", DebloatLevel.Junk, L.T("Tips"), L.T("Shows tips about Windows features."), L.T("Safe to remove."), "Microsoft.Getstarted");
        App("feedbackhub", DebloatLevel.Junk, L.T("Feedback Hub"), L.T("Sends feedback and bug reports to Microsoft."),
            L.T("Safe to remove unless you're in the Windows Insider program."), "Microsoft.WindowsFeedbackHub");
        App("solitaire", DebloatLevel.Junk, L.T("Solitaire & Casual Games"), L.T("Card games with ads and an optional subscription."),
            L.T("Safe to remove if you don't play it."), "Microsoft.MicrosoftSolitaireCollection");
        App("devhome", DebloatLevel.Junk, L.T("Dev Home"), L.T("A dashboard for programmers that Microsoft has discontinued."), L.T("Safe to remove."), "Microsoft.Windows.DevHome");
        App("powerautomate", DebloatLevel.Junk, L.T("Power Automate"), L.T("A tool for recording office automations."),
            L.T("Safe to remove unless you build automations for work."), "Microsoft.PowerAutomateDesktop");
        App("quickassist", DebloatLevel.Junk, L.T("Quick Assist"), L.T("Lets someone else control your PC over the internet to help you."),
            L.T("Safe to remove. Scammers pretending to be 'Microsoft support' often ask people to open it, so most people are safer without it."), "MicrosoftCorporationII.QuickAssist");
        App("officehub", DebloatLevel.Junk, L.T("Microsoft 365 (Office) hub"), L.T("A launcher that advertises Microsoft 365 subscriptions."),
            L.T("Safe to remove. Word and Excel keep working if you have them."), "Microsoft.MicrosoftOfficeHub");
        App("promo", DebloatLevel.Junk, L.T("Preinstalled promo apps (Candy Crush, TikTok, LinkedIn…)"), L.T("Games and apps Windows or the PC maker installed to advertise them."),
            L.T("Safe to remove. If you use one, reinstall it from the Microsoft Store."),
            "king.com.CandyCrushSaga", "king.com.CandyCrushSodaSaga", "king.com.CandyCrushFriends", "king.com.BubbleWitch3Saga", "king.com.FarmHeroesSaga",
            "A278AB0D.MarchofEmpires", "A278AB0D.DisneyMagicKingdoms", "Playtika.CaesarsSlotsFreeCasino", "7EE7776C.LinkedInforWindows",
            "BytedancePte.Ltd.TikTok", "Facebook.Facebook", "Facebook.InstagramBeta", "Microsoft.MicrosoftMahjong");
        App("filmstv", DebloatLevel.Junk, L.T("Films & TV"), L.T("Microsoft's old video store and player."), L.T("Safe to remove."), "Microsoft.ZuneVideo");
        App("maps", DebloatLevel.Junk, L.T("Maps"), L.T("Microsoft's map app, which Microsoft is retiring."), L.T("Safe to remove."), "Microsoft.WindowsMaps");
        App("mail", DebloatLevel.Junk, L.T("Mail, Calendar and People (discontinued)"), L.T("Old email and contacts apps that Microsoft no longer supports."),
            L.T("Safe to remove."), "microsoft.windowscommunicationsapps", "Microsoft.People");
        App("skype", DebloatLevel.Junk, L.T("Skype"), L.T("Microsoft shut Skype down in 2025."), L.T("Safe to remove."), "Microsoft.SkypeApp");
        App("cortana", DebloatLevel.Junk, L.T("Cortana"), L.T("Microsoft's old voice assistant, discontinued."), L.T("Safe to remove."), "Microsoft.549981C3F5F10");
        App("win10extras", DebloatLevel.Junk, L.T("Old Windows 10 extras (3D Viewer, Paint 3D, Mixed Reality…)"), L.T("Apps from Windows 10 that Microsoft has dropped."),
            L.T("Safe to remove."), "Microsoft.Microsoft3DViewer", "Microsoft.MSPaint", "Microsoft.MixedReality.Portal", "Microsoft.Wallet",
            "Microsoft.Print3D", "Microsoft.OneConnect", "Microsoft.Messaging");
        App("clipchamp", DebloatLevel.Optional, L.T("Clipchamp"), L.T("Microsoft's simple video editor."),
            L.T("Remove it if you edit clips with something else, or not at all."), "Clipchamp.Clipchamp");
        App("todo", DebloatLevel.Optional, L.T("Microsoft To Do"), L.T("A to-do list app."), L.T("Remove it if you don't keep lists in it."), "Microsoft.Todos");
        App("outlook", DebloatLevel.Optional, L.T("Outlook (new)"), L.T("Microsoft's free email app."), L.T("Remove it if you read your email in a browser."), "Microsoft.OutlookForWindows");
        App("teams", DebloatLevel.Optional, L.T("Microsoft Teams (free)"), L.T("Chat and video-call app. It starts with Windows and runs in the background."),
            L.T("Remove it if you use Discord or something else. Work or school accounts may need it."), "MSTeams", "MicrosoftTeams");
        App("phonelink", DebloatLevel.Optional, L.T("Phone Link"), L.T("Shows your phone's messages, calls and photos on the PC. Runs in the background."),
            L.T("Remove it if you don't connect your phone to this PC."), "Microsoft.YourPhone", "MicrosoftWindows.CrossDevice");
        App("copilot", DebloatLevel.Optional, L.T("Copilot"), L.T("Microsoft's AI chat app."), L.T("Remove it if you don't use it."), "Microsoft.Copilot");
        App("family", DebloatLevel.Optional, L.T("Microsoft Family Safety"), L.T("Parental controls app."),
            L.T("Remove it unless a parent uses it on this PC. Family settings on the account still apply either way."), "MicrosoftCorporationII.MicrosoftFamily");
        App("clock", DebloatLevel.Optional, L.T("Clock"), L.T("Alarms, timers and a stopwatch."), L.T("Remove it if you never use them."), "Microsoft.WindowsAlarms");
        App("soundrec", DebloatLevel.Optional, L.T("Sound Recorder"), L.T("Records audio from your microphone."), L.T("Remove it if you record with something else."), "Microsoft.WindowsSoundRecorder");
        App("camera", DebloatLevel.Optional, L.T("Camera"), L.T("Takes photos and videos with a webcam."),
            L.T("Remove it if you don't have a webcam. Discord and browsers use the webcam without it."), "Microsoft.WindowsCamera");
        App("mediaplayer", DebloatLevel.Optional, L.T("Media Player"), L.T("Windows' music and video player."),
            L.T("Remove it if you use VLC or another player."), "Microsoft.ZuneMusic");
        App("stickynotes", DebloatLevel.Optional, L.T("Sticky Notes"), L.T("Little notes on your desktop."), L.T("Remove it if you don't use them."), "Microsoft.MicrosoftStickyNotes");
        App("optane", DebloatLevel.Optional, L.T("Intel Optane Memory and Storage Management"), L.T("Settings app for Intel Optane memory and Intel RAID."),
            L.T("Only useful if your PC uses Optane memory or Intel RAID. Most gaming PCs don't."), "AppUp.IntelOptaneMemoryandStorageManagement");
        App("dts", DebloatLevel.Optional, L.T("DTS Sound Unbound"), L.T("Paid 3D sound (DTS:X) for headphones and speakers."),
            L.T("Remove it if you don't use DTS. Your headset's own software and Windows Sonic work without it."), "DTSInc.DTSSoundUnbound");
        App("xboxapp", DebloatLevel.Optional, L.T("Xbox app"), L.T("PC Game Pass, Xbox friends and party chat."),
            L.T("Keep it if you use PC Game Pass or play Xbox games on PC. Otherwise safe to remove."), "Microsoft.GamingApp");
        App("gamebar", DebloatLevel.Keep, L.T("Xbox Game Bar"), L.T("The Win+G overlay: FPS counter, clips and volume."),
            L.T("Better to keep. Removing it makes some games show an 'ms-gamingoverlay' error. To save resources, turn off background recording on the My PC page instead."),
            "Microsoft.XboxGamingOverlay");
        App("xboxsignin", DebloatLevel.Keep, L.T("Xbox sign-in components"), L.T("Let games sign in with an Xbox account (Minecraft, Forza, Sea of Thieves, Game Pass games)."),
            L.T("Keep them. Those games won't start without them, and they do nothing when you aren't playing."),
            "Microsoft.XboxIdentityProvider", "Microsoft.Xbox.TCUI", "Microsoft.XboxGameCallableUI");
        App("store", DebloatLevel.Keep, L.T("Microsoft Store"), L.T("Installs and updates Store apps, Game Pass games and parts of Windows."),
            L.T("Keep it. Without it, Store apps stop updating and can't be reinstalled."), "Microsoft.WindowsStore");

        // ------------------------------------------------------------------ ads
        Set("startads", ads, DebloatLevel.Junk, L.T("Ads and suggested apps in Start and Settings"), L.T("Promoted apps and 'recommendations' in the Start menu and the Settings app."),
            L.T("Safe to turn off. Nothing you use goes away."),
            U(CDM, "SystemPaneSuggestionsEnabled", 0, 1), U(CDM, "SubscribedContent-338388Enabled", 0, 1), U(CDM, "SubscribedContent-338393Enabled", 0, 1),
            U(CDM, "SubscribedContent-353694Enabled", 0, 1), U(CDM, "SubscribedContent-353696Enabled", 0, 1), U(ADV, "Start_IrisRecommendations", 0, null));
        Set("autoinstall", ads, DebloatLevel.Junk, L.T("Windows installing promo apps by itself"), L.T("Lets Windows quietly download games and promo apps like Candy Crush."),
            L.T("Safe to turn off. It also stops removed junk from coming back."),
            U(CDM, "SilentInstalledAppsEnabled", 0, 1), U(CDM, "PreInstalledAppsEnabled", 0, 1), U(CDM, "PreInstalledAppsEverEnabled", 0, 1),
            U(CDM, "OemPreInstalledAppsEnabled", 0, 1), U(CDM, "FeatureManagementEnabled", 0, 1));
        Set("tipspopups", ads, DebloatLevel.Junk, L.T("Tips and tricks pop-ups"), L.T("Notifications suggesting Windows features and Microsoft apps."),
            L.T("Safe to turn off."), U(CDM, "SubscribedContent-338389Enabled", 0, 1), U(CDM, "SoftLandingEnabled", 0, 1));
        Set("lockads", ads, DebloatLevel.Junk, L.T("Fun facts and ads on the lock screen"), L.T("Text tips and promotions on top of the lock screen picture."),
            L.T("Safe to turn off. Your lock screen picture stays."), U(CDM, "RotatingLockScreenOverlayEnabled", 0, 1), U(CDM, "SubscribedContent-338387Enabled", 0, 1));
        Set("nags", ads, DebloatLevel.Junk, L.T("'Finish setting up your PC' screens"), L.T("Full-screen nags after updates that push OneDrive, Microsoft 365, Game Pass and more."),
            L.T("Safe to turn off."), U(@"Software\Microsoft\Windows\CurrentVersion\UserProfileEngagement", "ScoobeSystemSettingEnabled", 0, null),
            U(CDM, "SubscribedContent-310093Enabled", 0, 1));
        Set("websearch", ads, DebloatLevel.Junk, L.T("Web results and ads in Start search"), L.T("Sends what you type in Start to Bing and mixes web results into your search."),
            L.T("Safe to turn off. Searching for apps, files and settings gets faster."),
            U(@"Software\Microsoft\Windows\CurrentVersion\Search", "BingSearchEnabled", 0, null), U(@"Software\Microsoft\Windows\CurrentVersion\Search", "CortanaConsent", 0, null),
            U(@"Software\Policies\Microsoft\Windows\Explorer", "DisableSearchBoxSuggestions", 1, null, adminOnly: true));
        Set("accountnotif", ads, DebloatLevel.Junk, L.T("Account offers in the Start menu"), L.T("Microsoft account reminders and offers on your Start menu picture."),
            L.T("Safe to turn off."), U(ADV, "Start_AccountNotifications", 0, null));
        Set("adid", ads, DebloatLevel.Junk, L.T("Advertising ID"), L.T("A number apps use to show you personalised ads."),
            L.T("Safe to turn off. You still see some ads, they just track you less."), U(@"Software\Microsoft\Windows\CurrentVersion\AdvertisingInfo", "Enabled", 0, 1));
        Set("tailored", ads, DebloatLevel.Junk, L.T("Tailored experiences"), L.T("Lets Microsoft use your diagnostic data for tips, ads and recommendations."),
            L.T("Safe to turn off."), U(@"Software\Microsoft\Windows\CurrentVersion\Privacy", "TailoredExperiencesWithDiagnosticDataEnabled", 0, 1));
        Set("feedbackq", ads, DebloatLevel.Junk, L.T("Feedback questions from Windows"), L.T("Pop-ups asking how likely you are to recommend Windows."),
            L.T("Safe to turn off."), U(@"Software\Microsoft\Siuf\Rules", "NumberOfSIUFInPeriod", 0, null));

        // ------------------------------------------------------------------ privacy
        Set("telemetry", priv, DebloatLevel.Junk, L.T("Diagnostic data sent to Microsoft"), L.T("Windows sends data about how you use your PC to Microsoft all the time."),
            L.T("Safe to set to the minimum. Windows Update and the Store keep working."),
            M(@"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "AllowTelemetry", 0, null),
            M(@"SOFTWARE\Policies\Microsoft\Windows\DataCollection", "DoNotShowFeedbackNotifications", 1, null));
        Svc("diagtrack", DebloatLevel.Junk, "auto", L.T("Telemetry service (DiagTrack)"), L.T("The service that collects and uploads diagnostic data in the background."),
            L.T("Safe to disable. It's Windows' main tracking service and uses some disk and network."), "DiagTrack");
        Svc("dmwappush", DebloatLevel.Junk, "demand", L.T("WAP Push Message Routing"), L.T("Passes device-management and telemetry messages along."),
            L.T("Safe to disable on home PCs. PCs managed by a company IT department may need it."), "dmwappushservice");
        list.Add(new DebloatItem
        {
            Id = "teltasks", Category = priv, Kind = DebloatKind.Task, Level = DebloatLevel.Junk, Recommended = true, NeedsAdmin = true,
            Name = L.T("Telemetry scheduled tasks"),
            What = L.T("Background jobs that scan your PC and upload data. 'Compatibility Appraiser' (CompatTelRunner.exe) is known for eating CPU and disk."),
            Advice = L.T("Safe to disable. Windows Update still works."),
            Tasks = new[]
            {
                @"\Microsoft\Windows\Application Experience\Microsoft Compatibility Appraiser",
                @"\Microsoft\Windows\Application Experience\Microsoft Compatibility Appraiser Exp",
                @"\Microsoft\Windows\Application Experience\ProgramDataUpdater",
                @"\Microsoft\Windows\Application Experience\MareBackup",
                @"\Microsoft\Windows\Customer Experience Improvement Program\Consolidator",
                @"\Microsoft\Windows\Customer Experience Improvement Program\UsbCeip",
                @"\Microsoft\Windows\Feedback\Siuf\DmClient",
                @"\Microsoft\Windows\Feedback\Siuf\DmClientOnScenarioDownload",
                @"\Microsoft\Windows\Windows Error Reporting\QueueReporting",
            },
        });
        Set("activity", priv, DebloatLevel.Junk, L.T("Activity history"), L.T("Records which apps and files you use."), L.T("Safe to turn off."),
            M(@"SOFTWARE\Policies\Microsoft\Windows\System", "PublishUserActivities", 0, null), M(@"SOFTWARE\Policies\Microsoft\Windows\System", "UploadUserActivities", 0, null));
        Set("recall", priv, DebloatLevel.Junk, L.T("Recall and AI snapshots"), L.T("On Copilot+ PCs, Recall saves screenshots of everything you do so you can search them later."),
            L.T("Safe to turn off. On PCs without an AI chip it does nothing anyway, so this just makes sure."),
            M(@"SOFTWARE\Policies\Microsoft\Windows\WindowsAI", "AllowRecallEnablement", 0, null), M(@"SOFTWARE\Policies\Microsoft\Windows\WindowsAI", "DisableAIDataAnalysis", 1, null));
        Set("langlist", priv, DebloatLevel.Junk, L.T("Websites reading your language list"), L.T("Lets websites see which languages you have installed, which helps track you."),
            L.T("Safe to turn off."), U(@"Control Panel\International\User Profile", "HttpAcceptLanguageOptOut", 1, null));
        Svc("wer", DebloatLevel.Optional, "demand", L.T("Windows Error Reporting"), L.T("Sends crash reports to Microsoft and looks for fixes."),
            L.T("Optional. It only runs when something crashes. Turning it off saves the disk space crash reports take."), "WerSvc");

        // ------------------------------------------------------------------ background extras
        Set("edge", bg, DebloatLevel.Junk, L.T("Edge running in the background"),
            L.T("Edge starts hidden when you sign in ('startup boost') and keeps running after you close it, even if you use another browser."),
            L.T("Safe to turn off. Edge opens a second slower when you do use it, and you get the RAM back."),
            M(@"SOFTWARE\Policies\Microsoft\Edge", "StartupBoostEnabled", 0, null), M(@"SOFTWARE\Policies\Microsoft\Edge", "BackgroundModeEnabled", 0, null));
        Set("delivery", bg, DebloatLevel.Junk, L.T("Sharing updates with other PCs (Delivery Optimization)"),
            L.T("Your PC uploads Windows updates to other people's PCs over the internet, using your upload bandwidth, which can raise ping."),
            L.T("Safe to turn off. Updates still download straight from Microsoft."),
            M(@"SOFTWARE\Policies\Microsoft\Windows\DeliveryOptimization", "DODownloadMode", 0, null));
        Set("copilotbtn", bg, DebloatLevel.Junk, L.T("Copilot button on the taskbar"), L.T("A taskbar button that opens Copilot."),
            L.T("Safe to turn off if you don't use Copilot."),
            U(ADV, "ShowCopilotButton", 0, null), U(@"Software\Policies\Microsoft\Windows\WindowsCopilot", "TurnOffWindowsCopilot", 1, null, adminOnly: true));
        Set("bgapps", bg, DebloatLevel.Optional, L.T("Store apps running in the background"), L.T("Lets Microsoft Store apps keep running after you close them, for notifications and live updates."),
            L.T("Saves RAM, but Store apps like WhatsApp and Telegram may only show notifications while they're open."),
            U(@"Software\Microsoft\Windows\CurrentVersion\BackgroundAccessApplications", "GlobalUserDisabled", 1, null),
            U(@"Software\Microsoft\Windows\CurrentVersion\Search", "BackgroundAppGlobalToggle", 0, null));

        // ------------------------------------------------------------------ services
        Svc("maps", DebloatLevel.Junk, "delayed-auto", L.T("Downloaded Maps Manager"), L.T("Keeps offline maps up to date for the Maps app."), L.T("Safe to disable."), "MapsBroker");
        Svc("retaildemo", DebloatLevel.Junk, "demand", L.T("Retail Demo"), L.T("Runs the shop-display mode on demo PCs in stores."), L.T("Safe to disable."), "RetailDemo");
        Svc("fax", DebloatLevel.Junk, "demand", L.T("Fax"), L.T("Sends and receives faxes with a fax modem."), L.T("Safe to disable."), "Fax");
        Svc("insider", DebloatLevel.Junk, "demand", L.T("Windows Insider Service"), L.T("Only used if you join Microsoft's Windows beta program."), L.T("Safe to disable."), "wisvc");
        Svc("nfc", DebloatLevel.Junk, "demand", L.T("Payments and NFC"), L.T("Tap-to-pay with NFC. Desktop PCs don't have NFC."), L.T("Safe to disable."), "SEMgrSvc");
        Svc("linktrack", DebloatLevel.Junk, "auto", L.T("Distributed Link Tracking Client"), L.T("Keeps shortcuts working when files move between PCs on a company network."),
            L.T("Safe to disable on home PCs."), "TrkWks");
        Svc("wmpshare", DebloatLevel.Junk, "demand", L.T("Media Player network sharing"), L.T("Shares your music and videos with other devices on the network."),
            L.T("Safe to disable."), "WMPNetworkSvc");
        Svc("parental", DebloatLevel.Optional, "demand", L.T("Parental Controls"), L.T("Applies Microsoft Family screen-time limits and filters."),
            L.T("Keep it if a parent manages this PC with Microsoft Family."), "WpcMonSvc");
        Svc("spooler", DebloatLevel.Optional, "auto", L.T("Print Spooler"), L.T("Needed to print, including 'Microsoft Print to PDF'."),
            L.T("Disable it only if you never print or save as PDF."), "Spooler");
        Svc("sysmain", DebloatLevel.Keep, "auto", L.T("SysMain (Superfetch)"), L.T("Preloads the apps you use most into spare RAM so they open faster."),
            L.T("Better to keep. The RAM it uses is handed back the moment a game needs it, and turning it off rarely helps."), "SysMain");
        Svc("search", DebloatLevel.Keep, "delayed-auto", L.T("Windows Search"), L.T("Indexes your files so Start and File Explorer search are instant."),
            L.T("Better to keep. Without it, searching becomes very slow."), "WSearch");

        // ------------------------------------------------------------------ disk space
        bool battery = HasBattery();
        list.Add(new DebloatItem
        {
            Id = "hibernate", Category = disk, Kind = DebloatKind.Storage, NeedsAdmin = true,
            Level = battery ? DebloatLevel.Optional : DebloatLevel.Junk, Recommended = !battery,
            Name = L.T("Hibernation file (hiberfil.sys)"),
            What = L.T("A hidden file, often several GB, that Windows uses for Hibernate and Fast Startup."),
            Advice = battery
                ? L.T("On a laptop you lose Hibernate. Turn it off only if you never hibernate.")
                : L.T("Safe to turn off on a desktop. Boot takes a few seconds longer without Fast Startup, and every restart is a clean start."),
        });
        list.Add(new DebloatItem
        {
            Id = "reserved", Category = disk, Kind = DebloatKind.Storage, NeedsAdmin = true, Level = DebloatLevel.Optional,
            Name = L.T("Reserved storage"),
            What = L.T("Space Windows keeps aside so updates always have room to install."),
            Advice = L.T("Safe to turn off if your drive has plenty of free space. If the drive gets nearly full, updates can fail until you free some space."),
        });
        list.Add(new DebloatItem
        {
            Id = "components", Category = disk, Kind = DebloatKind.Action, NeedsAdmin = true, Level = DebloatLevel.Optional,
            Name = L.T("Old update files (component store)"),
            What = L.T("Windows keeps old copies of system files after every update, in case you want to uninstall it."),
            Advice = L.T("Safe to clean. Updates installed so far can no longer be uninstalled. Takes 5–15 minutes, and you can keep using the PC."),
        });
        list.Add(new DebloatItem
        {
            Id = "docache", Category = disk, Kind = DebloatKind.Action, NeedsAdmin = true, Level = DebloatLevel.Junk, Recommended = true,
            Name = L.T("Delivery Optimization cache"), What = L.T("Update files kept to share with other PCs."), Advice = L.T("Safe to clean."),
        });
        return list;
    }

    static bool HasBattery()
    {
        WinSys.SYSTEM_POWER_STATUS ps;
        return WinSys.GetSystemPowerStatus(&ps) != 0 && (ps.BatteryFlag & 128) == 0 && ps.BatteryFlag != 255;
    }

    // ------------------------------------------------------------------ detection

    /// <summary>Store package names installed for this user, from the registry (no PowerShell needed).</summary>
    static HashSet<string> InstalledPackages()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(Packages);
            foreach (var full in k?.GetSubKeyNames() ?? Array.Empty<string>())
            {
                int us = full.IndexOf('_');
                set.Add(us > 0 ? full[..us] : full);
            }
        }
        catch { }
        return set;
    }

    /// <summary>All scheduled tasks: path → (enabled, xml). One schtasks call (~0.3 s).</summary>
    static Dictionary<string, (bool Enabled, string Xml)> AllTasks()
    {
        var d = new Dictionary<string, (bool, string)>(StringComparer.OrdinalIgnoreCase);
        var (code, xml) = Shell.Run("schtasks.exe", "/query /xml ONE", 15000);
        if (code != 0 || xml.Length == 0) return d;
        foreach (Match m in Regex.Matches(xml, @"<!-- (\\[^>]*?) -->\s*(<Task[\s\S]*?</Task>)"))
        {
            string body = m.Groups[2].Value;
            var settings = Regex.Match(body, @"<Settings>[\s\S]*?</Settings>").Value;
            bool enabled = !Regex.IsMatch(settings, @"<Enabled>false</Enabled>");
            d[m.Groups[1].Value] = (enabled, body);
        }
        return d;
    }

    public List<DebloatItem> DebloatItems()
    {
        var list = Catalog();
        var pkgs = InstalledPackages();
        Dictionary<string, (bool Enabled, string Xml)>? tasks = null;
        foreach (var it in list)
        {
            try
            {
                switch (it.Kind)
                {
                    case DebloatKind.App:
                        it.Present = it.Packages.Any(pkgs.Contains);
                        it.Clean = !it.Present;
                        break;
                    case DebloatKind.Setting:
                    {
                        var check = it.Values.Where(v => !v.AdminOnly).DefaultIfEmpty(it.Values[0]);
                        it.Clean = check.All(v => ReadDword(v) == v.On);
                        break;
                    }
                    case DebloatKind.Service:
                    {
                        var starts = it.Services.Select(ServiceStart).Where(x => x >= 0).ToList();
                        it.Present = starts.Count > 0;
                        it.Clean = it.Present && starts.All(x => x == 4);
                        break;
                    }
                    case DebloatKind.Task:
                    {
                        tasks ??= AllTasks();
                        var found = it.Tasks.Where(tasks.ContainsKey).ToList();
                        it.Present = found.Count > 0;
                        it.Clean = it.Present && found.All(t => !tasks[t].Enabled);
                        break;
                    }
                    case DebloatKind.Storage when it.Id == "hibernate":
                    {
                        var fi = new FileInfo(HiberFile);
                        it.Size = fi.Exists ? fi.Length : 0;
                        it.Clean = !fi.Exists;
                        break;
                    }
                    case DebloatKind.Storage when it.Id == "reserved":
                    {
                        using var k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\ReserveManager");
                        int active = k?.GetValue("ActiveScenario") is int a ? a : 0;
                        it.Clean = active == 0;
                        if (!it.Clean)
                            it.Size = Convert.ToInt64(k?.GetValue("BaseHardReserveSize") ?? 0L) + Convert.ToInt64(k?.GetValue("BaseSoftReserveSize") ?? 0L)
                                      + Convert.ToInt64(k?.GetValue("HardReserveAdjustment") ?? 0L);
                        var free = new DriveInfo("C").AvailableFreeSpace;
                        it.Recommended = free > 60L * 1024 * 1024 * 1024;
                        break;
                    }
                    case DebloatKind.Action when it.Id == "docache":
                        it.Size = FolderSize(Path.Combine(WinDir, @"ServiceProfiles\NetworkService\AppData\Local\Microsoft\Windows\DeliveryOptimization\Cache"));
                        it.Clean = IsAdmin && it.Size == 0;
                        break;
                }
            }
            catch (Exception ex) { Log.Error(ex); }
        }
        return list;
    }

    static long FolderSize(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return 0;
            return new DirectoryInfo(dir).EnumerateFiles("*", new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = 0 })
                .Sum(f => f.Length);
        }
        catch { return 0; }
    }

    static RegistryKey HiveOf(string h) => h == "HKLM" ? Registry.LocalMachine : Registry.CurrentUser;

    static int? ReadDword(RegValue v)
    {
        try
        {
            using var k = HiveOf(v.Hive).OpenSubKey(v.Path);
            return k?.GetValue(v.Name) is int i ? i : null;
        }
        catch { return null; }
    }

    static int ServiceStart(string name)
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + name);
            return k?.GetValue("Start") is int i ? i : -1;
        }
        catch { return -1; }
    }

    // ------------------------------------------------------------------ actions

    static string Ps(string script) => "-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command \"" + script.Replace("\"", "\\\"") + "\"";

    public string? ApplyDebloat(DebloatItem it, bool clean)
    {
        if (!it.CanChange) return L.T("Pulse leaves this one alone.");
        if (it.NeedsAdmin && !IsAdmin) return L.T("This one needs admin. Use 'Restart as admin' first.");
        try
        {
            switch (it.Kind)
            {
                case DebloatKind.App:
                {
                    if (!clean)
                    {
                        Shell.Start("ms-windows-store://search/?query=" + Uri.EscapeDataString(it.Name.Split('(')[0].Trim()));
                        return null;
                    }
                    string names = string.Join(",", it.Packages.Select(p => "'" + p + "'"));
                    string script = $"$n=@({names}); Get-AppxPackage | Where-Object {{ $n -contains $_.Name }} | Remove-AppxPackage -ErrorAction Continue";
                    if (IsAdmin)
                        script += $"; Get-AppxProvisionedPackage -Online | Where-Object {{ $n -contains $_.DisplayName }} | Remove-AppxProvisionedPackage -Online -ErrorAction SilentlyContinue | Out-Null";
                    var (_, output, err) = Shell.RunFull("powershell.exe", Ps(script), 180000);
                    var still = InstalledPackages();
                    if (it.Packages.Any(still.Contains))
                        return L.T("Windows didn't let Pulse remove it.") + (err.Trim().Length > 0 ? "\n\n" + FirstLines(err, 4) : "");
                    return null;
                }
                case DebloatKind.Setting:
                    foreach (var v in it.Values)
                    {
                        if (v.AdminOnly && !IsAdmin) continue;
                        using var k = HiveOf(v.Hive).CreateSubKey(v.Path, true);
                        int? val = clean ? v.On : v.Off;
                        if (val is int i) k.SetValue(v.Name, i, RegistryValueKind.DWord);
                        else k.DeleteValue(v.Name, false);
                    }
                    return null;
                case DebloatKind.Service:
                    foreach (var s in it.Services.Where(s => ServiceStart(s) >= 0))
                    {
                        var (code, o, e) = Shell.RunFull("sc.exe", $"config {s} start= {(clean ? "disabled" : it.ServiceDefault)}", 20000);
                        if (code != 0) return FirstLines(o + e, 3);
                        if (clean) Shell.RunFull("sc.exe", $"stop {s}", 20000);
                        else if (it.ServiceDefault != "demand") Shell.RunFull("sc.exe", $"start {s}", 20000);
                    }
                    return null;
                case DebloatKind.Task:
                {
                    var tasks = AllTasks();
                    foreach (var t in it.Tasks.Where(tasks.ContainsKey))
                    {
                        var (code, o, e) = Shell.RunFull("schtasks.exe", $"/Change /TN \"{t}\" {(clean ? "/Disable" : "/Enable")}", 20000);
                        if (code != 0) return FirstLines(o + e, 3);
                    }
                    return null;
                }
                case DebloatKind.Storage when it.Id == "hibernate":
                {
                    var (code, o, e) = Shell.RunFull("powercfg.exe", clean ? "/hibernate off" : "/hibernate on", 30000);
                    return code == 0 ? null : FirstLines(o + e, 3);
                }
                case DebloatKind.Storage when it.Id == "reserved":
                {
                    var (code, o, e) = Shell.RunFull("dism.exe", $"/Online /Set-ReservedStorageState /State:{(clean ? "Disabled" : "Enabled")} /NoRestart", 300000);
                    return code == 0 ? null : L.T("Windows can't change reserved storage while an update is being installed. Restart the PC and try again.") + "\n\n" + FirstLines(o + e, 3);
                }
                case DebloatKind.Action when it.Id == "components":
                {
                    var (code, o, e) = Shell.RunFull("dism.exe", "/Online /Cleanup-Image /StartComponentCleanup /NoRestart", 3600000);
                    return code == 0 ? null : FirstLines(o + e, 4);
                }
                case DebloatKind.Action when it.Id == "docache":
                {
                    var (code, o, e) = Shell.RunFull("powershell.exe", Ps("Delete-DeliveryOptimizationCache -Force"), 120000);
                    return code == 0 ? null : FirstLines(o + e, 3);
                }
            }
            return L.T("Pulse can't change this one.");
        }
        catch (UnauthorizedAccessException) { return L.T("This one needs admin. Use 'Restart as admin' first."); }
        catch (Exception ex) { Log.Error(ex); return ex.Message; }
    }

    static string FirstLines(string s, int n) =>
        string.Join("\n", s.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Take(n));

    /// <summary>"ChatGPT" instead of "Codex": the Store app's own display name from the package registry.</summary>
    static string? AppxDisplayName(string pkg, string pub)
    {
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(Packages);
            var full = root?.GetSubKeyNames().FirstOrDefault(n => n.StartsWith(pkg + "_", StringComparison.OrdinalIgnoreCase) && n.EndsWith("__" + pub, StringComparison.OrdinalIgnoreCase));
            if (full == null) return null;
            using var k = root!.OpenSubKey(full);
            var dn = k?.GetValue("DisplayName") as string;
            if (string.IsNullOrWhiteSpace(dn)) return null;
            if (!dn.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase) && !dn.StartsWith("@{")) return dn;
            string src = dn.StartsWith("@{") ? dn
                : "@{" + full + "?" + (dn.StartsWith("ms-resource://", StringComparison.OrdinalIgnoreCase) ? dn
                    : "ms-resource://" + pkg + "/Resources/" + dn["ms-resource:".Length..].TrimStart('/')) + "}";
            char* buf = stackalloc char[512];
            fixed (char* s = src)
                if (WinSys.SHLoadIndirectString(s, buf, 512, IntPtr.Zero) == 0)
                {
                    var r = new string(buf);
                    if (r.Length > 0) return r;
                }
        }
        catch { }
        return null;
    }
}

internal static unsafe class WinSys
{
    [StructLayout(LayoutKind.Sequential)]
    public struct SYSTEM_POWER_STATUS { public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag; public int BatteryLifeTime, BatteryFullLifeTime; }
    [DllImport("kernel32.dll")] public static extern int GetSystemPowerStatus(SYSTEM_POWER_STATUS* s);
    [DllImport("shlwapi.dll")] public static extern int SHLoadIndirectString(char* src, char* outBuf, uint cch, IntPtr reserved);
}
