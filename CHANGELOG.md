# Changelog

All notable changes to **N-Helper** are documented in this file.

## [1.0.0] — 2026-12-12

### First Universal Public Release
- **Clean-room single-process WinForms app (~2.2 MB, ~25–30 MB idle RAM)** replacing Acer NitroSense / PredatorSense bloatware with zero background telemetry and MIT licensing.
- **Universal Acer Nitro & Predator hardware adaptation:**
  - Automatically probes Acer WMI (`0x0B`), EC HID (2024+ models), SMBIOS, and displays only real supported operating modes (`Eco / Quiet / Balanced / Performance / Turbo`).
  - **AMD Ryzen Mobile (4000–8000 / AI):** Live `Vcore`, `PM STAPM / Slow / Fast`, `Radeon iGPU % / VRAM`, and customizable SMU power/temperature limits with 5 presets (`Cool / Quiet / Balanced / Performance / Max`) via signed [PawnIO](https://pawnio.eu/) driver.
  - **Intel Core (10th–14th Gen / Core Ultra):** Lower-only safe `PL1 / PL2` package power caps (`MSR 0x610`, bounded by `MCHBAR 0x59A0` firmware ceiling) per power profile via PawnIO.
  - **NVIDIA dGPU + MUX / Advanced Optimus:** Dynamic GPU detection, strict D3 sleep respect (zero battery drain), BIOS MUX (`Hybrid / Discrete`), automatic Advanced Optimus (DDS) detection, WhisperMode, Core/Mem OC, Thermal Target, and Clock Cap. Gracefully hides GPU section on iGPU-only laptops.
  - **Display Control:** Dynamic panel refresh rates (`60–240 Hz`), `Auto AC/Battery` switching, and `LCD Overdrive` toggle.
  - **Keyboard & CoolBoost:** Automatic switching between **4-Zone RGB** (ENEK HID / WMI effects + color picker + brightness) and **Single-Color** stepped brightness (auto-detected levels per model + 30s Auto-Off), plus **CoolBoost** where supported.
  - **Interactive 60 FPS Fan Curves:** Independent CPU & GPU curves per profile, Fan Ramp Smoothing, and Anti-Throttle safety boost.
  - **Battery & System Care:** 80% Charge Limit, Battery Calibration, Battery Health (`mWh` & cycle count), Power-off USB Charging, Keep Awake, Mic Pin guard, DTS:X / TrueHarmony presets, Acer Service stop/restore, BIOS WMI viewer, Boot Logo tool, JSON settings backup, and privacy-safe Diagnostics ZIP export.
  - **Gaming & UX:** Physical **Nitro** & **Mode** key interception, Global Hotkeys, Per-App Auto Profiles (`.exe` browser + running apps picker), One-Click Scenes (with AC/DC auto-switch), Anti-Cheat Safe **UpdateLayeredWindow** fullscreen telemetry overlay, Automatic PawnIO Anti-Cheat Pause, and CrashGuard boot recovery.
- **Appearance & Branding:** Dark / Light / System themes, 4 Brand Accent presets (**Nitro Orange**, **Nitro Red**, **Predator Blue**, **Emerald**) that re-theme both UI and `N` logo, auto-detected OS language (English / Russian), and strictly manual opt-in GitHub Releases update check.
