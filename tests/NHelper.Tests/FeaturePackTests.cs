using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Windows.Forms;
using NHelper.Enums;
using NHelper.Helpers;
using NHelper.Hooks;
using NHelper.Managers;
using NHelper.Ui;
using Xunit;

namespace NHelper.Tests;

public class FeaturePackTests
{
    [Fact]
    public void WinKeyLock_SuppressesOnlyWinAndMenuKeysWhenLocked()
    {
        const int wmKeyDown = 0x0100;
        const int wmKeyUp = 0x0101;

        Assert.True(NitroKeyHook.ShouldSuppressWinKey(true, wmKeyDown, 0x5B));  // VK_LWIN
        Assert.True(NitroKeyHook.ShouldSuppressWinKey(true, wmKeyUp, 0x5C));    // VK_RWIN
        Assert.True(NitroKeyHook.ShouldSuppressWinKey(true, wmKeyDown, 0x5D));  // VK_APPS
        Assert.False(NitroKeyHook.ShouldSuppressWinKey(true, wmKeyDown, 0x41)); // 'A'
        Assert.False(NitroKeyHook.ShouldSuppressWinKey(false, wmKeyDown, 0x5B));
    }

    [Fact]
    public void WinKeyLock_StatefulSuppression_DoesNotTrapKeyHeldBeforeLock()
    {
        const int wmKeyDown = 0x0100;
        const int wmKeyUp = 0x0101;
        const uint vkLWin = 0x5B;
        var held = new HashSet<uint>();

        // Win key pressed BEFORE lock became active: KEYUP after lock MUST pass through so Windows never sticks it down.
        Assert.False(NitroKeyHook.ShouldSuppressWinKey(locked: false, wmKeyDown, vkLWin, held));
        Assert.False(NitroKeyHook.ShouldSuppressWinKey(locked: true, wmKeyUp, vkLWin, held));

        // Win key pressed WHILE locked: both KEYDOWN and matching KEYUP are suppressed (even if unlocked mid-hold).
        Assert.True(NitroKeyHook.ShouldSuppressWinKey(locked: true, wmKeyDown, vkLWin, held));
        Assert.True(NitroKeyHook.ShouldSuppressWinKey(locked: false, wmKeyUp, vkLWin, held));
        Assert.Empty(held);

        // Missed KEYUP across UAC / Win+L: next unlocked KEYDOWN clears stale suppressed state so its KEYUP passes through.
        Assert.True(NitroKeyHook.ShouldSuppressWinKey(locked: true, wmKeyDown, vkLWin, held));
        Assert.False(NitroKeyHook.ShouldSuppressWinKey(locked: false, wmKeyDown, vkLWin, held));
        Assert.False(NitroKeyHook.ShouldSuppressWinKey(locked: false, wmKeyUp, vkLWin, held));
        Assert.Empty(held);
    }

    [Fact]
    public void HotkeyBinding_FormatsAndDetectsModifierKeysWithoutWpf()
    {
        var encoded = HotkeyBinding.Create(HotkeyBinding.ModControl | HotkeyBinding.ModShift, (uint)Keys.F4);
        Assert.True(HotkeyBinding.TryParse(encoded, out var mod, out var vk));
        Assert.Equal(HotkeyBinding.ModControl | HotkeyBinding.ModShift, mod);
        Assert.Equal((uint)Keys.F4, vk);
        Assert.Equal("Ctrl + Shift + F4", HotkeyBinding.Format(encoded));

        Assert.True(HotkeyBinding.IsModifierKey(Keys.LMenu));
        Assert.True(HotkeyBinding.IsModifierKey(Keys.LControlKey));
        Assert.True(HotkeyBinding.IsModifierKey(Keys.LWin));
        Assert.False(HotkeyBinding.IsModifierKey(Keys.F4));
    }

