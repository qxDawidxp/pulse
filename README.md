# PC Pulse

A friendlier Task Manager for Windows that tells you **why your games lag**, not just what's running.

## Features

- **Overview** – live CPU (with clock speed), RAM (with swapping rate), GPU (temperature, power, fan, VRAM on NVIDIA cards), disk, network and ping graphs, plus the heaviest apps right now.
- **Processes** – apps grouped like Task Manager, with GPU, VRAM, disk and "swapping" (hard page faults) columns and heat-map colouring. Right-click to end a task, change priority or open the file location. Core Windows processes are protected from being ended.
- **Lag Doctor** – looks at the last 10 seconds and explains, in plain English, what is most likely causing lag:
  - RAM full / Windows swapping to disk
  - the game itself being paged out
  - CPU or GPU maxed out, or background apps using them
  - GPU overheating or thermal throttling, VRAM nearly full
  - handle leaks and high kernel (non-paged pool) memory
  - background recorders (Medal, OBS, ShadowPlay…)
  - busy disk, downloads, unstable internet (ping, jitter, packet loss)
  - power-saver plans, long uptime, Defender scans
- **Game Boost** – tick the apps you don't need while gaming and close them in one click (choices are remembered), give the game high CPU priority, and switch power plans.
- **Startup apps** – turn apps that launch at sign-in on or off.
- **Mini overlay** – a small always-on-top bar with CPU / RAM / GPU / temperature / ping that works over borderless and windowed games.

Games are detected automatically (Roblox, Minecraft, Fortnite, Valorant, CS2 and more), or you can pick one.

## Requirements

- Windows 10 or 11 (64-bit)
- [.NET 10 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/10.0)
- GPU temperature, fan and power readings need an NVIDIA card. Other GPUs still show usage and VRAM.

## Build and run

```powershell
dotnet run -c Release
```

Build a single `PCPulse.exe`:

```powershell
dotnet publish -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o publish
```

Some actions (ending system-level apps, changing startup items for all users) need admin rights. Use **Restart as admin** in the sidebar.

## How it works

- Process data comes from one `NtQuerySystemInformation` call per second (much cheaper than querying each process).
- CPU, disk, network, paging and per-process GPU usage come from Windows performance counters (PDH).
- NVIDIA temperature, fan, power, clocks and throttle reasons come from `nvml.dll`, which ships with the NVIDIA driver.
- Ping is measured against 1.1.1.1 once a second.
- Settings are saved to `%AppData%\PCPulse\settings.json`.

The app itself uses well under 1% CPU.

## Not included (yet)

- FPS counter (needs ETW / PresentMon)
- CPU temperature (needs a kernel driver)
- Per-app network usage
