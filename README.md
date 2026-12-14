<p align="center">
  <img src="docs/screenshots/logo.png" alt="N-Helper Logo" width="96" />
</p>

<h1 align="center">N-Helper</h1>

<p align="center">
  <b>Lightweight, open-source hardware control utility for Acer Nitro &amp; Predator laptops.</b><br/>
  Single ~2.2 MB executable · ~25 MB idle RAM · Zero telemetry · MIT License
</p>

<p align="center">
  <a href="https://github.com/dxrk666/N-Helper/releases/latest"><img src="https://img.shields.io/github/v/release/dxrk666/N-Helper?color=FF6B00&label=Release" alt="Latest Release" /></a>
  <a href="https://github.com/dxrk666/N-Helper/actions/workflows/build.yml"><img src="https://img.shields.io/github/actions/workflow/status/dxrk666/N-Helper/build.yml?label=CI%20Build" alt="Build Status" /></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-blue.svg" alt="MIT License" /></a>
  <img src="https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6" alt="Windows 10/11 x64" />
</p>

<p align="center">
  <b>English</b> · <a href="README.ru.md">Русский</a>
</p>

---

<p align="center">
  <img src="docs/screenshots/amd-nitro-orange.png" alt="N-Helper AMD Nitro Orange Dark Mode" width="880" />
</p>

## Why N-Helper?

Official Acer NitroSense / PredatorSense installs heavy Electron/UWP services consuming 300–600+ MB of RAM and background CPU cycles. **N-Helper** is a clean-room, single-process WinForms utility inspired by the simplicity of G-Helper — giving you instant control over performance modes, fan curves, CPU power limits (AMD SMU & Intel PL1/PL2), NVIDIA GPU tuning, display refresh rates, RGB/single-color keyboard lighting, battery care, and anti-cheat-safe telemetry in **~25 MB of RAM**.

---

## Adaptive UI Across Every Acer Laptop

N-Helper automatically probes your laptop's real hardware capabilities (Acer WMI, EC HID, CPU vendor, GPU/MUX/Advanced Optimus, panel refresh rates, RGB vs single-color keyboard, CoolBoost, DTS) and adapts its layout with zero clutter:

| Intel + 4-Zone RGB + CoolBoost (`Nitro Red`) | Predator + Advanced Optimus + 240 Hz (`Predator Blue`) |
| :---: | :---: |
| <img src="docs/screenshots/intel-nitro-red-rgb.png" alt="Intel RGB Nitro Red" width="460" /> | <img src="docs/screenshots/predator-blue.png" alt="Predator Blue Advanced Optimus" width="320" /> |

| iGPU-Only Compact Mode (`Light` + `Emerald`) | Brand Accents, Themes &amp; Manual Updates |
| :---: | :---: |
| <img src="docs/screenshots/light-igpu.png" alt="Light Mode iGPU" width="320" /> | <img src="docs/screenshots/extra-look.png" alt="Extra Look and Backup" width="420" /> |

---

## Feature Matrix

