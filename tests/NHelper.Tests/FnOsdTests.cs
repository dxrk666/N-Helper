using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using NHelper.Engine;
using NHelper.Helpers;
using NHelper.Hooks;
using NHelper.Localization;
using NHelper.Managers;
using NHelper.Managers.Acer;
using NHelper.Ui;
using Xunit;

namespace NHelper.Tests;

[Collection("AppEventsStatic")]
public class FnOsdTests
{
    private static readonly string[] FnOsdLocalizationKeys =
    {
        "NH_FnOsd",
        "NH_OsdMicTitle",
        "NH_OsdMicOn",
        "NH_OsdMicOff",
        "NH_OsdTouchpadTitle",
        "NH_OsdTouchpadOn",
        "NH_OsdTouchpadOff"
    };

    private static void RunOnSta(Action action)
    {
        Exception? caught = null;
        var thread = new Thread(() =>
        {
            try { action(); }
            catch (Exception ex) { caught = ex; }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (caught != null)
            ExceptionDispatchInfo.Capture(caught).Throw();
    }

    // -------------------------------------------------------------------------
    // 1. FnToggleStateTracker
    // -------------------------------------------------------------------------

    [Fact]
    public void FnToggleStateTracker_IgnoresUnseededFirstObservationAndUnchangedBaseline()
    {
        long nowMs = 1_000;
        var tracker = new FnToggleStateTracker(180, () => Volatile.Read(ref nowMs));

        Assert.Throws<ArgumentOutOfRangeException>(() => new FnToggleStateTracker(-1));

        // Startup / unseeded first observation seeds state silently.
        Assert.False(tracker.TryProcessTransition(true, "mic-1"));
        Assert.Equal("mic-1", tracker.CurrentDeviceKey);
        Assert.Equal(true, tracker.CurrentState);

        // Redundant same state never emits.
        nowMs += 500;
        Assert.False(tracker.TryProcessTransition(true, "mic-1"));

        // Explicit ResetBaseline with concrete state ignores unchanged value, emits on flip.
        tracker.ResetBaseline("mic-1", false);
        Assert.Equal(false, tracker.CurrentState);
        Assert.False(tracker.TryProcessTransition(false, "mic-1"));
        Assert.True(tracker.TryProcessTransition(true, "mic-1"));

        // Explicit ResetBaseline with unknown (null) state re-seeds silently on next observation.
        nowMs += 500;
        tracker.ResetBaseline("mic-1", null);
        Assert.Null(tracker.CurrentState);
        Assert.False(tracker.TryProcessTransition(false, "mic-1"));
        Assert.Equal(false, tracker.CurrentState);
        Assert.False(tracker.TryProcessTransition(false, "mic-1"));
        Assert.True(tracker.TryProcessTransition(true, "mic-1"));
    }

    [Fact]
    public void FnToggleStateTracker_SuppressesDeviceSwitchAndDisconnectReconnect()
    {
        long nowMs = 2_000;
        var tracker = new FnToggleStateTracker(180, () => Volatile.Read(ref nowMs));

        tracker.ResetBaseline("mic-1", false);

        // Switching to another device with a different mute state must NOT emit a false OSD.
        Assert.False(tracker.TryProcessTransition(true, "mic-2"));
        Assert.Equal("mic-2", tracker.CurrentDeviceKey);
        Assert.Equal(true, tracker.CurrentState);

        // Case-insensitive match on the same device emits on real transition.
        Assert.True(tracker.TryProcessTransition(false, "MIC-2"));

        // Disconnect clears baseline; reconnect re-seeds silently even if state differs.
        nowMs += 500;
        tracker.ResetBaseline(null, null);
        Assert.Null(tracker.CurrentDeviceKey);
        Assert.Null(tracker.CurrentState);

        Assert.False(tracker.TryProcessTransition(true, "mic-1"));
        Assert.Equal("mic-1", tracker.CurrentDeviceKey);
        Assert.Equal(true, tracker.CurrentState);

        // Genuine transition after reconnect emits normally.
        Assert.True(tracker.TryProcessTransition(false, "mic-1"));
    }

    [Fact]
    public void FnToggleStateTracker_DebouncesRapidTransitionsUsingInjectableClock()
    {
        long nowMs = 10_000;
        var tracker = new FnToggleStateTracker(180, () => Volatile.Read(ref nowMs));
        tracker.ResetBaseline("mic-1", false);

        // Initial real transition emits at t=10000.
        Assert.True(tracker.TryProcessTransition(true, "mic-1"));

        // Bounces inside the 180ms window are suppressed while keeping state current.
        nowMs = 10_050;
        Assert.False(tracker.TryProcessTransition(false, "mic-1"));
        Assert.Equal(false, tracker.CurrentState);

        nowMs = 10_179;
        Assert.False(tracker.TryProcessTransition(true, "mic-1"));
        Assert.Equal(true, tracker.CurrentState);

        // Exact boundary (elapsed == 180ms) emits.
        nowMs = 10_180;
        Assert.True(tracker.TryProcessTransition(false, "mic-1"));
        Assert.Equal(false, tracker.CurrentState);

        // Next window measured from 10_180.
        nowMs = 10_359;
        Assert.False(tracker.TryProcessTransition(true, "mic-1"));

        nowMs = 10_360;
        Assert.True(tracker.TryProcessTransition(false, "mic-1"));
    }

    [Fact]
    public void FnToggleStateTracker_SyncStateSilently_UpdatesStateWithoutBurningDebounceTimestamp()
    {
        long nowMs = 5_000;
        var tracker = new FnToggleStateTracker(180, () => Volatile.Read(ref nowMs));
        tracker.ResetBaseline("mic-1", false);

        // Silent sync before any emit must not consume the debounce window.
        tracker.SyncStateSilently(true, "mic-1");
        Assert.Equal("mic-1", tracker.CurrentDeviceKey);
        Assert.Equal(true, tracker.CurrentState);

        nowMs = 5_010;
        Assert.True(tracker.TryProcessTransition(false, "mic-1"));

        // Silent sync mid-window (with omitted deviceKey) preserves device key and does not push _lastEmitMs forward.
        nowMs = 5_100;
        tracker.SyncStateSilently(true);
        Assert.Equal("mic-1", tracker.CurrentDeviceKey);
        Assert.Equal(true, tracker.CurrentState);

        // 180ms after 5_010 (only 90ms after SyncStateSilently at 5_100) must still emit.
        nowMs = 5_190;
        Assert.True(tracker.TryProcessTransition(false, "mic-1"));
    }

    [Fact]
    public void FnToggleStateTracker_EmitIfUnseeded_EmitsFirstObservationSuppressesDuplicateAndAppliesDebounce()
    {
        long nowMs = 8_000;
        var tracker = new FnToggleStateTracker(180, () => Volatile.Read(ref nowMs));

        // Explicit hardware event on an unseeded tracker emits immediately and seeds state.
        Assert.True(tracker.TryProcessTransition(false, "touchpad", emitIfUnseeded: true));
        Assert.Equal("touchpad", tracker.CurrentDeviceKey);
        Assert.Equal(false, tracker.CurrentState);

        // Duplicate same state from either source is suppressed.
        nowMs += 500;
        Assert.False(tracker.TryProcessTransition(false, "touchpad", emitIfUnseeded: false));
        Assert.False(tracker.TryProcessTransition(false, "touchpad", emitIfUnseeded: true));

        // Real transition emits, then rapid bounce after ResetBaseline(null) is still debounced.
        Assert.True(tracker.TryProcessTransition(true, "touchpad", emitIfUnseeded: true));
        tracker.ResetBaseline("touchpad", null);
        nowMs += 100;
        Assert.False(tracker.TryProcessTransition(false, "touchpad", emitIfUnseeded: true));
        Assert.Equal(false, tracker.CurrentState);

        nowMs += 80; // elapsed = 180ms since last emit
        Assert.True(tracker.TryProcessTransition(true, "touchpad", emitIfUnseeded: true));
    }

    // -------------------------------------------------------------------------
    // 2. InputEventsCoordinator Fn OSD Integration
    // -------------------------------------------------------------------------

    [Fact]
    public void InputEventsCoordinator_MicFnOsd_HandlesBaselineVolumeOnlyMuteUnmuteSelfContextAndDebounce()
    {
        try
        {
            Loc.SetCaptureOverride(Loc.English);

            long nowMs = 10_000;
            var host = new FakeFnOsdHost();
            using var cts = new CancellationTokenSource();
            using var coordinator = new InputEventsCoordinator(
                host,
                cts.Token,
                clockMs: () => Volatile.Read(ref nowMs));

            // Startup baseline ignored.
            coordinator.HandleMicBaseline("mic-1", false);
            Assert.Empty(host.Osds);

            // Volume-only notification (same mute state) ignored.
            coordinator.HandleMicMuteNotification("mic-1", muted: false, isSelfContext: false);
            Assert.Empty(host.Osds);

            // Real mute transition emits localized title + Muted + MicOff badge.
            coordinator.HandleMicMuteNotification("mic-1", muted: true, isSelfContext: false);
            Assert.Single(host.Osds);
            Assert.Equal(
                (Loc.Get("NH_OsdMicTitle"), Loc.Get("NH_OsdMicOff"), OsdBadgeKind.MicOff),
                host.Osds[0]);

            // Rapid toggles within 180ms are debounced.
            nowMs += 100;
            coordinator.HandleMicMuteNotification("mic-1", muted: false, isSelfContext: false);
            nowMs += 79; // elapsed = 179ms
            coordinator.HandleMicMuteNotification("mic-1", muted: true, isSelfContext: false);
            Assert.Single(host.Osds);

            // Transition at >= 180ms emits localized On + MicOn badge.
            nowMs += 1; // elapsed = 180ms
            coordinator.HandleMicMuteNotification("mic-1", muted: false, isSelfContext: false);
            Assert.Equal(2, host.Osds.Count);
            Assert.Equal(
                (Loc.Get("NH_OsdMicTitle"), Loc.Get("NH_OsdMicOn"), OsdBadgeKind.MicOn),
                host.Osds[1]);

            // Self-initiated context is ignored without double toast and syncs state silently.
            nowMs += 500;
            coordinator.HandleMicMuteNotification("mic-1", muted: true, isSelfContext: true);
            Assert.Equal(2, host.Osds.Count);

            // Follow-up notification matching synced self state does not fire a duplicate toast.
            coordinator.HandleMicMuteNotification("mic-1", muted: true, isSelfContext: false);
            Assert.Equal(2, host.Osds.Count);

            // Subsequent real unmute emits immediately (SyncStateSilently did not burn debounce).
            nowMs += 10;
            coordinator.HandleMicMuteNotification("mic-1", muted: false, isSelfContext: false);
            Assert.Equal(3, host.Osds.Count);
            Assert.Equal(
                (Loc.Get("NH_OsdMicTitle"), Loc.Get("NH_OsdMicOn"), OsdBadgeKind.MicOn),
                host.Osds[2]);
        }
        finally
        {
            Loc.SetCaptureOverride(null);
        }
    }

    [Fact]
    public void InputEventsCoordinator_MicFnOsd_MissingDeviceEmptyIdAndDeviceSwitch_EmitZeroOsds()
    {
        try
        {
            Loc.SetCaptureOverride(Loc.English);

            long nowMs = 20_000;
            var host = new FakeFnOsdHost();
            using var cts = new CancellationTokenSource();
            using var coordinator = new InputEventsCoordinator(
                host,
                cts.Token,
                clockMs: () => Volatile.Read(ref nowMs));

            // Missing device and blank device IDs never emit or throw.
            coordinator.HandleMicBaseline(null, null);
            coordinator.HandleMicMuteNotification("", muted: true, isSelfContext: false);
            coordinator.HandleMicMuteNotification("   ", muted: false, isSelfContext: false);
            Assert.Empty(host.Osds);

            // Seed default capture device, then switch default devices in multiple ways.
            coordinator.HandleMicBaseline("mic-1", false);
            coordinator.HandleMicBaseline("mic-2", true);
            coordinator.HandleMicMuteNotification("mic-2", muted: true, isSelfContext: false);
            Assert.Empty(host.Osds);

            // Switch with null mute state (as OnDefaultDeviceChanged queues) re-seeds silently.
            coordinator.HandleMicBaseline("mic-3", null);
            coordinator.HandleMicMuteNotification("mic-3", muted: false, isSelfContext: false);
            Assert.Empty(host.Osds);

            // Notification from a different device ID suppresses false OSD.
            coordinator.HandleMicMuteNotification("mic-4", muted: true, isSelfContext: false);
            Assert.Empty(host.Osds);

            // Disconnect -> reconnect re-seeds silently without OSD.
            coordinator.HandleMicBaseline(null, null);
            coordinator.HandleMicBaseline("mic-1", true);
            coordinator.HandleMicMuteNotification("mic-1", muted: true, isSelfContext: false);
            Assert.Empty(host.Osds);

            // Real transition on reconnected device works normally.
            coordinator.HandleMicMuteNotification("mic-1", muted: false, isSelfContext: false);
            Assert.Single(host.Osds);
            Assert.Equal(OsdBadgeKind.MicOn, host.Osds[0].Badge);
        }
        finally
        {
            Loc.SetCaptureOverride(null);
        }
    }

    [Fact]
    public void InputEventsCoordinator_TouchpadFnOsd_HandlesBaselineTransitionsDebounceAndBaselineReset()
    {
        try
        {
            Loc.SetCaptureOverride(Loc.English);

            long nowMs = 30_000;
            var host = new FakeFnOsdHost();
            using var cts = new CancellationTokenSource();
            using var coordinator = new InputEventsCoordinator(
                host,
                cts.Token,
                clockMs: () => Volatile.Read(ref nowMs));

            // Startup baseline and redundant same state are ignored.
            coordinator.HandleTouchpadBaseline(true);
            coordinator.HandleTouchpadStateChanged(true);
            Assert.Empty(host.Osds);

            // Real Off transition emits localized Disabled + TouchpadOff badge.
            coordinator.HandleTouchpadStateChanged(false);
            Assert.Single(host.Osds);
            Assert.Equal(
                (Loc.Get("NH_OsdTouchpadTitle"), Loc.Get("NH_OsdTouchpadOff"), OsdBadgeKind.TouchpadOff),
                host.Osds[0]);

            // Rapid bounces within 180ms are suppressed.
            nowMs += 90;
            coordinator.HandleTouchpadStateChanged(true);
            nowMs += 89; // elapsed = 179ms
            coordinator.HandleTouchpadStateChanged(false);
            Assert.Single(host.Osds);

            // Real On transition at >= 180ms emits localized Enabled + TouchpadOn badge.
            nowMs += 1; // elapsed = 180ms
            coordinator.HandleTouchpadStateChanged(true);
            Assert.Equal(2, host.Osds.Count);
            Assert.Equal(
                (Loc.Get("NH_OsdTouchpadTitle"), Loc.Get("NH_OsdTouchpadOn"), OsdBadgeKind.TouchpadOn),
                host.Osds[1]);

            // Baseline reset (null) followed by state re-seeds silently.
            nowMs += 500;
            coordinator.HandleTouchpadBaseline(null);
            coordinator.HandleTouchpadStateChanged(false);
            coordinator.HandleTouchpadStateChanged(false);
            Assert.Equal(2, host.Osds.Count);

            // Next genuine transition after silent re-seed emits.
            coordinator.HandleTouchpadStateChanged(true);
            Assert.Equal(3, host.Osds.Count);
            Assert.Equal(
                (Loc.Get("NH_OsdTouchpadTitle"), Loc.Get("NH_OsdTouchpadOn"), OsdBadgeKind.TouchpadOn),
                host.Osds[2]);
        }
        finally
        {
            Loc.SetCaptureOverride(null);
        }
    }

    [Fact]
    public void InputEventsCoordinator_FnOsdToggles_SuppressWhenDisabledAndStaySynced()
    {
        try
        {
            Loc.SetCaptureOverride(Loc.English);

            long nowMs = 40_000;
            var host = new FakeFnOsdHost
            {
                OsdToastsEnabled = true,
                FnOsdEnabled = false
            };
            using var cts = new CancellationTokenSource();
            using var coordinator = new InputEventsCoordinator(
                host,
                cts.Token,
                clockMs: () => Volatile.Read(ref nowMs));

            coordinator.HandleMicBaseline("mic-1", false);
            coordinator.HandleTouchpadBaseline(true);

            // FnOsdEnabled == false (with OsdToastsEnabled == true) suppresses both mic & touchpad OSDs.
            coordinator.HandleMicMuteNotification("mic-1", muted: true, isSelfContext: false);
            coordinator.HandleTouchpadStateChanged(false);
            Assert.Empty(host.Osds);

            // Re-enabling FnOsdEnabled must NOT emit stale toasts for unchanged state.
            host.FnOsdEnabled = true;
            nowMs += 500;
            coordinator.HandleMicMuteNotification("mic-1", muted: true, isSelfContext: false);
            coordinator.HandleTouchpadStateChanged(false);
            Assert.Empty(host.Osds);

            // Genuine new transitions emit once re-enabled.
            coordinator.HandleMicMuteNotification("mic-1", muted: false, isSelfContext: false);
            coordinator.HandleTouchpadStateChanged(true);
            Assert.Equal(2, host.Osds.Count);
            Assert.Equal(OsdBadgeKind.MicOn, host.Osds[0].Badge);
            Assert.Equal(OsdBadgeKind.TouchpadOn, host.Osds[1].Badge);

            // OsdToastsEnabled == false (with FnOsdEnabled == true) also suppresses both and stays synced.
            host.OsdToastsEnabled = false;
            nowMs += 500;
            coordinator.HandleMicMuteNotification("mic-1", muted: true, isSelfContext: false);
            coordinator.HandleTouchpadStateChanged(false);
            Assert.Equal(2, host.Osds.Count);

            host.OsdToastsEnabled = true;
            nowMs += 500;
            coordinator.HandleMicMuteNotification("mic-1", muted: true, isSelfContext: false);
            coordinator.HandleTouchpadStateChanged(false);
            Assert.Equal(2, host.Osds.Count);

            coordinator.HandleMicMuteNotification("mic-1", muted: false, isSelfContext: false);
            coordinator.HandleTouchpadStateChanged(true);
            Assert.Equal(4, host.Osds.Count);
            Assert.Equal(OsdBadgeKind.MicOn, host.Osds[2].Badge);
            Assert.Equal(OsdBadgeKind.TouchpadOn, host.Osds[3].Badge);
        }
        finally
        {
            Loc.SetCaptureOverride(null);
        }
    }

    [Fact]
    public void InputEventsCoordinator_FnOsd_IgnoresCallbacksWhenCanceledOrDisposed()
    {
        long nowMs = 50_000;
        var host = new FakeFnOsdHost();
        using var cts = new CancellationTokenSource();
        var coordinator = new InputEventsCoordinator(
            host,
            cts.Token,
            clockMs: () => Volatile.Read(ref nowMs));

        coordinator.HandleMicBaseline("mic-1", false);
        coordinator.HandleTouchpadBaseline(true);

        cts.Cancel();
        coordinator.HandleMicMuteNotification("mic-1", muted: true, isSelfContext: false);
        coordinator.HandleTouchpadStateChanged(false);
        coordinator.HandleFirmwareTouchpadToggled(false);
        Assert.Empty(host.Osds);

        coordinator.Dispose();
        coordinator.HandleMicBaseline("mic-1", false);
        coordinator.HandleMicMuteNotification("mic-1", muted: true, isSelfContext: false);
        coordinator.HandleTouchpadBaseline(true);
        coordinator.HandleTouchpadStateChanged(false);
        coordinator.HandleFirmwareTouchpadToggled(false);
        Assert.Empty(host.Osds);
    }

    [Fact]
    public void InputEventsCoordinator_FirmwareTouchpadEvent_WorksWithBaselineUnseededDualSourceDedupDebounceAndDisabledToggle()
    {
        try
        {
            Loc.SetCaptureOverride(Loc.English);

            long nowMs = 60_000;
            var host = new FakeFnOsdHost();
            using var cts = new CancellationTokenSource();
            using var coordinator = new InputEventsCoordinator(
                host,
                cts.Token,
                clockMs: () => Volatile.Read(ref nowMs));

            // 1. Seeded baseline true -> firmware false emits TouchpadOff.
            coordinator.HandleTouchpadBaseline(true);
            Assert.Empty(host.Osds);

            coordinator.HandleFirmwareTouchpadToggled(false);
            Assert.Single(host.Osds);
            Assert.Equal(
                (Loc.Get("NH_OsdTouchpadTitle"), Loc.Get("NH_OsdTouchpadOff"), OsdBadgeKind.TouchpadOff),
                host.Osds[0]);

            // 2. Registry duplicate false right after emits nothing (dual-source dedup).
            nowMs += 10;
            coordinator.HandleTouchpadStateChanged(false);
            Assert.Single(host.Osds);

            // 3. Rapid firmware toggles within 180ms are debounced.
            nowMs += 90; // elapsed = 100ms
            coordinator.HandleFirmwareTouchpadToggled(true);
            nowMs += 79; // elapsed = 179ms
            coordinator.HandleFirmwareTouchpadToggled(false);
            Assert.Single(host.Osds);

            // 4. Firmware transition at >= 180ms emits TouchpadOn.
            nowMs += 1; // elapsed = 180ms
            coordinator.HandleFirmwareTouchpadToggled(true);
            Assert.Equal(2, host.Osds.Count);
            Assert.Equal(
                (Loc.Get("NH_OsdTouchpadTitle"), Loc.Get("NH_OsdTouchpadOn"), OsdBadgeKind.TouchpadOn),
                host.Osds[1]);

            // 5. Reverse dual-source order: registry fires first, firmware duplicate right after is suppressed.
            nowMs += 500;
            coordinator.HandleTouchpadStateChanged(false);
            Assert.Equal(3, host.Osds.Count);
            Assert.Equal(OsdBadgeKind.TouchpadOff, host.Osds[2].Badge);

            nowMs += 10;
            coordinator.HandleFirmwareTouchpadToggled(false);
            Assert.Equal(3, host.Osds.Count);

            // 6. Unseeded (null) baseline -> first explicit firmware false emits TouchpadOff (unlike registry).
            nowMs += 500;
            coordinator.HandleTouchpadBaseline(null);
            coordinator.HandleFirmwareTouchpadToggled(false);
            Assert.Equal(4, host.Osds.Count);
            Assert.Equal(
                (Loc.Get("NH_OsdTouchpadTitle"), Loc.Get("NH_OsdTouchpadOff"), OsdBadgeKind.TouchpadOff),
                host.Osds[3]);

            // Rapid repeat after unseeded emit is debounced.
            nowMs += 100;
            coordinator.HandleFirmwareTouchpadToggled(true);
            Assert.Equal(4, host.Osds.Count);

            nowMs += 80; // elapsed = 180ms
            coordinator.HandleFirmwareTouchpadToggled(false);
            Assert.Equal(5, host.Osds.Count);
            Assert.Equal(OsdBadgeKind.TouchpadOff, host.Osds[4].Badge);

            // 7. Disabled FnOsdEnabled suppresses firmware event and syncs state silently.
            nowMs += 500;
            host.FnOsdEnabled = false;
            coordinator.HandleFirmwareTouchpadToggled(true);
            Assert.Equal(5, host.Osds.Count);

            host.FnOsdEnabled = true;
            nowMs += 500;
            coordinator.HandleFirmwareTouchpadToggled(true); // Already synced to true -> no stale toast.
            Assert.Equal(5, host.Osds.Count);

            coordinator.HandleFirmwareTouchpadToggled(false);
            Assert.Equal(6, host.Osds.Count);
            Assert.Equal(OsdBadgeKind.TouchpadOff, host.Osds[5].Badge);

            // 8. Disabled OsdToastsEnabled also suppresses firmware event and syncs state silently.
            nowMs += 500;
            host.OsdToastsEnabled = false;
            coordinator.HandleFirmwareTouchpadToggled(true);
            Assert.Equal(6, host.Osds.Count);

            host.OsdToastsEnabled = true;
            nowMs += 500;
            coordinator.HandleFirmwareTouchpadToggled(true);
            Assert.Equal(6, host.Osds.Count);

            coordinator.HandleFirmwareTouchpadToggled(false);
            Assert.Equal(7, host.Osds.Count);
            Assert.Equal(OsdBadgeKind.TouchpadOff, host.Osds[6].Badge);

            // 9. Fresh coordinator with no baseline call at all still emits on first explicit firmware toggle.
            using var freshCoordinator = new InputEventsCoordinator(
                host,
                cts.Token,
                clockMs: () => Volatile.Read(ref nowMs));
            freshCoordinator.HandleFirmwareTouchpadToggled(false);
            Assert.Equal(8, host.Osds.Count);
            Assert.Equal(OsdBadgeKind.TouchpadOff, host.Osds[7].Badge);
        }
        finally
        {
            Loc.SetCaptureOverride(null);
        }
    }

    // -------------------------------------------------------------------------
    // 3. TouchpadWatcher & Core Audio Struct
    // -------------------------------------------------------------------------

    [Fact]
    public void TouchpadWatcher_MissingRegistryKey_DegradesSilentlyAndDoesNotThrow()
    {
        const string missingSubKey = @"Software\NHelper_NonExistent_FnOsdTest_987654";
        using var watcher = new TouchpadWatcher(Registry.CurrentUser, missingSubKey);

        Assert.False(watcher.IsSupported);
        Assert.Null(watcher.InitialState);

        watcher.Start();
        watcher.Dispose();
        watcher.Dispose(); // Idempotent dispose.
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(2, true)]
    [InlineData(null, null)]
    [InlineData("1", null)]
    [InlineData(1L, null)]
    public void TouchpadWatcher_ParseEnabledValue_ParsesDwordAndRejectsNonIntValues(object? raw, bool? expected)
    {
        Assert.Equal(expected, TouchpadWatcher.ParseEnabledValue(raw));
    }

    [Fact]
    public void TouchpadWatcher_ReadTouchpadEnabled_ReturnsNullForNullRootOrNonExistentSubKey()
    {
        Assert.Null(TouchpadWatcher.ReadTouchpadEnabled(null));
        Assert.Null(TouchpadWatcher.ReadTouchpadEnabled(null, TouchpadWatcher.StatusSubKeyName));
        Assert.Null(TouchpadWatcher.ReadTouchpadEnabled(
            Registry.CurrentUser,
            @"Software\NHelper_NonExistent_FnOsdTest_987654\Status"));
    }

    [Fact]
    public void AudioVolumeNotificationData_StructSizeMatches28ByteWin32Header()
    {
        Assert.Equal(28, Marshal.SizeOf<AudioVolumeNotificationData>());
    }

    // -------------------------------------------------------------------------
    // 3b. Acer SMBIOS 0xAA Touchpad Hotkey, APGeAction & APGeEvent Parsing
    // -------------------------------------------------------------------------

    [Fact]
    public void AcerSmbios_TouchpadHotkey_ResolvesFromType0xAAValue0x0002()
    {
        // Exact Nitro ANV16-41 SMBIOS Type 0xAA records: 0x83 -> 0x0002 (touchpad), 0x84 -> 0x0008 (backlight).
        byte[] rawTable =
        [
            0xAA, 22, 0x01, 0x00,                   // type 0xAA, formatted length = 14 + 2*4 = 22
            0x00, 0x00, 0x00, 0x00, 0x00,           // remaining 10 header bytes
            0x00, 0x00, 0x00, 0x00, 0x00,
            0x83, 0x02, 0x02, 0x00,                 // Function = 0x83, Flag = 0x02, Value = 0x0002
            0x84, 0x01, 0x08, 0x00,                 // Function = 0x84, Flag = 0x01, Value = 0x0008
            0x00, 0x00                              // double-NUL string terminator
        ];

        var parsed = AcerSmbios.Parse(rawTable);
        Assert.Equal((byte)0x83, parsed.TouchpadHotkey);
        Assert.Equal((byte)0x84, parsed.BacklightHotkey);

        // Empty or missing value 0x0002 -> null.
        Assert.Null(AcerSmbios.Empty.TouchpadHotkey);
        var backlightOnly = new AcerSmbios(
            null, null,
            Array.Empty<AcerSmbiosRecord>(),
            [new AcerHotkeyRecord(0x84, 0x01, 0x0008)]);
        Assert.Null(backlightOnly.TouchpadHotkey);

        // Out-of-range function IDs (< 0x81 or > 0x9F) are ignored even when Value == 0x0002.
        var outOfRange = new AcerSmbios(
            null, null,
            Array.Empty<AcerSmbiosRecord>(),
            [
                new AcerHotkeyRecord(0x80, 0x02, 0x0002),
                new AcerHotkeyRecord(0xA0, 0x02, 0x0002)
            ]);
        Assert.Null(outOfRange.TouchpadHotkey);

        // Boundary functions 0x81 and 0x9F are accepted, and multiple matches resolve to the last one.
        var boundaryAndMultiple = new AcerSmbios(
            null, null,
            Array.Empty<AcerSmbiosRecord>(),
            [
                new AcerHotkeyRecord(0x81, 0x02, 0x0002),
                new AcerHotkeyRecord(0x9F, 0x02, 0x0002)
            ]);
        Assert.Equal((byte)0x9F, boundaryAndMultiple.TouchpadHotkey);

        var lowerBoundary = new AcerSmbios(
            null, null,
            Array.Empty<AcerSmbiosRecord>(),
            [new AcerHotkeyRecord(0x81, 0x02, 0x0002)]);
        Assert.Equal((byte)0x81, lowerBoundary.TouchpadHotkey);
    }

    [Fact]
    public void AcerWmiProtocol_DeviceStateQueryAndEnabled_MatchesContract()
    {
        Assert.Equal(0x00028301u, AcerWmiProtocol.DeviceStateQuery(0x83));
        Assert.Equal(0x00028101u, AcerWmiProtocol.DeviceStateQuery(0x81));

        Assert.True(AcerWmiProtocol.DeviceStateEnabled(0x00020000UL));
        Assert.True(AcerWmiProtocol.DeviceStateEnabled(0x00028301UL));
        Assert.False(AcerWmiProtocol.DeviceStateEnabled(0x00000000UL));
        Assert.False(AcerWmiProtocol.DeviceStateEnabled(0xFFFF_FFFF_FFFD_FFFFUL));
    }

    [Fact]
    public void FirmwareEvents_TryParseTouchpadEvent_ParsesEnabledDisabledAndRejectsOtherEvents()
    {
        Assert.True(FirmwareEvents.TryParseTouchpadEvent([0x01, 0x83, 0x00, 0x00], 0x83, out bool disabled));
        Assert.False(disabled);

        Assert.True(FirmwareEvents.TryParseTouchpadEvent([0x01, 0x83, 0x01, 0x00], 0x83, out bool enabledLow));
        Assert.True(enabledLow);

        Assert.True(FirmwareEvents.TryParseTouchpadEvent([0x01, 0x83, 0x00, 0x01], 0x83, out bool enabledHigh));
        Assert.True(enabledHigh);

        Assert.True(FirmwareEvents.TryParseTouchpadEvent([0x01, 0x83, 0x01], 0x83, out bool threeByteEnabled));
        Assert.True(threeByteEnabled);

        Assert.True(FirmwareEvents.TryParseTouchpadEvent([0x01, 0x83, 0x00], 0x83, out bool threeByteDisabled));
        Assert.False(threeByteDisabled);

        Assert.True(FirmwareEvents.TryParseTouchpadEvent([0x01, 0x83, 0x00, 0x00, 0xFF, 0xFF], 0x83, out bool paddedDisabled));
        Assert.False(paddedDisabled);

        // Mode key event must not be misinterpreted as a touchpad event.
        byte[] modeKey = [0x07, 0x04, 0x01];
        Assert.True(FirmwareEvents.IsModeKey(modeKey));
        Assert.False(FirmwareEvents.TryParseTouchpadEvent(modeKey, 0x83, out bool modeEnabled));
        Assert.False(modeEnabled);

        // Different hotkey, null hotkey, or short/null payload must return false.
        Assert.False(FirmwareEvents.TryParseTouchpadEvent([0x01, 0x84, 0x01, 0x00], 0x83, out _));
        Assert.False(FirmwareEvents.TryParseTouchpadEvent([0x01, 0x83, 0x01, 0x00], null, out _));
        Assert.False(FirmwareEvents.TryParseTouchpadEvent(null, 0x83, out _));
        Assert.False(FirmwareEvents.TryParseTouchpadEvent([], 0x83, out _));
        Assert.False(FirmwareEvents.TryParseTouchpadEvent([0x01], 0x83, out _));
        Assert.False(FirmwareEvents.TryParseTouchpadEvent([0x01, 0x83], 0x83, out _));
    }

    [Fact]
    public void TouchpadWatcher_ReadFirmwareEnabled_UsesTransportAndDegradesSilently()
    {
        var transport = new FakeActionTransport();

        // Bit 17 set -> true, and verifies exact APGeAction uiInput 0x00028301.
        transport.ActionReader = input => input == 0x00028301u ? (true, 0x00020000UL) : (false, 0UL);
        Assert.Equal(true, TouchpadWatcher.ReadFirmwareEnabled(0x83, transport));
        Assert.Equal([0x00028301u], transport.ActionReads);

        // Bit 17 clear -> false.
        transport.ActionReader = _ => (true, 0x00008301UL);
        Assert.Equal(false, TouchpadWatcher.ReadFirmwareEnabled(0x83, transport));

        // Transport returns false -> null.
        transport.ActionReader = _ => (false, 0x00020000UL);
        Assert.Null(TouchpadWatcher.ReadFirmwareEnabled(0x83, transport));

        // Transport throws -> degrades silently to null.
        transport.ActionReader = _ => throw new InvalidOperationException("simulated WMI error");
        Assert.Null(TouchpadWatcher.ReadFirmwareEnabled(0x83, transport));

        // Null hotkey or null transport -> returns null without invoking transport.
        int readsBefore = transport.ActionReads.Count;
        Assert.Null(TouchpadWatcher.ReadFirmwareEnabled(null, transport));
        Assert.Equal(readsBefore, transport.ActionReads.Count);
        Assert.Null(TouchpadWatcher.ReadFirmwareEnabled(0x83, null));
    }

    // -------------------------------------------------------------------------
    // 4. OsdForm Contrast, Mode-Color Isolation & Rendering
    // -------------------------------------------------------------------------

    [Fact]
    public void OsdForm_ResolveBadgeStyle_FnBadgesAreIsolatedFromModeLedColorsAndMeetAaContrast()
    {
        Color[] modeLedColors =
        {
            NTheme.EcoColor,
            NTheme.QuietColor,
            NTheme.BalancedColor,
            NTheme.PerformanceColor,
            NTheme.TurboColor
        };

        (OsdBadgeKind Badge, NIconKind ExpectedIcon)[] cases =
        {
            (OsdBadgeKind.MicOn, NIconKind.MicOn),
            (OsdBadgeKind.MicOff, NIconKind.MicOff),
            (OsdBadgeKind.TouchpadOn, NIconKind.TouchpadOn),
            (OsdBadgeKind.TouchpadOff, NIconKind.TouchpadOff)
        };

        foreach (bool isDark in new[] { true, false })
        {
            foreach (var (badge, expectedIcon) in cases)
            {
                var (badgeColor, icon) = OsdForm.ResolveBadgeStyle(badge, isDark);

                Assert.NotNull(icon);
                Assert.Equal(expectedIcon, icon!.Value);

                foreach (var modeColor in modeLedColors)
                {
                    Assert.NotEqual(modeColor.ToArgb(), badgeColor.ToArgb());
                }

                var iconFg = OsdForm.GetContrastingIconColor(badgeColor);
                double contrast = NTheme.GetContrastRatio(iconFg, badgeColor);
                Assert.True(
                    contrast >= 4.5,
                    $"Expected >= 4.5:1 icon contrast for {badge} (isDark={isDark}), got {contrast:F2}:1.");
            }
        }
    }

    [Fact]
    public void OsdForm_ResolveCardColors_TitleAndSubtitleMeetAaContrastInDarkAndLightThemes()
    {
        OsdBadgeKind[] fnBadges =
        {
            OsdBadgeKind.MicOn,
            OsdBadgeKind.MicOff,
            OsdBadgeKind.TouchpadOn,
            OsdBadgeKind.TouchpadOff
        };

        foreach (bool isDark in new[] { true, false })
        {
            foreach (var badge in fnBadges)
            {
                var (badgeColor, _) = OsdForm.ResolveBadgeStyle(badge, isDark);
                var (cardFill, titleColor, subtitleColor, _) = OsdForm.ResolveCardColors(badgeColor, isDark);
                var opaqueCardFill = Color.FromArgb(255, cardFill.R, cardFill.G, cardFill.B);

                double titleContrast = NTheme.GetContrastRatio(titleColor, opaqueCardFill);
                double subtitleContrast = NTheme.GetContrastRatio(subtitleColor, opaqueCardFill);

                Assert.True(
                    titleContrast >= 4.5,
                    $"Expected >= 4.5:1 title contrast for {badge} (isDark={isDark}), got {titleContrast:F2}:1.");
                Assert.True(
                    subtitleContrast >= 4.5,
                    $"Expected >= 4.5:1 subtitle contrast for {badge} (isDark={isDark}), got {subtitleContrast:F2}:1.");
            }
        }
    }

    [Fact]
    public void OsdForm_RenderToastBitmap_AllFnIconsRenderNonEmptyAndDistinctInDarkAndLightThemes()
    {
        RunOnSta(() =>
        {
            var originalPreference = NTheme.Preference;
            var badgeRegion = new Rectangle(14, 14, 36, 36);

            try
            {
                using var osd = new OsdForm();
                Bitmap? darkMicOn = null;
                Bitmap? lightMicOn = null;

                try
                {
                    foreach (var pref in new[] { ThemePreference.Dark, ThemePreference.Light })
                    {
                        NTheme.SetCaptureOverride(pref);
                        bool isDark = pref == ThemePreference.Dark;
                        Assert.Equal(isDark, NTheme.IsDarkMode);

                        var micOnStyle = OsdForm.ResolveBadgeStyle(OsdBadgeKind.MicOn, isDark);
                        var micOffStyle = OsdForm.ResolveBadgeStyle(OsdBadgeKind.MicOff, isDark);
                        var touchpadOnStyle = OsdForm.ResolveBadgeStyle(OsdBadgeKind.TouchpadOn, isDark);
                        var touchpadOffStyle = OsdForm.ResolveBadgeStyle(OsdBadgeKind.TouchpadOff, isDark);

                        using var bmpMicOn = osd.RenderToastBitmap("Microphone", "On", micOnStyle.BadgeColor, 1f, micOnStyle.Icon);
                        using var bmpMicOff = osd.RenderToastBitmap("Microphone", "Muted", micOffStyle.BadgeColor, 1f, micOffStyle.Icon);
                        using var bmpTouchpadOn = osd.RenderToastBitmap("Touchpad", "Enabled", touchpadOnStyle.BadgeColor, 1f, touchpadOnStyle.Icon);
                        using var bmpTouchpadOff = osd.RenderToastBitmap("Touchpad", "Disabled", touchpadOffStyle.BadgeColor, 1f, touchpadOffStyle.Icon);

                        foreach (var bmp in new[] { bmpMicOn, bmpMicOff, bmpTouchpadOn, bmpTouchpadOff })
                        {
                            Assert.True(bmp.Width > 0 && bmp.Height > 0);
                            Assert.True(CountOpaquePixels(bmp, new Rectangle(0, 0, bmp.Width, bmp.Height)) > 100);
                            Assert.True(CountOpaquePixels(bmp, badgeRegion) > 100);
                        }

                        // Verify full toast and circular badge regions are visibly distinct between On and Off states.
                        Assert.True(
                            BitmapsDiffer(bmpMicOn, bmpMicOff, new Rectangle(0, 0, bmpMicOn.Width, bmpMicOn.Height)),
                            $"Expected MicOn and MicOff bitmaps to differ (pref={pref}).");
                        Assert.True(
                            BitmapsDiffer(bmpMicOn, bmpMicOff, badgeRegion),
                            $"Expected MicOn and MicOff badge regions to differ (pref={pref}).");

                        Assert.True(
                            BitmapsDiffer(bmpTouchpadOn, bmpTouchpadOff, new Rectangle(0, 0, bmpTouchpadOn.Width, bmpTouchpadOn.Height)),
                            $"Expected TouchpadOn and TouchpadOff bitmaps to differ (pref={pref}).");
                        Assert.True(
                            BitmapsDiffer(bmpTouchpadOn, bmpTouchpadOff, badgeRegion),
                            $"Expected TouchpadOn and TouchpadOff badge regions to differ (pref={pref}).");

                        if (isDark)
                            darkMicOn = (Bitmap)bmpMicOn.Clone();
                        else
                            lightMicOn = (Bitmap)bmpMicOn.Clone();
                    }

                    Assert.NotNull(darkMicOn);
                    Assert.NotNull(lightMicOn);
                    Assert.True(
                        BitmapsDiffer(darkMicOn!, lightMicOn!, new Rectangle(0, 0, darkMicOn!.Width, darkMicOn.Height)),
                        "Expected Dark and Light OSD toast bitmaps to differ.");
                }
                finally
                {
                    darkMicOn?.Dispose();
                    lightMicOn?.Dispose();
                }
            }
            finally
            {
                NTheme.SetCaptureOverride(null);
            }

            Assert.Equal(originalPreference, NTheme.Preference);
        });
    }

    // -------------------------------------------------------------------------
    // 5. Localization
    // -------------------------------------------------------------------------

    [Fact]
    public void FnOsdLocalizationKeys_ExistNonEmptyInEnglishAndRussianAndResolveViaLocGet()
    {
        var en = Loc.LoadMap(Loc.English);
        var ru = Loc.LoadMap(Loc.Russian);

        foreach (var key in FnOsdLocalizationKeys)
        {
            Assert.True(en.TryGetValue(key, out var enVal), $"Missing EN key '{key}'.");
            Assert.False(string.IsNullOrWhiteSpace(enVal), $"Empty EN value for '{key}'.");
            Assert.NotEqual(key, enVal);

            Assert.True(ru.TryGetValue(key, out var ruVal), $"Missing RU key '{key}'.");
            Assert.False(string.IsNullOrWhiteSpace(ruVal), $"Empty RU value for '{key}'.");
            Assert.NotEqual(key, ruVal);
        }

        try
        {
            Loc.SetCaptureOverride(Loc.English);
            foreach (var key in FnOsdLocalizationKeys)
            {
                string resolved = Loc.Get(key);
                Assert.False(string.IsNullOrWhiteSpace(resolved));
                Assert.NotEqual(key, resolved);
                Assert.Equal(en[key], resolved);
            }

            Loc.SetCaptureOverride(Loc.Russian);
            foreach (var key in FnOsdLocalizationKeys)
            {
                string resolved = Loc.Get(key);
                Assert.False(string.IsNullOrWhiteSpace(resolved));
                Assert.NotEqual(key, resolved);
                Assert.Equal(ru[key], resolved);
            }
        }
        finally
        {
            Loc.SetCaptureOverride(null);
        }
    }

    private static int CountOpaquePixels(Bitmap bmp, Rectangle region)
    {
        int count = 0;
        int xEnd = Math.Min(bmp.Width, region.Right);
        int yEnd = Math.Min(bmp.Height, region.Bottom);
        for (int y = Math.Max(0, region.Top); y < yEnd; y++)
        {
            for (int x = Math.Max(0, region.Left); x < xEnd; x++)
            {
                if (bmp.GetPixel(x, y).A > 200)
                    count++;
            }
        }
        return count;
    }

    private static bool BitmapsDiffer(Bitmap first, Bitmap second, Rectangle region)
    {
        if (first.Width != second.Width || first.Height != second.Height)
            return true;

        int xEnd = Math.Min(first.Width, region.Right);
        int yEnd = Math.Min(first.Height, region.Bottom);
        for (int y = Math.Max(0, region.Top); y < yEnd; y++)
        {
            for (int x = Math.Max(0, region.Left); x < xEnd; x++)
            {
                if (first.GetPixel(x, y).ToArgb() != second.GetPixel(x, y).ToArgb())
                    return true;
            }
        }
        return false;
    }

    private sealed class FakeFnOsdHost : IInputEventsHost
    {
        public List<(string Title, string? Subtitle, OsdBadgeKind Badge)> Osds { get; } = new();

        public bool IsPreviewMode => true;
        public bool OverlayEnabled => false;
        public bool WinKeyLocked => false;
        public bool OsdToastsEnabled { get; set; } = true;
        public bool FnOsdEnabled { get; set; } = true;

        public Task CyclePowerModeAsync() => Task.CompletedTask;
        public void SetOverlayEnabled(bool enabled) { }
        public void SetWinKeyLock(bool locked, bool showOsd) { }
        public void RequestToggleMainPopup() { }

        public void RequestStatusOsd(string title, string? subtitle) =>
            Osds.Add((title, subtitle, OsdBadgeKind.Default));

        public void RequestStatusOsd(string title, string? subtitle, OsdBadgeKind badge) =>
            Osds.Add((title, subtitle, badge));

        public void HandleSystemResume() { }
        public void HandlePowerSourceChanged(bool acOnline) { }
        public void HandleDynamicPowerLimitChanged(string source) { }
        public void HandleBatteryCalibrationEvent(byte behavior) { }
        public void HandleBacklightHardwareEvent(string source) => BacklightHardwareSources.Add(source);
        public void HandleBacklightHotkeyEvent(byte levelByte) => BacklightHotkeyLevels.Add(levelByte);

        public List<string> BacklightHardwareSources { get; } = new();
        public List<byte> BacklightHotkeyLevels { get; } = new();
    }

    // -------------------------------------------------------------------------
    // Stage 6 Test #10: Legacy NitroKeyHook 0x6F/0x70 E0 + FirmwareEvents
    // BacklightHotkeyChanged (strictly read-only without WMI writeback)
    // -------------------------------------------------------------------------

    [Fact]
    public void LegacyFnBacklightSync_NitroKeyHookE0AndFirmwareEvents_AreStrictlyReadOnly()
    {
        const uint HeaderSize = 24;

        static byte[] BuildRawKeyboard(uint dwType, ushort makeCode, ushort flags)
        {
            var buf = new byte[HeaderSize + 16];
            BinaryPrimitives.WriteUInt32LittleEndian(buf.AsSpan(0, 4), dwType);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan((int)HeaderSize, 2), makeCode);
            BinaryPrimitives.WriteUInt16LittleEndian(buf.AsSpan((int)HeaderSize + 2, 2), flags);
            return buf;
        }

        // 1. NitroKeyHook RIM_TYPEKEYBOARD parsing: 0x6F E0 -> Up, 0x70 E0 -> Down
        Assert.Equal(
            AcerRawHidEventKind.BacklightBrightnessUp,
            NitroKeyHook.ParseRawKeyboardBuffer(BuildRawKeyboard(NitroKeyHook.RimTypeKeyboard, 0x6F, NitroKeyHook.RiKeyE0), HeaderSize));
        Assert.Equal(
            AcerRawHidEventKind.BacklightBrightnessDown,
            NitroKeyHook.ParseRawKeyboardBuffer(BuildRawKeyboard(NitroKeyHook.RimTypeKeyboard, 0x70, NitroKeyHook.RiKeyE0), HeaderSize));

        // Key-up (RI_KEY_BREAK) and non-E0 presses are ignored
        Assert.Equal(
            AcerRawHidEventKind.None,
            NitroKeyHook.ParseRawKeyboardBuffer(BuildRawKeyboard(NitroKeyHook.RimTypeKeyboard, 0x6F, (ushort)(NitroKeyHook.RiKeyE0 | NitroKeyHook.RiKeyBreak)), HeaderSize));
        Assert.Equal(
            AcerRawHidEventKind.None,
            NitroKeyHook.ParseRawKeyboardBuffer(BuildRawKeyboard(NitroKeyHook.RimTypeKeyboard, 0x70, (ushort)(NitroKeyHook.RiKeyE0 | NitroKeyHook.RiKeyBreak)), HeaderSize));
        Assert.Equal(
            AcerRawHidEventKind.None,
            NitroKeyHook.ParseRawKeyboardBuffer(BuildRawKeyboard(NitroKeyHook.RimTypeKeyboard, 0x6F, 0x00), HeaderSize));
        Assert.Equal(
            AcerRawHidEventKind.None,
            NitroKeyHook.ParseRawKeyboardBuffer(BuildRawKeyboard(NitroKeyHook.RimTypeKeyboard, 0x70, 0x00), HeaderSize));

        // 0x75 Nitro key is left completely untouched by the legacy backlight parser,
        // while ParseRawKeyboardBuffer recognizes E0 0x75 key-down as NitroKey and ignores key-up
        Assert.Equal(
            AcerRawHidEventKind.None,
            NitroKeyHook.ParseLegacyBacklightKeyboardInput(0x75, NitroKeyHook.RiKeyE0));
        Assert.Equal(
            AcerRawHidEventKind.NitroKey,
            NitroKeyHook.ParseRawKeyboardBuffer(BuildRawKeyboard(NitroKeyHook.RimTypeKeyboard, 0x75, NitroKeyHook.RiKeyE0), HeaderSize));
        Assert.Equal(
            AcerRawHidEventKind.None,
            NitroKeyHook.ParseRawKeyboardBuffer(BuildRawKeyboard(NitroKeyHook.RimTypeKeyboard, 0x75, (ushort)(NitroKeyHook.RiKeyE0 | NitroKeyHook.RiKeyBreak)), HeaderSize));

        // Non-keyboard dwType (RIM_TYPEHID = 2) is ignored by ParseRawKeyboardBuffer
        Assert.Equal(
            AcerRawHidEventKind.None,
            NitroKeyHook.ParseRawKeyboardBuffer(BuildRawKeyboard(2u, 0x6F, NitroKeyHook.RiKeyE0), HeaderSize));

        // 2. FirmwareEvents.DispatchEventDetail: kind 1 with detail[1] == bkHotkey raises BacklightHotkeyChanged
        // without interfering with touchpadHotkey
        var touchpadEvents = new List<bool>();
        var backlightEvents = new List<byte>();

        var bkKind = FirmwareEvents.DispatchEventDetail(
            detail: new byte[] { 0x01, 0x84, 0x32, 0x00 }, // 0x32 = 50%
            touchpadHotkey: 0x83,
            onModeKey: null,
            onTouchpad: enabled => touchpadEvents.Add(enabled),
            onAdapterStatus: null,
            onBatteryBoost: null,
            onBatteryCalibration: null,
            backlightHotkey: 0x84,
            onBacklightHotkey: lvl => backlightEvents.Add(lvl));

        Assert.Equal(FirmwareEvents.FirmwareEventKind.BacklightHotkey, bkKind);
        Assert.Empty(touchpadEvents);
        Assert.Equal(new byte[] { 0x32 }, backlightEvents);

        // Touchpad hotkey 0x83 still works without triggering BacklightHotkeyChanged
        var tpKind = FirmwareEvents.DispatchEventDetail(
            detail: new byte[] { 0x01, 0x83, 0x01, 0x00 },
            touchpadHotkey: 0x83,
            onModeKey: null,
            onTouchpad: enabled => touchpadEvents.Add(enabled),
            onAdapterStatus: null,
            onBatteryBoost: null,
            onBatteryCalibration: null,
            backlightHotkey: 0x84,
            onBacklightHotkey: lvl => backlightEvents.Add(lvl));

        Assert.Equal(FirmwareEvents.FirmwareEventKind.Touchpad, tpKind);
        Assert.Equal(new[] { true }, touchpadEvents);
        Assert.Single(backlightEvents);

        // 3. InputEventsCoordinator forwards BacklightHotkeyChanged to host
        var host = new FakeFnOsdHost();
        using var cts = new CancellationTokenSource();
        using var coordinator = new InputEventsCoordinator(host, cts.Token);
        coordinator.HandleFirmwareBacklightHotkeyChanged(0x4B); // 75%
        Assert.Equal(new byte[] { 0x4B }, host.BacklightHotkeyLevels);

        // 4. NHelperEngine read-only sync on legacy write-only 4-zone RGB:
        // steps cached brightness +-25% clamped to 0..100 and handles BacklightHotkeyChanged with ZERO WMI writes,
        // including the 150ms double-step guard when APGeEvent and E0 6F/70 fire for the same Fn press.
        long nowMs = 10_000;
        using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.IntelNitroRgbRed);
        engine.SkipHostSideEffectsForTest = true;
        engine.IsLegacyWriteOnlyRgbOverrideForTest = () => true;
        engine.TickCountMsProviderForTest = () => Volatile.Read(ref nowMs);

        int wmiWrites = 0;
        int stateChanges = 0;
        engine.SetRgbZoneColorsOverrideForTest = (_, _) => { wmiWrites++; return true; };
        engine.SetRgbEffectOverrideForTest = (_, _, _, _, _) => { wmiWrites++; return true; };
        engine.SetWmiRgbBrightnessOverrideForTest = (_, _, _, _) => { wmiWrites++; return true; };
        engine.SetKeyboardAutoOffOverrideForTest = (_, _) => { wmiWrites++; return KeyboardAutoOffWriteStatus.Applied; };
        engine.StateChanged += () => stateChanges++;

        // Starting RgbBrightness in IntelNitroRgbRed preview is 100 -> Down steps to 75 -> Down steps to 50 -> Up steps to 75
        Assert.Equal(100, engine.RgbBrightness);
        engine.HandleBacklightHardwareEvent(nameof(AcerRawHidEventKind.BacklightBrightnessDown));
        Assert.Equal(75, engine.RgbBrightness);
        engine.HandleBacklightHardwareEvent(nameof(AcerRawHidEventKind.BacklightBrightnessDown));
        Assert.Equal(50, engine.RgbBrightness);
        engine.HandleBacklightHardwareEvent(nameof(AcerRawHidEventKind.BacklightBrightnessUp));
        Assert.Equal(75, engine.RgbBrightness);
        engine.HandleBacklightHardwareEvent(nameof(AcerRawHidEventKind.BacklightBrightnessUp));
        Assert.Equal(100, engine.RgbBrightness);
        // Clamped at 100
        engine.HandleBacklightHardwareEvent(nameof(AcerRawHidEventKind.BacklightBrightnessUp));
        Assert.Equal(100, engine.RgbBrightness);

        // APGeEvent BacklightHotkeyChanged(25%) updates UI read-only
        engine.HandleBacklightHotkeyEvent(25);
        Assert.Equal(25, engine.RgbBrightness);
        Assert.Equal(25, engine.KeyboardBrightness);

        // (a) Duplicate E0 70 arriving within 150ms after APGeEvent is skipped (no double-step!)
        nowMs += 50;
        engine.HandleBacklightHardwareEvent(nameof(AcerRawHidEventKind.BacklightBrightnessDown));
        Assert.Equal(25, engine.RgbBrightness);

        // (b) After >= 150ms elapses, E0 70 steps cleanly down to 0% and clamps at 0%
        nowMs += 100; // total 150ms since APGeEvent
        engine.HandleBacklightHardwareEvent(nameof(AcerRawHidEventKind.BacklightBrightnessDown));
        Assert.Equal(0, engine.RgbBrightness);
        engine.HandleBacklightHardwareEvent(nameof(AcerRawHidEventKind.BacklightBrightnessDown));
        Assert.Equal(0, engine.RgbBrightness);

        Assert.Equal(0, wmiWrites);
        Assert.True(stateChanges >= 6);
    }

