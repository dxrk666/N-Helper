using System;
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
using NHelper.Engine;
using NHelper.Enums;
using NHelper.Helpers;
using NHelper.Localization;
using NHelper.Managers;
using NHelper.Ui;
using NHelper.Ui.Controls;
using NHelper.Ui.Dialogs;
using Xunit;

namespace NHelper.Tests;

[Collection("AppEventsStatic")]
public class UiHardeningTests
{
    private const uint GrGdiObjects = 0;

    [DllImport("user32.dll")]
    private static extern uint GetGuiResources(IntPtr hProcess, uint uiFlags);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    private static void RunOnSta(Action action)
    {
        Exception? caught = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                caught = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        if (caught != null)
            ExceptionDispatchInfo.Capture(caught).Throw();
    }

    private static List<Font> CaptureTrackedFonts(NForm form)
    {
        var field = typeof(NForm).GetField("_ownedFonts", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        var list = Assert.IsType<List<Font>>(field!.GetValue(form));
        return list.ToList();
    }

    private static void AssertFontDisposed(Font font)
    {
        Assert.Throws<ArgumentException>(() => _ = font.Height);
    }

    private static bool IsDoubleBuffered(Control control)
    {
        var prop = typeof(Control).GetProperty("DoubleBuffered", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(prop);
        return Assert.IsType<bool>(prop!.GetValue(control));
    }

    private static T GetPrivateField<T>(object instance, string fieldName) where T : class
    {
        var field = instance.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return Assert.IsAssignableFrom<T>(field!.GetValue(instance));
    }

    private static bool HasSubscriberTarget(Type targetType, object? instance, string eventFieldName, object subscriber)
    {
        var field = targetType.GetField(eventFieldName, BindingFlags.Instance | BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(field);
        var del = field!.GetValue(instance) as Delegate;
        if (del == null) return false;
        return del.GetInvocationList().Any(d => ReferenceEquals(d.Target, subscriber));
    }

    [Fact]
    public void CustomControls_DisposeOwnedFontsOnDispose()
    {
        RunOnSta(() =>
        {
            Control[] controls =
            {
                new NSectionHeader(),
                new NComboBox(),
                new NFanCurveCanvas(),
                new NTabStrip(),
                new NTileButton()
            };

            var capturedFonts = controls.Select(c => c.Font).ToArray();
            foreach (var f in capturedFonts)
                Assert.True(f.Height > 0);

            foreach (var c in controls)
                c.Dispose();

            foreach (var f in capturedFonts)
                AssertFontDisposed(f);
        });
    }

    [Fact]
    public void NFormAndDialogs_DisposeAllTrackedFontsAndStayBoundedAcrossCycles()
    {
        RunOnSta(() =>
        {
            using (var form = new NForm())
            {
                var fonts = CaptureTrackedFonts(form);
                Assert.Single(fonts);
                form.Dispose();
                Assert.Equal(0, form.OwnedFontCount);
                AssertFontDisposed(fonts[0]);
            }

            var snapshot = new BiosReadSnapshot(
                Available: true,
                Settings: new[]
                {
                    new BiosSetting("Fast Boot", BiosSettingKind.Choice, "Enabled", new[] { "Enabled", "Disabled" }, BiosRisk.Normal)
                },
                StatusMessage: "OK");

            using (var dlg = new BiosEditorDialog(snapshot))
            {
                var fonts = CaptureTrackedFonts(dlg);
                Assert.Equal(6, fonts.Count);
                dlg.Dispose();
                Assert.Equal(0, dlg.OwnedFontCount);
                foreach (var f in fonts)
                    AssertFontDisposed(f);
            }

            using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);

            // Warm-up once so static GDI caches stabilize, then measure GDI handle delta across cycles.
            using (var warmupPopup = new MainPopupForm(engine, () => { }, () => { }, () => { }, () => false))
            using (var warmupFans = new FansPowerForm(engine))
            using (var warmupExtra = new ExtraForm(engine, () => { }))
            {
            }

            uint gdiBefore = GetGuiResources(GetCurrentProcess(), GrGdiObjects);

            for (int i = 0; i < 5; i++)
            {
                var popup = new MainPopupForm(engine, () => { }, () => { }, () => { }, () => false);
                var popupFonts = CaptureTrackedFonts(popup);
                Assert.True(popupFonts.Count >= 6);
                popup.Dispose();
                Assert.Equal(0, popup.OwnedFontCount);
                foreach (var f in popupFonts)
                    AssertFontDisposed(f);

                var fans = new FansPowerForm(engine);
                var fansFonts = CaptureTrackedFonts(fans);
                Assert.InRange(fansFonts.Count, 2, 5);
                fans.Dispose();
                Assert.Equal(0, fans.OwnedFontCount);
                foreach (var f in fansFonts)
                    AssertFontDisposed(f);

                var extra = new ExtraForm(engine, () => { });
                var extraFonts = CaptureTrackedFonts(extra);
                Assert.InRange(extraFonts.Count, 2, 6);
                extra.Dispose();
                Assert.Equal(0, extra.OwnedFontCount);
                foreach (var f in extraFonts)
                    AssertFontDisposed(f);
            }

            GC.Collect();
            GC.WaitForPendingFinalizers();
            uint gdiAfter = GetGuiResources(GetCurrentProcess(), GrGdiObjects);
            Assert.True(gdiAfter <= gdiBefore + 12, $"Expected bounded GDI objects (before={gdiBefore}, after={gdiAfter}).");
        });
    }

    [Fact]
    public void MainPopupForm_Dispose_DisposesUnparentedDynamicTileButtons()
    {
        RunOnSta(() =>
        {
            using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.IgpuOnly);
            var popup = new MainPopupForm(engine, () => { }, () => { }, () => { }, () => false);

            string[] tileFieldNames =
            {
                "_btnEco", "_btnQuiet", "_btnBalanced", "_btnPerf", "_btnTurbo", "_btnFansPower",
                "_btnGpuHybrid", "_btnGpuDiscrete", "_btnGpuOptimus", "_btnWhisper",
                "_btnScreenAuto", "_btnScreenLow", "_btnScreenHigh", "_btnOverdrive"
            };

            var tiles = tileFieldNames
                .Select(name => typeof(MainPopupForm).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(popup) as NTileButton)
                .Where(t => t != null)
                .Select(t => t!)
                .ToList();

            Assert.Equal(tileFieldNames.Length, tiles.Count);
            Assert.Contains(tiles, t => t.Parent == null);

            popup.Dispose();

            foreach (var tile in tiles)
                Assert.True(tile.IsDisposed, $"Expected tile '{tile.Name}' (Text='{tile.Text}') to be disposed.");
        });
    }

    [Fact]
    public async Task Forms_Dispose_UnsubscribesAllEngineAndAppEvents()
    {
        NHelperEngine? engine = null;
        RunOnSta(() =>
        {
            engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);

            var popup = new MainPopupForm(engine, () => { }, () => { }, () => { }, () => false);
            var fans = new FansPowerForm(engine);
            var extra = new ExtraForm(engine, () => { });

            Assert.True(HasSubscriberTarget(typeof(AppEvents), null, "AppearanceChanged", popup));
            Assert.True(HasSubscriberTarget(typeof(AppEvents), null, "LanguageChanged", popup));
            Assert.True(HasSubscriberTarget(typeof(NHelperEngine), engine, "TelemetryUpdated", popup));
            Assert.True(HasSubscriberTarget(typeof(NHelperEngine), engine, "StateChanged", popup));

            Assert.True(HasSubscriberTarget(typeof(AppEvents), null, "AppearanceChanged", fans));
            Assert.True(HasSubscriberTarget(typeof(AppEvents), null, "LanguageChanged", fans));
            Assert.True(HasSubscriberTarget(typeof(NHelperEngine), engine, "TelemetryUpdated", fans));
            Assert.True(HasSubscriberTarget(typeof(NHelperEngine), engine, "StateChanged", fans));

            Assert.True(HasSubscriberTarget(typeof(AppEvents), null, "AppearanceChanged", extra));
            Assert.True(HasSubscriberTarget(typeof(AppEvents), null, "LanguageChanged", extra));

            popup.Dispose();
            fans.Dispose();
            extra.Dispose();

            Assert.False(HasSubscriberTarget(typeof(AppEvents), null, "AppearanceChanged", popup));
            Assert.False(HasSubscriberTarget(typeof(AppEvents), null, "LanguageChanged", popup));
            Assert.False(HasSubscriberTarget(typeof(NHelperEngine), engine, "TelemetryUpdated", popup));
            Assert.False(HasSubscriberTarget(typeof(NHelperEngine), engine, "StateChanged", popup));

            Assert.False(HasSubscriberTarget(typeof(AppEvents), null, "AppearanceChanged", fans));
            Assert.False(HasSubscriberTarget(typeof(AppEvents), null, "LanguageChanged", fans));
            Assert.False(HasSubscriberTarget(typeof(NHelperEngine), engine, "TelemetryUpdated", fans));
            Assert.False(HasSubscriberTarget(typeof(NHelperEngine), engine, "StateChanged", fans));

            Assert.False(HasSubscriberTarget(typeof(AppEvents), null, "AppearanceChanged", extra));
            Assert.False(HasSubscriberTarget(typeof(AppEvents), null, "LanguageChanged", extra));

            AppEvents.RaiseAppearanceChanged();
            AppEvents.RaiseLanguageChanged();
            engine.SetWhisperMode(!engine.WhisperModeEnabled);
        });

        if (engine != null)
        {
            await engine.SetPowerModeAsync(PowerProfile.Balanced, showOsd: false);
            engine.Dispose();
        }
    }

    [Fact]
    public void TelemetryOverlayForm_StopsTimersOnDeactivateAndClose()
    {
        RunOnSta(() =>
        {
            using (var overlay = new TelemetryOverlayForm(null))
            {
                overlay.SetOverlayActive(true);
                Assert.True(overlay.IsOverlayActive);
                Assert.True(overlay.AreTimersRunning);

                overlay.SetOverlayActive(false);
                Assert.False(overlay.IsOverlayActive);
                Assert.False(overlay.AreTimersRunning);
            }

            using (var overlay = new TelemetryOverlayForm(null))
            {
                overlay.SetOverlayActive(true);
                Assert.True(overlay.IsOverlayActive);
                Assert.True(overlay.AreTimersRunning);

                overlay.Close();
                Assert.False(overlay.IsOverlayActive);
                Assert.False(overlay.AreTimersRunning);
            }
        });
    }

