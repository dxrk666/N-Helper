<p align="center">
  <img src="docs/screenshots/logo.png" alt="N-Helper Logo" width="96" />
</p>

<h1 align="center">N-Helper</h1>

<p align="center">
  <b>Lightweight, open-source hardware control utility for Acer Nitro &amp; Predator laptops.</b><br/>
  Single ~2.5 MB executable · ~25 MB idle RAM · Zero telemetry · MIT License
</p>

<p align="center">
  <a href="https://github.com/dxrk666/N-Helper/releases/latest"><img src="https://img.shields.io/github/v/release/dxrk666/N-Helper?style=flat-square&color=ff6b00&label=Release" alt="Latest Release" /></a>
  <a href="https://github.com/dxrk666/N-Helper/releases"><img src="https://img.shields.io/github/downloads/dxrk666/N-Helper/total?style=flat-square&label=Downloads&color=ff6b2b" alt="Total Downloads" /></a>
  <a href="https://github.com/dxrk666/N-Helper/actions/workflows/build.yml"><img src="https://img.shields.io/github/actions/workflow/status/dxrk666/N-Helper/build.yml?style=flat-square&label=CI%20Build" alt="Build Status" /></a>
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-MIT-blue?style=flat-square" alt="MIT License" /></a>
  <img src="https://img.shields.io/badge/Platform-Windows%2010%2F11%20x64-0078D6?style=flat-square" alt="Windows 10/11 x64" />
  <a href="https://github.com/sponsors/dxrk666"><img src="https://img.shields.io/badge/GitHub-Sponsors-ea4aaa?style=flat-square&logo=githubsponsors&logoColor=white" alt="GitHub Sponsors" /></a>
</p>

<p align="center">
  <a href="https://github.com/dxrk666/N-Helper/releases/latest"><b>Download Latest</b></a> ·
  <a href="#why-n-helper">Comparison</a> ·
  <a href="#adaptive-ui-across-every-acer-laptop">Adaptive UI</a> ·
  <a href="#feature-matrix">Features</a> ·
  <a href="#supported-hardware">Supported Hardware</a> ·
  <a href="#safety-privacy--anti-cheat">Safety</a> ·
  <a href="https://github.com/dxrk666/N-Helper/discussions">Discussions</a>
  <br/>
  <b>English</b> · <a href="README.ru.md">Русский</a>
</p>

---

<p align="center">
  <img src="docs/screenshots/amd-nitro-orange.png" alt="N-Helper AMD Nitro Orange Dark Mode" width="880" />
</p>

## Why N-Helper?

Official Acer NitroSense and PredatorSense rely on heavy Electron/UWP stacks and multiple background services. **N-Helper** is a clean-room, single-process WinForms replacement inspired by G-Helper for direct hardware control with minimal overhead.

| Metric | NitroSense / PredatorSense | N-Helper |
|---|---|---|
| **Footprint / Size** | ~300–500 MB installer + UWP/Electron stack | ~2.5 MB single executable (~1 MB ZIP) |
| **Idle RAM** | 300–600+ MB | ~25 MB |
| **Background Services** | Multiple persistent Acer & telemetry services | None (single tray process) |
| **Telemetry** | OEM analytics & background update daemons | Zero network calls (manual update check only) |
| **Hardware Control** | Fixed OEM presets, model-locked | Adaptive WMI/EC, custom fan curves, SMU/PL1-PL2, NVAPI, MUX, OSD |

---

## Adaptive UI Across Every Acer Laptop

N-Helper probes your laptop's real hardware interfaces (Acer WMI, EC HID, CPU vendor, GPU/MUX/Advanced Optimus, panel refresh rates, RGB vs single-color keyboard, CoolBoost, DTS) and hides unsupported controls automatically:

| Predator + Advanced Optimus + 240 Hz (`Predator Blue`) | iGPU-Only Compact Mode (`Light` + `Emerald`) |
| :---: | :---: |
| <img src="docs/screenshots/predator-blue.png" alt="Predator Blue Advanced Optimus" width="340" /> | <img src="docs/screenshots/light-igpu.png" alt="Light Mode iGPU" width="340" /> |

