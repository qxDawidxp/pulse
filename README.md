# Pulse

A friendlier system monitor for **Windows and Linux** that tells you **why your games lag**, not just what's running.

## Download

| System | Download | |
|---|---|---|
| Windows 10 / 11 (64-bit) | [**Pulse-windows-x64.exe**](https://github.com/qxDawidxp/pulse/releases/latest/download/Pulse-windows-x64.exe) | Download and double-click. Nothing to install. |
| Linux (x64) | [**Pulse-linux-x64**](https://github.com/qxDawidxp/pulse/releases/latest/download/Pulse-linux-x64) | `chmod +x Pulse-linux-x64 && ./Pulse-linux-x64` |

Pulse updates itself: when a new version is out it asks you, then downloads it, checks it and restarts.

> **Windows "protected your PC" warning?** Pulse isn't code-signed (signing certificates are expensive), so Windows SmartScreen warns about new downloads. Click **More info → Run anyway**.
>
> **Linux:** needs an X11 or XWayland desktop and glibc 2.35+ (Ubuntu 22.04, Debian 12, Fedora 36, Arch and newer). GPU details need an NVIDIA (driver) or AMD card. Power profiles need `power-profiles-daemon`.

See [CHANGELOG.md](CHANGELOG.md) for what changed in every version. Each [release](https://github.com/qxDawidxp/pulse/releases) lists only its own changes.

## What it does

- **Overview**: live CPU (clock speed, temperature on Linux), RAM (with swapping rate), GPU (temperature, power, fan, VRAM), disk, network and ping, plus the heaviest apps right now.
- **Processes**: a bar showing where every GB of RAM goes (apps, Windows, shared memory, kernel and drivers, free), plus rows for the parts that aren't a process, so it always adds up. Apps grouped like Task Manager, with GPU, VRAM, disk and "swapping" columns and heat-map colouring. **Click any app** for everything about it:
  - what it is and whether it's safe to end (a built-in guide to ~170 common programs, plus the services it runs, the package or publisher it belongs to and the app that started it, so almost nothing shows as "unknown")
  - command line, user, parent, start time, 32/64-bit, file version
  - memory breakdown, GPU and video-encoder use, threads, handles/open files
  - the processes it started
  - its open network connections
- **Lag Doctor**: looks at the last 10 seconds and explains in plain English what's most likely causing lag. It checks:
  - RAM full or the game being swapped out
  - CPU or GPU maxed out, background hogs, thermal throttling
  - VRAM full, handle/memory leaks, recorders, a full disk
  - unstable internet, power-saving mode
  - RAM running below its rated speed (XMP/EXPO off) or a single RAM stick
  - a monitor below its best refresh rate, a game on a hard drive, an old graphics driver

  When the culprit starts by itself at sign-in (like HyperX NGENUITY), untick **Starts automatically when you sign in** right on the finding.

  **Copy report** puts the findings on your clipboard to paste into Discord or a forum.
- **RAM Cleaner**: free memory in one click, like Mem Reduct: apps' working sets, system file cache, standby and modified lists, registry cache, combining identical pages (Linux: page cache, dentries/inodes, compaction). Auto-clean above a RAM % or on a timer, RAM % in the tray icon, `Ctrl+Shift+F1` from inside a game. The game you're playing is never trimmed.
- **My PC**: CPU, motherboard, BIOS, each RAM stick with its speed, GPUs and driver, monitors and refresh rate, drives (NVMe/SSD/HDD), and the gaming settings people usually change (Game Mode, Game Bar recording, mouse acceleration, Sticky Keys shortcut, GPU scheduling). **Copy specs** for Discord or a forum.
- **Game Boost**: tick the apps you don't need while gaming and close them in one click (choices are remembered), give the game high CPU priority, and switch power plans/profiles.
- **Storage**:
  - **Apps & games**: every program plus Steam, Epic, Flatpak, Snap and system packages, with *measured* sizes.
  - **Explore drive**: a fast parallel scan with folder drill-down, the biggest files and space per file type.
  - **Cleanup**: Recycle Bin/Trash, temp files, shader caches, crash dumps, update leftovers and app caches.
- **Startup apps**: turn apps that launch at sign-in on or off, including Microsoft Store apps and Task Scheduler entries. Pulse keeps them off even if an app turns itself back on, and you can also do it from the Processes page ("Don't start with Windows").
- **Debloat** (Windows): remove preinstalled apps, ads, telemetry, background extras, useless services and hidden disk hogs (hibernation file, reserved storage, old update files). Every item explains what it is and how safe it is to remove; one click cleans up everything marked safe, and everything can be undone.
- **Mini overlay**: a small always-on-top bar (CPU / RAM / GPU / temperature / ping) for borderless and windowed games. On Windows, `Ctrl+Shift+O` toggles it from inside a game.
- **Feedback & ideas**: a sidebar button to send the developer ideas or bug reports (only what you type is sent).
- **Settings**: language (English, Polski, Español, Français), update speed, start with your PC, keep running in the tray, ping server, auto-update.

Keyboard: `Ctrl+1…9, Ctrl+0` pages · `Ctrl+F` search · `Delete` end task · `Esc` close details · `Ctrl+O` overlay · `F5` refresh.

## Light on resources

Pulse is compiled to native code. It typically uses **~70 MB of RAM and about 0.1% CPU**, reads all processes in one system call per second, and drops to one update every 5 seconds while minimized.

## Privacy

By default, Pulse sends nothing about you anywhere. Its only network traffic is:
- a ping to `1.1.1.1` (configurable) for the ping meter
- a check of this repository's latest release on GitHub for updates (can be turned off)

**Community stats are optional.** Pulse asks once. If you say yes, then after each game session of 3+ minutes it sends one anonymous summary:
- your OS, CPU, GPU and RAM model
- the game and how long you played
- average CPU and GPU use, peak RAM, swapping and ping
- what held the game back

That's all. There's no name, no account, and IP addresses are never stored. A random install number lets one PC be counted once per game per day, and lets **Delete my data** in Settings remove everything it sent.

Stats are only shown for groups of at least 3 different PCs. Settings shows exactly what a report looks like, and the server code is in [`server/`](server/), a small Cloudflare Worker with a D1 database.

## Build it yourself

```
dotnet publish src/Pulse/Pulse.csproj -c Release -r win-x64      # or linux-x64
```

Needs the .NET 10 SDK, plus the C++ build tools on Windows or `clang` + `zlib1g-dev` on Linux for the native build. Releases are built by GitHub Actions (`.github/workflows/release.yml`) whenever a `v*` tag is pushed.

## Credits

Fonts: [Cinzel](https://fonts.google.com/specimen/Cinzel) and [Rajdhani](https://fonts.google.com/specimen/Rajdhani), both under the SIL Open Font License (see `licenses/`). UI built with [Avalonia](https://avaloniaui.net/).