    private sealed class FakeActionTransport : IAcerWmiTransport
    {
        public List<uint> ActionReads { get; } = new();
        public Func<uint, (bool Ok, ulong Value)>? ActionReader { get; set; }

        public bool IsHardwareSupported() => false;
        public void InvalidateConnections() { }
        public void InvalidateGaming() { }
        public void InvalidateBattery() { }
        public T ExecuteLocked<T>(Func<T> action) => action();
        public bool IsGamingAvailable() => false;
        public bool InvokeGaming(string methodName, ulong input) => false;
        public ulong? InvokeGamingRaw(string methodName, ulong input) => null;
        public bool TryInvokeGamingRaw(string methodName, ulong input, out ulong? output)
        {
            output = null;
            return false;
        }
        public ulong? ReadGamingMethod(string methodName, uint input, bool logFailure = true) => null;
        public ulong? ReadGamingSensorRaw(uint address) => null;
        public ulong? ReadGamingScalar(string methodName, ulong input) => null;
        public bool WriteGamingScalar(string methodName, ulong input) => false;
        public bool WriteGamingArray(string methodName, byte[] input) => false;
        public byte[]? ReadGamingArray(string methodName) => null;
        public bool GamingInputIsArray(string methodName) => false;
        public string GamingInputShape(string methodName) => string.Empty;

        public bool TryReadActionFunction(uint input, out ulong value)
        {
            ActionReads.Add(input);
            if (ActionReader != null)
            {
                var (ok, readValue) = ActionReader(input);
                value = readValue;
                return ok;
            }

            value = 0;
            return false;
        }

        public bool TryWriteActionFunction(ulong value) => false;
        public BatteryWriteResult TrySetBatteryHealthControl(byte batteryNo, byte functionMask, byte functionStatus) => new(false, false, null);
        public BatteryCalibrationStatusRaw? GetBatteryHealthControlStatus(byte batteryNo, byte functionQuery) => null;
        public WmiClassInfo ProbeGamingClass() => new(false, null, Array.Empty<string>());
        public WmiClassInfo ProbeBatteryClass() => new(false, null, Array.Empty<string>());
        public bool TryGetClassMethods(string className, out string[] methods) { methods = Array.Empty<string>(); return false; }
        public bool IsActionClassPresent() => false;
        public string[] GetClassMethods(string className) => Array.Empty<string>();
    }
}
