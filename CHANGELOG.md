# Changelog

All notable changes to **N-Helper** are documented in this file.

## [1.4.0] - 2026-12-29

- **Legacy NitroSense 3.x & Broad Acer Hardware Support:**
  - Added automatic `WindowsPowerPlan` power-mode channel for legacy NitroSense 3.x / CoolBoost models (e.g., Nitro `AN515-45`, BIOS `V1.08`) with zero WMI `0x0B` writes, including when `ManageCpuPower` is disabled.
  - Added NitroSense 3.1 4-zone WMI RGB support and Row A1b quick brightness steps (`0% / 25 / 50 / 75 / 100`) preserving per-zone colors.
  - Added non-polling `Fn` keyboard backlight synchronization via legacy raw keyboard scan codes (`E0 6F` / `E0 70`) and firmware `APGeEvent` backlight hotkey notifications, plus `EcProbe` v16.
- **Hardware-First WinLock:**
  - Unified bidirectional hardware WinLock via `GetGamingProfile(0)` / `SetGamingProfile(0)` (`0x00000002` lock / `0x01000002` unlock) serialized with `_winLockIoGate` (without polling), post-show async popup sync (`RefreshAsyncStateOnPopupShown`), UI-thread button refresh, and automatic software `WH_KEYBOARD_LL` fallback when hardware WinLock is unsupported or refused by BIOS.
- **Nitro Key Hook & Popup Toggle Reliability:**
  - Moved `WH_KEYBOARD_LL` (`SetWindowsHookEx` / `UnhookWindowsHookEx`) in `NitroKeyHook` onto a dedicated background thread with its own Win32 `GetMessage` / `DispatchMessage` loop and microsecond-fast `HookCallback` (moving logging and event dispatch off the hook thread) to prevent Windows' silent `LowLevelHooksTimeout` detach during UI work.
  - Added `RimTypeKeyboard` raw-input fallback recognizing Nitro key-down (`E0 75` / scan code `117`, plus `175` and `236`) deduplicated through `_nitroKeyDebouncer` while keeping `WH_KEYBOARD_LL` key swallowing intact.
  - Made the Nitro key `open` action a reliable show/hide popup toggle across pinned and unpinned states with Win32 `IsWindowVisible` desync handling and a 250 ms `Deactivate` auto-hide race guard.
- **Anti-Throttle & AMD SMU Baseline Restore:**
  - Hardened Anti-Throttle with 9 °C release hysteresis, 50 s hold/cooldown pacing, WMI write deduplication, and clean pre-mode release.
  - Added automatic capture of stock Ryzen PM-table limits (`STAPM`, `Slow`, `Fast`, and `TempLimitC`) in `AmdRyzenSmuManager` and clean baseline restoration when switching to profiles without custom SMU limits.
- **Offline Hardware Emulation, Replay & Model-Matrix Testing:**
  - Added an in-memory virtual hardware backend (`app/Simulation/`: WMI, EC HID, Windows Power Plans, AMD SMU, LightingHID, and isolated in-memory settings) with strict host isolation from live daily-driver N-Helper instances, real hardware transports, and `%LOCALAPPDATA%` / `HKCU\Software\NHelper`.
  - Added `NitroSenseIniProfileLoader` (NitroSense 3 and NitroSense 4/5 OEM `.ini` schemas), `DiagnosticZipProfileLoader` (`NHelper-Diagnostics-*.zip` replay), a 10-archetype built-in `SimulationCatalog`, and CLI flags `--simulate`, `--simulate-ini`, `--replay`, and headless `--simulate-smoke` (`--ini-dir`, `--replay-zip`).
- **Tests:**
  - 999 tests total (+131 over `v1.3.5`), adding `AcerCapabilitiesTests`, `AcerSmbiosTests`, `AmdRyzenSmuTests`, `KeyboardRgbAndTimeoutTests`, `SimulationModelMatrixTests`, `SimulationProfileLoaderTests`, and `WinLockAndNitroKeyToggleTests`, plus headless model-matrix smoke verification across 80 OEM models / 14 hardware archetypes.

## [1.3.5] - 2026-12-25