    [Fact]
    public void OsdForm_DisposesToastBitmapAndStopsTimerOnHideAndClose()
    {
        RunOnSta(() =>
        {
            using var osd = new OsdForm();
            osd.ShowStatus("Hardening", "Toast");
            Assert.True(osd.HasToastBitmap);
            Assert.True(osd.IsAnimTimerRunning);

            // Pump message loop until animation completes (~1.72s) and toast hides.
            var deadline = DateTime.UtcNow.AddSeconds(4);
            while (osd.IsAnimTimerRunning && DateTime.UtcNow < deadline)
            {
                Application.DoEvents();
                Thread.Sleep(15);
            }

            Assert.False(osd.IsAnimTimerRunning);
            Assert.False(osd.HasToastBitmap);

            osd.ShowStatus("Hardening", "CloseCheck");
            Assert.True(osd.IsAnimTimerRunning);
            osd.Close();
            Assert.False(osd.IsAnimTimerRunning);
        });
    }

    [Fact]
    public void MainPopupForm_GridRowMatchesAndSetGridRow_SkipsNoOpAndRebuildsOnChange()
    {
        RunOnSta(() =>
        {
            using var tbl = new NBufferedTableLayoutPanel { RowCount = 1, ColumnCount = 1 };
            tbl.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));
            using var a = new NTileButton { Text = "A" };
            using var b = new NTileButton { Text = "B" };
            using var c = new NTileButton { Text = "C" };

            int added = 0;
            int removed = 0;
            tbl.ControlAdded += (_, _) => added++;
            tbl.ControlRemoved += (_, _) => removed++;

            Assert.False(MainPopupForm.GridRowMatches(tbl, new Control[] { a, b }));
            Assert.True(MainPopupForm.SetGridRow(tbl, a, b));
            Assert.Equal(2, added);
            Assert.Equal(0, removed);
            Assert.Equal(2, tbl.ColumnCount);
            Assert.Equal(2, tbl.ColumnStyles.Count);
            Assert.Same(a, tbl.GetControlFromPosition(0, 0));
            Assert.Same(b, tbl.GetControlFromPosition(1, 0));
            Assert.True(MainPopupForm.GridRowMatches(tbl, new Control[] { a, b }));

            // Re-applying the exact same row must be a complete no-op.
            added = 0;
            removed = 0;
            Assert.False(MainPopupForm.SetGridRow(tbl, a, b));
            Assert.Equal(0, added);
            Assert.Equal(0, removed);

            // Reordering triggers a clean rebuild with updated positions.
            Assert.False(MainPopupForm.GridRowMatches(tbl, new Control[] { b, a }));
            Assert.True(MainPopupForm.SetGridRow(tbl, b, a));
            Assert.Equal(2, removed);
            Assert.Equal(2, added);
            Assert.Same(b, tbl.GetControlFromPosition(0, 0));
            Assert.Same(a, tbl.GetControlFromPosition(1, 0));

            // Adding a third tile rebuilds and updates column count.
            added = 0;
            removed = 0;
            Assert.True(MainPopupForm.SetGridRow(tbl, a, b, c));
            Assert.Equal(2, removed);
            Assert.Equal(3, added);
            Assert.Equal(3, tbl.ColumnCount);
            Assert.Same(c, tbl.GetControlFromPosition(2, 0));

            // Removing tiles rebuilds back down cleanly.
            added = 0;
            removed = 0;
            Assert.True(MainPopupForm.SetGridRow(tbl, c));
            Assert.Equal(3, removed);
            Assert.Equal(1, added);
            Assert.Equal(1, tbl.ColumnCount);
            Assert.Same(c, tbl.GetControlFromPosition(0, 0));
            Assert.False(MainPopupForm.SetGridRow(tbl, c));
        });
    }

    [Fact]
    public void MainPopupForm_RepeatedTogglesAndRefresh_DoNotRebuildGridsOrJitterAndUseBufferedContainers()
    {
        using var regGuard = new RegistryValueGuard(
            NHelperEngine.WhisperModeKey,
            NHelperEngine.BatteryLimit80Key,
            TelemetryOverlayForm.VisibleSettingKey);

        RunOnSta(() =>
        {
            using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
            using var popup = new MainPopupForm(engine, () => { }, () => { }, () => { }, () => false);

            var tblModes = GetPrivateField<TableLayoutPanel>(popup, "_tblModes");
            var tblGpu = GetPrivateField<TableLayoutPanel>(popup, "_tblGpu");
            var tblScreen = GetPrivateField<TableLayoutPanel>(popup, "_tblScreen");

            Control[] bufferedContainers =
            {
                tblModes,
                tblGpu,
                tblScreen,
                GetPrivateField<Panel>(popup, "_headerPanel"),
                GetPrivateField<Panel>(popup, "_secPerf"),
                GetPrivateField<Panel>(popup, "_secGpu"),
                GetPrivateField<Panel>(popup, "_secScreen"),
                GetPrivateField<Panel>(popup, "_secKbdAudio"),
                GetPrivateField<Panel>(popup, "_secBattery"),
                GetPrivateField<Panel>(popup, "_batteryCard"),
                GetPrivateField<Panel>(popup, "_secFooter"),
                GetPrivateField<Panel>(popup, "_divider")
            };
            foreach (var container in bufferedContainers)
                Assert.True(IsDoubleBuffered(container), $"Expected {container.GetType().Name} to be double-buffered.");

            popup.StartPosition = FormStartPosition.Manual;
            popup.Location = new Point(120, 140);
            var initialClientSize = popup.ClientSize;
            var initialLocation = popup.Location;

            int gridMutations = 0;
            ControlEventHandler onGridMutated = (_, _) => gridMutations++;
            tblModes.ControlAdded += onGridMutated;
            tblModes.ControlRemoved += onGridMutated;
            tblGpu.ControlAdded += onGridMutated;
            tblGpu.ControlRemoved += onGridMutated;
            tblScreen.ControlAdded += onGridMutated;
            tblScreen.ControlRemoved += onGridMutated;

            try
            {
                engine.SetPowerModeAsync(PowerProfile.Quiet, showOsd: false).GetAwaiter().GetResult();
                popup.RefreshFromEngine();
                engine.SetPowerModeAsync(PowerProfile.Performance, showOsd: false).GetAwaiter().GetResult();
                popup.RefreshFromEngine();
                engine.SetPowerModeAsync(PowerProfile.Turbo, showOsd: false).GetAwaiter().GetResult();
                popup.RefreshFromEngine();

                engine.SetWhisperMode(!engine.WhisperModeEnabled);
                popup.RefreshFromEngine();
                engine.SetLcdOverdrive(!engine.LcdOverdriveEnabled);
                popup.RefreshFromEngine();
                engine.SetWinKeyLock(!engine.WinKeyLocked, showOsd: false);
                popup.RefreshFromEngine();
                engine.SetBatteryLimit80Async(!engine.BatteryLimit80Enabled).GetAwaiter().GetResult();
                popup.RefreshFromEngine();
                engine.SetRefreshFixed(60);
                popup.RefreshFromEngine();
                engine.SetRefreshAuto();
                popup.RefreshFromEngine();
                engine.SetOverlayEnabled(!engine.OverlayEnabled);
                popup.RefreshFromEngine();

                Assert.Equal(0, gridMutations);
                Assert.Equal(initialClientSize, popup.ClientSize);
                Assert.Equal(initialLocation, popup.Location);
            }
            finally
            {
                tblModes.ControlAdded -= onGridMutated;
                tblModes.ControlRemoved -= onGridMutated;
                tblGpu.ControlAdded -= onGridMutated;
                tblGpu.ControlRemoved -= onGridMutated;
                tblScreen.ControlAdded -= onGridMutated;
                tblScreen.ControlRemoved -= onGridMutated;
            }
        });
    }

    [Fact]
    public void ExtraForm_LoadAllData_DoesNotTriggerUsbWriteOrStateChanged_AndUsesBufferedPanels()
    {
        RunOnSta(() =>
        {
            using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
            using var extra = new ExtraForm(engine, () => { });
            using var fans = new FansPowerForm(engine);

            bool initialUsbEnabled = engine.UsbChargingEnabled;
            int initialUsbFloor = engine.UsbChargingFloor;
            int stateChangedCount = 0;
            engine.StateChanged += () => stateChangedCount++;

            extra.LoadAllData();
            extra.ApplyLocalization();
            extra.SyncUsbChargingControlsFromEngine();
            extra.SelectTab(3);
            extra.SelectTab(3);

            Assert.Equal(0, stateChangedCount);
            Assert.Equal(initialUsbEnabled, engine.UsbChargingEnabled);
            Assert.Equal(initialUsbFloor, engine.UsbChargingFloor);

            var pages = GetPrivateField<Panel[]>(extra, "_pages");
            Assert.Equal(5, pages.Length);
            foreach (var page in pages)
                Assert.True(IsDoubleBuffered(page), "Expected ExtraForm page panel to be double-buffered.");

            Panel[] fansPanels =
            {
                GetPrivateField<Panel>(fans, "_pnlCpu"),
                GetPrivateField<Panel>(fans, "_pnlGpu"),
                GetPrivateField<Panel>(fans, "_pnlPawn"),
                GetPrivateField<Panel>(fans, "_vertDivider")
            };
            foreach (var panel in fansPanels)
                Assert.True(IsDoubleBuffered(panel), "Expected FansPowerForm container panel to be double-buffered.");
        });
    }

    [Fact]
    public async Task NHelperEngine_SaveAndApplyCurvesAsync_ActivateCustom_RaisesStateChangedOnce()
    {
        const string cpuKey = "CpuCurve_Balanced";
        const string gpuKey = "GpuCurve_Balanced";
        using var regGuard = new RegistryValueGuard(cpuKey, gpuKey, NHelperEngine.FanModeKey);
        using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);

        int stateChangedCount = 0;
        engine.StateChanged += () => stateChangedCount++;

        var curve = new List<FanPoint> { new(30, 30), new(65, 65), new(100, 100) };
        await engine.SaveAndApplyCurvesAsync(PowerProfile.Balanced, curve, curve, activateCustom: true);

        Assert.Equal(AppFanMode.Custom, engine.CurrentFanMode);
        Assert.Equal(1, stateChangedCount);

        stateChangedCount = 0;
        await engine.SaveAndApplyCurvesAsync(PowerProfile.Balanced, curve, curve, activateCustom: false);
        Assert.Equal(1, stateChangedCount);
    }

    [Fact]
    public void NHelperEngine_UsbFloorNormalizationAndRefreshOverlay_AvoidSpuriousStateChanged()
    {
        using var regGuard = new RegistryValueGuard(TelemetryOverlayForm.VisibleSettingKey);
        using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);

        Assert.Equal(10, NHelperEngine.NormalizeUsbChargingFloor(0));
        Assert.Equal(10, NHelperEngine.NormalizeUsbChargingFloor(10));
        Assert.Equal(10, NHelperEngine.NormalizeUsbChargingFloor(15));
        Assert.Equal(20, NHelperEngine.NormalizeUsbChargingFloor(20));
        Assert.Equal(30, NHelperEngine.NormalizeUsbChargingFloor(30));
        Assert.Equal(30, NHelperEngine.NormalizeUsbChargingFloor(50));

        int stateChanged = 0;
        var overlayEvents = new List<bool>();
        int refreshEvents = 0;
        engine.StateChanged += () => stateChanged++;
        engine.ToggleOverlayRequested += v => overlayEvents.Add(v);
        engine.RefreshOverlayRequested += () => refreshEvents++;

        // No-op when USB charging state does not change
        Assert.True(engine.SetUsbCharging(engine.UsbChargingEnabled, engine.UsbChargingFloor));
        Assert.Equal(0, stateChanged);

        // Fires once when changing state
        Assert.True(engine.SetUsbCharging(!engine.UsbChargingEnabled, 30));
        Assert.Equal(30, engine.UsbChargingFloor);
        Assert.Equal(1, stateChanged);

        // RefreshOverlay does nothing while OverlayEnabled is false
        stateChanged = 0;
        overlayEvents.Clear();
        refreshEvents = 0;
        engine.RefreshOverlay();
        Assert.Empty(overlayEvents);
        Assert.Equal(0, refreshEvents);
        Assert.Equal(0, stateChanged);

        // RefreshOverlay requests live in-place refresh without toggling or raising StateChanged
        engine.SetOverlayEnabled(true);
        stateChanged = 0;
        overlayEvents.Clear();
        refreshEvents = 0;
        engine.RefreshOverlay();
        Assert.Empty(overlayEvents);
        Assert.Equal(1, refreshEvents);
        Assert.Equal(0, stateChanged);
    }

    [Fact]
    public void ExtraForm_UsbCharging_RapidToggleAndFloorChange_CoalescesAndKeepsControlsEnabled()
    {
        RunOnSta(() =>
        {
            using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
            using var extra = new ExtraForm(engine, () => { });

            var tgl = GetPrivateField<NToggle>(extra, "_tglUsbCharge");
            var cmb = GetPrivateField<NComboBox>(extra, "_cmbUsbFloor");
            Assert.True(tgl.Enabled);
            Assert.True(cmb.Enabled);

            using var write1Started = new ManualResetEventSlim();
            using var allowWrite1Finish = new ManualResetEventSlim();
            var gate = new object();
            var writes = new List<(bool Enabled, int Floor)>();
            int activeWrites = 0;
            int maxConcurrency = 0;

            extra.UsbChargingWriterOverride = (enabled, floor) =>
            {
                int current = Interlocked.Increment(ref activeWrites);
                int writeIndex;
                lock (gate)
                {
                    if (current > maxConcurrency) maxConcurrency = current;
                    writes.Add((enabled, floor));
                    writeIndex = writes.Count;
                }

                try
                {
                    if (writeIndex == 1)
                    {
                        write1Started.Set();
                        Assert.True(allowWrite1Finish.Wait(TimeSpan.FromSeconds(5)));
                    }
                    return true;
                }
                finally
                {
                    Interlocked.Decrement(ref activeWrites);
                }
            };

            var firstTask = extra.ApplyUsbChargingCoreAsync(false, 20);
            Assert.True(write1Started.Wait(TimeSpan.FromSeconds(5)));

            // Controls must never be disabled while a write is in flight.
            Assert.True(tgl.Enabled);
            Assert.True(cmb.Enabled);

            // Intermediate value (false, 10) is superseded by (false, 30) while write #1 is blocked.
            var secondTask = extra.ApplyUsbChargingCoreAsync(false, 10);
            var thirdTask = extra.ApplyUsbChargingCoreAsync(false, 30);
            Assert.True(secondTask.IsCompleted);
            Assert.True(thirdTask.IsCompleted);
            Assert.True(tgl.Enabled);
            Assert.True(cmb.Enabled);

            allowWrite1Finish.Set();
            PumpUntilCompleted(firstTask);

            Assert.Equal(1, maxConcurrency);
            Assert.Equal(new[] { (false, 20), (false, 30) }, writes);
            Assert.True(tgl.Enabled);
            Assert.True(cmb.Enabled);

            extra.SyncUsbChargingControlsFromEngine();
            Assert.True(tgl.Enabled);
            Assert.True(cmb.Enabled);
        });
    }

    [Fact]
    public void ExtraForm_UsbCharging_LastWriteFails_RollsBackControlsUnderSuppressUi()
    {
        RunOnSta(() =>
        {
            using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
            using var extra = new ExtraForm(engine, () => { });

            var tgl = GetPrivateField<NToggle>(extra, "_tglUsbCharge");
            var cmb = GetPrivateField<NComboBox>(extra, "_cmbUsbFloor");
            var suppressField = typeof(ExtraForm).GetField("_suppressUi", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(suppressField);

            // Engine starts at Enabled=true, Floor=20 (index 1). Move UI controls to mismatched state without firing writes yet.
            suppressField!.SetValue(extra, true);
            try
            {
                tgl.Checked = false;
                cmb.SelectedIndex = 0; // 10%
            }
            finally
            {
                suppressField.SetValue(extra, false);
            }

            int writeCount = 0;
            extra.UsbChargingWriterOverride = (_, _) =>
            {
                Interlocked.Increment(ref writeCount);
                return false;
            };

            var task = extra.ApplyUsbChargingCoreAsync(false, 10);
            PumpUntilCompleted(task);

            // Rolled back to engine state (true, 20 -> index 1) without triggering a second write.
            Assert.Equal(1, writeCount);
            Assert.True(tgl.Checked);
            Assert.Equal(1, cmb.SelectedIndex);
            Assert.True(tgl.Enabled);
            Assert.True(cmb.Enabled);
        });
    }

    [Fact]
    public void ExtraForm_UsbCharging_SupersededFailure_DoesNotRollBackControls()
    {
        RunOnSta(() =>
        {
            using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
            using var extra = new ExtraForm(engine, () => { });

            var tgl = GetPrivateField<NToggle>(extra, "_tglUsbCharge");
            var cmb = GetPrivateField<NComboBox>(extra, "_cmbUsbFloor");
            var suppressField = typeof(ExtraForm).GetField("_suppressUi", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(suppressField);

            // Engine stays at Enabled=true, Floor=20 (index 1); UI reflects user's latest choice (false, 30% -> index 2).
            suppressField!.SetValue(extra, true);
            try
            {
                tgl.Checked = false;
                cmb.SelectedIndex = 2; // 30%
            }
            finally
            {
                suppressField.SetValue(extra, false);
            }

            using var write1Started = new ManualResetEventSlim();
            using var allowWrite1Finish = new ManualResetEventSlim();
            var writes = new List<(bool Enabled, int Floor)>();
            var gate = new object();

            extra.UsbChargingWriterOverride = (enabled, floor) =>
            {
                int index;
                lock (gate)
                {
                    writes.Add((enabled, floor));
                    index = writes.Count;
                }

                if (index == 1)
                {
                    write1Started.Set();
                    Assert.True(allowWrite1Finish.Wait(TimeSpan.FromSeconds(5)));
                    return false;
                }

                return true;
            };

            var firstTask = extra.ApplyUsbChargingCoreAsync(false, 20);
            Assert.True(write1Started.Wait(TimeSpan.FromSeconds(5)));

            var secondTask = extra.ApplyUsbChargingCoreAsync(false, 30);
            Assert.True(secondTask.IsCompleted);

            allowWrite1Finish.Set();
            PumpUntilCompleted(firstTask);

            Assert.Equal(new[] { (false, 20), (false, 30) }, writes);
            Assert.False(tgl.Checked);
            Assert.Equal(2, cmb.SelectedIndex);
        });
    }

    [Fact]
    public void MainPopupForm_BatteryLimit80Unsupported_GatesToggleAndCardCleanly()
    {
        RunOnSta(() =>
        {
            using var engine = NHelperEngine.CreateUninitializedForTest(hasNvidiaGpu: false);
            Assert.False(engine.BatteryLimit80Supported);
            Assert.False(engine.CalibrationSupported);

            using var popup = new MainPopupForm(engine, () => { }, () => { }, () => { }, () => false);
            popup.ShowInTaskbar = false;
            popup.StartPosition = FormStartPosition.Manual;
            popup.Location = new Point(-32000, -32000);
            popup.Show();
            var secBattery = GetPrivateField<Panel>(popup, "_secBattery");
            var batteryCard = GetPrivateField<Panel>(popup, "_batteryCard");
            var lblBatLimit = GetPrivateField<Label>(popup, "_lblBatLimit");
            var tglBat80 = GetPrivateField<NToggle>(popup, "_tglBat80");
            var btnCalibrate = GetPrivateField<NTileButton>(popup, "_btnCalibrate");

            // Neither 80% limit nor calibration supported -> card hidden, toggle/calibrate hidden & disabled, header kept
            Assert.False(batteryCard.Visible);
            Assert.False(lblBatLimit.Visible);
            Assert.False(tglBat80.Visible);
            Assert.False(tglBat80.Enabled);
            Assert.False(btnCalibrate.Visible);
            Assert.False(btnCalibrate.Enabled);
            int collapsedHeight = secBattery.Height;

            // Calibration only -> card shown, 80% toggle still hidden/disabled, calibrate button expanded cleanly inside card
            engine.ProbeSecondaryInitialHardwareStateForTestAsync(
                new NHelperEngine.SecondaryHardwareProbeDeps(
                    GetBatteryHealthControlStatus: () => BatteryCalibrationManager.ParseBatteryHealthStatus(
                        new byte[] { 0, 0 }, (byte)0x02, new byte[] { 0, 0, 0, 0, 0 })))
                .GetAwaiter().GetResult();
            popup.RefreshFromEngine();

            Assert.True(batteryCard.Visible);
            Assert.False(lblBatLimit.Visible);
            Assert.False(tglBat80.Visible);
            Assert.False(tglBat80.Enabled);
            Assert.True(btnCalibrate.Visible);
            Assert.True(btnCalibrate.Enabled);
            Assert.True(secBattery.Height > collapsedHeight);
            Assert.True(btnCalibrate.Right <= batteryCard.ClientSize.Width);

            // Both 80% limit and calibration supported -> both visible and non-overlapping
            engine.ProbeSecondaryInitialHardwareStateForTestAsync(
                new NHelperEngine.SecondaryHardwareProbeDeps(
                    GetBatteryHealthControlStatus: () => BatteryCalibrationManager.ParseBatteryHealthStatus(
                        new byte[] { 0, 0 }, (byte)0x03, new byte[] { 1, 0, 0, 0, 0 })))
                .GetAwaiter().GetResult();
            popup.RefreshFromEngine();

            Assert.True(batteryCard.Visible);
            Assert.True(lblBatLimit.Visible);
            Assert.True(tglBat80.Visible);
            Assert.True(tglBat80.Enabled);
            Assert.True(btnCalibrate.Visible);
            Assert.True(btnCalibrate.Enabled);
            Assert.True(tglBat80.Right <= btnCalibrate.Left);
        });
    }

    [Fact]
    public void MainPopupForm_ComputeAnchoredTop_PinsBottomOnExpandCollapseAndClampsAtTop()
    {
        var wa = new Rectangle(0, 0, 1920, 1140);
        const int margin = 12;

        // 1) Expansion (+58px): bottom stays pinned at wa.Bottom - margin.
        int prevHeight = 600;
        int initialTop = wa.Bottom - prevHeight - margin;
        int expandedHeight = prevHeight + 58;
        int expandedTop = MainPopupForm.ComputeAnchoredTop(initialTop, prevHeight, expandedHeight, wa, margin);
        Assert.Equal(initialTop - 58, expandedTop);
        Assert.Equal(wa.Bottom - margin, expandedTop + expandedHeight);

        // 2) Collapse (-45px): bottom stays pinned at wa.Bottom - margin.
        int collapsedHeight = expandedHeight - 45;
        int collapsedTop = MainPopupForm.ComputeAnchoredTop(expandedTop, expandedHeight, collapsedHeight, wa, margin);
        Assert.Equal(expandedTop + 45, collapsedTop);
        Assert.Equal(wa.Bottom - margin, collapsedTop + collapsedHeight);

        // 3) Tall-window top clamping: never rises above wa.Top + margin (including non-zero wa.Top).
        var shortWa = new Rectangle(0, 48, 1920, 680);
        int oversizedTop = MainPopupForm.ComputeAnchoredTop(currentTop: 72, prevHeight: 620, newHeight: 710, shortWa, margin);
        Assert.Equal(shortWa.Top + margin, oversizedTop);

        int topClampedFit = MainPopupForm.ComputeAnchoredTop(currentTop: 70, prevHeight: 600, newHeight: 650, shortWa, margin);
        Assert.Equal(shortWa.Top + margin, topClampedFit);

        // 4) Zero-delta no-op: leaves an in-bounds top unchanged.
        int sameTop = MainPopupForm.ComputeAnchoredTop(collapsedTop, collapsedHeight, collapsedHeight, wa, margin);
        Assert.Equal(collapsedTop, sameTop);
    }

    [Fact]
    public void MainPopupForm_AsyncBatteryCardExpansionViaStateChanged_ShiftsTopUpWithoutOverflowAndKeepsOffscreenParked()
    {
        RunOnSta(() =>
        {
            static void PumpUntil(Func<bool> condition, int timeoutMs = 5000)
            {
                var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                while (!condition() && DateTime.UtcNow < deadline)
                {
                    Application.DoEvents();
                    Thread.Sleep(10);
                }
                Assert.True(condition(), "Timed out waiting for async UI state update.");
            }

            static NHelperEngine.SecondaryHardwareProbeDeps MakeDeps(bool batterySupported) =>
                new(
                    GetLcdOverdrive: () => (Supported: false, On: false),
                    GetKeyboardBacklightState: () => (Brightness: 50, TimeoutSeconds: 30),
                    GetBatteryHealthControlStatus: () => batterySupported
                        ? BatteryCalibrationManager.ParseBatteryHealthStatus(
                            new byte[] { 0, 0 }, (byte)0x03, new byte[] { 1, 0, 0, 0, 0 })
                        : BatteryCalibrationManager.ParseBatteryHealthStatus(
                            new byte[] { 0, 0 }, (byte)0x00, new byte[] { 0, 0, 0, 0, 0 }),
                    IsNvidiaDdsSupported: () => true,
                    ReadDtsCurrentPreset: () => "APO4-Automatic");

            // Part 1: Real visible on-screen popup anchored above the taskbar shifts Top upward when _batteryCard expands.
            using (var engine = NHelperEngine.CreateUninitializedForTest(hasNvidiaGpu: true))
            {
                // Prime baseline secondary state (DDS + DTS active, battery care unsupported) so this test isolates _batteryCard expansion/collapse.
                engine.ProbeSecondaryInitialHardwareStateForTestAsync(MakeDeps(batterySupported: false))
                    .GetAwaiter().GetResult();

                using var popup = new MainPopupForm(engine, () => { }, () => { }, () => { }, () => false);
                var batteryCard = GetPrivateField<Panel>(popup, "_batteryCard");
                var primaryWa = Screen.PrimaryScreen!.WorkingArea;

                popup.ShowInTaskbar = false;
                popup.StartPosition = FormStartPosition.Manual;
                popup.Opacity = 0.0;
                popup.Location = new Point(primaryWa.Left + 40, primaryWa.Top + 40);
                popup.Show();
                try
                {
                    var wa = Screen.FromControl(popup).WorkingArea;
                    int margin = (int)Math.Round(10 * (popup.DeviceDpi > 0 ? popup.DeviceDpi / 96f : 1f));
                    popup.Location = new Point(
                        Math.Max(wa.Left + margin, wa.Right - popup.Width - margin),
                        Math.Max(wa.Top + margin, wa.Bottom - popup.Height - margin));

                    Assert.False(batteryCard.Visible);
                    int initialHeight = popup.Height;
                    int initialTop = popup.Top;
                    int initialBottom = popup.Bottom;

                    var expandTask = Task.Run(async () =>
                    {
                        await engine.ProbeSecondaryInitialHardwareStateForTestAsync(MakeDeps(batterySupported: true));
                        ((IAppProfileHost)engine).NotifyStateChanged();
                    });
                    PumpUntilCompleted(expandTask);
                    PumpUntil(() => batteryCard.Visible);

                    Assert.True(popup.Height > initialHeight);
                    int expectedExpandedTop = MainPopupForm.ComputeAnchoredTop(initialTop, initialHeight, popup.Height, wa, margin);
                    Assert.Equal(expectedExpandedTop, popup.Top);
                    if (initialTop > wa.Top + margin)
                        Assert.True(popup.Top < initialTop);
                    if (popup.Height <= wa.Height - 2 * margin)
                    {
                        Assert.Equal(initialBottom, popup.Bottom);
                        Assert.True(popup.Bottom <= wa.Bottom);
                    }

                    // Collapsing back restores exact bottom anchor and height.
                    var collapseTask = Task.Run(async () =>
                    {
                        await engine.ProbeSecondaryInitialHardwareStateForTestAsync(MakeDeps(batterySupported: false));
                        ((IAppProfileHost)engine).NotifyStateChanged();
                    });
                    PumpUntilCompleted(collapseTask);
                    PumpUntil(() => !batteryCard.Visible);

                    Assert.Equal(initialHeight, popup.Height);
                    Assert.Equal(initialTop, popup.Top);
                    Assert.Equal(initialBottom, popup.Bottom);
                }
                finally
                {
                    popup.Hide();
                }
            }

            // Part 2: Offscreen test forms parked at (-32000, -32000) stay parked and never jump onto the screen.
            using (var engine = NHelperEngine.CreateUninitializedForTest(hasNvidiaGpu: true))
            using (var popup = new MainPopupForm(engine, () => { }, () => { }, () => { }, () => false))
            {
                var batteryCard = GetPrivateField<Panel>(popup, "_batteryCard");
                var offscreen = new Point(-32000, -32000);

                popup.ShowInTaskbar = false;
                popup.StartPosition = FormStartPosition.Manual;
                popup.Location = offscreen;
                popup.Show();
                try
                {
                    Assert.False(batteryCard.Visible);
                    int initialHeight = popup.Height;

                    var expandTask = Task.Run(async () =>
                    {
                        await engine.ProbeSecondaryInitialHardwareStateForTestAsync(MakeDeps(batterySupported: true));
                        ((IAppProfileHost)engine).NotifyStateChanged();
                    });
                    PumpUntilCompleted(expandTask);
                    PumpUntil(() => batteryCard.Visible);

                    Assert.True(popup.Height > initialHeight);
                    Assert.Equal(offscreen, popup.Location);
                }
                finally
                {
                    popup.Hide();
                }
            }
        });
    }

    [Fact]
    public async Task NHelperEngine_SecondaryProbe_RunsFastUsbChargingBeforeSlowDtsAndBatteryHealth()
    {
        using var engine = NHelperEngine.CreateUninitializedForTest(hasNvidiaGpu: true);
        var order = new List<string>();

        await engine.ProbeSecondaryInitialHardwareStateForTestAsync(
            new NHelperEngine.SecondaryHardwareProbeDeps(
                GetLcdOverdrive: () => { order.Add("Overdrive"); return (Supported: true, On: false); },
                GetKeyboardBacklightState: () => { order.Add("Keyboard"); return (Brightness: 50, TimeoutSeconds: 30); },
                GetBatteryHealthControlStatus: () =>
                {
                    order.Add("BatteryControl");
                    return BatteryCalibrationManager.ParseBatteryHealthStatus(
                        new byte[] { 0, 0 }, (byte)0x03, new byte[] { 1, 0, 0, 0, 0 });
                },
                IsNvidiaDdsSupported: () => { order.Add("Dds"); return true; },
                GetUsbCharging: () => { order.Add("UsbCharging"); return new UsbChargingState(true, 30); },
                ReadDtsCurrentPreset: () => { order.Add("Dts"); return "APO4-Automatic"; },
                GetBatteryHealth: () => { order.Add("BatteryHealth"); return null; }));

        int usbIdx = order.IndexOf("UsbCharging");
        int ddsIdx = order.IndexOf("Dds");
        int dtsIdx = order.IndexOf("Dts");
        int batHealthIdx = order.IndexOf("BatteryHealth");

        Assert.True(ddsIdx >= 0 && usbIdx > ddsIdx, $"Expected UsbCharging after Dds: {string.Join(" -> ", order)}");
        Assert.True(dtsIdx > usbIdx, $"Expected UsbCharging before Dts: {string.Join(" -> ", order)}");
        Assert.True(batHealthIdx > usbIdx, $"Expected UsbCharging before BatteryHealth: {string.Join(" -> ", order)}");
        Assert.True(engine.UsbChargingSupported);
        Assert.True(engine.UsbChargingEnabled);
        Assert.Equal(30, engine.UsbChargingFloor);
    }

    [Fact]
    public void MainPopupForm_RefreshAcerServicesStatusAsync_CoalescesOverlappingCallsOnUiThread()
    {
        Loc.SetCaptureOverride(Loc.English);
        try
        {
            RunOnSta(() =>
            {
                int uiThreadId = Environment.CurrentManagedThreadId;
                using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange, previewAcerServices: false);
                using var popup = new MainPopupForm(engine, () => { }, () => { }, () => { }, () => false);
                _ = popup.Handle;
                Assert.True(popup.IsHandleCreated);

                var lblBanner = GetPrivateField<Label>(popup, "_lblAcerBanner");
                int? applyThreadId = null;
                lblBanner.TextChanged += (_, _) => applyThreadId = Environment.CurrentManagedThreadId;

                using var read1Started = new ManualResetEventSlim();
                using var allowRead1Finish = new ManualResetEventSlim();
                var gate = new object();
                int activeReads = 0;
                int maxConcurrency = 0;
                int readCount = 0;

                popup.AcerServicesStateReaderOverride = () =>
                {
                    int current = Interlocked.Increment(ref activeReads);
                    int index;
                    lock (gate)
                    {
                        if (current > maxConcurrency) maxConcurrency = current;
                        readCount++;
                        index = readCount;
                    }

                    try
                    {
                        if (index == 1)
                        {
                            read1Started.Set();
                            Assert.True(allowRead1Finish.Wait(TimeSpan.FromSeconds(5)));
                            return new AcerServiceManager.AcerServiceState(
                                new[]
                                {
                                    new AcerServiceManager.AcerServiceInfo("PSSvc", "PredatorSense", "", "Auto", "Running", false)
                                },
                                false,
                                "",
                                null);
                        }

                        return new AcerServiceManager.AcerServiceState(
                            new[]
                            {
                                new AcerServiceManager.AcerServiceInfo("PSSvc", "PredatorSense", "", "Auto", "Running", false),
                                new AcerServiceManager.AcerServiceInfo("AcerQAAgent", "Quick Access", "", "Auto", "Running", false)
                            },
                            false,
                            "",
                            null);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref activeReads);
                    }
                };

                var t1 = popup.RefreshAcerServicesStatusAsync();
                Assert.True(read1Started.Wait(TimeSpan.FromSeconds(5)));

                // Two overlapping calls while read #1 is blocked coalesce into a single trailing read #2.
                var t2 = popup.RefreshAcerServicesStatusAsync();
                var t3 = popup.RefreshAcerServicesStatusAsync();
                Assert.Same(t1, t2);
                Assert.Same(t1, t3);

                allowRead1Finish.Set();
                PumpUntilCompleted(t1);

                Assert.Equal(1, maxConcurrency);
                Assert.Equal(2, readCount);
                Assert.Equal(uiThreadId, applyThreadId);
                Assert.Contains("PSSvc", lblBanner.Text);
                Assert.Contains("AcerQAAgent", lblBanner.Text);
            });
        }
        finally
        {
            Loc.SetCaptureOverride(null);
        }
    }

    [Fact]
    public void MainPopupForm_RefreshAcerServicesStatusAsync_CancelsPendingIterationOnDispose()
    {
        RunOnSta(() =>
        {
            using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange, previewAcerServices: false);
            var popup = new MainPopupForm(engine, () => { }, () => { }, () => { }, () => false);
            _ = popup.Handle;
            Assert.True(popup.IsHandleCreated);

            using var read1Started = new ManualResetEventSlim();
            using var allowRead1Finish = new ManualResetEventSlim();
            int callCount = 0;

            popup.AcerServicesStateReaderOverride = () =>
            {
                int n = Interlocked.Increment(ref callCount);
                if (n == 1)
                {
                    read1Started.Set();
                    Assert.True(allowRead1Finish.Wait(TimeSpan.FromSeconds(5)));
                }

                return new AcerServiceManager.AcerServiceState(
                    new[]
                    {
                        new AcerServiceManager.AcerServiceInfo("PSSvc", "PredatorSense", "", "Auto", "Running", false)
                    },
                    false,
                    "",
                    null);
            };

            var t1 = popup.RefreshAcerServicesStatusAsync();
            Assert.True(read1Started.Wait(TimeSpan.FromSeconds(5)));

            // Queue a pending 2nd iteration, then dispose before releasing read #1.
            var t2 = popup.RefreshAcerServicesStatusAsync();
            Assert.Same(t1, t2);

            popup.Dispose();
            allowRead1Finish.Set();
            PumpUntilCompleted(t1);

            Assert.Equal(1, Volatile.Read(ref callCount));
            Assert.True(t1.IsCompletedSuccessfully);

            // Subsequent calls on disposed form return immediately without reading.
            var afterDispose = popup.RefreshAcerServicesStatusAsync();
            Assert.True(afterDispose.IsCompletedSuccessfully);
            Assert.Equal(1, Volatile.Read(ref callCount));
        });
    }

    [Theory]
    [InlineData(ThemePreference.Dark)]
    [InlineData(ThemePreference.Light)]
    public void WarningStatusLabels_MeetWcagAaContrast45_InDarkAndLightThemes(ThemePreference theme)
    {
        NTheme.SetCaptureOverride(theme);
        Loc.SetCaptureOverride(Loc.English);
        try
        {
            RunOnSta(() =>
            {
                // 1) ExtraForm._lblAcerStatus warning contrast on load, after ApplyTheme, and tag reset on !res.Success
                using (var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange, PreviewAcerServicesMode.Running))
                using (var extra = new ExtraForm(engine, () => { }))
                {
                    var lblAcerStatus = GetPrivateField<Label>(extra, "_lblAcerStatus");

                    Assert.Equal("status-warning", lblAcerStatus.Tag);
                    Assert.Equal(NTheme.WarningOnSurface(NTheme.Current), lblAcerStatus.ForeColor);
                    Assert.True(NTheme.GetContrastRatio(lblAcerStatus.ForeColor, NTheme.Current.Surface) >= 4.5);

                    extra.ApplyTheme();
                    Assert.Equal(NTheme.WarningOnSurface(NTheme.Current), lblAcerStatus.ForeColor);
                    Assert.True(NTheme.GetContrastRatio(lblAcerStatus.ForeColor, NTheme.Current.Surface) >= 4.5);

                    // Non-success operation result must clear stale "status-warning" tag and stay TextSecondary across ApplyTheme.
                    var failTask = extra.HandleAcerServicesActionAsync(
                        () => Task.FromResult(new AcerServiceManager.AcerServiceOperationResult(false, "Access denied.", 0)),
                        "AcerStop");
                    PumpUntilCompleted(failTask);

                    Assert.Equal("Access denied.", lblAcerStatus.Text);
                    Assert.Null(lblAcerStatus.Tag);
                    Assert.Equal(NTheme.Current.TextSecondary, lblAcerStatus.ForeColor);

                    extra.ApplyTheme();
                    Assert.Equal(NTheme.Current.TextSecondary, lblAcerStatus.ForeColor);
                }

                // 2) FansPowerForm._lblFansLockedHint warning contrast on LoadStateFromEngine and after ApplyTheme
                using (var quietEngine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange))
                {
                    quietEngine.SetPowerModeAsync(PowerProfile.Quiet, showOsd: false).GetAwaiter().GetResult();
                    using var fans = new FansPowerForm(quietEngine);
                    var lblHint = GetPrivateField<Label>(fans, "_lblFansLockedHint");

                    Assert.Equal(NTheme.WarningOnSurface(NTheme.Current), lblHint.ForeColor);
                    Assert.True(NTheme.GetContrastRatio(lblHint.ForeColor, NTheme.Current.Surface) >= 4.5);

                    fans.ApplyTheme();
                    Assert.Equal(NTheme.WarningOnSurface(NTheme.Current), lblHint.ForeColor);
                    Assert.True(NTheme.GetContrastRatio(lblHint.ForeColor, NTheme.Current.Surface) >= 4.5);
                }
            });
        }
        finally
        {
            NTheme.SetCaptureOverride(null);
            Loc.SetCaptureOverride(null);
        }
    }

    [Theory]
    [InlineData(ThemePreference.Dark)]
    [InlineData(ThemePreference.Light)]
    public void ExtraForm_AcerServicesButtons_InvertAccentAndEnabledState_AndSurviveThemeSwitch(ThemePreference theme)
    {
        NTheme.SetCaptureOverride(theme);
        NTheme.SetAccentCaptureOverride(AccentPreset.NitroOrange);
        try
        {
            RunOnSta(() =>
            {
                static void AssertPrimaryAccent(NTileButton button)
                {
                    Assert.True(button.Enabled);
                    Assert.True(button.AccentFilled);
                    Assert.False(button.Secondary);
                    var colors = NTileButton.ResolvePaintColors(
                        NTheme.Current, button.ActiveColor, button.Enabled,
                        button.AccentFilled, button.Active, button.Secondary, hovered: false, pressed: false);
                    Assert.Equal(NTheme.Current.Accent, colors.Fill);
                }

                static void AssertDisabledSecondary(NTileButton button)
                {
                    Assert.False(button.Enabled);
                    Assert.False(button.AccentFilled);
                    Assert.True(button.Secondary);
                    var colors = NTileButton.ResolvePaintColors(
                        NTheme.Current, button.ActiveColor, button.Enabled,
                        button.AccentFilled, button.Active, button.Secondary, hovered: false, pressed: false);
                    Assert.Equal(NTheme.Current.TextMuted, colors.Foreground);
                    Assert.NotEqual(NTheme.Current.Accent, colors.Fill);
                }

                var oppositeTheme = theme == ThemePreference.Dark ? ThemePreference.Light : ThemePreference.Dark;

                // 1) Running Acer services: Stop is enabled primary accent, Start is disabled grey/secondary.
                using (var engineRunning = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange, PreviewAcerServicesMode.Running))
                using (var extra = new ExtraForm(engineRunning, () => { }))
                {
                    var btnStop = GetPrivateField<NTileButton>(extra, "_btnAcerStop");
                    var btnStart = GetPrivateField<NTileButton>(extra, "_btnAcerStart");

                    AssertPrimaryAccent(btnStop);
                    AssertDisabledSecondary(btnStart);

                    NTheme.SetCaptureOverride(oppositeTheme);
                    NTheme.SetAccentCaptureOverride(AccentPreset.PredatorBlue);
                    extra.ApplyTheme();
                    AssertPrimaryAccent(btnStop);
                    AssertDisabledSecondary(btnStart);

                    NTheme.SetCaptureOverride(theme);
                    NTheme.SetAccentCaptureOverride(AccentPreset.NitroOrange);
                }

                // 2) Installed & disabled/stopped Acer services: Stop is disabled grey/secondary, Start is enabled primary accent.
                using (var engineDisabled = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange, PreviewAcerServicesMode.Disabled))
                using (var extra = new ExtraForm(engineDisabled, () => { }))
                {
                    var btnStop = GetPrivateField<NTileButton>(extra, "_btnAcerStop");
                    var btnStart = GetPrivateField<NTileButton>(extra, "_btnAcerStart");

                    AssertDisabledSecondary(btnStop);
                    AssertPrimaryAccent(btnStart);

                    NTheme.SetCaptureOverride(oppositeTheme);
                    NTheme.SetAccentCaptureOverride(AccentPreset.Emerald);
                    extra.ApplyTheme();
                    AssertDisabledSecondary(btnStop);
                    AssertPrimaryAccent(btnStart);

                    NTheme.SetCaptureOverride(theme);
                    NTheme.SetAccentCaptureOverride(AccentPreset.NitroOrange);
                }

                // 3) No Acer services installed: both buttons disabled & secondary/grey.
                using (var engineNone = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange, PreviewAcerServicesMode.None))
                using (var extra = new ExtraForm(engineNone, () => { }))
                {
                    var btnStop = GetPrivateField<NTileButton>(extra, "_btnAcerStop");
                    var btnStart = GetPrivateField<NTileButton>(extra, "_btnAcerStart");

                    AssertDisabledSecondary(btnStop);
                    AssertDisabledSecondary(btnStart);

                    extra.ApplyTheme();
                    AssertDisabledSecondary(btnStop);
                    AssertDisabledSecondary(btnStart);
                }
            });
        }
        finally
        {
            NTheme.SetCaptureOverride(null);
            NTheme.SetAccentCaptureOverride(null);
        }
    }

    [Fact]
    public void MainPopupForm_ComputeFadeOpacity_EaseOutCurvesAndClamps()
    {
        Assert.Equal(0.0, MainPopupForm.ComputeFadeOpacity(0.0, MainPopupForm.FadeDurationMs), 6);
        Assert.Equal(0.0, MainPopupForm.ComputeFadeOpacity(-25.0, MainPopupForm.FadeDurationMs), 6);

        double half = MainPopupForm.ComputeFadeOpacity(MainPopupForm.FadeDurationMs * 0.5, MainPopupForm.FadeDurationMs);
        Assert.Equal(0.75, half, 6);
        Assert.True(half > 0.5); // quadratic ease-out exceeds linear midpoint

        Assert.Equal(1.0, MainPopupForm.ComputeFadeOpacity(MainPopupForm.FadeDurationMs, MainPopupForm.FadeDurationMs), 6);
        Assert.Equal(1.0, MainPopupForm.ComputeFadeOpacity(MainPopupForm.FadeDurationMs * 2.0, MainPopupForm.FadeDurationMs), 6);
        Assert.Equal(1.0, MainPopupForm.ComputeFadeOpacity(10.0, 0.0), 6);
        Assert.Equal(1.0, MainPopupForm.ComputeFadeOpacity(10.0, -5.0), 6);
    }

    [Fact]
    public void MainPopupForm_PrepareAndCancelFadeIn_RespectsSettingAndPreviewMode()
    {
        using var regGuard = new RegistryValueGuard(NTheme.PopupFadeInKey);
        bool registryWritable = SettingsManager.TrySave(NTheme.PopupFadeInKey, 0);

        RunOnSta(() =>
        {
            using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);

            // 1) Disabled by default (0): stays at Opacity = 1.0 even when preview bypass is enabled.
            using (var popup = new MainPopupForm(engine, () => { }, () => { }, () => { }, () => false))
            {
                popup.BypassPreviewModeForFadeTests = true;
                popup.PrepareForFadeInIfEnabled(enabledOverride: false);
                Assert.False(popup.IsFadeArmed);
                Assert.False(popup.IsFadeTimerRunning);
                Assert.Equal(1.0, popup.Opacity, 6);

                if (registryWritable)
                {
                    popup.PrepareForFadeInIfEnabled();
                    Assert.False(popup.IsFadeArmed);
                    Assert.False(popup.IsFadeTimerRunning);
                    Assert.Equal(1.0, popup.Opacity, 6);
                }
            }

            // 2) Enabled while previewMode is active (no test bypass): must bypass fade for --capture / tests.
            if (registryWritable)
                Assert.True(SettingsManager.TrySave(NTheme.PopupFadeInKey, 1));
            using (var popup = new MainPopupForm(engine, () => { }, () => { }, () => { }, () => false))
            {
                popup.PrepareForFadeInIfEnabled(enabledOverride: true);
                Assert.False(popup.IsFadeArmed);
                Assert.False(popup.IsFadeTimerRunning);
                Assert.Equal(1.0, popup.Opacity, 6);

                if (registryWritable)
                {
                    popup.PrepareForFadeInIfEnabled();
                    Assert.False(popup.IsFadeArmed);
                    Assert.False(popup.IsFadeTimerRunning);
                    Assert.Equal(1.0, popup.Opacity, 6);
                }
            }

            // 3) Enabled with non-preview fade behavior: arms at Opacity = 0.0, starts timer on show, and resets on cancel.
            using (var popup = new MainPopupForm(engine, () => { }, () => { }, () => { }, () => false))
            {
                popup.BypassPreviewModeForFadeTests = true;
                popup.StartPosition = FormStartPosition.Manual;
                popup.Location = new Point(-32000, -32000);
                if (registryWritable)
                    popup.PrepareForFadeInIfEnabled();
                else
                    popup.PrepareForFadeInIfEnabled(enabledOverride: true);

                Assert.True(popup.IsFadeArmed);
                Assert.Equal(0.0, popup.Opacity, 6);

                popup.Show();
                Assert.True(popup.IsFadeTimerRunning);

                popup.CancelFadeInAndResetOpacity();
                Assert.False(popup.IsFadeArmed);
                Assert.False(popup.IsFadeTimerRunning);
                Assert.Equal(1.0, popup.Opacity, 6);
                popup.Hide();
            }
        });
    }

    [Fact]
    public void ExtraForm_PopupFadeInControl_FitsLookTabWithoutOverlapAndPersists()
    {
        using var regGuard = new RegistryValueGuard(NTheme.PopupFadeInKey);
        bool registryWritable = SettingsManager.TrySave(NTheme.PopupFadeInKey, 1);

        RunOnSta(() =>
        {
            using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
            using var extra = new ExtraForm(engine, () => { });

            var pages = GetPrivateField<Panel[]>(extra, "_pages");
            var lookPage = pages[4];
            var lblAutoHide = GetPrivateField<Label>(extra, "_lblAutoHide");
            var tglAutoHide = GetPrivateField<NToggle>(extra, "_tglAutoHide");
            var lblFadeIn = GetPrivateField<Label>(extra, "_lblPopupFadeIn");
            var tglFadeIn = GetPrivateField<NToggle>(extra, "_tglPopupFadeIn");
            var hdrBackup = GetPrivateField<NSectionHeader>(extra, "_hdrBackup");
            var btnCheckUpdates = GetPrivateField<NTileButton>(extra, "_btnCheckUpdates");

            Assert.Same(lookPage, lblFadeIn.Parent);
            Assert.Same(lookPage, tglFadeIn.Parent);
            Assert.False(string.IsNullOrWhiteSpace(lblFadeIn.Text));
            Assert.Equal(Loc.Get("NH_PopupFadeInLabel"), lblFadeIn.Text);
            Assert.True(lblFadeIn.Top >= lblAutoHide.Bottom);
            Assert.True(tglFadeIn.Top >= tglAutoHide.Bottom);
            Assert.True(lblFadeIn.Bottom <= hdrBackup.Top);
            Assert.True(tglFadeIn.Bottom <= hdrBackup.Top);
            Assert.True(btnCheckUpdates.Bottom <= lookPage.Height);

            var onClick = typeof(NToggle).GetMethod("OnClick", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(onClick);
            void ClickToggle(NToggle toggle) => onClick!.Invoke(toggle, new object[] { EventArgs.Empty });

            if (registryWritable)
            {
                Assert.True(tglFadeIn.Checked);
                ClickToggle(tglFadeIn);
                Assert.False(tglFadeIn.Checked);
                Assert.Equal(0, SettingsManager.Get(NTheme.PopupFadeInKey, -1));
                ClickToggle(tglFadeIn);
                Assert.True(tglFadeIn.Checked);
                Assert.Equal(1, SettingsManager.Get(NTheme.PopupFadeInKey, -1));
            }
            else
            {
                bool initial = tglFadeIn.Checked;
                ClickToggle(tglFadeIn);
                Assert.Equal(!initial, tglFadeIn.Checked);
                ClickToggle(tglFadeIn);
                Assert.Equal(initial, tglFadeIn.Checked);
            }
        });
    }

    [Fact]
    public void FansPowerForm_StatusLabelsWrapWithoutClipping_AndAmdSmuPartialAndRussianLocalizationWork()
    {
        Loc.SetCaptureOverride(Loc.Russian);
        NTheme.SetCaptureOverride(ThemePreference.Dark);
        NTheme.SetAccentCaptureOverride(AccentPreset.NitroOrange);
        try
        {
            // 1) Russian AMD SMU status localization + parity with EN
            var limits = new AmdSmuLimits(45, 50, 60, 90);
            var fullOk = AmdRyzenSmuManager.FinalizeLimitWrites(limits, true, true, true, true, false, () => { });
            Assert.True(fullOk.Ok);
            Assert.False(fullOk.PartialSuccess);
            Assert.Contains("Применено:", fullOk.Message);

            var partial = AmdRyzenSmuManager.FinalizeLimitWrites(limits, true, true, false, false, false, () => { });
            Assert.True(partial.Ok);
            Assert.True(partial.PartialSuccess);
            Assert.Contains("Частично применено (2/4):", partial.Message);

            var rejected = AmdRyzenSmuManager.FinalizeLimitWrites(limits, false, false, false, false, false, () => { });
            Assert.False(rejected.Ok);
            Assert.Contains("Прошивка SMU отклонила", rejected.Message);

            Assert.False(string.IsNullOrWhiteSpace(Loc.Get("NH_SmuMgmtOff")));
            Assert.False(string.IsNullOrWhiteSpace(Loc.Get("NH_SmuNoCustomSaved")));
            Assert.False(string.IsNullOrWhiteSpace(Loc.Get("NH_SmuMailboxNoAnswer")));

            RunOnSta(() =>
            {
                var prevCtx = SynchronizationContext.Current;
                var wfCtx = new WindowsFormsSynchronizationContext();
                SynchronizationContext.SetSynchronizationContext(wfCtx);
                try
                {
                    using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
                    var actions = new FansPowerForm.CpuPowerActions(
                        GetEppSnapshot: () => new CpuPowerManager.EppSnapshot(50, 50, false, "test", null),
                        GetBoostModeSnapshot: () => new CpuPowerManager.BoostModeSnapshot(
                            Array.Empty<CpuPowerManager.BoostModeOption>(), 2, 2, false, "test", null),
                        ApplyEppAsync: v => Task.FromResult(new CpuPowerManager.EppApplyResult(true, "OK", v)),
                        ApplyBoostModeAsync: v => Task.FromResult(new CpuPowerManager.BoostApplyResult(true, "OK", v)),
                        ApplyAmdSmuAsync: (_, _, l, _) => Task.FromResult(
                            AmdRyzenSmuManager.FinalizeLimitWrites(l, true, true, false, false, false, () => { })),
                        ApplyIntelCapAsync: (_, _, _) => Task.FromResult(new CpuPowerCap.Result(true, "OK")),
                        SkipPreviewPowerShortCircuit: true);

                    using var fans = new FansPowerForm(engine, actions);
                    _ = fans.Handle;
                    PumpUntilCompleted(fans.RefreshWindowsPowerStateAsync());

                    var pnlCpu = GetPrivateField<Panel>(fans, "_pnlCpu");
                    var btnApplyCpu = GetPrivateField<NTileButton>(fans, "_btnApplyCpu");
                    var lblCpuFeedback = GetPrivateField<Label>(fans, "_lblCpuFeedback");
                    var pnlGpu = GetPrivateField<Panel>(fans, "_pnlGpu");
                    var btnApplyGpu = GetPrivateField<NTileButton>(fans, "_btnApplyGpu");
                    var lblGpuFeedback = GetPrivateField<Label>(fans, "_lblGpuFeedback");

                    // 2) Status labels sit cleanly below Apply buttons and inside panel bounds without clipping long multi-line messages.
                    Assert.True(lblCpuFeedback.Top >= btnApplyCpu.Bottom);
                    Assert.True(lblCpuFeedback.Bottom <= pnlCpu.Height);
                    Assert.True(lblGpuFeedback.Top >= btnApplyGpu.Bottom);
                    Assert.True(lblGpuFeedback.Bottom <= pnlGpu.Height);

                    const string longCpuMsg = "SMU: Почтовый ящик MP1 SMU не ответил на GetSmuVersion (0x02); запись отменена · EPP 50% · Буст Агрессивный (2)";
                    var measuredCpu = TextRenderer.MeasureText(
                        longCpuMsg,
                        lblCpuFeedback.Font,
                        new Size(lblCpuFeedback.Width, int.MaxValue),
                        TextFormatFlags.WordBreak);
                    Assert.True(
                        lblCpuFeedback.Height >= measuredCpu.Height,
                        $"Expected CPU feedback height ({lblCpuFeedback.Height}) >= measured wrapped height ({measuredCpu.Height}).");

                    const string longGpuMsg = "NVIDIA RTX 4060 Laptop GPU: смещение ядра +150 MHz, память +500 MHz, целевая температура 84 °C, потолок 2400 MHz";
                    var measuredGpu = TextRenderer.MeasureText(
                        longGpuMsg,
                        lblGpuFeedback.Font,
                        new Size(lblGpuFeedback.Width, int.MaxValue),
                        TextFormatFlags.WordBreak);
                    Assert.True(
                        lblGpuFeedback.Height >= measuredGpu.Height,
                        $"Expected GPU feedback height ({lblGpuFeedback.Height}) >= measured wrapped height ({measuredGpu.Height}).");

                    // 3) PartialSuccess displays localized partial text and accent styling distinct from Success & Warning.
                    PumpUntilCompleted(fans.ApplyCpuSettingsAsync());
                    Assert.Contains("Частично применено (2/4):", lblCpuFeedback.Text);
                    Assert.NotEqual(NTheme.Current.Success, lblCpuFeedback.ForeColor);
                    Assert.NotEqual(NTheme.Current.Warning, lblCpuFeedback.ForeColor);
                    Assert.Equal(NTheme.EnsureContrast(NTheme.Current.Accent, NTheme.Current.Surface, 4.5), lblCpuFeedback.ForeColor);
                }
                finally
                {
                    SynchronizationContext.SetSynchronizationContext(prevCtx);
                    wfCtx.Dispose();
                }
            });
        }
        finally
        {
            NTheme.SetAccentCaptureOverride(null);
            NTheme.SetCaptureOverride(null);
            Loc.SetCaptureOverride(null);
        }
    }

    [Fact]
    public void MainPopupForm_ExpandsCleanlyWhenGpuMuxAndDtsBecomeSupportedAfterProbe()
    {
        RunOnSta(() =>
        {
            static void PumpUntil(Func<bool> condition, int timeoutMs = 5000)
            {
                var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                while (!condition() && DateTime.UtcNow < deadline)
                {
                    Application.DoEvents();
                    Thread.Sleep(10);
                }
                Assert.True(condition(), "Timed out waiting for async UI state update.");
            }

            static void AssertVisibleSectionsStackedWithoutOverlapOrClipping(MainPopupForm popup)
            {
                var header = GetPrivateField<Panel>(popup, "_headerPanel");
                Panel[] orderedSections =
                {
                    GetPrivateField<Panel>(popup, "_secPerf"),
                    GetPrivateField<Panel>(popup, "_secGpu"),
                    GetPrivateField<Panel>(popup, "_secScreen"),
                    GetPrivateField<Panel>(popup, "_secKbdAudio"),
                    GetPrivateField<Panel>(popup, "_secBattery"),
                    GetPrivateField<Panel>(popup, "_secFooter")
                };

                int prevBottom = header.Bottom;
                foreach (var sec in orderedSections)
                {
                    if (!sec.Visible) continue;
                    Assert.True(sec.Top >= prevBottom, $"Section overlaps previous section (top={sec.Top}, prevBottom={prevBottom}).");
                    Assert.True(sec.Bottom <= popup.ClientSize.Height, $"Section clipped at bottom (bottom={sec.Bottom}, clientH={popup.ClientSize.Height}).");
                    prevBottom = sec.Bottom;
                }
            }

            static void AssertGeometryEventsNeverDip(
                List<(string EventName, int Top, int Height, int Bottom)> events,
                Rectangle wa,
                int margin,
                int initialBottom,
                bool requireResizeEvent,
                string waveLabel)
            {
                if (requireResizeEvent)
                {
                    Assert.Contains(events, ev => ev.EventName == "SizeChanged");
                }

                foreach (var ev in events)
                {
                    Assert.True(
                        ev.Bottom <= wa.Bottom,
                        $"{waveLabel} {ev.EventName} dipped below working area (Top={ev.Top}, Height={ev.Height}, Bottom={ev.Bottom}, wa.Bottom={wa.Bottom}).");
                    if (ev.Height <= wa.Height - 2 * margin)
                    {
                        Assert.Equal(initialBottom, ev.Bottom);
                    }
                }
            }

            static BatteryHealthStatus? MakeFullBatterySupport() =>
                BatteryCalibrationManager.ParseBatteryHealthStatus(
                    new byte[] { 0, 0 }, (byte)0x03, new byte[] { 1, 0, 0, 0, 0 });

            using var engine = NHelperEngine.CreateUninitializedForTest(hasNvidiaGpu: true);
            Assert.False(engine.GpuMuxSupported);
            Assert.False(engine.IsAdvancedOptimus);
            Assert.False(engine.DtsAvailable);
            Assert.False(engine.LcdOverdriveSupported);
            Assert.False(engine.BatteryLimit80Supported);
            Assert.False(engine.CalibrationSupported);

            using var popup = new MainPopupForm(engine, () => { }, () => { }, () => { }, () => false);
            var secGpu = GetPrivateField<Panel>(popup, "_secGpu");
            var tblGpu = GetPrivateField<TableLayoutPanel>(popup, "_tblGpu");
            var btnGpuHybrid = GetPrivateField<NTileButton>(popup, "_btnGpuHybrid");
            var btnGpuDiscrete = GetPrivateField<NTileButton>(popup, "_btnGpuDiscrete");
            var btnGpuOptimus = GetPrivateField<NTileButton>(popup, "_btnGpuOptimus");
            var btnWhisper = GetPrivateField<NTileButton>(popup, "_btnWhisper");
            var secScreen = GetPrivateField<Panel>(popup, "_secScreen");
            var tblScreen = GetPrivateField<TableLayoutPanel>(popup, "_tblScreen");
            var btnOverdrive = GetPrivateField<NTileButton>(popup, "_btnOverdrive");
            var secKbdAudio = GetPrivateField<Panel>(popup, "_secKbdAudio");
            var lblDts = GetPrivateField<Label>(popup, "_lblDts");
            var cmbDts = GetPrivateField<NComboBox>(popup, "_cmbDts");
            var batteryCard = GetPrivateField<Panel>(popup, "_batteryCard");
            var tglBat80 = GetPrivateField<NToggle>(popup, "_tglBat80");
            var btnCalibrate = GetPrivateField<NTileButton>(popup, "_btnCalibrate");

            var primaryWa = Screen.PrimaryScreen!.WorkingArea;
            popup.ShowInTaskbar = false;
            popup.StartPosition = FormStartPosition.Manual;
            popup.Opacity = 0.0;
            popup.Location = new Point(primaryWa.Left + 40, primaryWa.Top + 40);
            popup.Show();

            var geometryEvents = new List<(string EventName, int Top, int Height, int Bottom)>();
            EventHandler onSizeChanged = (_, _) => geometryEvents.Add(("SizeChanged", popup.Top, popup.Height, popup.Bottom));
            EventHandler onLocationChanged = (_, _) => geometryEvents.Add(("LocationChanged", popup.Top, popup.Height, popup.Bottom));

            try
            {
                var wa = Screen.FromControl(popup).WorkingArea;
                int margin = (int)Math.Round(10 * (popup.DeviceDpi > 0 ? popup.DeviceDpi / 96f : 1f));
                popup.Location = new Point(
                    Math.Max(wa.Left + margin, wa.Right - popup.Width - margin),
                    Math.Max(wa.Top + margin, wa.Bottom - popup.Height - margin));

                // Initial fail-closed state: only Whisper in GPU row; battery card & DTS hidden & disabled
                Assert.True(secGpu.Visible);
                Assert.Single(tblGpu.Controls);
                Assert.Same(btnWhisper, tblGpu.GetControlFromPosition(0, 0));
                Assert.False(btnGpuHybrid.Enabled);
                Assert.False(btnGpuDiscrete.Enabled);
                Assert.Null(btnOverdrive.Parent);
                Assert.False(lblDts.Visible);
                Assert.False(cmbDts.Visible);
                Assert.False(cmbDts.Enabled);
                Assert.False(batteryCard.Visible);
                AssertVisibleSectionsStackedWithoutOverlapOrClipping(popup);

                int initialHeight = popup.Height;
                int initialTop = popup.Top;
                int initialBottom = popup.Bottom;
                int initialKbdHeight = secKbdAudio.Height;

                popup.SizeChanged += onSizeChanged;
                popup.LocationChanged += onLocationChanged;

                // Wave 1: fast WMI probes discover GPU MUX, LCD Overdrive, Battery 80% + Calibration (DTS still unavailable)
                var wave1Task = Task.Run(async () =>
                {
                    await engine.ProbeSecondaryInitialHardwareStateForTestAsync(
                        new NHelperEngine.SecondaryHardwareProbeDeps(
                            GetLcdOverdrive: () => (Supported: true, On: false),
                            GetKeyboardBacklightState: () => (Brightness: 50, TimeoutSeconds: 30),
                            GetBatteryHealthControlStatus: MakeFullBatterySupport,
                            IsNvidiaDdsSupported: () => false,
                            ReadGpuMuxAsync: () => Task.FromResult<GpuMuxState?>(new GpuMuxState(Mask: 3, Mode: 2)),
                            ReadDtsCurrentPreset: () => null));
                    ((IAppProfileHost)engine).NotifyStateChanged();
                });
                PumpUntilCompleted(wave1Task);
                PumpUntil(() => batteryCard.Visible && tblGpu.Controls.Count == 3 && ReferenceEquals(btnOverdrive.Parent, tblScreen));

                Assert.True(engine.GpuMuxSupported);
                Assert.False(engine.IsAdvancedOptimus);
                Assert.True(engine.LcdOverdriveSupported);
                Assert.True(engine.BatteryLimit80Supported);
                Assert.True(engine.CalibrationSupported);
                Assert.False(engine.DtsAvailable);

                Assert.Equal(3, tblGpu.Controls.Count);
                Assert.Same(btnGpuHybrid, tblGpu.GetControlFromPosition(0, 0));
                Assert.Same(btnGpuDiscrete, tblGpu.GetControlFromPosition(1, 0));
                Assert.Same(btnWhisper, tblGpu.GetControlFromPosition(2, 0));
                Assert.True(btnGpuHybrid.Enabled);
                Assert.True(btnGpuDiscrete.Enabled);
                Assert.True(btnGpuDiscrete.Active);
                Assert.True(tblGpu.Bottom <= secGpu.Height);

                Assert.True(secScreen.Visible);
                Assert.Same(tblScreen, btnOverdrive.Parent);
                Assert.True(tblScreen.Bottom <= secScreen.Height);

                Assert.True(batteryCard.Visible);
                Assert.True(tglBat80.Visible);
                Assert.True(tglBat80.Enabled);
                Assert.True(btnCalibrate.Visible);
                Assert.True(btnCalibrate.Enabled);
                Assert.True(tglBat80.Right <= btnCalibrate.Left);

                Assert.False(lblDts.Visible);
                Assert.False(cmbDts.Visible);
                Assert.False(cmbDts.Enabled);

                Assert.True(popup.Height > initialHeight);
                int expectedWave1Top = MainPopupForm.ComputeAnchoredTop(initialTop, initialHeight, popup.Height, wa, margin);
                Assert.Equal(expectedWave1Top, popup.Top);
                if (popup.Height <= wa.Height - 2 * margin)
                {
                    Assert.Equal(initialBottom, popup.Bottom);
                    Assert.True(popup.Bottom <= wa.Bottom);
                }
                AssertGeometryEventsNeverDip(geometryEvents, wa, margin, initialBottom, requireResizeEvent: true, "Wave 1");
                AssertVisibleSectionsStackedWithoutOverlapOrClipping(popup);

                int wave1Height = popup.Height;
                int wave1Top = popup.Top;
                geometryEvents.Clear();

                // Wave 2: delayed DTS probe arrives and expands the keyboard/audio section atomically
                var wave2Task = Task.Run(async () =>
                {
                    await engine.ProbeSecondaryInitialHardwareStateForTestAsync(
                        new NHelperEngine.SecondaryHardwareProbeDeps(
                            GetLcdOverdrive: () => (Supported: true, On: false),
                            GetKeyboardBacklightState: () => (Brightness: 50, TimeoutSeconds: 30),
                            GetBatteryHealthControlStatus: MakeFullBatterySupport,
                            IsNvidiaDdsSupported: () => false,
                            ReadGpuMuxAsync: () => Task.FromResult<GpuMuxState?>(new GpuMuxState(Mask: 3, Mode: 2)),
                            ReadDtsCurrentPreset: () => "APO4-Game3"));
                    ((IAppProfileHost)engine).NotifyStateChanged();
                });
                PumpUntilCompleted(wave2Task);
                PumpUntil(() => lblDts.Visible && cmbDts.Visible && popup.Height > wave1Height);

                Assert.True(engine.DtsAvailable);
                Assert.Equal("APO4-Game3", engine.CurrentDtsPreset);
                Assert.True(lblDts.Visible);
                Assert.True(cmbDts.Visible);
                Assert.True(cmbDts.Enabled);
                Assert.True(secKbdAudio.Height > initialKbdHeight);
                Assert.True(cmbDts.Bottom <= secKbdAudio.Height);

                Assert.True(popup.Height > wave1Height);
                int expectedWave2Top = MainPopupForm.ComputeAnchoredTop(wave1Top, wave1Height, popup.Height, wa, margin);
                Assert.Equal(expectedWave2Top, popup.Top);
                if (popup.Height <= wa.Height - 2 * margin)
                {
                    Assert.Equal(initialBottom, popup.Bottom);
                    Assert.True(popup.Bottom <= wa.Bottom);
                }
                AssertGeometryEventsNeverDip(geometryEvents, wa, margin, initialBottom, requireResizeEvent: true, "Wave 2");
                AssertVisibleSectionsStackedWithoutOverlapOrClipping(popup);

                geometryEvents.Clear();

                // Wave 3: Advanced Optimus (DDS) switch replaces GPU row cleanly with [Optimus, Whisper]
                var wave3Task = Task.Run(async () =>
                {
                    await engine.ProbeSecondaryInitialHardwareStateForTestAsync(
                        new NHelperEngine.SecondaryHardwareProbeDeps(
                            GetLcdOverdrive: () => (Supported: true, On: false),
                            GetKeyboardBacklightState: () => (Brightness: 50, TimeoutSeconds: 30),
                            GetBatteryHealthControlStatus: MakeFullBatterySupport,
                            IsNvidiaDdsSupported: () => true,
                            ReadDtsCurrentPreset: () => "APO4-Game3"));
                    ((IAppProfileHost)engine).NotifyStateChanged();
                });
                PumpUntilCompleted(wave3Task);
                PumpUntil(() => tblGpu.Controls.Count == 2 && ReferenceEquals(tblGpu.GetControlFromPosition(0, 0), btnGpuOptimus));

                Assert.False(engine.GpuMuxSupported);
                Assert.True(engine.IsAdvancedOptimus);
                Assert.Equal(2, tblGpu.Controls.Count);
                Assert.Same(btnGpuOptimus, tblGpu.GetControlFromPosition(0, 0));
                Assert.Same(btnWhisper, tblGpu.GetControlFromPosition(1, 0));
                Assert.True(btnGpuOptimus.Active);
                Assert.True(tblGpu.Bottom <= secGpu.Height);
                AssertGeometryEventsNeverDip(geometryEvents, wa, margin, initialBottom, requireResizeEvent: false, "Wave 3");
                AssertVisibleSectionsStackedWithoutOverlapOrClipping(popup);
            }
            finally
            {
                popup.SizeChanged -= onSizeChanged;
                popup.LocationChanged -= onLocationChanged;
                popup.Hide();
            }
        });
    }

    [Fact]
    public void ExtraForm_AsyncBootLogoProbe_GatesButtonAndSurvivesRapidDispose()
    {
        RunOnSta(() =>
        {
            static void PumpUntil(Func<bool> condition, int timeoutMs = 5000)
            {
                var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
                while (!condition() && DateTime.UtcNow < deadline)
                {
                    Application.DoEvents();
                    Thread.Sleep(10);
                }
                Assert.True(condition(), "Timed out waiting for async BootLogo probe UI update.");
            }

            using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);

            // Case 1 (unsupported) & Case 2 (supported)
            using (var extra = new ExtraForm(engine, () => { }))
            {
                _ = extra.Handle;
                Assert.True(extra.IsHandleCreated);

                var btnBootLogo = GetPrivateField<NTileButton>(extra, "_btnBootLogo");
                var toolTip = GetPrivateField<ToolTip>(extra, "_toolTip");

                extra.BootLogoSupportReaderOverride = () => false;
                var unsupportedTask = extra.RefreshBootLogoSupportAsync();
                PumpUntilCompleted(unsupportedTask);
                PumpUntil(() =>
                    !btnBootLogo.Enabled &&
                    string.Equals(toolTip.GetToolTip(btnBootLogo), Loc.Get("NH_TipBootLogoUnsupported"), StringComparison.Ordinal));

                Assert.False(btnBootLogo.Enabled);
                Assert.Equal(Loc.Get("NH_TipBootLogoUnsupported"), toolTip.GetToolTip(btnBootLogo));

                // Localization refresh preserves unsupported tooltip while unsupported
                extra.ApplyLocalization();
                Assert.False(btnBootLogo.Enabled);
                Assert.Equal(Loc.Get("NH_TipBootLogoUnsupported"), toolTip.GetToolTip(btnBootLogo));

                extra.BootLogoSupportReaderOverride = () => true;
                var supportedTask = extra.RefreshBootLogoSupportAsync();
                PumpUntilCompleted(supportedTask);
                PumpUntil(() =>
                    btnBootLogo.Enabled &&
                    string.Equals(toolTip.GetToolTip(btnBootLogo), Loc.Get("NH_TipBootLogo"), StringComparison.Ordinal));

                Assert.True(btnBootLogo.Enabled);
                Assert.Equal(Loc.Get("NH_TipBootLogo"), toolTip.GetToolTip(btnBootLogo));
            }

            // Case 3: rapid close & dispose while background probe is still running
            using var probeStarted = new ManualResetEventSlim();
            using var allowProbeFinish = new ManualResetEventSlim();
            var rapidExtra = new ExtraForm(engine, () => { });
            rapidExtra.ShowInTaskbar = false;
            rapidExtra.StartPosition = FormStartPosition.Manual;
            rapidExtra.Opacity = 0.0;
            rapidExtra.Location = new Point(-32000, -32000);
            rapidExtra.Show();
            try
            {
                rapidExtra.BootLogoSupportReaderOverride = () =>
                {
                    probeStarted.Set();
                    Assert.True(allowProbeFinish.Wait(TimeSpan.FromSeconds(5)));
                    return true;
                };

                var midProbeTask = rapidExtra.RefreshBootLogoSupportAsync();
                Assert.True(probeStarted.Wait(TimeSpan.FromSeconds(5)));

                rapidExtra.Close();
                rapidExtra.Dispose();
                Assert.True(rapidExtra.IsDisposed);

                allowProbeFinish.Set();
                PumpUntilCompleted(midProbeTask);
                Application.DoEvents();
                Assert.True(midProbeTask.IsCompletedSuccessfully);
            }
            finally
            {
                allowProbeFinish.Set();
                if (!rapidExtra.IsDisposed)
                    rapidExtra.Dispose();
            }
        });
    }

    private static void PumpUntilCompleted(Task task, int timeoutMs = 5000)
    {
        var deadline = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!task.IsCompleted && DateTime.UtcNow < deadline)
        {
            Application.DoEvents();
            Thread.Sleep(10);
        }

        Assert.True(task.IsCompleted, "Timed out waiting for async UI task to complete.");
        task.GetAwaiter().GetResult();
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
                    _saved[name] = val != null ? (true, val, key!.GetValueKind(name)) : (false, null, RegistryValueKind.Unknown);
                }
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException) { _accessible = false; }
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
                    if (entry.Exists && entry.Value != null) key.SetValue(name, entry.Value, entry.Kind);
                    else key.DeleteValue(name, throwOnMissingValue: false);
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
}