    [Fact]
    public void FanCurveHelper_RoundTripsAndInterpolatesWithFanPoint()
    {
        var curve = new List<FanPoint> { new(40, 25), new(60, 50), new(80, 90) };
        var serialized = FanCurveHelper.SerializeCurve(curve);
        var parsed = FanCurveHelper.ParseCurve(serialized, FanCurveHelper.GetDefaultCpuCurve(PowerProfile.Balanced));

        Assert.Equal(3, parsed.Count);
        Assert.Equal(25, FanCurveHelper.InterpolateSpeed(parsed, 35));
        Assert.Equal(38, FanCurveHelper.InterpolateSpeed(parsed, 50));
        Assert.Equal(70, FanCurveHelper.InterpolateSpeed(parsed, 70));
        Assert.Equal(90, FanCurveHelper.InterpolateSpeed(parsed, 95));
    }

    [Fact]
    public void SettingsBackup_RoundTripsNegativeIntegersUnderNonEnglishCulture()
    {
        var prevCulture = CultureInfo.CurrentCulture;
        try
        {
            // Swedish/Finnish cultures use Unicode minus (U+2212) rather than ASCII '-'.
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fi-FI");
            var input = new Dictionary<string, object?> { ["GpuMemory_Turbo"] = -20, ["GpuCore_Turbo"] = -150 };
            var json = SettingsBackupManager.SerializeBackup(input);
            Assert.Contains("\"-20\"", json);
            Assert.Contains("\"-150\"", json);

            var restored = SettingsBackupManager.DeserializeBackup(json);
            Assert.Equal(-20, restored["GpuMemory_Turbo"]);
            Assert.Equal(-150, restored["GpuCore_Turbo"]);
        }
        finally
        {
            CultureInfo.CurrentCulture = prevCulture;
        }
    }

    [Fact]
    public void AutoAntiCheat_FindActiveProcess_HandlesCaseSensitiveHashSet()
    {
        var caseSensitive = new HashSet<string>(System.StringComparer.Ordinal) { "VGC", "explorer" };
        Assert.Equal("vgc", AutoAntiCheatManager.FindActiveProcess(caseSensitive, "vgc.exe, faceitclient.exe"));
    }

    [Fact]
    public void Scene_GpuSummary_FormatsNegativeOffsetsWithoutDoubleSign()
    {
        var scene = new Scene
        {
            SetGpu = true,
            GpuCore = -100,
            GpuMemory = -200,
            GpuClock = 1950
        };

        var summary = scene.GpuSummary();
        Assert.DoesNotContain("+-", summary);
        Assert.Contains("GPU -100/-200", summary);
        Assert.Contains("1950", summary);
    }

    [Fact]
    public void AutoAntiCheat_ParsesAndMatchesRunningProcessesCaseInsensitively()
    {
        var list = "faceitclient.exe, vgc; VALORANT-Win64-Shipping.EXE";
        var parsed = AutoAntiCheatManager.ParseProcessList(list);
        Assert.Equal(new[] { "faceitclient", "vgc", "VALORANT-Win64-Shipping" }, parsed);

        Assert.Equal("vgc", AutoAntiCheatManager.FindActiveProcess(new[] { "explorer", "VGC", "cs2" }, list));
        Assert.Null(AutoAntiCheatManager.FindActiveProcess(new[] { "explorer", "cs2" }, list));
    }