- **Capabilities & Power Modes:**
  - Fail-closed defaults for `LcdOverdriveSupported`, `BatteryLimit80Supported`, and `CalibrationSupported`; suppress BIOS MUX when WMI advertises Advanced Optimus / DDS (`0x04`); validate low-byte WMI status across `GetGamingMiscSetting(0x0A)`, `GetGamingProfile(0)`, `APGeAction`, and `GetBatteryHealthControlStatus`.
  - Relabel `0x0901` as `Gpu2FanRpm`, fall back GPU temperature `0x0A01` → `0x0B01`, and exclude `SYS1`/`SYS2` bits from `Set`/`GetGamingFanBehavior` control masks and `Auto` readback.
  - Live EC HID / WMI AC and Battery Boost power-limit refresh on AC/DC switches, USB-C PD `StatusChange`, and `APGeEvent 8`/`9` via SMBIOS `0xAC` rec `0x0E` (`Two_AC_Support` / `PD_Support`), `APGeAction(0x0A)`, and `GetGamingSysInfo(0x02)`.
  - Strict EC HID and `ActionFunction7` mode routing (no fallback to legacy WMI `0x0B`), dynamic EC HID buffer sizing (`Max(FeatureLength, 65)`), and a D3-safe 30 s NVIDIA GPU OC watchdog with separate cooldown handling for `Applied`/`NvapiError` vs `Skipped`.
- **Battery & Power:**
  - Strict `BatteryControl` parsing: full little-endian `uint16` `uReturn`, reject `uFunctionList == 0xFF`, require exact `uFunctionStatus[i] == 1`.
  - Unify `BatteryLimit80` registry state across calibration, startup, and resume guards; protect Windows power-scheme settings (`BATACTIONCRIT`, `BATLEVELCRIT`, `BATLEVELRESERVE`, `HIBERNATEIDLE`, `STANDBYIDLE`) during calibration with persisted backup and crash-recovery restore; handle `APGeEvent 0x0B` and immediate AC→DC cancel/restore.
  - Validate `(uiOutput & 0xFF) == 0` on all `APGeAction` writes; decode the 4-bit CoolBoost / OperatingMode mask (`(raw >> 16) & 0x0F`), isolate CoolBoost on EC HID models, and sync CoolBoost on startup and resume.
- **Lighting:**
  - Preserve live keyboard backlight brightness across 30 s auto-off toggles and mode switches; require EC HID `>= 0.6` for EC backlight/auto-off and verify `0x84` hotkey support before enabling legacy WMI fallback.
  - Use array payloads for WMI `SetGamingLED` on SMBIOS `>= 2.86` (scalar fallback `< 2.86`) with inter-zone settle delays (`30 ms` WMI, `20 ms` LightingHID).
  - Generic `UsagePage 0xFF5A` LightingHID discovery with `HidP_GetCaps` exception cleanup, monotonic cache-generation invalidation on resume, Windows 11 Dynamic Lighting gating, and Raw Input Fn backlight sync (`0x7C`/`0x7D`/`0x89`/`0x8A`) with unsigned `ulong` bounds checks.
- **Display & Misc:**
  - Fail-closed `GpuMuxSupported` and `DtsAvailable` defaults; atomic `SetBounds` popup anchoring to prevent transient dips below the taskbar.
  - Strict `gmOutput` check on `LCD Overdrive` writes, read-only `LCD Overdrive` resume sync, and `LcdOverdriveSupported` gating in App Profile rules.
  - Adaptive battery refresh-rate selection (`60 Hz` → highest `<= 60 Hz` → lowest supported rate) replacing hardcoded `60 Hz`.
  - Async `BootLogo.IsSupported` gating in `ExtraForm`, retryable D3-safe `NvidiaDds` probe with targeted resume re-probe, WMI Boot Sound (`0x06`) 2-bit codec for SMBIOS `>= 2.96`, and `EcProbe` v15.
- **Tests:**
  - 868 tests total (+81 over `v1.3.4`), adding `AcerEcHidTests`, `DisplayManagerTests`, `LightingHardeningTests`, and `V135HardeningTests`.

## [1.3.4] - 2026-12-24

