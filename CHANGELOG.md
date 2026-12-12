# Changelog

Everything that changed in each version of Pulse, newest first. Each release on GitHub lists only its own changes.

## 2.6.1 (13 December 2026)

• Fixed impossible VRAM numbers in Processes (like 22,318 GB for Medal's video encoder). Windows' own counter sometimes misreports them, so Pulse now ignores any reading bigger than your graphics card.
• The RAM bar's "Shared between apps" is now called "Shared and other", and its explanation lists everything it includes: memory shared between processes, memory the graphics driver locks, and Windows' memory bookkeeping.

## 2.6.0 (9 December 2026)

• The Processes page now starts with a bar showing where every GB of your RAM goes: your apps, Windows' own processes, memory shared between apps, the kernel and drivers, and what's free. It always adds up to the RAM your PC has. Hover any part for what it means.
• The list adds up too: "Windows kernel and drivers", "Shared between apps" and "Hardware interrupts" now have their own rows, marked "not a process", with an explanation when you click them.
• Windows' own processes are shown by default, so nothing using your PC is hidden.
• The RAM Cleaner page shows the same breakdown.

## 2.5.2 (9 December 2026)

• The update window now shows what's new in every version since the one you have, not just the latest, so nothing gets missed when you skip an update.

## 2.5.1 (9 December 2026)

• Pulse checks for updates the moment you open it (and every 3 hours), so the update prompt shows up straight away. If Pulse is in the tray, it asks as soon as you open the window.
• The process list no longer jumps around: apps at the same usage keep a fixed order, the order follows smoothed values instead of every flicker, and nothing moves while your mouse is over the list.

## 2.5.0 (9 December 2026)

• New Debloat page: removes the junk Windows comes with, with a plain-English note on every item saying what it is and how safe it is to remove (SAFE TO REMOVE / IF YOU DON'T USE IT / BETTER TO KEEP). It covers:
  - preinstalled apps: News, Weather, Bing Search, Widgets, Teams, Phone Link, Copilot, Candy Crush and more
  - ads and suggestions in Start, the lock screen and Settings
  - telemetry and tracking: diagnostic data, the DiagTrack service, the CompatTelRunner tasks, Recall, activity history
  - background extras: Edge starting hidden, Windows uploading updates to strangers
  - useless services
  - hidden disk hogs: the hibernation file (often 6+ GB), reserved storage (~7 GB), old update files and the update cache
  One click cleans up everything marked safe, and every change can be undone on the same page.
• Processes: apps that start by themselves now have a "Starts automatically when you sign in" switch in the detail panel, and a "Don't start with Windows" right-click option. Pulse remembers your choice and switches it off again if the app turns itself back on.
• Startup apps now shows real names for Store apps (e.g. "ChatGPT" instead of "Codex") and also finds apps that start through Task Scheduler (like OneDrive).
• New Feedback & ideas button in the sidebar: send the developer ideas or bug reports straight from Pulse.
• Lag Doctor no longer mistakes Roblox's hidden tray process for a running game, and the community line now says how many PCs have shared a game so far.
• Pulse uses less memory: about 10 MB while minimized (was ~85 MB), less CPU while open, and a big drive scan is released after a while in the background.

## 2.4.1 (3 December 2026)

• Restart as admin works again if you moved Pulse to another folder while it was running (for example from Downloads to the Desktop). Updates and "start with your PC" now also follow the file wherever it is, and if restarting fails Pulse tells you why instead of doing nothing.

## 2.4.0 (3 December 2026)

• New RAM Cleaner page: see how much RAM, page file and system cache is in use, and free memory with one click. It shows how much was freed each time.
• Choose what to clean: apps' working sets, the system file cache, the modified page list, the standby list (low priority or everything), the registry cache, and combining identical pages. On Linux: page cache, dentries and inodes, and memory compaction.
• The game you're playing is never trimmed, so cleaning from inside a game doesn't make it stutter.
• Automatic cleaning when RAM goes above a level you pick (75–95%), or on a timer (every 5–60 minutes).
• Optional RAM % number in the tray icon, a "Clean memory" item in the tray menu, and Ctrl+Shift+F1 to clean from anywhere, even in a game (Windows).
• Without admin, Pulse trims your apps' memory. Restart as admin to clean the system cache and standby list too. Linux needs root.

## 2.3.1 (2 December 2026)

• The old-driver warning no longer shows for the generic Microsoft display adapter or virtual machines.

## 2.3.0 (2 December 2026)

• New My PC page: your CPU, motherboard, BIOS, each RAM stick (speed, maker, part number), graphics cards and driver version, monitors with their refresh rate, and drives (NVMe, SSD or HDD). Copy specs puts it all on your clipboard for Discord or a forum.
• Gaming settings you can flip from My PC, each with a recommendation: Game Mode, Xbox Game Bar background recording, mouse acceleration, the Sticky Keys shortcut, and hardware GPU scheduling. On Linux it shows Feral GameMode, the CPU governor and swappiness.
• Lag Doctor now also warns when RAM runs below its rated speed (XMP/EXPO off), when there's only one RAM stick, when a monitor runs below its best refresh rate, when the game is on a hard drive, and when the graphics driver is old.
• Apps that keep coming back after a restart (like HyperX NGENUITY): Lag Doctor findings now have a "Starts automatically when you sign in" box. Untick it and the app stops starting by itself. Microsoft Store apps now show up in Startup apps too.
• Ctrl+Shift+O opens the mini overlay from inside a game on Windows, even while Pulse is in the background.

## 2.2.0 (1 December 2026)

• Pulse now speaks Polish, Spanish and French as well as English. It follows your system language automatically, or pick one in Settings → Language.
• Clicking a process now almost always tells you what it is. The built-in guide covers far more programs, and for everything else Pulse works it out from the Windows services it runs, the Linux package it comes from, its publisher or the app that started it.
• Processes running from a temp or Downloads folder are flagged so you can check them.

## 2.1.0 (1 December 2026)

• New, optional: share anonymous game performance to help other players. Pulse asks once and nothing is sent unless you say yes.
• Lag Doctor now shows how your game runs on PCs like yours, e.g. "on PCs with your RTX 3060, Roblox runs smoothly 87% of the time".
• Settings shows exactly what a report contains, lets you turn sharing off, and has a "Delete my data" button.
• No name, account or IP address is ever stored. Results only appear once at least 3 different PCs have reported a game.

## 2.0.0 (1 December 2026)

• Now runs on Linux as well as Windows
• New name, new look: Cinzel + Rajdhani fonts on the black & bronze theme
• Click any process to see everything about it: what it is, whether it's safe to end, command line, user, parent, start time, memory breakdown, GPU use, open network connections and the processes it started
• Auto-updates: Pulse checks for new versions and asks before installing
• Native build: starts instantly, around 70 MB of RAM and ~0.1% CPU
• New Settings page: update speed, start with your PC, keep running in the tray, ping server
• Tray icon, keyboard shortcuts (Ctrl+1–7, Ctrl+F, Delete, Esc, Ctrl+O, F5)
• Lag Doctor: "Copy report" for sharing on Discord or forums
• End process tree, copy path, priority from the detail panel
• Pulse slows itself down to every 5 s while minimized