    [Fact]
    public void SettingsBackup_RoundTripsTypedValuesAndExcludesTransientKeys()
    {
        var input = new Dictionary<string, object?>
        {
            ["UiLanguage"] = "ru",
            ["AutoAntiCheatEnabled"] = 1,
            ["CpuCurve_Balanced"] = "40:25,60:50,80:90",
            ["GpuCore_Turbo"] = 120,
            ["TelemetryOverlayEnabled"] = 1,
            ["BiosAccessEnabled"] = 1,
            ["BiosDangerousEnabled"] = 1,
            ["ManageGpuClocks"] = 1,
            ["ManageAmdSmu"] = 1,
            ["AmdCoOffset"] = -15,
            ["AutoAntiCheatProcesses"] = "custom.exe",
            ["KbBootLogo"] = 1,
            ["KbBootLogoFile"] = "AcerLogo.jpg",
            ["KbBootLogoSwitch"] = 0,
            ["CpuPowerCapConfigured"] = 1,
            ["CpuPowerCapWatts"] = 35,
            ["CpuPowerCapBurstWatts"] = 45,
            ["CpuPowerCapCeiling"] = 55,
            ["CpuPowerCapBurstCeiling"] = 65,
            ["CpuPowerCap_Turbo"] = "35,45",
            ["CpuPowerCapMax_Balanced_AC"] = "45,65",
            ["CrashGuard_ActiveDirty"] = 3,
            ["CrashGuard_Dirty_GpuOc"] = 1,
            ["CrashGuard_BootUtc"] = "2026-12-12T06:00:00Z",
            ["SceneRequest"] = "gaming",
            ["ActiveScene"] = "gaming",
            ["PawnIoAntiCheatPaused"] = 1,
            ["AutoAntiCheatPausedByAuto"] = 1,
            ["CpuPowerBackup_AC"] = "100",
            ["AppProfileActive"] = "CS2",
            ["DesktopLeft"] = 120
        };

        var json = SettingsBackupManager.SerializeBackup(input);
        var restored = SettingsBackupManager.DeserializeBackup(json);

        Assert.Equal("ru", restored["UiLanguage"]);
        Assert.Equal(1, restored["AutoAntiCheatEnabled"]);
        Assert.Equal("40:25,60:50,80:90", restored["CpuCurve_Balanced"]);
        Assert.Equal(120, restored["GpuCore_Turbo"]);
        Assert.Equal(1, restored["TelemetryOverlayEnabled"]);

        string[] excludedKeys =
        {
            "BiosAccessEnabled",
            "BiosDangerousEnabled",
            "ManageGpuClocks",
            "ManageAmdSmu",
            "AmdCoOffset",
            "AutoAntiCheatProcesses",
            "KbBootLogo",
            "KbBootLogoFile",
            "KbBootLogoSwitch",
            "CpuPowerCapConfigured",
            "CpuPowerCapWatts",
            "CpuPowerCapBurstWatts",
            "CpuPowerCapCeiling",
            "CpuPowerCapBurstCeiling",
            "CpuPowerCap_Turbo",
            "CpuPowerCapMax_Balanced_AC",
            "CrashGuard_ActiveDirty",
            "CrashGuard_Dirty_GpuOc",
            "CrashGuard_BootUtc",
            "SceneRequest",
            "ActiveScene",
            "PawnIoAntiCheatPaused",
            "AutoAntiCheatPausedByAuto",
            "CpuPowerBackup_AC",
            "AppProfileActive",
            "DesktopLeft"
        };

        foreach (var key in excludedKeys)
        {
            Assert.True(SettingsBackupManager.IsExcludedKey(key), $"Expected '{key}' to be excluded.");
            Assert.False(restored.ContainsKey(key), $"Expected '{key}' to be excluded from round-trip.");
        }

        // Also verify import directly rejects dangerous/opt-in/ESP/anti-cheat keys from hand-edited JSON.
        const string craftedImportJson = """
            {
              "Product": "N-Helper",
              "SchemaVersion": 1,
              "Settings": {
                "UiLanguage": { "Type": "string", "Value": "en" },
                "BiosAccessEnabled": { "Type": "int", "Value": "1" },
                "BiosDangerousEnabled": { "Type": "int", "Value": "1" },
                "ManageGpuClocks": { "Type": "int", "Value": "1" },
                "ManageAmdSmu": { "Type": "int", "Value": "1" },
                "AmdCoOffset": { "Type": "int", "Value": "-20" },
                "CpuPowerCap_Turbo": { "Type": "string", "Value": "30,45" },
                "CpuPowerCapConfigured": { "Type": "int", "Value": "1" },
                "KbBootLogo": { "Type": "int", "Value": "1" },
                "KbBootLogoFile": { "Type": "string", "Value": "AcerLogo.jpg" },
                "KbBootLogoSwitch": { "Type": "int", "Value": "0" },
                "AutoAntiCheatProcesses": { "Type": "string", "Value": "evil.exe" }
              }
            }
            """;

        var imported = SettingsBackupManager.DeserializeBackup(craftedImportJson);
        Assert.Single(imported);
        Assert.Equal("en", imported["UiLanguage"]);
    }

    [Theory]
    [InlineData("""{"SchemaVersion":1,"Settings":{"UiLanguage":{"Type":"string","Value":"en"}}}""")]
    [InlineData("""{"Product":"OtherApp","SchemaVersion":1,"Settings":{"UiLanguage":{"Type":"string","Value":"en"}}}""")]
    public void SettingsBackup_DeserializeBackup_RejectsMissingOrMismatchedProduct(string json)
    {
        Assert.Throws<InvalidDataException>(() => SettingsBackupManager.DeserializeBackup(json));
    }