| Intel + 4-Zone RGB + CoolBoost (`Nitro Red`) | Brand Accents, Themes &amp; Manual Updates |
| :---: | :---: |
| <img src="docs/screenshots/intel-nitro-red-rgb.png" alt="Intel RGB Nitro Red" width="490" /> | <img src="docs/screenshots/extra-look.png" alt="Extra Look and Backup" width="351" /> |

<p align="center">
  <img src="docs/screenshots/telemetry-osd.png" alt="N-Helper Non-Injected Fullscreen Telemetry OSD" width="638" /><br/>
  <sub>OSD 2.0 — Non-injected Fullscreen Telemetry Overlay (Card &amp; Compact styles, live dGPU clock in MHz auto-hidden in D3 sleep, 10-segment load bars, 60s power sparklines · Win32 <code>UpdateLayeredWindow</code>)</sub>
</p>

---

## Feature Matrix

| Category | Capabilities |
|---|---|
| **Performance Modes** | NitroSense 3.x–5.0 `Eco` / `Quiet` / `Balanced` / `Performance` / `Turbo` (filtered by model & AC/DC, including automatic `WindowsPowerPlan` mode channel on legacy CoolBoost models with zero WMI `0x0B` writes) + dedicated-thread **Nitro** / **Mode** key hooks (`WH_KEYBOARD_LL` + `RawInput` `E0 75` fallback) with popup toggle |
| **Fan Control** | `Auto` / `Max` / 60 FPS **CPU & GPU curves** per profile, Fan Ramp Smoothing, **CoolBoost**, hardened **Anti-Throttle** boost (9 °C release hysteresis, 50 s hold/cooldown), **Custom Fan Failsafe** (CPU sensor loss → `Auto`), and non-disableable **95 °C / 98 °C** thermal floor (`>= 85%` at `95 °C`, `100%` at `98 °C`) |
| **AMD Ryzen CPU** | Live `Vcore`, `STAPM / Slow / Fast`, `Radeon iGPU % / VRAM`, and **Ryzen SMU** wattage/temp limits (5 presets) with automatic **stock PM-table baseline restore** (`STAPM / Slow / Fast / TempLimitC`) when leaving custom-limit profiles via [PawnIO](https://pawnio.eu/) for **Ryzen 4000/5000** (Renoir / Lucienne / Cezanne, mailbox `0x03B10564`, All-Core Curve Optimizer `0x55` on Cezanne) and **Rembrandt / Phoenix / Hawk Point+** (`0x03B10578`, CO `0x4C`) |
| **Intel Core CPU** | Lower-only **PL1 / PL2** power caps (`MSR 0x610`, bounded by `MCHBAR 0x59A0`), Windows EPP, and CPU Boost via PawnIO |
| **NVIDIA GPU & MUX** | Strict **D3 sleep** respect, BIOS MUX (`Hybrid / Discrete`), **Advanced Optimus (DDS)** detection, WhisperMode, OC, plus independent **Thermal Target** and **Clock Cap** at stock `0/0` offsets (without arming GPU OC or waking D3 GPUs) |
| **Display** | Refresh rate control, adaptive **Auto AC / Battery** switching, and **LCD Overdrive** |
| **Keyboard & Audio** | Auto **4-Zone RGB** (LightingHID `0xFF5A` / **NitroSense 3.1+ WMI** effects, color, quick brightness steps preserving per-zone colors; respects **Windows 11 Dynamic Lighting**) or **Single-Color** stepped brightness + 30s Auto-Off + non-polling `Fn` backlight sync; **DTS:X / TrueHarmony** presets |
| **Battery & System** | **80% Charge Limit**, Calibration (power-scheme protected), Health (`mWh` & cycles), USB Charging, Keep Awake, Mic Pin, Acer Services toggle, BIOS WMI viewer, Boot Logo, JSON Backup, redacted Diagnostics ZIP |
| **Gaming & Safety** | **Per-App Profiles**, **Scenes** (AC/DC auto-switch), **hardware-first bidirectional WinLock** (`Get/SetGamingProfile(0)` with software-hook fallback), non-injected **Telemetry OSD 2.0** (`Compact` & `Card` with live dGPU `MHz`, auto-hidden in D3), push-based **Auto Anti-Cheat Pause**, and **CrashGuard** recovery |
| **Personalization** | Dark / Light / System themes, **4 Brand Accents** (`Nitro Orange`, `Nitro Red`, `Predator Blue`, `Emerald`), optional **Popup Fade In** (off by default), **EN / RU** UI, manual GitHub update check |

---

## Supported Hardware

N-Helper works generically across **NitroSense 3.x–5.0** and **PredatorSense** generations without per-model hardcoding (verified via offline model-matrix emulation across 80 OEM models / 14 hardware archetypes, including legacy CoolBoost laptops such as `AN515-45`):

- **Acer Nitro 5** (`AN515-*`, `AN517-*`)
- **Acer Nitro 16 / 17** (`AN16-*`, `AN17-*`)
- **Acer Nitro V 15 / V 16** (`ANV15-*`, `ANV16-*`)
- **Acer Predator Helios / Neo / Triton** (`PH315-*`, `PH16-*`, `PHN16-*`, `PT*`)
- **CPUs:** AMD Ryzen Mobile (4000–8000 / Ryzen AI — `Renoir / Lucienne / Cezanne`, `Rembrandt / Phoenix / Hawk Point+`) & Intel Core Mobile (10th–14th Gen / Core Ultra)

### Tested Models

- **Acer Nitro V 16** (`ANV16-41` — AMD Ryzen 7 8845HS, RTX 4050) — primary development machine, full support
- **Acer Nitro V 15** (`ANV15-51` — Intel Core i5-13420H, RTX 3050)
- **Acer Nitro 5** (`AN515-45` — AMD Ryzen 5000, legacy NitroSense 3.1 / CoolBoost) — verified via diagnostics replay

> Not seeing a feature on your model? Open a [Model Support Issue](https://github.com/dxrk666/N-Helper/issues/new?template=model_support.yml) and attach `NHelper-Diagnostics-*.zip` from **Extra → System → Diagnostics** (serial numbers, usernames, and hardware UUIDs are automatically redacted).

---

## Installation

1. **Download the latest release:** Grab `NHelper-vX.Y.Z-win-x64.zip` (~1 MB ZIP / ~2.5 MB single executable) from [GitHub Releases](https://github.com/dxrk666/N-Helper/releases/latest) and extract `NHelper.exe` to a permanent folder (e.g. `C:\NHelper\NHelper.exe`). The archive includes `NHelper.exe`, `LICENSE` (MIT), and `COPYING` (LGPL-2.1 for PawnIO modules).
2. **Install .NET 10 Desktop Runtime (x64):** Required once on Windows — [Download from Microsoft](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) (*".NET Desktop Runtime 10.x — Windows x64"*).
3. *(Optional)* **Install PawnIO Driver:** Needed only for direct CPU wattage/Vcore telemetry, AMD Ryzen SMU limits, or Intel PL1/PL2 caps — [Download signed driver from pawnio.eu](https://pawnio.eu/). N-Helper runs cleanly without it using Acer EC/WMI alone.
4. **Run `NHelper.exe`:** Grant UAC administrator elevation (needed for Acer WMI/EC control and scheduled startup), enable **Run on Startup**, and optionally click **Extra → System → Stop & Disable** to stop stock Acer background services from conflicting with N-Helper.

---

## Safety, Privacy & Anti-Cheat

- **Zero Background Network Traffic:** N-Helper sends no analytics and never auto-downloads binaries. Update checks run only on explicit click and open GitHub Releases in your browser.
- **Anti-Cheat Friendly:**
  - The fullscreen telemetry bar uses Win32 `UpdateLayeredWindow` with **zero DLL injection**.
  - **Auto Anti-Cheat Pause** watches anti-cheat processes (Vanguard, FACEIT, EAC, BattlEye, etc.), closes every handle, and stops/unloads `PawnIO.sys` until the game exits.
- **Safe First-Run Defaults:** CPU power tuning, GPU overclocking, battery charge limits, direct EC probing, dangerous BIOS edits, and Boot Logo writes stay untouched until explicitly opted in. Thermal Target and Clock Cap work independently at stock `0/0` offsets without arming GPU OC, Intel caps are lower-only, **Custom Fan Failsafe** resets to `Auto` on CPU sensor loss with a non-disableable **95 °C / 98 °C** thermal floor (`>= 85%` at `95 °C`, `100%` at `98 °C`), and **CrashGuard** reverts custom tuning after an unexpected crash.
- **Unsigned Open-Source Binary:** Release binaries are built publicly in GitHub Actions without a paid code-signing certificate, so Windows SmartScreen or heuristic antivirus engines may report a false positive. Verify downloads via **GitHub Build Provenance attestation** (`gh attestation verify NHelper-vX.Y.Z-win-x64.zip --repo dxrk666/N-Helper`) and `SHA256SUMS.txt` on the release page, or build from source yourself.

---

## Building From Source

Requires [.NET 10 SDK](https://dotnet.microsoft.com/en-us/download/dotnet/10.0) on Windows:

```powershell
git clone https://github.com/dxrk666/N-Helper.git
cd N-Helper

# Run full unit test suite (999 tests)
dotnet test tests/NHelper.Tests/NHelper.Tests.csproj -c Release

# Build lightweight single-file executable (~2.5 MB)
dotnet publish app/NHelper.csproj -c Release -r win-x64 --no-self-contained -p:PublishSingleFile=true -p:DebugType=None -p:DebugSymbols=false -o dist
```

### Offline Hardware Emulation & Diagnostics Replay

```powershell
# Launch UI against a built-in virtual model archetype (e.g. anv16-41, an515-45, ph16-71)
NHelper.exe --simulate anv16-41

# Launch UI against a local NitroSense 3/4/5 OEM .ini profile
NHelper.exe --simulate-ini path\to\model.ini

# Replay a user NHelper-Diagnostics-*.zip bundle offline
NHelper.exe --replay path\to\NHelper-Diagnostics-*.zip

# Run headless model-matrix smoke suite
NHelper.exe --simulate-smoke [--ini-dir <dir>] [--replay-zip <zip>]
```

All simulation and replay modes run strictly isolated in memory from host WMI/EC/PawnIO transports, persisted settings, and any live tray instance.

---

## Disclaimer

> [!WARNING]
> - **Not affiliated with Acer Inc.:** N-Helper is an independent open-source project and is not endorsed or supported by Acer.
> - **Low-level hardware access:** This tool interacts directly with Acer WMI/EC, AMD SMU, Intel power limits, NVIDIA NVAPI/NVML, PawnIO, BIOS settings, and EFI boot logo.
> - **Stability & BitLocker risk:** Incorrect power, thermal, fan, or BIOS changes can cause instability, hardware issues, or trigger BitLocker recovery.
> - **No warranty:** Provided "as is", without warranty of any kind — use at your own risk.

---

## Support

Have a question, feature idea, or laptop compatibility report? Join [GitHub Discussions](https://github.com/dxrk666/N-Helper/discussions).

N-Helper is and will remain free and open-source under the MIT license. If you want to support ongoing development — including funding a Windows code-signing certificate to remove SmartScreen warnings — you can sponsor the project via [GitHub Sponsors](https://github.com/sponsors/dxrk666).

---

## Credits & License

- **License:** [MIT License](LICENSE) — free and open-source.
- **Inspired by:** The minimalist tray-first UX of [G-Helper](https://github.com/seerge/g-helper) (clean-room MIT implementation; zero GPL code or assets used).
- **Hardware Telemetry Modules:** Unmodified LGPL-2.1 PawnIO modules from [PawnIO.Modules](https://github.com/namazso/PawnIO.Modules) (`COPYING` is bundled in the release ZIP and in [`assets/pawnio/COPYING`](assets/pawnio/COPYING)):

| Module | SHA-256 |
|---|---|
| `AMDFamily17.bin` | `DAE74615761B78BDF064DFB3E136252DDCC6FC727D88F14738D0E5800D427A91` |
| `IntelMCHBAR.bin` | `3F82B832D99B4AAC37D2A20FDB7C9BAA2A3BC0488612C9019C9484EB0E8A6EAE` |
| `IntelMSR.bin` | `30A5A302283DE1E080DFEE99E686ECA91D7E53E911095CB91A320FB961F1CE12` |
| `RyzenSMU.bin` | `301D9CA397108E09F31BFBD5AC4C9BB4F352A5DE68532C32DB3BA7DDCDE93450` |
