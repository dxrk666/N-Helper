using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Win32;
using NHelper.Diagnostics;
using NHelper.Engine;
using NHelper.Enums;
using NHelper.Hooks;
using NHelper.Localization;
using NHelper.Managers;
using NHelper.Simulation;
using NHelper.Ui;
using Xunit;

namespace NHelper.Tests;

[Collection("AppEventsStatic")]
public sealed class WinLockAndNitroKeyToggleTests
{
    private sealed class LogCaptureScope : IDisposable
    {
        private readonly Action<string>? _previousSink;
        private readonly ConcurrentQueue<string> _lines = new();

        public LogCaptureScope()
        {
            _previousSink = Logger.SimulationLogSink;
            Logger.SimulationLogSink = line =>
            {
                _lines.Enqueue(line);
                _previousSink?.Invoke(line);
            };
        }

        public IReadOnlyList<string> Lines => _lines.ToArray();

        public void Dispose()
        {
            Logger.SimulationLogSink = _previousSink;
        }
    }

    private sealed class RegistryValueGuard : IDisposable
    {
        private readonly bool _accessible;
        private readonly bool _subKeyExisted;
        private readonly Dictionary<string, (bool Exists, object? Value, RegistryValueKind Kind)> _saved = new();

        public RegistryValueGuard(params string[] valueNames)
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(AppIdentity.RegPath, writable: false);
                _accessible = true;
                _subKeyExisted = key != null;
                foreach (var name in valueNames)
                {
                    var val = key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    _saved[name] = val != null
                        ? (true, val, key!.GetValueKind(name))
                        : (false, null, RegistryValueKind.Unknown);
                }
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException)
            {
                _accessible = false;
            }
        }

        public void Dispose()
        {
            if (!_accessible) return;
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(AppIdentity.RegPath, writable: true);
                if (key == null) return;
                foreach (var (name, entry) in _saved)
                {
                    if (entry.Exists && entry.Value != null)
                        key.SetValue(name, entry.Value, entry.Kind);
                    else
                        key.DeleteValue(name, throwOnMissingValue: false);
                }
                if (!_subKeyExisted && key.ValueCount == 0 && key.SubKeyCount == 0)
                {
                    key.Close();
                    Registry.CurrentUser.DeleteSubKey(AppIdentity.RegPath, throwOnMissingSubKey: false);
                }
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException) { }
        }
    }

    // -------------------------------------------------------------------------
    // 1. Hardware-first bidirectional WinLock (ANV16-41 WMI & Direct Overrides)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task WinLock_HardwareCapableAnv16_41_WritesWmiBothWaysAndKeepsSoftwareHookOff()
    {
        using var session = new SimulationSession(SimulationCatalog.Anv16_41);
        using var logs = new LogCaptureScope();
        using var engine = new NHelperEngine(previewMode: false);

        engine.Start();
        await engine.WaitForStartupPipelineForTestAsync();

        Assert.False(engine.WinKeyLocked);
        Assert.False(engine.HardwareWinKeyLocked);
        Assert.False(engine.SoftwareWinKeyLocked);
        Assert.Equal(true, engine.HardwareWinLockSupportedForTest);

        session.Backend.ClearCommandLog();

        // Lock via hardware-first path: SetGamingProfile(0x00000002) -> GetGamingProfile(0) byte3 == 0x00
        engine.SetWinKeyLock(true, showOsd: false);

        Assert.True(engine.WinKeyLocked);
        Assert.True(engine.HardwareWinKeyLocked);
        Assert.False(engine.SoftwareWinKeyLocked);
        Assert.True(session.Backend.WinLock);
        Assert.Contains("[SIM WMI] SetGamingProfile(0x2)", session.Backend.CommandLog);

        var rawLocked = session.Backend.WmiTransport.ReadGamingMethod(AcerWmiProtocol.GetGamingProfile, 0);
        Assert.NotNull(rawLocked);
        Assert.Equal(0UL, (rawLocked!.Value >> AcerWmiProtocol.WinLockProfileByteShift) & 0xFFUL);
        Assert.True(AcerWmiManager.GetHardwareWinLock());
        Assert.Contains(logs.Lines, l => l.Contains("[INFO]", StringComparison.Ordinal) &&
                                         l.Contains("WinLock: hardware -> locked", StringComparison.Ordinal));

        // Unlock via hardware-first path: SetGamingProfile(0x01000002) -> GetGamingProfile(0) byte3 == 0x01
        engine.SetWinKeyLock(false, showOsd: false);

        Assert.False(engine.WinKeyLocked);
        Assert.False(engine.HardwareWinKeyLocked);
        Assert.False(engine.SoftwareWinKeyLocked);
        Assert.False(session.Backend.WinLock);
        Assert.Contains("[SIM WMI] SetGamingProfile(0x1000002)", session.Backend.CommandLog);

        var rawUnlocked = session.Backend.WmiTransport.ReadGamingMethod(AcerWmiProtocol.GetGamingProfile, 0);
        Assert.NotNull(rawUnlocked);
        Assert.Equal(1UL, (rawUnlocked!.Value >> AcerWmiProtocol.WinLockProfileByteShift) & 0xFFUL);
        Assert.False(AcerWmiManager.GetHardwareWinLock());
        Assert.Contains(logs.Lines, l => l.Contains("[INFO]", StringComparison.Ordinal) &&
                                         l.Contains("WinLock: hardware -> unlocked", StringComparison.Ordinal));
    }

    [Fact]
    public void WinLock_DirectEngineOverride_LockAndUnlockUseHardwareFirstAndKeepSoftwareOff()
    {
        using var logs = new LogCaptureScope();
        var writtenArgs = new List<bool>();
        var osdSubtitles = new List<string?>();
        bool hwState = false;

        using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange)
        {
            SkipHostSideEffectsForTest = true,
            GetHardwareWinLockOverrideForTest = () => hwState,
            SetHardwareWinLockOverrideForTest = locked =>
            {
                writtenArgs.Add(locked);
                hwState = locked;
                return true;
            }
        };
        engine.StatusOsdRequested += (_, sub) => osdSubtitles.Add(sub);

        engine.SetWinKeyLock(true, showOsd: true);
        Assert.True(engine.WinKeyLocked);
        Assert.True(engine.HardwareWinKeyLocked);
        Assert.False(engine.SoftwareWinKeyLocked);
        Assert.Equal(true, engine.HardwareWinLockSupportedForTest);

        engine.SetWinKeyLock(false, showOsd: true);
        Assert.False(engine.WinKeyLocked);
        Assert.False(engine.HardwareWinKeyLocked);
        Assert.False(engine.SoftwareWinKeyLocked);

        Assert.Equal(new[] { true, false }, writtenArgs);
        Assert.Equal(new[] { Loc.Get("NH_OsdWinLockOn"), Loc.Get("NH_OsdWinLockOff") }, osdSubtitles);
        Assert.Contains(logs.Lines, l => l.Contains("[INFO]", StringComparison.Ordinal) &&
                                         l.Contains("WinLock: hardware -> locked", StringComparison.Ordinal));
        Assert.Contains(logs.Lines, l => l.Contains("[INFO]", StringComparison.Ordinal) &&
                                         l.Contains("WinLock: hardware -> unlocked", StringComparison.Ordinal));
    }

    // -------------------------------------------------------------------------
    // 2. Software WinLock fallback (Unsupported BIOS & Refused Hardware Lock)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task WinLock_UnsupportedBiosAn515_42_UsesSoftwareFallbackAndLogsSoftwareTransitions()
    {
        using var session = new SimulationSession(SimulationCatalog.An515_42);
        using var logs = new LogCaptureScope();
        using var engine = new NHelperEngine(previewMode: false);

        engine.Start();
        await engine.WaitForStartupPipelineForTestAsync();

        Assert.Null(AcerWmiManager.GetHardwareWinLock());
        Assert.Equal(false, engine.HardwareWinLockSupportedForTest);

        engine.SetWinKeyLock(true, showOsd: false);
        Assert.True(engine.WinKeyLocked);
        Assert.True(engine.SoftwareWinKeyLocked);
        Assert.False(engine.HardwareWinKeyLocked);
        Assert.Equal(0, session.Backend.WinLockWrites);
        Assert.Contains(logs.Lines, l => l.Contains("[INFO]", StringComparison.Ordinal) &&
                                         l.Contains("WinLock: software -> locked", StringComparison.Ordinal));

        engine.SetWinKeyLock(false, showOsd: false);
        Assert.False(engine.WinKeyLocked);
        Assert.False(engine.SoftwareWinKeyLocked);
        Assert.False(engine.HardwareWinKeyLocked);
        Assert.Equal(0, session.Backend.WinLockWrites);
        Assert.Contains(logs.Lines, l => l.Contains("[INFO]", StringComparison.Ordinal) &&
                                         l.Contains("WinLock: software -> unlocked", StringComparison.Ordinal));
    }

    [Fact]
    public void WinLock_HardwareOverrideReturningNull_UsesSoftwareFallback()
    {
        using var logs = new LogCaptureScope();
        using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange)
        {
            SkipHostSideEffectsForTest = true,
            GetHardwareWinLockOverrideForTest = () => null
        };

        engine.SetWinKeyLock(true, showOsd: false);
        Assert.True(engine.WinKeyLocked);
        Assert.True(engine.SoftwareWinKeyLocked);
        Assert.False(engine.HardwareWinKeyLocked);
        Assert.Equal(false, engine.HardwareWinLockSupportedForTest);
        Assert.Contains(logs.Lines, l => l.Contains("[INFO]", StringComparison.Ordinal) &&
                                         l.Contains("WinLock: software -> locked", StringComparison.Ordinal));

        engine.SetWinKeyLock(false, showOsd: false);
        Assert.False(engine.WinKeyLocked);
        Assert.False(engine.SoftwareWinKeyLocked);
        Assert.False(engine.HardwareWinKeyLocked);
        Assert.Contains(logs.Lines, l => l.Contains("[INFO]", StringComparison.Ordinal) &&
                                         l.Contains("WinLock: software -> unlocked", StringComparison.Ordinal));
    }

    [Fact]
    public void WinLock_HardwareSupportedButLockRefusedByBios_FallsBackCleanlyToSoftwareHook()
    {
        using var logs = new LogCaptureScope();
        var setCalls = new List<bool>();

        using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange)
        {
            SkipHostSideEffectsForTest = true,
            GetHardwareWinLockOverrideForTest = () => false,
            SetHardwareWinLockOverrideForTest = locked =>
            {
                setCalls.Add(locked);
                return false;
            }
        };

        // BIOS supports read (false), but refuses SetHardwareWinLock(true) -> cleanly engage software fallback.
        engine.SetWinKeyLock(true, showOsd: false);
        Assert.Equal(new[] { true }, setCalls);
        Assert.True(engine.WinKeyLocked);
        Assert.True(engine.SoftwareWinKeyLocked);
        Assert.False(engine.HardwareWinKeyLocked);
        Assert.Contains(logs.Lines, l => l.Contains("[INFO]", StringComparison.Ordinal) &&
                                         l.Contains("WinLock: software -> locked", StringComparison.Ordinal));

        // Disabling while only software fallback is active clears software hook cleanly.
        engine.SetWinKeyLock(false, showOsd: false);
        Assert.Equal(new[] { true, false }, setCalls);
        Assert.False(engine.WinKeyLocked);
        Assert.False(engine.SoftwareWinKeyLocked);
        Assert.False(engine.HardwareWinKeyLocked);
        Assert.Contains(logs.Lines, l => l.Contains("[INFO]", StringComparison.Ordinal) &&
                                         l.Contains("WinLock: software -> unlocked", StringComparison.Ordinal));
    }

    // -------------------------------------------------------------------------
    // 3. WinLock UI Synchronization (MainPopupForm & TrayApplicationContext STA)
    // -------------------------------------------------------------------------

    [Fact]
    public void MainPopupForm_WinLockClick_UpdatesButtonActiveAfterAsyncEngineActionBothWays()
    {
        RunOnSta(() =>
        {
            using var session = new SimulationSession(SimulationCatalog.Anv16_41);
            NHelperEngine? engine = null;
            MainPopupForm? popup = null;

            try
            {
                engine = new NHelperEngine(previewMode: false);
                engine.Start();
                PumpUntilComplete(engine.WaitForStartupPipelineForTestAsync());

                popup = CreateOffscreenMainPopup(engine);
                Assert.False(engine.WinKeyLocked);
                Assert.False(popup.IsWinLockButtonActiveForTest);

                // Click 1 -> async background SetWinKeyLock(true) -> UI button turns active AFTER completion.
                popup.InvokeWinLockClickForTest();
                PumpUntilComplete(popup.LastEngineActionTaskForTest);
                PumpUntilCondition(() => popup.IsWinLockButtonActiveForTest);

                Assert.True(engine.WinKeyLocked);
                Assert.True(engine.HardwareWinKeyLocked);
                Assert.False(engine.SoftwareWinKeyLocked);
                Assert.True(session.Backend.WinLock);
                Assert.True(popup.IsWinLockButtonActiveForTest);

                // Click 2 -> async background SetWinKeyLock(false) -> UI button turns inactive AFTER completion.
                popup.InvokeWinLockClickForTest();
                PumpUntilComplete(popup.LastEngineActionTaskForTest);
                PumpUntilCondition(() => !popup.IsWinLockButtonActiveForTest);

                Assert.False(engine.WinKeyLocked);
                Assert.False(engine.HardwareWinKeyLocked);
                Assert.False(engine.SoftwareWinKeyLocked);
                Assert.False(session.Backend.WinLock);
                Assert.False(popup.IsWinLockButtonActiveForTest);
            }
            finally
            {
                DisposeFormSafely(popup);
                engine?.Dispose();
                Application.DoEvents();
            }
        });
    }

    [Fact]
    public void MainPopupForm_BackgroundHotkeyToggle_UpdatesButtonActiveOnUiThread()
    {
        RunOnSta(() =>
        {
            using var session = new SimulationSession(SimulationCatalog.Anv16_41);
            NHelperEngine? engine = null;
            MainPopupForm? popup = null;

            try
            {
                engine = new NHelperEngine(previewMode: false);
                engine.Start();
                PumpUntilComplete(engine.WaitForStartupPipelineForTestAsync());

                popup = CreateOffscreenMainPopup(engine);
                Assert.False(popup.IsWinLockButtonActiveForTest);

                PumpUntilComplete(Task.Run(() => engine.SetWinKeyLock(true, showOsd: false)));
                PumpUntilCondition(() => popup.IsWinLockButtonActiveForTest);
                Assert.True(popup.IsWinLockButtonActiveForTest);

                PumpUntilComplete(Task.Run(() => engine.SetWinKeyLock(false, showOsd: false)));
                PumpUntilCondition(() => !popup.IsWinLockButtonActiveForTest);
                Assert.False(popup.IsWinLockButtonActiveForTest);
            }
            finally
            {
                DisposeFormSafely(popup);
                engine?.Dispose();
                Application.DoEvents();
            }
        });
    }

    [Fact]
    public void TrayApplicationContext_ShowMainPopup_RefreshesExternalHardwareWinLockToButtonOnUiThread()
    {
        RunOnSta(() =>
        {
            var profile = SimulationCatalog.Anv16_41 with
            {
                SeedSettings = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
                {
                    [NTheme.PinMainPopupKey] = 1
                }
            };
            using var session = new SimulationSession(profile);
            NHelperEngine? engine = null;
            TrayApplicationContext? context = null;

            try
            {
                engine = new NHelperEngine(previewMode: false);
                context = new TrayApplicationContext(engine, startMinimized: true);
                PumpUntilComplete(engine.WaitForStartupPipelineForTestAsync());

                Assert.False(context.IsMainPopupVisible);
                Assert.False(engine.WinKeyLocked);

                // External hardware toggle (e.g. Fn+Win) locks WinKey while popup is still closed/uncreated.
                session.Backend.WinLock = true;

                // ShowMainPopup() shows the popup first, then triggers RefreshAsyncStateOnPopupShown()
                // so the handle exists & Visible == true when RefreshHardwareUiStateOnPopupOpen() finishes.
                context.ToggleMainPopupForTest("nitro-key");
                Assert.True(context.IsMainPopupVisible);
                Assert.NotNull(context.MainPopupForTest);

                if (engine.PendingPopupUiSyncTaskForTest != null)
                    PumpUntilComplete(engine.PendingPopupUiSyncTaskForTest);
                PumpUntilCondition(() => context.MainPopupForTest!.IsWinLockButtonActiveForTest);

                Assert.True(engine.WinKeyLocked);
                Assert.True(engine.HardwareWinKeyLocked);
                Assert.True(context.MainPopupForTest!.IsWinLockButtonActiveForTest);

                // Hide popup, flip hardware WinLock OFF externally, reopen -> button reflects OFF!
                context.ToggleMainPopupForTest("nitro-key");
                Assert.False(context.IsMainPopupVisible);

                session.Backend.WinLock = false;
                context.ToggleMainPopupForTest("nitro-key");
                Assert.True(context.IsMainPopupVisible);

                if (engine.PendingPopupUiSyncTaskForTest != null)
                    PumpUntilComplete(engine.PendingPopupUiSyncTaskForTest);
                PumpUntilCondition(() => !context.MainPopupForTest!.IsWinLockButtonActiveForTest);

                Assert.False(engine.WinKeyLocked);
                Assert.False(engine.HardwareWinKeyLocked);
                Assert.False(context.MainPopupForTest!.IsWinLockButtonActiveForTest);
            }
            finally
            {
                context?.Dispose();
                engine?.Dispose();
                Application.DoEvents();
            }
        });
    }

    // -------------------------------------------------------------------------
    // 4. Nitro Key 'open' Popup Toggle & Deactivate Race Guard
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(true, null, nameof(TrayApplicationContext.PopupToggleAction.Hide))]
    [InlineData(true, 50, nameof(TrayApplicationContext.PopupToggleAction.Hide))]
    [InlineData(false, null, nameof(TrayApplicationContext.PopupToggleAction.Show))]
    [InlineData(false, 100, nameof(TrayApplicationContext.PopupToggleAction.SuppressRecentDeactivate))]
    [InlineData(false, 249, nameof(TrayApplicationContext.PopupToggleAction.SuppressRecentDeactivate))]
    [InlineData(false, 250, nameof(TrayApplicationContext.PopupToggleAction.Show))]
    [InlineData(false, 300, nameof(TrayApplicationContext.PopupToggleAction.Show))]
    public void ResolvePopupToggleAction_CoversVisibleHiddenAndDeactivateRaceWindow(
        bool popupVisible,
        int? msSinceDeactivatedHide,
        string expectedActionName)
    {
        var expected = Enum.Parse<TrayApplicationContext.PopupToggleAction>(expectedActionName);
        var nowUtc = new DateTime(2026, 6, 1, 12, 0, 0, DateTimeKind.Utc);
        var lastDeactivatedHideUtc = msSinceDeactivatedHide.HasValue
            ? nowUtc.AddMilliseconds(-msSinceDeactivatedHide.Value)
            : DateTime.MinValue;

        var actual = TrayApplicationContext.ResolvePopupToggleAction(
            popupVisible,
            lastDeactivatedHideUtc,
            nowUtc);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void InputEventsCoordinator_NitroKeyOpenAndDashboardHotkey_PassDistinctSourcesToEngine()
    {
        using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange)
        {
            SkipHostSideEffectsForTest = true
        };
        var capturedSources = new List<string>();
        engine.ToggleMainPopupRequested += () => capturedSources.Add(engine.ConsumeTogglePopupSource());

        using var cts = new CancellationTokenSource();
        long fakeClock = 1000;
        using var coordinator = new InputEventsCoordinator(
            engine,
            cts.Token,
            getNitroKeyAction: () => "open",
            clockMs: () => fakeClock);

        Assert.True(coordinator.HandleNitroKeyPress());

        var onGlobalHotkey = typeof(InputEventsCoordinator).GetMethod(
            "OnGlobalHotkeyPressed",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(onGlobalHotkey);
        onGlobalHotkey!.Invoke(coordinator, new object[] { NHelperEngine.HotkeyIdDashboard });

        Assert.Equal(new[] { "nitro-key", "hotkey" }, capturedSources);
    }

    [Fact]
    public void TrayApplicationContext_NitroKeyOpen_TogglesPinnedUnpinnedAndSuppressesRecentDeactivateRace()
    {
        RunOnSta(() =>
        {
            using var regGuard = new RegistryValueGuard(NTheme.PinMainPopupKey);
            using var logs = new LogCaptureScope();
            NHelperEngine? engine = null;
            TrayApplicationContext? context = null;

            try
            {
                engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
                context = new TrayApplicationContext(engine, startMinimized: true);

                Assert.False(context.IsMainPopupVisible);

                // 1) Hidden -> Nitro key 'open' -> popup becomes visible.
                context.ToggleMainPopupForTest("nitro-key");
                Application.DoEvents();
                Assert.True(context.IsMainPopupVisible);
                var popup = context.MainPopupForTest;
                Assert.NotNull(popup);
                Assert.Contains(logs.Lines, l => l.Contains("Nitro key: toggling popup -> show", StringComparison.Ordinal));

                // 2) Visible + unpinned -> Nitro key 'open' -> popup hides.
                popup!.Pinned = false;
                context.ToggleMainPopupForTest("nitro-key");
                Application.DoEvents();
                Assert.False(context.IsMainPopupVisible);
                Assert.Contains(logs.Lines, l => l.Contains("Nitro key: toggling popup -> hide", StringComparison.Ordinal));

                // 3) Reopen, pin it -> Visible + pinned -> Nitro key 'open' -> popup STILL hides.
                context.ToggleMainPopupForTest("nitro-key");
                Application.DoEvents();
                Assert.True(context.IsMainPopupVisible);

                popup.Pinned = true;
                context.ToggleMainPopupForTest("nitro-key");
                Application.DoEvents();
                Assert.False(context.IsMainPopupVisible);

                // 4) Unpinned popup recently auto-hidden by Deactivate (<250ms ago) -> Nitro key stays hidden!
                popup.Pinned = false;
                popup.MarkDeactivatedHideForTest(DateTime.UtcNow.AddMilliseconds(-80));
                context.ToggleMainPopupForTest("nitro-key");
                Application.DoEvents();
                Assert.False(context.IsMainPopupVisible);
                Assert.Contains(logs.Lines, l =>
                    l.Contains("Nitro key: toggling popup -> hide (suppressed reopen after recent deactivate)", StringComparison.Ordinal));

                // 5) Once >250ms have elapsed after Deactivate auto-hide -> Nitro key reopens popup cleanly!
                popup.MarkDeactivatedHideForTest(DateTime.UtcNow.AddMilliseconds(-300));
                context.ToggleMainPopupForTest("nitro-key");
                Application.DoEvents();
                Assert.True(context.IsMainPopupVisible);
            }
            finally
            {
                context?.Dispose();
                engine?.Dispose();
                Application.DoEvents();
            }
        });
    }

    [Fact]
    public void TrayApplicationContext_NitroKeyOpen_LogsExactToggleStateAndUsesIsWindowVisibleOnDesync()
    {
        RunOnSta(() =>
        {
            using var regGuard = new RegistryValueGuard(NTheme.PinMainPopupKey);
            using var logs = new LogCaptureScope();
            NHelperEngine? engine = null;
            TrayApplicationContext? context = null;

            try
            {
                engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
                context = new TrayApplicationContext(engine, startMinimized: true);

                // 1) Initial toggle when popup has not yet been created logs all required state fields.
                context.ToggleMainPopupForTest("nitro-key");
                Application.DoEvents();
                Assert.True(context.IsMainPopupVisible);
                var popup = context.MainPopupForTest;
                Assert.NotNull(popup);
                Assert.True(popup!.IsHandleCreated);

                Assert.Contains(logs.Lines, l =>
                    l.Contains("Nitro key: toggling popup -> show [", StringComparison.Ordinal) &&
                    l.Contains("hasPopup=False", StringComparison.Ordinal) &&
                    l.Contains("disposed=null", StringComparison.Ordinal) &&
                    l.Contains("visible=null", StringComparison.Ordinal) &&
                    l.Contains("hwnd=null", StringComparison.Ordinal) &&
                    l.Contains("isWindowVisible=False", StringComparison.Ordinal) &&
                    l.Contains("msSinceDeactivate=none", StringComparison.Ordinal));

                // 2) Hide popup normally, then simulate desync: Visible == false while IsWindowVisible == true.
                context.ToggleMainPopupForTest("nitro-key");
                Application.DoEvents();
                Assert.False(context.IsMainPopupVisible);
                Assert.True(popup.IsHandleCreated);
                Assert.False(popup.Visible);

                var showWindowCalls = new List<(IntPtr Hwnd, int CmdShow)>();
                context.IsWindowVisibleOverrideForTest = _ => true;
                context.ShowWindowOverrideForTest = (hWnd, nCmdShow) => showWindowCalls.Add((hWnd, nCmdShow));

                int logsBeforeHideDesync = logs.Lines.Count;
                context.ToggleMainPopupForTest("nitro-key");
                Application.DoEvents();

                var hideDesyncLogs = logs.Lines.Skip(logsBeforeHideDesync).ToArray();
                Assert.Contains(hideDesyncLogs, l =>
                    l.Contains("Nitro key: toggling popup -> hide [", StringComparison.Ordinal) &&
                    l.Contains("hasPopup=True", StringComparison.Ordinal) &&
                    l.Contains("disposed=False", StringComparison.Ordinal) &&
                    l.Contains("visible=False", StringComparison.Ordinal) &&
                    l.Contains("hwnd=True", StringComparison.Ordinal) &&
                    l.Contains("isWindowVisible=True", StringComparison.Ordinal) &&
                    l.Contains("msSinceDeactivate=", StringComparison.Ordinal));
                Assert.Single(showWindowCalls);
                Assert.Equal((popup.Handle, 0), showWindowCalls[0]);
                Assert.False(popup.Visible);

                // 3) Re-open cleanly, then simulate opposite desync: Visible == true while IsWindowVisible == false.
                context.IsWindowVisibleOverrideForTest = null;
                context.ShowWindowOverrideForTest = null;
                context.ToggleMainPopupForTest("nitro-key");
                Application.DoEvents();
                Assert.True(context.IsMainPopupVisible);
                Assert.True(popup.Visible);

                var visibleTransitions = new List<bool>();
                popup.VisibleChanged += (_, _) => visibleTransitions.Add(popup.Visible);
                context.IsWindowVisibleOverrideForTest = _ => false;

                int logsBeforeShowDesync = logs.Lines.Count;
                context.ToggleMainPopupForTest("nitro-key");
                Application.DoEvents();

                var showDesyncLogs = logs.Lines.Skip(logsBeforeShowDesync).ToArray();
                Assert.Contains(showDesyncLogs, l =>
                    l.Contains("Nitro key: toggling popup -> show [", StringComparison.Ordinal) &&
                    l.Contains("hasPopup=True", StringComparison.Ordinal) &&
                    l.Contains("disposed=False", StringComparison.Ordinal) &&
                    l.Contains("visible=True", StringComparison.Ordinal) &&
                    l.Contains("hwnd=True", StringComparison.Ordinal) &&
                    l.Contains("isWindowVisible=False", StringComparison.Ordinal) &&
                    l.Contains("msSinceDeactivate=", StringComparison.Ordinal));
                Assert.True(context.IsMainPopupVisible);
                Assert.True(popup.Visible);
                Assert.Equal(new[] { false, true }, visibleTransitions);
            }
            finally
            {
                context?.Dispose();
                engine?.Dispose();
                Application.DoEvents();
            }
        });
    }

    // -------------------------------------------------------------------------
    // 5. NitroKeyHook Dedicated Hook Thread, RawKeyboard Nitro Fallback & Debounce
    // -------------------------------------------------------------------------

    [Fact]
    public void NitroKeyHook_ParseRawKeyboardBuffer_DecodesNitroKeyAndIgnoresKeyUpAndNonNitro()
    {
        const uint HeaderSize = 24;

        // E0 0x75 key-down -> NitroKey and out makeCode == 117
        Assert.Equal(
            AcerRawHidEventKind.NitroKey,
            NitroKeyHook.ParseRawKeyboardBuffer(
                BuildRawKeyboardBuffer(NitroKeyHook.RimTypeKeyboard, NitroKeyHook.NitroKeyMakeCode, NitroKeyHook.RiKeyE0, HeaderSize),
                HeaderSize,
                out ushort makeCode));
        Assert.Equal((ushort)117, makeCode);

        // E0 0x75 key-up (RI_KEY_E0 | RI_KEY_BREAK) -> None
        Assert.Equal(
            AcerRawHidEventKind.None,
            NitroKeyHook.ParseRawKeyboardBuffer(
                BuildRawKeyboardBuffer(
                    NitroKeyHook.RimTypeKeyboard,
                    NitroKeyHook.NitroKeyMakeCode,
                    (ushort)(NitroKeyHook.RiKeyE0 | NitroKeyHook.RiKeyBreak),
                    HeaderSize),
                HeaderSize));

        // Non-E0 0x75 (flags = 0) -> None
        Assert.Equal(
            AcerRawHidEventKind.None,
            NitroKeyHook.ParseRawKeyboardBuffer(
                BuildRawKeyboardBuffer(NitroKeyHook.RimTypeKeyboard, NitroKeyHook.NitroKeyMakeCode, 0, HeaderSize),
                HeaderSize));

        // Non-Nitro keys ('A' = 0x1E, LWin = 0x5B with/without E0) -> None
        Assert.Equal(
            AcerRawHidEventKind.None,
            NitroKeyHook.ParseRawKeyboardBuffer(
                BuildRawKeyboardBuffer(NitroKeyHook.RimTypeKeyboard, 0x1E, NitroKeyHook.RiKeyE0, HeaderSize),
                HeaderSize));
        Assert.Equal(
            AcerRawHidEventKind.None,
            NitroKeyHook.ParseRawKeyboardBuffer(
                BuildRawKeyboardBuffer(NitroKeyHook.RimTypeKeyboard, 0x5B, NitroKeyHook.RiKeyE0, HeaderSize),
                HeaderSize));
        Assert.Equal(
            AcerRawHidEventKind.None,
            NitroKeyHook.ParseRawKeyboardBuffer(
                BuildRawKeyboardBuffer(NitroKeyHook.RimTypeKeyboard, 0x5B, 0, HeaderSize),
                HeaderSize));

        // Non-keyboard dwType (RIM_TYPEHID = 2) -> None
        Assert.Equal(
            AcerRawHidEventKind.None,
            NitroKeyHook.ParseRawKeyboardBuffer(
                BuildRawKeyboardBuffer(2u, NitroKeyHook.NitroKeyMakeCode, NitroKeyHook.RiKeyE0, HeaderSize),
                HeaderSize));
    }

    [Fact]
    public void NitroKeyHook_LowLevelHookAndRawKeyboard_DeduplicateWithinDebounceWindow()
    {
        const uint HeaderSize = 24;
        const int WmKeyDown = 0x0100;

        long fakeNowMs = 1000;
        using var logs = new LogCaptureScope();
        using var hook = new NitroKeyHook(installOsHooks: false, clockMs: () => fakeNowMs);

        int pressCount = 0;
        hook.NitroKeyPressed += (_, _) => pressCount++;

        byte[] rawNitroDown = BuildRawKeyboardBuffer(
            NitroKeyHook.RimTypeKeyboard,
            NitroKeyHook.NitroKeyMakeCode,
            NitroKeyHook.RiKeyE0,
            HeaderSize);

        // Case A: LL hook fires first and swallows, then RawInput arrives 10 ms later -> fires ONCE
        Assert.True(hook.HandleLowLevelNitroScanCode(WmKeyDown, NitroKeyHook.NitroKeyMakeCode));
        fakeNowMs += 10;
        hook.DispatchRawKeyboardBuffer(rawNitroDown, HeaderSize);
        Assert.Equal(1, pressCount);
        Assert.Contains(logs.Lines, l => l.Contains("Nitro key: pressed (scanCode=117).", StringComparison.Ordinal));

        // Case B: After >300 ms, RawInput arrives first -> fires ONCE & logs raw keyboard scanCode=117;
        // then 10 ms later LL hook arrives -> deduplicated (no second event) YET still returns true to swallow
        fakeNowMs += 350;
        hook.DispatchRawKeyboardBuffer(rawNitroDown, HeaderSize);
        Assert.Equal(2, pressCount);
        Assert.Contains(logs.Lines, l => l.Contains("Nitro key: pressed (raw keyboard scanCode=117).", StringComparison.Ordinal));

        fakeNowMs += 10;
        Assert.True(hook.HandleLowLevelNitroScanCode(WmKeyDown, NitroKeyHook.NitroKeyMakeCode));
        Assert.Equal(2, pressCount);

        // Case C: After another >300 ms, RawInput alone (simulating detached/bypassed LL hook) fires reliably
        fakeNowMs += 350;
        hook.DispatchRawKeyboardBuffer(rawNitroDown, HeaderSize);
        Assert.Equal(3, pressCount);
    }

    [Fact]
    public void NitroKeyHook_UnderSimulationRuntime_SkipsOsHookAndThread()
    {
        using var session = new SimulationSession(SimulationCatalog.Anv16_41);
        using var simHook = new NitroKeyHook();

        Assert.False(simHook.IsHookThreadAliveForTest);
        Assert.False(simHook.IsHookInstalledForTest);
        Assert.Equal(0u, simHook.HookThreadIdForTest);
    }

    [Fact]
    public void NitroKeyHook_HookThread_StartsOnDedicatedThreadAndDisposesCleanlyWithoutLeaks()
    {
        Assert.False(SimulationRuntime.IsActive);

        uint callerThreadId = GetCurrentThreadId();
        var hook = new NitroKeyHook();
        try
        {
            Assert.NotEqual(callerThreadId, hook.HookThreadIdForTest);
            if (hook.IsHookInstalledForTest)
            {
                Assert.True(hook.IsHookThreadAliveForTest);
                Assert.NotEqual(0u, hook.HookThreadIdForTest);
            }
        }
        finally
        {
            hook.Dispose();
        }

        Assert.False(hook.IsHookThreadAliveForTest);
        Assert.False(hook.IsHookInstalledForTest);
        Assert.Equal(0u, hook.HookThreadIdForTest);

        // Second Dispose must be idempotent without throwing or hanging
        hook.Dispose();
        Assert.False(hook.IsHookThreadAliveForTest);
        Assert.False(hook.IsHookInstalledForTest);
        Assert.Equal(0u, hook.HookThreadIdForTest);
    }

    // -------------------------------------------------------------------------
    // Helpers
    // -------------------------------------------------------------------------

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    private static byte[] BuildRawKeyboardBuffer(uint dwType, ushort makeCode, ushort flags, uint headerSize)
    {
        var buf = new byte[headerSize + 16];
        BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), dwType);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan((int)headerSize, 2), makeCode);
        BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan((int)headerSize + 2, 2), flags);
        return buf;
    }

    private static MainPopupForm CreateOffscreenMainPopup(NHelperEngine engine)
    {
        var popup = new MainPopupForm(engine, () => { }, () => { }, () => { }, () => false)
        {
            Pinned = true,
            StartPosition = FormStartPosition.Manual,
            Location = new Point(-32000, -32000),
            ShowInTaskbar = false
        };
        popup.Show();
        popup.PerformLayout();
        popup.Refresh();
        Application.DoEvents();
        return popup;
    }

    private static void DisposeFormSafely(Form? form)
    {
        if (form == null || form.IsDisposed) return;
        form.Hide();
        form.Dispose();
    }

    private static void PumpUntilComplete(Task task, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            Application.DoEvents();
            Thread.Sleep(5);
        }
        Application.DoEvents();
        Assert.True(task.IsCompleted, $"Timed out after {timeoutMs}ms waiting for async task.");
        task.GetAwaiter().GetResult();
        Application.DoEvents();
    }

    private static void PumpUntilCondition(Func<bool> predicate, int timeoutMs = 3000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!predicate() && DateTime.UtcNow < deadline)
        {
            Application.DoEvents();
            Thread.Sleep(5);
        }
        Application.DoEvents();
    }

    private static void RunOnSta(Action action)
    {
        if (Thread.CurrentThread.GetApartmentState() == ApartmentState.STA)
        {
            action();
            return;
        }

        ExceptionDispatchInfo? captured = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                captured = ExceptionDispatchInfo.Capture(ex);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        captured?.Throw();
    }
}