    [Theory]
    [InlineData("""{"Product":"N-Helper","SchemaVersion":1,"Settings":{"GpuCore_Turbo":{"Type":"int","Value":"9999999999"}}}""")]
    [InlineData("""{"Product":"N-Helper","SchemaVersion":1,"Settings":{"GpuCore_Turbo":{"Type":"int","Value":"abc"}}}""")]
    [InlineData("""{"Product":"N-Helper","SchemaVersion":1,"Settings":{"GpuCore_Turbo":{"Type":"bool","Value":"true"}}}""")]
    public void SettingsBackup_DeserializeBackup_RejectsInvalidIntOrUnsupportedType(string json)
    {
        Assert.Throws<InvalidDataException>(() => SettingsBackupManager.DeserializeBackup(json));
    }

    [Fact]
    public void SettingsBackup_ExportToFile_CountsOnlyNonExcludedNonNullKeys()
    {
        var tempPath = Path.Combine(Path.GetTempPath(), $"nhelper-export-count-{Guid.NewGuid():N}.json");
        try
        {
            var fakeValues = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["UiLanguage"] = "en",
                ["AutoAntiCheatEnabled"] = 1,
                ["NullSetting"] = null,
                ["BiosAccessEnabled"] = 1,
                ["CpuPowerCap_Turbo"] = "35,45"
            };

            var res = SettingsBackupManager.ExportToFile(tempPath, () => fakeValues);
            Assert.True(res.Ok);
            Assert.Equal(2, res.Count);

            var restored = SettingsBackupManager.DeserializeBackup(File.ReadAllText(tempPath));
            Assert.Equal(2, restored.Count);
            Assert.Equal("en", restored["UiLanguage"]);
            Assert.Equal(1, restored["AutoAntiCheatEnabled"]);
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void SettingsBackup_ImportFromFile_RollsBackAndSkipsEventsOnPartialTrySaveFailure()
    {
        var store = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["UiLanguage"] = "en",
            ["AutoAntiCheatEnabled"] = 0
        };

        var backupJson = SettingsBackupManager.SerializeBackup(new Dictionary<string, object?>
        {
            ["AutoAntiCheatEnabled"] = 1,
            ["NewSettingKey"] = "custom",
            ["UiLanguage"] = "ru"
        });

        var tempPath = Path.Combine(Path.GetTempPath(), $"nhelper-import-rollback-{Guid.NewGuid():N}.json");
        try
        {
            File.WriteAllText(tempPath, backupJson);
            var eventsRaised = false;

            var result = SettingsBackupManager.ImportFromFile(
                tempPath,
                readAll: () => new Dictionary<string, object?>(store, StringComparer.OrdinalIgnoreCase),
                trySave: (key, value) =>
                {
                    if (string.Equals(key, "UiLanguage", StringComparison.OrdinalIgnoreCase))
                        return false;

                    store[key] = value;
                    return true;
                },
                deleteKey: key => store.Remove(key),
                raiseEvents: () => eventsRaised = true);

            Assert.False(result.Ok);
            Assert.Equal(0, result.Count);
            Assert.False(eventsRaised);

            // Prior key restored with exact int type; newly added key deleted.
            Assert.Equal(0, Assert.IsType<int>(store["AutoAntiCheatEnabled"]));
            Assert.Equal("en", Assert.IsType<string>(store["UiLanguage"]));
            Assert.False(store.ContainsKey("NewSettingKey"));
        }
        finally
        {
            if (File.Exists(tempPath)) File.Delete(tempPath);
        }
    }

