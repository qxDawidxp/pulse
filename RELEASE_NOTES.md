Pulse 2.6.1: fixes.

• Fixed impossible VRAM numbers in Processes (like 22,318 GB for Medal's video encoder). Windows' own counter sometimes misreports them, so Pulse now ignores any reading bigger than your graphics card.
• The RAM bar's "Shared between apps" is now called "Shared and other", and its explanation lists everything it includes: memory shared between processes, memory the graphics driver locks, and Windows' memory bookkeeping.
