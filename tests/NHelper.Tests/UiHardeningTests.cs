using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using NHelper.Engine;
using NHelper.Enums;
using NHelper.Helpers;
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
}
