# DesktopChecklist

**A quiet, flicker-free sticky notes and checklist board that lives natively on your Windows desktop.**

![DesktopChecklist Preview](assets/preview.jpg)

DesktopChecklist was built to solve the everyday frustrations of Windows desktop sticky notes: flickering windows, notes vanishing on `Win + D`, messy overlapping cards, lost text after sudden shutdowns, and heavy memory usage.

---

## What Problems It Solves

- **Zero-Flicker Desktop Layer:** All desktop-bound cards render on a single transparent, click-through desktop canvas instead of dozens of competing windows. Empty space stays 100% clickable for your desktop icons, with no flicker when clicking the taskbar, tray, or desktop.
- **Survives `Win + D` & Respects Focus:** Notes stay visible on the desktop when you press `Win + D`, and stay quietly behind your active apps when you work. Need a note above everything? Click the **Pin** icon to float it on top—protected against accidental demotion behind browsers.
- **Magnetic Snapping & Auto-Width Stacking:** Drag collapsed cards near each other to snap them into a clean vertical column. Every card in a stack automatically matches the width of the widest card. Drag a card out and the remaining cards smoothly animate to fill the gap.
- **Clean Glass Look + Quick Color Coding:** New cards start with a frosted glass look matching the floating control bar. Left-click the palette button for a pastel tint, or **right-click** it anytime to reset back to default glass.
- **Offline-First & Crash-Safe Storage:** Notes sync with plain `.txt` files in a folder you choose, backed by atomic disk writes (`FlushToDisk` + automatic `.bak` recovery) so sudden power loss will not corrupt your data.
- **Zero Dependencies & Low Footprint:** Ships as a self-contained Windows x64 app (no `.NET` runtime installation required, no `%TEMP%` extraction that PC cleaners can break) using ~79 MB private RAM at idle.
- **Full RTL / BiDi & Multilingual Support:** Natural Right-to-Left and Left-to-Right text handling, Markdown-friendly notes, checklist mode with drag-to-reorder tasks, quick copy, `.txt` export, and offline QR code sharing.
- **Reliable Autostart:** Uses a battery-safe Windows Scheduled Task with a 5-second logon delay so your notes reliably appear after reboot—even on laptops running on battery.

---

## Download & Run

Download the latest release from the **[Releases](https://github.com/brouzb/DesktopChecklist/releases/latest)** page:

- **`DesktopChecklist_v1.0.0_x64_Setup.exe`** *(if attached)* — Standard offline installer.
- **`DesktopChecklist_v1.0.0_x64_Portable.zip`** — Extract to any writable folder (e.g., `D:\Apps\DesktopChecklist\`) and run `DesktopChecklist.exe`.

> **System Requirements:** Windows 10 or Windows 11 (64-bit). No external runtimes or internet connection required.

---

## License

MIT License — see [LICENSE](LICENSE).