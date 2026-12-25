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
using System.Xml.Linq;
using NHelper.Engine;
using NHelper.Enums;
using NHelper.Helpers;
using NHelper.Managers;
using NHelper.Ui;
using NHelper.Ui.Controls;
using Xunit;

namespace NHelper.Tests;

[Collection("AppEventsStatic")]
public class V111FixesTests
{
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

    private static T GetPrivateField<T>(object instance, string fieldName) where T : class
    {
        var field = instance.GetType().GetField(fieldName, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return Assert.IsAssignableFrom<T>(field!.GetValue(instance));
    }

    // -------------------------------------------------------------------------
    // 1. Quiet Autostart to Tray (--minimized)
    // -------------------------------------------------------------------------

    [Theory]
    [InlineData(null, false)]
    [InlineData(new string[0], false)]
    [InlineData(new[] { "--other" }, false)]
    [InlineData(new[] { "--minimized-extra" }, false)]
    [InlineData(new[] { "--minimized" }, true)]
    [InlineData(new[] { "--MINIMIZED" }, true)]
    [InlineData(new[] { "--tray" }, true)]
    [InlineData(new[] { "--TRAY" }, true)]
    [InlineData(new[] { "--foo", "--minimized" }, true)]
    public void Program_ShouldStartMinimized_HandlesMinimizedAndTrayArgsCaseInsensitively(string[]? args, bool expected)
    {
        Assert.Equal(expected, Program.ShouldStartMinimized(args));
    }

    [Fact]
    public void StartupManager_BuildStartupTaskXml_EmitsValidXmlWithArgumentsBetweenCommandAndWorkingDirectory()
    {
        const string exePath = @"C:\Program Files\N-Helper & Tools\NHelper.exe";
        const string workDir = @"C:\Program Files\N-Helper & Tools";

        string xml = StartupManager.BuildStartupTaskXml(exePath, workDir);
        var doc = XDocument.Parse(xml);

        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        var exec = doc.Descendants(ns + "Exec").Single();
        var childNames = exec.Elements().Select(e => e.Name.LocalName).ToArray();

        // Windows Task Scheduler XML schema requires <Command>, <Arguments>, <WorkingDirectory> in exact sequence.
        Assert.Equal(new[] { "Command", "Arguments", "WorkingDirectory" }, childNames);
        Assert.Equal(exePath, StartupManager.ExtractCommandFromTaskXml(xml));
        Assert.Equal(StartupManager.MinimizedArgument, StartupManager.ExtractArgumentsFromTaskXml(xml));
        Assert.True(StartupManager.HasMinimizedArgument(StartupManager.ExtractArgumentsFromTaskXml(xml)));

        // Without working directory, <Command> then <Arguments> only.
        string xmlNoWorkDir = StartupManager.BuildStartupTaskXml(exePath, "");
        var execNoWorkDir = XDocument.Parse(xmlNoWorkDir).Descendants(ns + "Exec").Single();
        Assert.Equal(new[] { "Command", "Arguments" }, execNoWorkDir.Elements().Select(e => e.Name.LocalName).ToArray());
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("--tray", false)]
    [InlineData("--minimized-extra", false)]
    [InlineData("--minimized", true)]
    [InlineData("  --MINIMIZED  ", true)]
    [InlineData("--foo --minimized --bar", true)]
    [InlineData("\"--minimized\"", true)]
    public void StartupManager_HasMinimizedArgument_MatchesExactTokenCaseInsensitively(string? args, bool expected)
    {
        Assert.Equal(expected, StartupManager.HasMinimizedArgument(args));
    }

    [Fact]
    public void StartupManager_NeedsStartupTaskUpdate_MigratesV110XmlAndDetectsPathChanges()
    {
        const string exePath = @"C:\NHelper\NHelper.exe";

        // Old v1.1.0 XML without <Arguments>: must trigger migration update.
        const string legacyV110Xml = """
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Actions Context="Author">
                <Exec>
                  <Command>C:\NHelper\NHelper.exe</Command>
                  <WorkingDirectory>C:\NHelper</WorkingDirectory>
                </Exec>
              </Actions>
            </Task>
            """;

        Assert.Null(StartupManager.ExtractArgumentsFromTaskXml(legacyV110Xml));
        Assert.True(StartupManager.NeedsStartupTaskUpdate(legacyV110Xml, exePath));

        // Up-to-date v1.1.1 XML: no-op (also case-insensitive on path).
        string v111Xml = StartupManager.BuildStartupTaskXml(exePath, @"C:\NHelper");
        Assert.False(StartupManager.NeedsStartupTaskUpdate(v111Xml, exePath));
        Assert.False(StartupManager.NeedsStartupTaskUpdate(v111Xml, @"c:\nhelper\nhelper.exe"));

        // Moved executable path: must update even if --minimized is already present.
        Assert.True(StartupManager.NeedsStartupTaskUpdate(v111Xml, @"D:\Apps\NHelper\NHelper.exe"));

        // Different arguments lacking --minimized: must update.
        const string otherArgsXml = """
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Actions Context="Author">
                <Exec>
                  <Command>C:\NHelper\NHelper.exe</Command>
                  <Arguments>--debug</Arguments>
                </Exec>
              </Actions>
            </Task>
            """;
        Assert.Equal("--debug", StartupManager.ExtractArgumentsFromTaskXml(otherArgsXml));
        Assert.True(StartupManager.NeedsStartupTaskUpdate(otherArgsXml, exePath));

        // Empty or malformed XML: never triggers blind overwrite.
        Assert.False(StartupManager.NeedsStartupTaskUpdate("", exePath));
        Assert.False(StartupManager.NeedsStartupTaskUpdate("<broken", exePath));
        Assert.False(StartupManager.NeedsStartupTaskUpdate(v111Xml, ""));
    }

    [Fact]
    public void TrayApplicationContext_StartMinimized_DoesNotCreateOrShowMainPopup()
    {
        RunOnSta(() =>
        {
            using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
            using var context = new TrayApplicationContext(engine, startMinimized: true);

            Assert.False(context.HasMainPopup);
            Assert.False(context.IsMainPopupVisible);
        });
    }

    // -------------------------------------------------------------------------
    // 2. NitroSense Key Debounce & WindowActivationHelper (Foreground Lock Fix)
    // -------------------------------------------------------------------------

    [Fact]
    public void KeyEventDebouncer_RejectsWithinWindowAndAcceptsAfterWindow()
    {
        long nowMs = 1000;
        var debouncer = new KeyEventDebouncer(350, () => Volatile.Read(ref nowMs));

        Assert.True(debouncer.TryAcquire());

        nowMs = 1000;
        Assert.False(debouncer.TryAcquire());

        nowMs = 1349;
        Assert.False(debouncer.TryAcquire());

        nowMs = 1350;
        Assert.True(debouncer.TryAcquire());

        nowMs = 1500;
        Assert.False(debouncer.TryAcquire());

        nowMs = 1700;
        Assert.True(debouncer.TryAcquire());
    }

    [Fact]
    public async Task KeyEventDebouncer_ConcurrentCallersAtSameTimestamp_AcceptsExactlyOne()
    {
        const int threads = 16;
        long nowMs = 5000;
        var debouncer = new KeyEventDebouncer(350, () => Volatile.Read(ref nowMs));
        using var barrier = new Barrier(threads);
        int wins = 0;

        var tasks = Enumerable.Range(0, threads).Select(_ => Task.Factory.StartNew(() =>
        {
            barrier.SignalAndWait();
            if (debouncer.TryAcquire())
                Interlocked.Increment(ref wins);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();

        await Task.WhenAll(tasks);
        Assert.Equal(1, wins);
    }

    [Fact]
    public async Task InputEventsCoordinator_NitroKeyPress_DebouncesSimultaneousAndRapidTriggersSafely()
    {
        long nowMs = 10_000;
        string action = "open";
        var host = new FakeInputEventsHost();
        using var cts = new CancellationTokenSource();
        using var coordinator = new InputEventsCoordinator(
            host,
            cts.Token,
            clockMs: () => Volatile.Read(ref nowMs),
            getNitroKeyAction: () => action);

        // Simultaneous LL-hook + HID bursts must only trigger once.
        const int racingThreads = 8;
        using var barrier = new Barrier(racingThreads);
        var tasks = Enumerable.Range(0, racingThreads).Select(_ => Task.Factory.StartNew(() =>
        {
            barrier.SignalAndWait();
            coordinator.HandleNitroKeyPress();
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default)).ToArray();
        await Task.WhenAll(tasks);

        Assert.Equal(1, host.TogglePopupCount);

        // Repeat within 350ms window is dropped.
        nowMs += 200;
        Assert.False(coordinator.HandleNitroKeyPress());
        Assert.Equal(1, host.TogglePopupCount);

        // Press after 350ms window succeeds.
        nowMs += 150;
        Assert.True(coordinator.HandleNitroKeyPress());
        Assert.Equal(2, host.TogglePopupCount);

        // Action "cycle" cycles mode instead of toggling popup.
        action = "cycle";
        nowMs += 400;
        Assert.True(coordinator.HandleNitroKeyPress());
        Assert.Equal(2, host.TogglePopupCount);
        Assert.Equal(1, host.CycleModeCount);

        // Action "off" does nothing.
        action = "off";
        nowMs += 400;
        Assert.False(coordinator.HandleNitroKeyPress());
        Assert.Equal(2, host.TogglePopupCount);
        Assert.Equal(1, host.CycleModeCount);
    }

    [Fact]
    public void WindowActivationHelper_InputStruct_HasValidWin32SizeAndNeutralKeyUpPayload()
    {
        int expectedSize = IntPtr.Size == 8 ? 40 : 28;
        Assert.Equal(expectedSize, Marshal.SizeOf<WindowActivationHelper.INPUT>());

        var input = WindowActivationHelper.CreateNeutralKeyboardUpInput();
        Assert.Equal(WindowActivationHelper.InputKeyboard, input.Type);
        Assert.Equal(WindowActivationHelper.NeutralVirtualKey, input.U.Keyboard.WVk);
        Assert.Equal(WindowActivationHelper.KeyEventFKeyUp, input.U.Keyboard.DwFlags);
        // Must never synthesize Alt (VK_MENU=0x12, VK_LMENU=0xA4, VK_RMENU=0xA5).
        Assert.NotEqual((ushort)0x12, input.U.Keyboard.WVk);
        Assert.NotEqual((ushort)0xA4, input.U.Keyboard.WVk);
        Assert.NotEqual((ushort)0xA5, input.U.Keyboard.WVk);
    }

    [Fact]
    public void WindowActivationHelper_NormalActivation_EnsuresHandleBeforeAttachAndDetachesInFinally()
    {
        var calls = new List<string>();
        var window = new FakeActivatableWindow(new IntPtr(0x1000), initiallyVisible: false, calls);
        var native = new FakeWindowActivationNative(calls)
        {
            ForegroundHwnd = new IntPtr(0x2000),
            ForegroundThreadId = 200,
            CurrentThreadId = 100,
            AttachResult = true,
            SetForegroundResults = new Queue<bool>(new[] { true })
        };

        bool ok = WindowActivationHelper.BringToForeground(window, native);

        Assert.True(ok);
        Assert.True(window.Visible);
        Assert.Equal(0, native.SendNeutralInputCalls);
        Assert.Equal(
            new[]
            {
                "EnsureHandle",
                "Attach(100,200,True)",
                "Show",
                "BringWindowToTop",
                "SetForegroundWindow",
                "Attach(100,200,False)"
            },
            calls);
    }

    [Fact]
    public void WindowActivationHelper_AlwaysDetachesAttachThreadInputEvenWhenExceptionOccurs()
    {
        var calls = new List<string>();
        var window = new FakeActivatableWindow(new IntPtr(0x1000), initiallyVisible: false, calls)
        {
            ThrowOnShow = true
        };
        var native = new FakeWindowActivationNative(calls)
        {
            ForegroundHwnd = new IntPtr(0x2000),
            ForegroundThreadId = 200,
            CurrentThreadId = 100,
            AttachResult = true
        };

        Assert.Throws<InvalidOperationException>(() => WindowActivationHelper.BringToForeground(window, native));
        Assert.Contains("Attach(100,200,True)", calls);
        Assert.Equal("Attach(100,200,False)", calls[^1]);
    }

    [Fact]
    public void WindowActivationHelper_AlreadyVisibleAndForegroundAndNotIconic_IsNoOp()
    {
        var calls = new List<string>();
        var hwnd = new IntPtr(0x1000);
        var window = new FakeActivatableWindow(hwnd, initiallyVisible: true, calls);
        var native = new FakeWindowActivationNative(calls)
        {
            ForegroundHwnd = hwnd,
            ForegroundThreadId = 100,
            CurrentThreadId = 100,
            IsIconicResult = false
        };

        bool ok = WindowActivationHelper.BringToForeground(window, native);

        Assert.True(ok);
        Assert.Equal(new[] { "EnsureHandle" }, calls);
        Assert.Equal(0, native.SendNeutralInputCalls);
    }

    [Fact]
    public void WindowActivationHelper_VisibleBehindOtherWindow_SkipsRedundantShowAndRestoresIfIconic()
    {
        var calls = new List<string>();
        var window = new FakeActivatableWindow(new IntPtr(0x1000), initiallyVisible: true, calls);
        var native = new FakeWindowActivationNative(calls)
        {
            ForegroundHwnd = new IntPtr(0x2000),
            ForegroundThreadId = 200,
            CurrentThreadId = 100,
            IsIconicResult = true,
            AttachResult = true,
            SetForegroundResults = new Queue<bool>(new[] { true })
        };

        bool ok = WindowActivationHelper.BringToForeground(window, native);

        Assert.True(ok);
        Assert.DoesNotContain("Show", calls);
        Assert.Contains("ShowWindow(9)", calls);
        Assert.Equal("Attach(100,200,False)", calls[^1]);
    }

    [Fact]
    public void WindowActivationHelper_WhenSetForegroundFails_UsesNeutralSendInputFallback()
    {
        var calls = new List<string>();
        var window = new FakeActivatableWindow(new IntPtr(0x1000), initiallyVisible: false, calls);
        var native = new FakeWindowActivationNative(calls)
        {
            ForegroundHwnd = new IntPtr(0x2000),
            ForegroundThreadId = 200,
            CurrentThreadId = 100,
            IsIconicResult = true,
            AttachResult = false, // Simulates UIPI / foreground lock refusal
            SetForegroundResults = new Queue<bool>(new[] { false, true })
        };

        bool ok = WindowActivationHelper.BringToForeground(window, native);

        Assert.True(ok);
        Assert.Equal(1, native.SendNeutralInputCalls);
        Assert.Equal(
            new[]
            {
                "EnsureHandle",
                "Attach(100,200,True)",
                "Show",
                "ShowWindow(9)",
                "BringWindowToTop",
                "SetForegroundWindow",
                "SendNeutralInput",
                "ShowWindow(9)",
                "BringWindowToTop",
                "SetForegroundWindow"
            },
            calls);
    }

    [Fact]
    public void WindowActivationHelper_WhenSendInputFallbackDisabled_SkipsSendInputAndStillDetaches()
    {
        var calls = new List<string>();
        var window = new FakeActivatableWindow(new IntPtr(0x1000), initiallyVisible: false, calls);
        var native = new FakeWindowActivationNative(calls)
        {
            ForegroundHwnd = new IntPtr(0x2000),
            ForegroundThreadId = 200,
            CurrentThreadId = 100,
            IsIconicResult = true,
            AttachResult = true,
            SetForegroundResults = new Queue<bool>(new[] { false })
        };

        bool ok = WindowActivationHelper.BringToForeground(window, native, allowSendInputFallback: false);

        Assert.False(ok);
        Assert.Equal(0, native.SendNeutralInputCalls);
        Assert.Equal(
            new[]
            {
                "EnsureHandle",
                "Attach(100,200,True)",
                "Show",
                "ShowWindow(9)",
                "BringWindowToTop",
                "SetForegroundWindow",
                "Attach(100,200,False)"
            },
            calls);
    }

    [Fact]
    public void WindowActivationHelper_ShouldAllowSendInputFallback_RespectsPawnIoAntiCheatPause()
    {
        try
        {
            PawnIo.SetAntiCheatPausedCache(true);
            Assert.False(WindowActivationHelper.ShouldAllowSendInputFallback());

            var calls = new List<string>();
            var window = new FakeActivatableWindow(new IntPtr(0x1000), initiallyVisible: false, calls);
            var native = new FakeWindowActivationNative(calls)
            {
                ForegroundHwnd = new IntPtr(0x2000),
                ForegroundThreadId = 200,
                CurrentThreadId = 100,
                AttachResult = false,
                SetForegroundResults = new Queue<bool>(new[] { false, true })
            };

            bool okWhilePaused = WindowActivationHelper.BringToForeground(
                window,
                native,
                allowSendInputFallback: WindowActivationHelper.ShouldAllowSendInputFallback());
            Assert.False(okWhilePaused);
            Assert.Equal(0, native.SendNeutralInputCalls);

            PawnIo.SetAntiCheatPausedCache(false);
            Assert.True(WindowActivationHelper.ShouldAllowSendInputFallback());
        }
        finally
        {
            PawnIo.SetAntiCheatPausedCache(null);
        }
    }

    [Fact]
    public void WindowActivationHelper_NeverSetsTopMostOnForm()
    {
        RunOnSta(() =>
        {
            using var form = new Form { ShowInTaskbar = false, StartPosition = FormStartPosition.Manual, Location = new Point(-32000, -32000), Size = new Size(100, 100) };
            Assert.False(form.TopMost);

            WindowActivationHelper.BringToForeground(form);
            Assert.False(form.TopMost);
            form.Hide();
            Assert.False(form.TopMost);
        });
    }

    // -------------------------------------------------------------------------
    // 3. Mode-Button Style Active Colors + Readability
    // -------------------------------------------------------------------------

    [Fact]
    public void NTheme_GetModeColor_ReturnsExactModeRgbIndependentOfAccentPreset()
    {
        try
        {
            foreach (var preset in Enum.GetValues<AccentPreset>())
            {
                NTheme.SetAccentCaptureOverride(preset);
                Assert.Equal(Color.FromArgb(6, 180, 138), NTheme.GetModeColor(PowerProfile.Eco));
                Assert.Equal(Color.FromArgb(240, 242, 245), NTheme.GetModeColor(PowerProfile.Quiet));
                Assert.Equal(Color.FromArgb(255, 107, 0), NTheme.GetModeColor(PowerProfile.Balanced));
                Assert.Equal(Color.FromArgb(240, 40, 60), NTheme.GetModeColor(PowerProfile.Performance));
                Assert.Equal(Color.FromArgb(214, 43, 255), NTheme.GetModeColor(PowerProfile.Turbo));
            }
        }
        finally
        {
            NTheme.SetAccentCaptureOverride(null);
        }
    }

    [Fact]
    public void NTileButton_ActiveModeColors_MaintainReadabilityAndContrastOnDarkAndLightThemes()
    {
        var dark = NTheme.GetPalette(isDark: true, AccentPreset.NitroOrange);
        var light = NTheme.GetPalette(isDark: false, AccentPreset.NitroOrange);
        var modeColors = new[]
        {
            NTheme.EcoColor,
            NTheme.QuietColor,
            NTheme.BalancedColor,
            NTheme.PerformanceColor,
            NTheme.TurboColor
        };

        foreach (var modeColor in modeColors)
        {
            // Dark theme: preserves exact mode hue and maintains >= 3.0 graphical / >= 7.0 text contrast.
            var dc = NTileButton.ResolvePaintColors(dark, modeColor, enabled: true, accentFilled: false, active: true, secondary: false, hovered: false, pressed: false);
            Assert.Equal(modeColor, dc.Border);
            Assert.Equal(modeColor, dc.Icon);
            Assert.True(NTheme.GetContrastRatio(dc.Icon, dc.Fill) >= 3.0, $"Dark icon contrast too low for {modeColor}");
            Assert.True(NTheme.GetContrastRatio(dc.Border, dc.Fill) >= 3.0, $"Dark border contrast too low for {modeColor}");
            Assert.True(NTheme.GetContrastRatio(dc.Foreground, dc.Fill) >= 7.0, $"Dark text contrast too low for {modeColor}");

            // Light theme: adapts light/low-contrast mode colors (especially Quiet #F0F2F5) to >= 3.5 graphical / >= 10.0 text contrast.
            var lc = NTileButton.ResolvePaintColors(light, modeColor, enabled: true, accentFilled: false, active: true, secondary: false, hovered: false, pressed: false);
            Assert.True(NTheme.GetContrastRatio(lc.Icon, lc.Fill) >= 3.5, $"Light icon contrast too low for {modeColor}: {NTheme.GetContrastRatio(lc.Icon, lc.Fill):F2}");
            Assert.True(NTheme.GetContrastRatio(lc.Border, lc.Fill) >= 3.5, $"Light border contrast too low for {modeColor}: {NTheme.GetContrastRatio(lc.Border, lc.Fill):F2}");
            Assert.True(NTheme.GetContrastRatio(lc.Foreground, lc.Fill) >= 10.0, $"Light text contrast too low for {modeColor}");
        }

        // Quiet #F0F2F5 on Dark has > 8:1 contrast; on Light it adapts away from invisible white-on-white.
        var darkQuiet = NTileButton.ResolvePaintColors(dark, NTheme.QuietColor, true, false, true, false, false, false);
        Assert.True(NTheme.GetContrastRatio(darkQuiet.Icon, darkQuiet.Fill) > 8.0);

        var lightQuiet = NTileButton.ResolvePaintColors(light, NTheme.QuietColor, true, false, true, false, false, false);
        Assert.NotEqual(NTheme.QuietColor, lightQuiet.Border);
        Assert.NotEqual(NTheme.QuietColor, lightQuiet.Icon);
        Assert.True(NTheme.GetContrastRatio(lightQuiet.Border, light.Tile) >= 3.5);

        // AccentFilled flips text/icon to DarkInk on light fills and keeps White on saturated fills.
        var lightFilled = NTileButton.ResolvePaintColors(dark, NTheme.QuietColor, true, accentFilled: true, active: false, secondary: false, hovered: false, pressed: false);
        Assert.Equal(NTheme.DarkInk, lightFilled.Foreground);
        Assert.Equal(NTheme.DarkInk, lightFilled.Icon);
        Assert.True(NTheme.GetContrastRatio(lightFilled.Foreground, lightFilled.Fill) > 10.0);

        var orangeFilled = NTileButton.ResolvePaintColors(dark, NTheme.BalancedColor, true, accentFilled: true, active: false, secondary: false, hovered: false, pressed: false);
        Assert.Equal(Color.White, orangeFilled.Foreground);
    }

    [Fact]
    public void NTileButton_EmptyColorTracksThemeAccent_WhilePerformanceColorStaysRed()
    {
        var predatorDark = NTheme.GetPalette(isDark: true, AccentPreset.PredatorBlue);

        var accentTile = NTileButton.ResolvePaintColors(predatorDark, Color.Empty, true, false, active: true, secondary: true, hovered: false, pressed: false);
        Assert.Equal(predatorDark.Accent, accentTile.Border);

        var perfTile = NTileButton.ResolvePaintColors(predatorDark, NTheme.PerformanceColor, true, false, active: true, secondary: false, hovered: false, pressed: false);
        Assert.Equal(NTheme.PerformanceColor, perfTile.Border);
        Assert.NotEqual(predatorDark.Accent, perfTile.Border);
    }

    [Fact]
    public void NLogoRenderer_BadgeForegroundContrast_UsesDarkInkForQuietAndWhiteForOtherModes()
    {
        Assert.Equal(NTheme.DarkInk, NLogoRenderer.GetBadgeForegroundColor(NTheme.QuietColor));
        Assert.True(NTheme.GetContrastRatio(NLogoRenderer.GetBadgeForegroundColor(NTheme.QuietColor), NTheme.QuietColor) > 14.0);

        Assert.Equal(Color.White, NLogoRenderer.GetBadgeForegroundColor(NTheme.EcoColor));
        Assert.Equal(Color.White, NLogoRenderer.GetBadgeForegroundColor(NTheme.BalancedColor));
        Assert.Equal(Color.White, NLogoRenderer.GetBadgeForegroundColor(NTheme.PerformanceColor));
        Assert.Equal(Color.White, NLogoRenderer.GetBadgeForegroundColor(NTheme.TurboColor));
        Assert.Equal(Color.White, NLogoRenderer.GetBadgeForegroundColor(NTheme.NitroOrangeAccent));
        Assert.Equal(Color.White, NLogoRenderer.GetBadgeForegroundColor(NTheme.NitroRedAccent));
        Assert.Equal(Color.White, NLogoRenderer.GetBadgeForegroundColor(NTheme.PredatorBlueAccent));
        Assert.Equal(Color.White, NLogoRenderer.GetBadgeForegroundColor(NTheme.EmeraldAccent));

        // Verify Quiet badge bitmap actually paints dark glyph pixels (not invisible white-on-white).
        using var quietN = NLogoRenderer.RenderBadgeBitmap(64, NTheme.QuietColor);
        using var quietQ = NLogoRenderer.RenderBadgeBitmap(64, NTheme.QuietColor, "Q");
        Assert.True(HasDarkOpaquePixelInCenter(quietN), "Expected dark angular N glyph pixels on Quiet #F0F2F5 badge.");
        Assert.True(HasDarkOpaquePixelInCenter(quietQ), "Expected dark 'Q' letter pixels on Quiet #F0F2F5 badge.");
    }

    [Fact]
    public void MainPopupForm_ModeTilesUseExactModeColorsAndFansPowerUsesAccentSentinel()
    {
        RunOnSta(() =>
        {
            using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
            using var popup = new MainPopupForm(engine, () => { }, () => { }, () => { }, () => false);

            Assert.Equal(NTheme.EcoColor, GetPrivateField<NTileButton>(popup, "_btnEco").ActiveColor);
            Assert.Equal(NTheme.QuietColor, GetPrivateField<NTileButton>(popup, "_btnQuiet").ActiveColor);
            Assert.Equal(NTheme.BalancedColor, GetPrivateField<NTileButton>(popup, "_btnBalanced").ActiveColor);
            Assert.Equal(NTheme.PerformanceColor, GetPrivateField<NTileButton>(popup, "_btnPerf").ActiveColor);
            Assert.Equal(NTheme.TurboColor, GetPrivateField<NTileButton>(popup, "_btnTurbo").ActiveColor);
            Assert.True(GetPrivateField<NTileButton>(popup, "_btnFansPower").ActiveColor.IsEmpty);
            Assert.True(GetPrivateField<NTileButton>(popup, "_btnPin").ActiveColor.IsEmpty);
        });
    }

    [Fact]
    public void NonModeControls_RetainSemanticInfoBlueAndHotRedInsteadOfModeColors()
    {
        Assert.Equal(Color.FromArgb(58, 174, 239), NTheme.InfoBlue);
        Assert.Equal(Color.FromArgb(255, 59, 31), NTheme.HotRed);

        RunOnSta(() =>
        {
            using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
            using var popup = new MainPopupForm(engine, () => { }, () => { }, () => { }, () => false);
            using var fans = new FansPowerForm(engine);

            // MainPopupForm non-mode tiles keep semantic InfoBlue / HotRed rather than Balanced orange / Turbo purple.
            Assert.Equal(NTheme.InfoBlue, GetPrivateField<NTileButton>(popup, "_btnGpuHybrid").ActiveColor);
            Assert.Equal(NTheme.HotRed, GetPrivateField<NTileButton>(popup, "_btnGpuDiscrete").ActiveColor);
            Assert.Equal(NTheme.InfoBlue, GetPrivateField<NTileButton>(popup, "_btnGpuOptimus").ActiveColor);
            Assert.Equal(NTheme.InfoBlue, GetPrivateField<NTileButton>(popup, "_btnScreenAuto").ActiveColor);
            Assert.Equal(NTheme.InfoBlue, GetPrivateField<NTileButton>(popup, "_btnCoolBoost").ActiveColor);
            Assert.Equal(NTheme.HotRed, GetPrivateField<NTileButton>(popup, "_btnQuit").ActiveColor);

            // FansPowerForm: CPU fan curve stays InfoBlue (distinct from GPU accent), Auto=InfoBlue, Max=HotRed.
            var cpuCanvas = GetPrivateField<NFanCurveCanvas>(fans, "_cpuCanvas");
            var gpuCanvas = GetPrivateField<NFanCurveCanvas>(fans, "_gpuCanvas");
            Assert.Equal(NTheme.InfoBlue, cpuCanvas.LineColor);
            Assert.True(gpuCanvas.LineColor.IsEmpty);
            Assert.NotEqual(cpuCanvas.LineColor, NTheme.DarkPalette.Accent);
            Assert.Equal(NTheme.InfoBlue, GetPrivateField<NTileButton>(fans, "_btnFanAuto").ActiveColor);
            Assert.Equal(NTheme.HotRed, GetPrivateField<NTileButton>(fans, "_btnFanMax").ActiveColor);
            Assert.Equal(NTheme.InfoBlue, GetPrivateField<NTileButton>(fans, "_btnPawnDownload").ActiveColor);
        });
    }

    [Fact]
    public void OsdForm_QuietModeToast_RendersReadableDarkInkBadgeGlyph()
    {
        RunOnSta(() =>
        {
            using var osd = new OsdForm();
            using var bmp = osd.RenderToastBitmap("Quiet", AppIdentity.ProductName, NTheme.GetModeColor(PowerProfile.Quiet), scale: 1f);

            // Badge circle sits at (14, 14, 36, 36); verify inner area contains both light Quiet badge pixels and dark ink N glyph pixels.
            bool hasLightBadgePixel = false;
            bool hasDarkGlyphPixel = false;
            for (int y = 20; y <= 44; y++)
            {
                for (int x = 20; x <= 44; x++)
                {
                    var px = bmp.GetPixel(x, y);
                    if (px.A <= 200) continue;
                    if (px.R > 190 && px.G > 190 && px.B > 190) hasLightBadgePixel = true;
                    if (px.R < 60 && px.G < 60 && px.B < 60) hasDarkGlyphPixel = true;
                }
            }

            Assert.True(hasLightBadgePixel, "Expected light #F0F2F5 circular badge pixels in Quiet OSD toast.");
            Assert.True(hasDarkGlyphPixel, "Expected dark ink N glyph pixels inside Quiet OSD circular badge.");
        });
    }

    private static bool HasDarkOpaquePixelInCenter(Bitmap bmp)
    {
        for (int y = bmp.Height / 4; y < (bmp.Height * 3) / 4; y++)
        {
            for (int x = bmp.Width / 4; x < (bmp.Width * 3) / 4; x++)
            {
                var px = bmp.GetPixel(x, y);
                if (px.A > 200 && px.R < 60 && px.G < 60 && px.B < 60)
                    return true;
            }
        }
        return false;
    }

    private sealed class FakeInputEventsHost : IInputEventsHost
    {
        private int _togglePopupCount;
        private int _cycleModeCount;

        public int TogglePopupCount => Volatile.Read(ref _togglePopupCount);
        public int CycleModeCount => Volatile.Read(ref _cycleModeCount);

        public bool IsPreviewMode => true;
        public bool OverlayEnabled => false;
        public bool WinKeyLocked => false;
        public bool OsdToastsEnabled => false;
        public bool FnOsdEnabled => false;

        public Task CyclePowerModeAsync()
        {
            Interlocked.Increment(ref _cycleModeCount);
            return Task.CompletedTask;
        }

        public void SetOverlayEnabled(bool enabled) { }
        public void SetWinKeyLock(bool locked, bool showOsd) { }
        public void RequestToggleMainPopup() => Interlocked.Increment(ref _togglePopupCount);
        public void RequestStatusOsd(string title, string? subtitle) { }
        public void RequestStatusOsd(string title, string? subtitle, OsdBadgeKind badge) { }
        public void HandleSystemResume() { }
        public void HandlePowerSourceChanged(bool acOnline) { }
        public void HandleDynamicPowerLimitChanged(string source) { }
        public void HandleBatteryCalibrationEvent(byte behavior) { }
        public void HandleBacklightHardwareEvent(string source) { }
    }

    private sealed class FakeActivatableWindow : IActivatableWindow
    {
        private readonly IntPtr _hwnd;
        private readonly List<string> _calls;

        public FakeActivatableWindow(IntPtr hwnd, bool initiallyVisible, List<string> calls)
        {
            _hwnd = hwnd;
            Visible = initiallyVisible;
            _calls = calls;
        }

        public bool IsDisposed { get; set; }
        public bool Visible { get; private set; }
        public bool ThrowOnShow { get; set; }

        public IntPtr EnsureHandle()
        {
            _calls.Add("EnsureHandle");
            return _hwnd;
        }

        public void Show()
        {
            _calls.Add("Show");
            if (ThrowOnShow)
                throw new InvalidOperationException("Simulated Show failure");
            Visible = true;
        }
    }

    private sealed class FakeWindowActivationNative : IWindowActivationNative
    {
        private readonly List<string> _calls;

        public FakeWindowActivationNative(List<string> calls) => _calls = calls;

        public IntPtr ForegroundHwnd { get; set; }
        public uint ForegroundThreadId { get; set; }
        public uint CurrentThreadId { get; set; }
        public bool AttachResult { get; set; } = true;
        public bool IsIconicResult { get; set; }
        public Queue<bool> SetForegroundResults { get; set; } = new();
        public int SendNeutralInputCalls { get; private set; }

        public IntPtr GetForegroundWindow() => ForegroundHwnd;

        public uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId)
        {
            processId = 0;
            return hWnd == ForegroundHwnd ? ForegroundThreadId : 0;
        }

        public uint GetCurrentThreadId() => CurrentThreadId;

        public bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach)
        {
            _calls.Add($"Attach({idAttach},{idAttachTo},{fAttach})");
            return fAttach ? AttachResult : true;
        }

        public bool IsIconic(IntPtr hWnd) => IsIconicResult;

        public bool ShowWindow(IntPtr hWnd, int nCmdShow)
        {
            _calls.Add($"ShowWindow({nCmdShow})");
            return true;
        }

        public bool BringWindowToTop(IntPtr hWnd)
        {
            _calls.Add("BringWindowToTop");
            return true;
        }

        public bool SetForegroundWindow(IntPtr hWnd)
        {
            _calls.Add("SetForegroundWindow");
            return SetForegroundResults.Count > 0 && SetForegroundResults.Dequeue();
        }

        public uint SendNeutralInput()
        {
            SendNeutralInputCalls++;
            _calls.Add("SendNeutralInput");
            return 1;
        }
    }
}