| Category | Capabilities |
|---|---|
| **Performance Modes** | `Eco` / `Quiet` / `Balanced` / `Performance` / `Turbo` (dynamically filtered to what your model & AC/DC source actually support) + physical **Nitro** & **Mode** key interception |
| **Fan Control** | `Auto` / `Max` / interactive 60 FPS **Custom CPU & GPU Fan Curves** per profile, Fan Ramp Smoothing, CoolBoost toggle (where supported), and automatic **Anti-Throttle** thermal safety boost |
| **AMD Ryzen CPU** | Live `Vcore`, `PM STAPM / Slow / Fast`, `Radeon iGPU % / VRAM`, and customizable **Ryzen SMU** wattage & temperature limits (`Cool / Quiet / Balanced / Perf / Max` presets) via [PawnIO](https://pawnio.eu/) |
| **Intel Core CPU** | Lower-only safe **PL1 / PL2 Power Caps** (`MSR 0x610`, bounded by `MCHBAR 0x59A0` firmware ceiling) per profile + Windows EPP & CPU Boost modes via PawnIO |
| **NVIDIA GPU & MUX** | Strict **D3 sleep respect** (never wakes dGPU on battery), BIOS MUX (`Hybrid / Discrete`), automatic **Advanced Optimus (DDS)** detection, WhisperMode, Core/Mem OC, Thermal Target, and Clock Cap |
| **Display** | Dynamic refresh rate control (`60–240 Hz`), **Auto AC / Battery** switching, and **LCD Overdrive** |
| **Keyboard & Audio** | Auto-detects **4-Zone RGB** (ENEK HID / WMI effects + color picker + brightness) vs **Single-Color** stepped brightness + 30s Auto-Off, plus **DTS:X / TrueHarmony** presets |
| **Battery & System** | **80% Charge Limit**, Battery Calibration, Battery Health (`mWh` & cycles), Power-off USB Charging, Keep Awake, Microphone Level Pin, one-click **Stop/Restore Acer Services**, WMI BIOS Viewer, Boot Logo tool, JSON Backup, and privacy-safe Diagnostics ZIP |
| **Gaming & Safety** | **Per-App Auto Profiles** (`.exe` picker + running apps menu), **One-Click Scenes** (with AC/DC auto-switch), **UpdateLayeredWindow** fullscreen telemetry overlay (zero DLL injection), **Auto Anti-Cheat Pause** (unloads PawnIO automatically when Vanguard/FACEIT/EAC/BattlEye runs), and **CrashGuard** boot recovery |
| **Personalization** | Dark / Light / System themes, **4 Brand Accents** (`Nitro Orange`, `Nitro Red`, `Predator Blue`, `Emerald`) re-theming UI & `N` logo, Bilingual UI (**English / Russian**, auto-detected from Windows), and **100% manual** GitHub update check |

---

## Supported Hardware

N-Helper is designed to work generically across Acer gaming laptops without per-model hardcoding:

- **Acer Nitro 5** (`AN515-*`, `AN517-*`)
- **Acer Nitro 16 / 17** (`AN16-*`, `AN17-*`)
- **Acer Nitro V 15 / V 16** (`ANV15-*`, `ANV16-*`)
- **Acer Predator Helios / Neo / Triton** (`PH315-*`, `PH16-*`, `PHN16-*`, `PT*`)
- **CPUs:** AMD Ryzen Mobile (4000–8000 / Ryzen AI) & Intel Core Mobile (10th–14th Gen / Core Ultra)

> Not seeing a feature on your specific model? Open a [Model Support Issue](https://github.com/dxrk666/N-Helper/issues/new?template=model_support.yml) and attach `NHelper-Diagnostics-*.zip` from **Extra → System → Diagnostics** (serial numbers and hardware UUIDs are automatically stripped).

---

## Installation

1. **Download the latest release:** Grab `NHelper-v1.1.0-win-x64.zip` (~2.2 MB) from [GitHub Releases](https://github.com/dxrk666/N-Helper/releases/latest) and extract `NHelper.exe` to a permanent folder (e.g. `C:\NHelper\NHelper.exe`).
2. **Install .NET 10 Desktop Runtime (x64):** Required once on Windows — [Download from Microsoft](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) (*".NET Desktop Runtime 10.x — Windows x64"*).
3. *(Optional)* **Install PawnIO Driver:** Needed only if you want direct CPU wattage/Vcore telemetry, AMD Ryzen SMU limits, or Intel PL1/PL2 caps — [Download signed driver from pawnio.eu](https://pawnio.eu/). N-Helper runs cleanly without it using Acer EC/WMI alone.
4. **Run `NHelper.exe`:** Grant UAC administrator elevation (needed for Acer WMI/EC control and scheduled startup), enable **Run on Startup**, and optionally click **Extra → System → Stop & Disable** to stop stock Acer background services from conflicting with N-Helper.

---

## Safety, Privacy & Anti-Cheat

- **Zero background network traffic:** N-Helper never phones home, sends analytics, or auto-downloads binaries. Update checks run **only** when you click the version number or **Check for Updates** and simply open GitHub Releases in your browser.
- **Anti-Cheat Friendly:**
  - The fullscreen telemetry bar uses Win32 `UpdateLayeredWindow` with **zero DLL injection**.
  - **Auto Anti-Cheat Pause** detects running anti-cheat processes (Vanguard, FACEIT, EAC, BattlEye, etc.), cleanly closes every handle, and stops/unloads `PawnIO.sys` until the game closes.
- **Safe First-Run Defaults:** CPU power tuning, GPU overclocking, and battery charge limits stay untouched at stock until you explicitly opt in. Intel caps are lower-only (never above firmware ceilings), and **CrashGuard** reverts custom tuning automatically if the system crashes unexpectedly.

---

## Building From Source

Requires [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) on Windows:

```powershell
git clone https://github.com/dxrk666/N-Helper.git
cd N-Helper

# Run full unit test suite (333 tests)
dotnet test tests/NHelper.Tests/NHelper.Tests.csproj -c Release

# Build lightweight single-file executable (~2.2 MB)
dotnet publish app/NHelper.csproj -c Release -r win-x64 --no-self-contained -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o dist
```

---

## Disclaimer

- N-Helper is an independent open-source project and is not affiliated with, endorsed by, or supported by Acer Inc.
- This tool interacts directly with low-level hardware interfaces (Acer WMI/EC, AMD SMU, Intel power limits, NVIDIA NVAPI/NVML, PawnIO, BIOS settings, and EFI boot logo).
- Incorrect power, thermal, fan, or BIOS changes can cause instability, hardware issues, or trigger BitLocker recovery.
- Provided "as is", without warranty of any kind — use at your own risk.

---

## Credits & License

- **License:** [MIT License](LICENSE) — completely free and open-source.
- **Inspired by:** The minimalist tray-first UX philosophy of [G-Helper](https://github.com/seerge/g-helper) (clean-room MIT implementation; zero GPL code or assets used).
- **Hardware Telemetry Modules:** Unmodified LGPL-2.1 PawnIO modules from [PawnIO.Modules](https://github.com/namazso/PawnIO.Modules) (license bundled in `assets/pawnio/COPYING`).