- **EC Fan Protocol & Topology (Issue #5):**
  - Added dynamic fan topology detection via `GetGamingSysInfo(0)` (`TryParseFanTopology` / `BuildFanBehaviorPayload`, off the UI STA thread) ([#5](https://github.com/dxrk666/N-Helper/issues/5)) so CPU+GPU1 laptops such as Acer Nitro V 16 (`ANV16-41`) send exact `0x410009` / `0x820009` / `0xC30009` behavior payloads while retaining automatic fallback to legacy `0x0F` payloads on older firmware.
  - Restricted `SetGamingFanSpeed` writes to detected fan channels only (CPU `1`, GPU1 `4`, and GPU2 `5` where present — eliminating invalid `SYS1` device `2` writes on ANV16-41), validated `(gmOutput & 0xFF) == 0` with `30 ms` EC settle pacing (`WmiWriteSettleMs`) outside `_transport.ExecuteLocked`, and deduplicated repeated WMI behavior/speed failure logs with recovery reset.
  - Fixed `GetGamingFanBehavior` `Auto` readback to probe topology mask `0x09` first, fall back through `0x0F` and per-fan `0x01` + `0x08` (GPU1) before legacy `0x04`/`0x02`, require both `cpuMode == 1 && gpuMode == 1` on combined queries, and try the alternate `Auto` mask (`0x410009` ↔ `0x41000F`) on persistent mismatch.
- **Power Mode WMI & Auto Fan Self-Heal:**
  - Updated `AcerPowerModeService.SetPowerModeViaWmi` to check `(gmOutput & 0xFF) == 0` via `TryInvokeGamingRaw`, log `[WARN]` without sleeping on firmware rejection, and apply `30 ms` EC settle after each accepted write.
  - Hardened `NHelperEngine` fan recovery so `_pendingAutoFanReassert` and `_antiThrottleOverridingAuto` stay armed until `SetFansHardwareAsync(FanProfile.Auto)` succeeds (including `Quiet`/`Eco` locked modes, `anti-throttle:release`/`grace`/`off`, and `sensor-fault`), bounded by a 5-retry cap (`MaxAutoFanReassertRetries = 5`) with a single summary `[WARN]` and reset on explicit mode/fan actions or a new Anti-Throttle cycle.
  - Started the 8-second Anti-Throttle grace window on explicit `Fan Curves -> Auto` (`SetFanModeCoreAsync(AppFanMode.Auto)`) via a dedicated monotonic timestamp (`_lastFanAutoGraceTickMs`) without affecting AMD SMU EC settle timing.
- **Tests:**
  - Added `V134FanLatchTests` (**787** tests total, +36 over `v1.3.3`) covering topology parsing/payloads, `0x08` GPU1 readback and `0x09`↔`0x0F` fallback, WMI power-mode status & `30 ms` settle, `Auto` self-heal with 5-retry cap and real-service log deduplication, and manual `Fan Curves -> Auto` grace window.

## [1.3.3] - 2026-12-21

- **Anti-Throttle & Post-Game Fan Stability:**
  - Added a 3-tick engage dwell (`RequiredEngageTicks = 3`, ~4.5 s) to ignore brief single-core Ryzen `Tctl` idle spikes, paired with an 8-second monotonic (`Environment.TickCount64`) post-mode-switch / startup / resume grace window that resets dwell.
  - Switched the default Anti-Throttle threshold to hardware-aware defaults (`95 °C` AMD / `100 °C` Intel, slider extended to `100 °C`) without overwriting saved preferences, reset dwell/state on transition to `Custom`, and fixed the `_powerGate` race in `SetAntiThrottle(false)`.
- **CPU Power, AMD SMU & Windows Power Overlay:**
  - Fixed AMD SMU revert on `app:restore` when `ManageAmdSmu=1` and the restored profile uses default limits (`!HasSavedFor`, e.g. after CPU tab Reset), plus `[INFO]` logging when `ReapplyIfManagedCore` skips a profile without saved custom limits.
  - Added dirty flags in `FansPowerForm.ApplyCpuSettingsAsync` to prevent unintended `PERFEPP` / `PERFBOOSTMODE` overwrites when applying AMD SMU, and changed `ApplyEppAsync(bool, int)` / `ApplyBoostModeAsync(bool, int)` to per-power-source (AC or DC only) writes.
  - Added a non-intrusive read-only warning (`NH_WinOverlayBestPerfWarn`, EN/RU 1:1 parity) in the CPU tab when the Windows AC `Best Performance` power overlay (`ded574b5-45a0-4f42-8737-46345c09c238`) is active.
- **EC Fan Readback & App Profiles:**
  - Increased `PowerModeFanSettleMs` from `28 ms` to `120 ms`.
  - Updated fallback `GetGamingFanBehavior(0x01)` to probe GPU fan channels (`0x04` / `0x02`) and log a one-time CPU-only info message when GPU readback is unavailable instead of blindly assuming GPU `Auto`.
  - Updated `AppProfileCoordinator` to snapshot and restore `ActiveSceneId` via `SceneStore.SetActiveStateOnly` without re-applying the scene or bumping `SceneRequest`.
- **Tests:**
  - Added `V133FixesTests` and expanded `CpuPowerManagerTests` / `AcerWmiServicesTests` (**751** tests total, +24 over `v1.3.2`).

## [1.3.2] - 2026-12-20

- **AMD SMU & ACPI Race Fix (`DRIVER_POWER_STATE_FAILURE 0x9F`):**
  - Eliminated the hardware race condition between Acer EC WMI power-profile switches (`EC0._Q20` → `\_SB.A018`) and direct `PawnIO` (`RyzenSMU`) MP1 mailbox writes on AMD Ryzen laptops: complete WMI/EC mode, CoolBoost, and fan transitions before AMD SMU writes across `SetPowerModeCoreAsync`, `ApplyStartupHardwareAsync`, and `HandleResumeAsync`, and schedule deferred AMD SMU reapply with an 800 ms settle window on monotonic clocks (`Environment.TickCount64`), debounced generation/CTS tracking, atomic scheduling inside `_powerGate` (with in-gate `onBattery` snapshot), and end-to-end `CancellationToken` propagation through `AmdRyzenSmuManager` (including cancellable `WaitHandle.WaitOne` busy-retry waits).
  - Deduplicated back-to-back AMD SMU writes on per-app profile activation (`ApplySceneAsync` + `TryApplyAmdSmuPresetAsync` in `AppProfileCoordinator`) into a single deferred apply with automatic fallback to `ScheduleAmdSmuReapplyAsync` on invalid/unavailable presets.
  - Added a monotonic 1500 ms SMU polling silence window (`PawnIo.SuppressSmuPollingFor` / `BeginSmuPollingSuppressionScope`) engaged before EC mode switches and held until deferred SMU apply finishes, pausing `ReadRyzenPmTable` (`TelemetryPoller` extended telemetry) and `PawnIo.ReadAmdSmn` (PCI `0xB8`/`0xBC` Tctl reads in `AmdCpuTelemetry`, falling back to EC temp while preserving RAPL/APERF MSR reads).
  - Hardened `AmdRyzenSmuManager` MP1 mailbox handling (preserving `v1.3.1` Ryzen 4000/5000 `0x03B10564` compatibility): check `mp1AddrRsp == 0` before any write, release `Global\Access_PCI` cleanly during cancellable 300 ms soft retries (up to 2 retries, with distinct PCI-mutex vs mailbox-busy warnings), immediately abort remaining commands in the series on timeout or `IoError`, and restrict `PsmuCmdSetStapmFallback (0x31)` strictly to explicit non-zero SMU rejections on families where `MP1 0x14` is not yet confirmed (never on `rsp == 0`).
- **CrashGuard Hardening:**
  - Closed `CrashGuard` blind spots for `TuningDomains.AmdSmu`: kept `AmdSmu` armed under `Kernel-Power` EventID 41 verification across both manual tray exits (`MarkCleanOnManualTrayExit`) and Windows shutdowns (`TrayApplicationContext.OnSessionEnded` now invokes `CrashGuard.MarkSessionEnded()` before `_engine.Dispose()`, preserving fresh EventID 41 baselines while avoiding false positives on normal shutdowns).
  - Routed `FansPowerForm`'s `ManageAmdSmu` checkbox through `AmdRyzenSmuManager.IsManaged` so disabling AMD SMU management immediately clears `CrashGuard_Dirty_AmdSmu`.
- **Global Hotkeys & Localization (Issue #3):**
  - Fixed global shortcut reset in `ExtraForm` ([#3](https://github.com/dxrk666/N-Helper/issues/3)): separated **Clear** (`Очистить`) and **Reset** (`Сбросить` → restores shipped defaults via `HotkeyDefaults.ResetToDefault`), added `Backspace`/`Delete` clearing and `Esc` cancel in capture mode with a localized hint, persisted `""` on clear so `EnsureSeeded()` never resurrects deleted shortcuts, automatically cleared conflicting duplicate bindings across rows on assign and reset, and localized unbound shortcut display (`None` / `Нет`) with 1:1 EN/RU parity in `Strings.en.xml` and `Strings.ru.xml`.
- **Tests:**
  - Added `V132FixesTests` (23 tests, 727 total) covering deferred WMI→SMU ordering inside `_powerGate`, rapid-switch debounce, `CancellationToken` abort during 300 ms retry and between CO/Apply, monotonic `TickCount64` suppression of `ReadRyzenPmTable` & `ReadAmdSmn`, `mp1AddrRsp == 0` / `IoError` / `PSMU 0x31` / Cezanne `0x03B10564` guards, `CrashGuard` manual-exit/`SessionEnded`/`FansPowerForm` flows, and Issue #3 hotkey reset/duplicate-clearing/localization.

## [1.3.1] - 2026-12-19

- **Added / UI:**
  - Optional smooth Fade In animation for `MainPopupForm` (~165 ms ease-out `PopupFadeIn`, off by default, bypassed in `--capture` / preview modes, toggleable in **Extra → Look & Backup**, Issue #2).
  - Multi-line wrapping and tooltips on CPU/GPU feedback labels in `FansPowerForm`, plus full EN/RU localization for AMD SMU status messages (with distinct partial-apply display).
  - **OSD 2.0:** display live dGPU core clock (`DgpuClockMhz` from NVML in MHz) in both **Compact** and **Card** styles when `ShowPowerClock` is enabled, automatically hidden during `dGPU D3` sleep or `<= 0` MHz, with a dedicated `"3000MHz"` fixed-width slot to prevent horizontal jitter (and refreshed `docs/screenshots/telemetry-osd.png`).
- **Hardware & Engine Safety:**
  - Custom-mode CPU sensor failsafe: holds on 1–2 missing ticks and latches hardware fans to Auto after 3 consecutive `CpuTempC <= 0` ticks even when Anti-Throttle is off, while respecting `GpuSleepingD3`.
  - Non-disableable hardware thermal floor (`CPU >= 95 °C → >= 85%`, `>= 98 °C → 100%`) with curve chart guide, plus `SaveAndApplyCurvesAsync` TOCTOU guard inside `_powerGate`.
  - Serialized `AcerWmiTransport.TryGetClassMethods` locking and deduplicated COM `Dispose` warnings; `SetFansAsync` / `SetCustomFansAsync` short-circuit on failed `behavior` and return `false` on `OperationCanceledException`.
  - Ordered `NHelperEngine` startup pipeline preserving saved `LastPowerProfile`.
  - **GPU Tuning, `CrashGuard` & Localization:** decouple `GpuThermalTarget` and `GpuClockLimit` from `ManageGpuClocks` so `0/0` offset profiles apply and reassert thermal target / clock cap across startup, mode switches, scenes, and resume without false errors or waking D3 GPUs; defer disabling `ManageGpuClocks` until after `TryClearAppliedOffsets` succeeds; keep `CrashGuard` `GpuOc` armed strictly for non-zero P0 clock deltas; remove the obsolete `'N-Helper manages GPU clocks'` message and dead `Loc_ManageGpuTuning` key; localize all user-facing messages across `NvidiaGpuManager`, `GpuThermalTarget`, `GpuClockLimit`, and GPU tab feedback in EN/RU.
- **PawnIO, SMU, Anti-Cheat & Power:**
  - Added 45s per-channel `LoadModule` failure backoff in `PawnIo`, and driver responsiveness verification in `ResumeDriverAsync` before clearing `AntiCheatPaused = 0`.
  - Wired `AmdRyzenSmuManager.ResetVerificationCache()` on pause/close and added explicit `PartialSuccess` metadata keeping `CrashGuard` armed on partial writes.
  - Subscribed `AntiCheatCoordinator` to `PawnIoStateChanged` for immediate re-pause in WMI push mode, and added pre-mutex stale-version check in `CpuPowerManager`.
  - **AMD SMU (Ryzen 4000/5000 — `AN515-45`):** route `Mp1AddrRsp` to `0x03B10564` for Renoir (`1`), Lucienne (`22`), and Cezanne (`13`) while preserving `0x03B10578` for Rembrandt / Phoenix / Hawk Point and newer (plus `null` fallback); dispatch All-Core Curve Optimizer via MP1 `0x55` on Cezanne, reject unsupported Zen 2 (`1`/`22`) cleanly before MP1 writes, key MP1 mailbox verification by response register address, and localize CO feedback in EN/RU.
- **Backup, BootLogo, CrashGuard & Diagnostics:**
  - Hardened `SettingsBackupManager` to exclude dangerous opt-in/ESP/anti-cheat keys (`BiosAccessEnabled`, `BiosDangerousEnabled`, `ManageGpuClocks`, `ManageAmdSmu`, `AmdCoOffset`, `AutoAntiCheatProcesses`, `KbBootLogo*`, `CpuPowerCap*`), enforce `Product == "N-Helper"` and strict `int` validation, fix `ExportToFile` count, and add transactional rollback on failed `TrySave` without firing `AppEvents`; updated `SettingsManager.Get<T>` to use `CultureInfo.InvariantCulture`.
  - Hardened `BootLogo` with `LogoLock`, atomic FAT32 `.bak` swap + rollback, ANV16 status `0`/`8` check via `AcerWmiTransport`, `Restore` switch-check guard, and `Read()` `.jpg → .gif` fallback.
  - Fixed `CrashGuard` `MarkCleanOnManualTrayExit` ordering and `HasUnexpectedShutdownAfter` `TimeCreated == null` scan budget; hooked `TaskScheduler.UnobservedTaskException` and logged startup/IPC warnings in `Program.cs`; protected all UI `async void` pre-`try` lines.
  - **Settings & Backup (`GpuMemory_{profile}`):** unify `GpuMem_{profile}` and `GpuMemory_{profile}` on canonical `GpuMemory_{profile}` across `FansPowerForm`, `NHelperEngine`, `NvidiaGpuManager`, and `SettingsBackupManager` with coexistence-safe fallback reads, idempotent startup migration, and legacy-key normalization + shadow-key cleanup on backup export/import.
- **Release Hygiene & CI:**
  - Bundled LGPL-2.1 `assets/pawnio/COPYING` in the release ZIP with archive verification, enabled GitHub Build Provenance (`actions/attest-build-provenance`), added MSBuild `NuGetAudit` + JSON vulnerable-package gate in CI, pinned PawnIO `.bin` SHA-256 hashes in READMEs and unit tests, and backfilled `1.1.0`–`1.2.1` changelog history.

## [1.3.0] - 2026-12-18

- **OSD 2.0 (Telemetry Overlay):**
  - 2 customizable layouts: **Compact** (single-row bar with crisp 1px vertical dividers) and **Card** (two-row layout with 10-segment load bars and 60s rolling power sparklines).
  - 3 color modes (**Theme Accent**, **Thermal**, **Monochrome**), background opacity `0–100%` (including frameless `0%` mode with 1px text drop shadow at `<= 25%`), `80–150%` scale, and per-metric visibility toggles (`CPU`, `dGPU`, `iGPU`, `Fans`, `Power & Clock`).
  - Smart `dGPU D3 + iGPU` sleep handling and flicker-free live updates via `UpdateLayeredWindow` with anti-cheat invariants preserved (`PawnIo.IsAntiCheatPaused` hides CPU watts and CPU graph cleanly).
- **Fans & Power:**
  - Atomic `PowerProfile` + `FanMode` transitions, `gmOutput` validation and `GetGamingFanBehavior` readback verification, compact non-spammy transition logging, and `Anti-Throttle` defaulted to `false` on fresh installs (Issue #1 feedback).
- **Keyboard:**
  - 4-Zone RGB Static lighting controls (preserving simple single-color mode and keeping single-color laptop models isolated) plus unified 30-second backlight auto-off timeout (`EC HID` / `APGeAction`) with `KbTimeoutRefused` safety guard.
- **UI & Stability:**
  - Coalesced Acer background service checks with cancellation on `Dispose`, WCAG `>= 4.5` contrast for warning text across Dark/Light themes, state-aware accent inversion on Acer service Stop/Restore buttons (Issue #1 feedback), and migration to `NativeMemory` in `CpuPowerManager`.

## [1.2.1] - 2026-12-18

- **Hardware & Logging Fixes:**
  - Fixed WMI keyboard backlight restore and Quiet fan reset behavior on Acer Nitro `AN515-45`.
  - Deduplicated repeated PawnIO log entries and improved diagnostics/power reporting.
- **UX & Visual Polish:**
  - Refined layouts, labels, and state synchronization across `MainPopupForm`, `FansPowerForm`, `ExtraForm`, and `SceneEditorDialog`, and refreshed README screenshots for `v1.2.1`.

## [1.2.0] - 2026-12-17

- **Native Fn OSD:**
  - Added event-driven Fn toggle OSD notifications for microphone mute (`MicrophoneWatcher` via Core Audio) and touchpad lock (`TouchpadWatcher` via `APGeEvent` and Precision TouchPad state), backed by debounced `FnToggleStateTracker`.
- **CPU Power & Boost:**
  - Applied Windows Energy Performance Preference (`PERFEPP` / `PERFEPP1`) and CPU Turbo Boost (`PERFBOOSTMODE` / `PERFBOOSTMODE1`) via `powrprof.dll` / `powercfg` and synced UI controls.
- **Autostart, Focus & Mode LED Colors (`v1.1.1`):**
  - Passed `--minimized` in Task Scheduler autostart XML with automatic migration of existing tasks for silent tray startup.
  - Added lock-free `KeyEventDebouncer` for Nitro/Mode hardware keys and replaced `TopMost` toggles with `WindowActivationHelper` (`AttachThreadInput` + anti-cheat-gated `SendInput`).
  - Updated active performance mode LED colors (`Quiet`, `Balanced`, `Performance`, `Turbo`, `Eco`) across tiles, OSD, and `ModeLetter` tray icons with WCAG contrast adaptation.
- **Support:**
  - Added GitHub Sponsors funding configuration, README links, and UI button.

## [1.1.0] - 2026-12-14

- **WMI MTA Transport & Caching:**
  - Extracted `IAcerWmiTransport` / `AcerWmiTransport` to isolate `root\WMI` calls off the UI STA thread, split WMI services (power mode, fan telemetry, battery, keyboard backlight, display MUX), cached `APGeAction`, and coalesced USB charging writes to eliminate UI stalls.
- **Engine & Lighting Architecture:**
  - Extracted `AntiCheatCoordinator`, `AppProfileCoordinator`, `TelemetryPoller`, `InputEventsCoordinator`, and `PreviewStateFactory` from `NHelperEngine`.
  - Decomposed `LightingSync` into `ScreenColorCapture`, `SpectrumAnalyzer`, `SoundEnvelope`, `WasapiAudioCapture`, and `LightingPresetRestorer`.
- **UI, Safety & Privacy Hardening:**
  - Eliminated GDI font/control leaks, stopped inactive timers, and prevented window flicker on state changes.
  - Hardened `EcProbe`, BIOS BitLocker/password guards, and `BootLogo` opt-in checks, and closed diagnostics redaction bypasses across JSON objects, EC probe output, logs, and ZIP exports.
- **Tests:**
  - Added xUnit suites for Acer WMI services, engine coordinators, lighting DSP/color math, and pre-release regressions, and suppressed live file logging during test runs.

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