    [Fact]
    public void SettingsManager_GetDouble_ParsesInvariantDotDecimalUnderCommaDecimalCulture()
    {
        var prevCulture = CultureInfo.CurrentCulture;
        var tempKey = $"_TestInvariantDouble_{Guid.NewGuid():N}";
        var savedToRegistry = false;

        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("ru-RU");

            Assert.Equal(3.14, SettingsManager.ConvertFromRegistryValue("3.14", -1.0), precision: 5);

            savedToRegistry = SettingsManager.TrySave(tempKey, "3.14");
            if (savedToRegistry)
                Assert.Equal(3.14, SettingsManager.Get(tempKey, -1.0), precision: 5);
        }
        finally
        {
            CultureInfo.CurrentCulture = prevCulture;
            if (savedToRegistry) SettingsManager.Delete(tempKey);
        }
    }

    [Fact]
    public void SettingsBackup_ImportFiltersLegacyTransientKeysFromOldJson()
    {
        const string legacyJson = """
            {
              "Product": "N-Helper",
              "SchemaVersion": 1,
              "Settings": {
                "UiLanguage": { "Type": "string", "Value": "ru" },
                "SceneRequest": { "Type": "string", "Value": "gaming" },
                "ActiveScene": { "Type": "string", "Value": "gaming" },
                "PawnIoAntiCheatPaused": { "Type": "int", "Value": "1" },
                "CpuPowerBackup_Scheme": { "Type": "string", "Value": "abc" },
                "CrashGuard_Dirty_AmdSmu": { "Type": "int", "Value": "1" }
              }
            }
            """;

        var parsed = SettingsBackupManager.DeserializeBackup(legacyJson);
        Assert.Single(parsed);
        Assert.Equal("ru", parsed["UiLanguage"]);
    }

    [Fact]
    public void AppProfileStore_SanitizesExtendedGamingFields()
    {
        var rules = new[]
        {
            new AppProfileRule
            {
                Executable = @"C:\Games\cs2.exe",
                DisplayName = "CS2",
                Profile = PowerProfile.Performance,
                RefreshHz = 165,
                LcdOverdrive = true,
                WinKeyLock = true,
                AmdSmuPreset = "balanced"
            },
            new AppProfileRule
            {
                Executable = "bad.exe",
                RefreshHz = 9999,
                AmdSmuPreset = "InvalidPreset"
            }
        };

        var clean = AppProfileStore.Sanitize(rules);
        Assert.Equal(2, clean.Count);
        Assert.Equal("cs2.exe", clean[0].Executable);
        Assert.Equal(165, clean[0].RefreshHz);
        Assert.True(clean[0].LcdOverdrive);
        Assert.True(clean[0].WinKeyLock);
        Assert.Equal("Balanced", clean[0].AmdSmuPreset);

        Assert.Equal(0, clean[1].RefreshHz);
        Assert.Equal("", clean[1].AmdSmuPreset);
    }

    [Fact]
    public void AmdCpuTelemetry_DecodesSvi3VoltageAndPmTableLimits()
    {
        // SVI3 VID = 180 -> 0.245 + 180 * 0.005 = 1.145 V
        ulong msrSvi3 = 180UL << 14;
        Assert.Equal(1.145, AmdCpuTelemetry.DecodeAmdCoreVoltageV(msrSvi3, isSvi3: true));

        // SVI2 VID = 64 -> 1.55 - 64 * 0.00625 = 1.150 V
        ulong msrSvi2 = 64UL << 14;
        Assert.Equal(1.15, AmdCpuTelemetry.DecodeAmdCoreVoltageV(msrSvi2, isSvi3: false));

        // Out-of-range VID rejected cleanly
        Assert.Null(AmdCpuTelemetry.DecodeAmdCoreVoltageV(0UL, isSvi3: true));

        // Universal mobile PM table header: [0]=STAPM limit, [2]=Fast limit, [4]=Slow limit
        var floats = new float[] { 45.0f, 28.4f, 65.0f, 31.2f, 54.0f, 29.0f };
        var (stapm, slow, fast) = AmdCpuTelemetry.ParsePmTableLimits(floats);
        Assert.Equal(45.0, stapm);
        Assert.Equal(54.0, slow);
        Assert.Equal(65.0, fast);
    }

    [Fact]
    public void StartupManager_ExtractsCommandFromScheduledTaskXml()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-16"?>
            <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
              <Actions Context="Author">
                <Exec>
                  <Command>"C:\NHelper\NHelper.exe"</Command>
                </Exec>
              </Actions>
            </Task>
            """;

        Assert.Equal(@"C:\NHelper\NHelper.exe", StartupManager.ExtractCommandFromTaskXml(xml));
        Assert.Null(StartupManager.ExtractCommandFromTaskXml(""));
        Assert.Null(StartupManager.ExtractCommandFromTaskXml("<not valid"));
    }

    [Fact]
    public void TelemetryOverlay_DetectsFullscreenWindowCoveringMonitor()
    {
        var mon1920 = new Rectangle(0, 0, 1920, 1200);
        var mon1280 = new Rectangle(0, 0, 1280, 960);

        Assert.True(TelemetryOverlayForm.IsWindowCoveringMonitor(new Rectangle(0, 0, 1920, 1200), mon1920));
        Assert.True(TelemetryOverlayForm.IsWindowCoveringMonitor(new Rectangle(-1, -1, 1922, 1202), mon1920));
        Assert.True(TelemetryOverlayForm.IsWindowCoveringMonitor(new Rectangle(0, 0, 1280, 960), mon1280));

        // Regular window or work-area-only window (taskbar visible) is not fullscreen.
        Assert.False(TelemetryOverlayForm.IsWindowCoveringMonitor(new Rectangle(0, 0, 1920, 1152), mon1920));
        Assert.False(TelemetryOverlayForm.IsWindowCoveringMonitor(new Rectangle(100, 100, 1280, 720), mon1920));
        Assert.False(TelemetryOverlayForm.IsWindowCoveringMonitor(Rectangle.Empty, mon1920));
    }

    [Fact]
    public void TelemetryOverlay_KeepsBarInsideBoundsAcrossResolutionsAndMonitors()
    {
        var areas = new[]
        {
            new Rectangle(0, 0, 1920, 1152),      // 1920x1200 desktop work area
            new Rectangle(0, 0, 1280, 960),       // 4:3 stretched fullscreen resolution
            new Rectangle(-1920, 0, 1920, 1080),  // secondary left monitor
            new Rectangle(0, 0, 800, 600)         // low-res fallback
        };

        var corners = new[] { "TopLeft", "TopRight", "BottomLeft", "BottomRight" };

        foreach (var area in areas)
        {
            foreach (var corner in corners)
            {
                var p = TelemetryOverlayForm.ComputePlacement(area, dpi: 120, corner, measuredTextWidth: 460f, measuredTextHeight: 18f);
                Assert.True(p.X >= area.Left, $"X out of left bound for {area} {corner}");
                Assert.True(p.Y >= area.Top, $"Y out of top bound for {area} {corner}");
                Assert.True(p.X + p.Width <= area.Right, $"Right edge overflow for {area} {corner}");
                Assert.True(p.Y + p.Height <= area.Bottom, $"Bottom edge overflow for {area} {corner}");
            }
        }

        // Narrow resolution + high DPI should shrink the font rather than overflowing.
        var tight = TelemetryOverlayForm.ComputePlacement(
            new Rectangle(0, 0, 640, 480),
            dpi: 144,
            "TopRight",
            measuredTextWidth: 720f,
            measuredTextHeight: 20f);
        Assert.True(tight.FontPx < 11.5f * 1.5f);
        Assert.True(tight.X >= 0 && tight.X + tight.Width <= 640);
    }

    [Fact]
    public void WinKeyLock_AutoRepeatKeyDownWhileHeldBeforeLock_DoesNotSwallowKeyUp()
    {
        const int wmKeyDown = 0x0100;
        const int wmKeyUp = 0x0101;
        const uint vkLWin = 0x5B;
        var suppressed = new HashSet<uint>();
        var passedDown = new HashSet<uint>();

        // 1. User holds LWin BEFORE lock engages.
        Assert.False(NitroKeyHook.ShouldSuppressWinKey(locked: false, wmKeyDown, vkLWin, suppressed, passedDown));

        // 2. Lock engages while LWin is still physically held -> auto-repeat WM_KEYDOWN is suppressed
        //    WITHOUT adding to suppressedDown, so Windows never receives repeat downs and still receives WM_KEYUP.
        Assert.True(NitroKeyHook.ShouldSuppressWinKey(locked: true, wmKeyDown, vkLWin, suppressed, passedDown));
        Assert.Empty(suppressed);

        // 3. User releases LWin -> WM_KEYUP MUST pass through so Windows never leaves Win stuck down.
        Assert.False(NitroKeyHook.ShouldSuppressWinKey(locked: true, wmKeyUp, vkLWin, suppressed, passedDown));
        Assert.Empty(passedDown);

        // 4. Next fresh press while locked is suppressed cleanly (both down and up).
        Assert.True(NitroKeyHook.ShouldSuppressWinKey(locked: true, wmKeyDown, vkLWin, suppressed, passedDown));
        Assert.True(NitroKeyHook.ShouldSuppressWinKey(locked: true, wmKeyUp, vkLWin, suppressed, passedDown));
        Assert.Empty(suppressed);
    }

    [Fact]
    public void ProcessEventWatcher_BuildWqlQuery_Includes14CharKernelPrefixesForLongExecutables()
    {
        var query = ProcessEventWatcher.BuildWqlQuery(
            "Win32_ProcessStopTrace",
            new[] { "Cyberpunk2077.exe", "VALORANT-Win64-Shipping.exe", "cs2.exe" });

        Assert.Contains("ProcessName = 'Cyberpunk2077.exe'", query);
        Assert.Contains("ProcessName = 'Cyberpunk2077.'", query);
        Assert.Contains("ProcessName = 'Cyberpunk2077.e'", query);
        Assert.Contains("ProcessName = 'VALORANT-Win64-Shipping.exe'", query);
        Assert.Contains("ProcessName = 'VALORANT-Win64'", query);
        Assert.Contains("ProcessName = 'cs2.exe'", query);
    }

    [Fact]
    public void ProcessEventWatcher_ResolveWatchedName_ResolvesTruncatedNamesAndFlagsAmbiguity()
    {
        var watched = new[] { "Cyberpunk2077.exe", "VALORANT-Win64-Shipping.exe" };
        Assert.Equal("Cyberpunk2077", ProcessEventWatcher.ResolveWatchedName("Cyberpunk2077.", watched));
        Assert.Equal("Cyberpunk2077", ProcessEventWatcher.ResolveWatchedName("Cyberpunk2077.exe", watched));
        Assert.Equal("VALORANT-Win64-Shipping", ProcessEventWatcher.ResolveWatchedName("VALORANT-Win64", watched));

        // Two rules sharing the same 14-char prefix return empty string so caller falls back to live Resync.
        var ambiguous = new[] { "LongGameTitle1A.exe", "LongGameTitle1B.exe" };
        Assert.Equal("", ProcessEventWatcher.ResolveWatchedName("LongGameTitle1", ambiguous));
    }

    [Fact]
    public void MicrophoneManager_PropVariant_MatchesWin32X64Size24Bytes()
    {
        Assert.Equal(24, System.Runtime.InteropServices.Marshal.SizeOf<PropVariant>());
    }

    [Fact]
    public void NLogoRenderer_RendersBadgeTrayIconAndValidMultiSizeIco()
    {
        using var bmp = NLogoRenderer.RenderBadgeBitmap(64, NTheme.PerformanceColor);
        Assert.Equal(64, bmp.Width);
        Assert.Equal(64, bmp.Height);
        // Center pixel sits on the white angular N stroke or orange badge (alpha > 0)
        Assert.True(bmp.GetPixel(32, 32).A > 200);
        // Corner pixel outside circular badge is transparent
        Assert.Equal(0, bmp.GetPixel(0, 0).A);

        using var icon = NLogoRenderer.CreateTrayIcon(PowerProfile.Performance, TrayIconStyle.Logo, 55, 32);
        Assert.Equal(32, icon.Width);

        var tempIco = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"nhelper-test-{System.Guid.NewGuid():N}.ico");
        try
        {
            NLogoRenderer.WriteMultiSizeIco(tempIco);
            var bytes = System.IO.File.ReadAllBytes(tempIco);
            Assert.True(bytes.Length > 2048);
            // ICONDIR header: 00 00 01 00 07 00 (7 resolutions: 16..256 px)
            Assert.Equal(0, bytes[0]);
            Assert.Equal(0, bytes[1]);
            Assert.Equal(1, bytes[2]);
            Assert.Equal(0, bytes[3]);
            Assert.Equal(7, bytes[4]);
        }
        finally
        {
            if (System.IO.File.Exists(tempIco)) System.IO.File.Delete(tempIco);
        }
    }
}
