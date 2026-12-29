using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using NHelper.Diagnostics;
using NHelper.Engine;
using NHelper.Enums;
using NHelper.Managers;
using NHelper.Simulation;
using NHelper.Ui;
using Xunit;

namespace NHelper.Tests;

[Collection("AppEventsStatic")]
public sealed class SimulationModelMatrixTests
{
    public static TheoryData<string> BuiltInArchetypeIds()
    {
        var data = new TheoryData<string>();
        foreach (var profile in SimulationCatalog.All)
            data.Add(profile.Id);
        return data;
    }

    [Theory]
    [MemberData(nameof(BuiltInArchetypeIds))]
    public void BuiltInArchetype_SmokeTestPassesAndMatchesExpectedContract(string archetypeId)
    {
        Assert.True(
            SimulationCatalog.TryGet(archetypeId, out var profile) && profile != null,
            $"Archetype '{archetypeId}' was not found in SimulationCatalog.");

        var result = SimulationSmokeRunner.SmokeTestProfile(profile!);

        Assert.True(
            result.Passed,
            $"Smoke test failed for '{profile.Id}' ({profile.ModelName}): {string.Join(" | ", result.Failures)}");
        Assert.Empty(result.Failures);
        Assert.Empty(result.Warnings);

        var (expectedChannel, expectedBootLogo, expectedRowA1b) = GetExpectedContract(profile.Id);

        Assert.Equal(expectedChannel, result.Channel);
        switch (expectedChannel)
        {
            case PowerModeChannel.WindowsPowerPlan:
                Assert.Contains(PowerProfile.Quiet, result.ExposedModes);
                Assert.Contains(PowerProfile.Balanced, result.ExposedModes);
                Assert.Contains(PowerProfile.Performance, result.ExposedModes);
                Assert.Equal(0, result.Wmi0BWrites);
                Assert.True(
                    result.PowerPlanWrites > 0,
                    $"Expected PowerPlanWrites > 0 for '{profile.Id}', got {result.PowerPlanWrites}.");
                break;

            case PowerModeChannel.Wmi:
                Assert.True(
                    result.Wmi0BWrites > 0,
                    $"Expected Wmi0BWrites > 0 for '{profile.Id}', got {result.Wmi0BWrites}.");
                break;

            case PowerModeChannel.EcHid:
                Assert.Contains(PowerProfile.Quiet, result.ExposedModes);
                Assert.Contains(PowerProfile.Balanced, result.ExposedModes);
                Assert.Contains(PowerProfile.Performance, result.ExposedModes);
                Assert.Contains(PowerProfile.Turbo, result.ExposedModes);
                Assert.DoesNotContain(PowerProfile.Eco, result.ExposedModes); // Eco is battery-only (DC)
                Assert.Equal(0, result.Wmi0BWrites);
                break;
        }

        Assert.Equal(result.BootLogoSupported, result.BootLogoUiEnabled);
        Assert.Equal(expectedBootLogo, result.BootLogoSupported);
        Assert.Equal(expectedBootLogo, result.BootLogoUiEnabled);
        Assert.Equal(expectedRowA1b, result.RowA1bVisible);
    }

    [Fact]
    public void An515_45_UsesWindowsPowerPlan_ZeroWmi0BWrites_ShowsRowA1b_DisablesBootLogo()
    {
        RunOnSta(() =>
        {
            using var session = new SimulationSession(SimulationCatalog.An515_45);
            NHelperEngine? engine = null;
            MainPopupForm? popup = null;
            ExtraForm? extra = null;

            try
            {
                engine = new NHelperEngine(previewMode: false);
                engine.Start();
                PumpUntilComplete(engine.WaitForStartupPipelineForTestAsync());
                PumpUntilComplete(engine.PollTelemetryOnceForTestAsync());

                var caps = AcerCapabilitiesProvider.Current;
                Assert.Equal(PowerModeChannel.WindowsPowerPlan, caps.PowerModeChannel);

                var exposed = AcerWmiManager.AllowedProfileChoices(isOnline: true);
                Assert.Contains(PowerProfile.Quiet, exposed);
                Assert.Contains(PowerProfile.Balanced, exposed);
                Assert.Contains(PowerProfile.Performance, exposed);
                Assert.DoesNotContain(PowerProfile.Turbo, exposed);

                foreach (var mode in exposed)
                {
                    PumpUntilComplete(engine.SetPowerModeAsync(mode, showOsd: false, trigger: "test"));
                    Application.DoEvents();
                }

                Assert.Equal(0, session.Backend.Wmi0BWriteCount);
                Assert.Empty(session.Backend.Wmi0BWrites);
                Assert.True(session.Backend.PowerPlanWriteCount > 0);
                Assert.Contains(
                    session.Backend.CommandLog,
                    entry => entry.StartsWith("[SIM PowerPlan]", StringComparison.Ordinal));

                engine.SetRgbBrightness(75);
                engine.SetRgbKeyboard(KeyboardEffect.Static, NTheme.NitroOrangeAccent, 100);
                Application.DoEvents();

                Assert.True(session.Backend.RgbWrites > 0);
                Assert.Contains(
                    session.Backend.CommandLog,
                    entry => entry.StartsWith("[SIM WMI]", StringComparison.Ordinal) &&
                             (entry.Contains("SetGamingKBBacklight", StringComparison.Ordinal) ||
                              entry.Contains("SetGamingRgbKb", StringComparison.Ordinal) ||
                              entry.Contains("SetGamingLED", StringComparison.Ordinal)));

                popup = CreateOffscreenMainPopup(engine);
                Assert.True(popup.IsRgbQuickBrightnessRowVisibleForTest);

                extra = CreateOffscreenExtraForm(engine);
                PumpUntilComplete(extra.WaitForBootLogoProbeForTestAsync());
                Application.DoEvents();

                Assert.False(BootLogo.IsSupported);
                Assert.False(extra.IsBootLogoButtonEnabledForTest);
            }
            finally
            {
                DisposeFormSafely(extra);
                DisposeFormSafely(popup);
                engine?.Dispose();
                Application.DoEvents();
            }
        });
    }

    [Fact]
    public void Anv16_41_UsesWmi_InvertedWinLockByte3_HidesRowA1b_EnablesBootLogo()
    {
        RunOnSta(() =>
        {
            using var session = new SimulationSession(SimulationCatalog.Anv16_41);
            NHelperEngine? engine = null;
            MainPopupForm? popup = null;
            ExtraForm? extra = null;

            try
            {
                engine = new NHelperEngine(previewMode: false);
                engine.Start();
                PumpUntilComplete(engine.WaitForStartupPipelineForTestAsync());
                PumpUntilComplete(engine.PollTelemetryOnceForTestAsync());

                var caps = AcerCapabilitiesProvider.Current;
                Assert.Equal(PowerModeChannel.Wmi, caps.PowerModeChannel);

                foreach (var mode in AcerWmiManager.AllowedProfileChoices(isOnline: true))
                {
                    PumpUntilComplete(engine.SetPowerModeAsync(mode, showOsd: false, trigger: "test"));
                    Application.DoEvents();
                }

                Assert.True(session.Backend.Wmi0BWriteCount > 0);
                Assert.NotEmpty(session.Backend.Wmi0BWrites);
                Assert.Contains(
                    session.Backend.CommandLog,
                    entry => entry.StartsWith("[SIM WMI] SetGamingMiscSetting(", StringComparison.Ordinal));

                popup = CreateOffscreenMainPopup(engine);
                Assert.False(popup.IsRgbQuickBrightnessRowVisibleForTest);

                extra = CreateOffscreenExtraForm(engine);
                PumpUntilComplete(extra.WaitForBootLogoProbeForTestAsync());
                Application.DoEvents();

                Assert.True(BootLogo.IsSupported);
                Assert.True(extra.IsBootLogoButtonEnabledForTest);

                // Verify exact inverted byte 3 wire semantics on SetGamingProfile and GetGamingProfile(0):
                // byte 3 == 0 -> locked (WinLock ON), byte 3 == 1 -> unlocked (WinLock OFF).
                session.Backend.ClearCommandLog();

                Assert.True(AcerWmiManager.SetHardwareWinLock(true));
                Assert.True(session.Backend.WinLock);
                Assert.Contains("[SIM WMI] SetGamingProfile(0x2)", session.Backend.CommandLog);

                var rawLocked = session.Backend.WmiTransport.ReadGamingMethod(AcerWmiProtocol.GetGamingProfile, 0);
                Assert.NotNull(rawLocked);
                Assert.Equal(0UL, (rawLocked!.Value >> AcerWmiProtocol.WinLockProfileByteShift) & 0xFFUL);
                Assert.True(AcerWmiManager.GetHardwareWinLock());

                Assert.True(AcerWmiManager.SetHardwareWinLock(false));
                Assert.False(session.Backend.WinLock);
                Assert.Contains("[SIM WMI] SetGamingProfile(0x1000002)", session.Backend.CommandLog);

                var rawUnlocked = session.Backend.WmiTransport.ReadGamingMethod(AcerWmiProtocol.GetGamingProfile, 0);
                Assert.NotNull(rawUnlocked);
                Assert.Equal(1UL, (rawUnlocked!.Value >> AcerWmiProtocol.WinLockProfileByteShift) & 0xFFUL);
                Assert.False(AcerWmiManager.GetHardwareWinLock());
            }
            finally
            {
                DisposeFormSafely(extra);
                DisposeFormSafely(popup);
                engine?.Dispose();
                Application.DoEvents();
            }
        });
    }

    [Fact]
    public void SimulationSession_IsolatesSettingsAndRecordsCommandPrefixes()
    {
        var token = Guid.NewGuid().ToString("N");
        var seedKey = $"SimTest_Seed_{token}";
        var sentinelKey = $"SimTest_Sentinel_{token}";

        var prevTag = Logger.SimulationTag;
        Assert.False(SimulationRuntime.IsActive);
        Assert.Equal("ABSENT", SettingsManager.Get(seedKey, "ABSENT"));
        Assert.Equal("ABSENT", SettingsManager.Get(sentinelKey, "ABSENT"));

        var profile = SimulationCatalog.An16s_61 with
        {
            SeedSettings = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                [seedKey] = "SeededInMemory"
            }
        };

        IReadOnlyList<string> recordedCommands;
        using (var session = new SimulationSession(profile))
        {
            Assert.True(SimulationRuntime.IsActive);
            Assert.Equal(session.Tag, Logger.SimulationTag);
            Assert.Contains("[SIMULATION:", Logger.SimulationTag ?? string.Empty, StringComparison.Ordinal);

            Assert.Equal("SeededInMemory", SettingsManager.Get(seedKey, "ABSENT"));
            SettingsManager.Save(sentinelKey, "WrittenInsideSimulation");
            Assert.Equal("WrittenInsideSimulation", SettingsManager.Get(sentinelKey, "ABSENT"));

            // Exercise all 4 simulated transport prefixes through the real virtual backend.
            Assert.True(AcerWmiManager.SetHardwareWinLock(true));
            Assert.Equal(0u, session.Backend.PowerSchemeBackend.SetActiveOverlayScheme(Guid.NewGuid()));
            Assert.NotNull(session.Backend.Smu.SendRyzenRsmuCommand(
                AmdRyzenSmuManager.PsmuCmdSetStapmFallback, 55_000UL, 0, 0, 0, 0, 0));
            Assert.True(session.Backend.EcHidTransport.SetMode(PowerProfile.Performance));

            recordedCommands = session.Backend.CommandLog;
        }

        Assert.False(SimulationRuntime.IsActive);
        Assert.Equal(prevTag, Logger.SimulationTag);
        Assert.Equal("ABSENT", SettingsManager.Get(seedKey, "ABSENT"));
        Assert.Equal("ABSENT", SettingsManager.Get(sentinelKey, "ABSENT"));

        Assert.Contains(recordedCommands, c => c.StartsWith("[SIM WMI] ", StringComparison.Ordinal));
        Assert.Contains(recordedCommands, c => c.StartsWith("[SIM PowerPlan] ", StringComparison.Ordinal));
        Assert.Contains(recordedCommands, c => c.StartsWith("[SIM SMU] ", StringComparison.Ordinal));
        Assert.Contains(recordedCommands, c => c.StartsWith("[SIM EC] ", StringComparison.Ordinal));
    }

    [Fact]
    public void SmokeRunReport_GroupsArchetypesAndFormatsMarkdown()
    {
        var clone = SimulationCatalog.Anv16_41 with
        {
            Id = "anv16-41-clone",
            ModelName = "Nitro ANV16-41 Clone",
            SourceDescription = "synthetic-clone"
        };

        var profiles = new[]
        {
            SimulationCatalog.Anv16_41,
            clone,
            SimulationCatalog.An515_45
        };

        var report = SimulationSmokeRunner.RunProfiles(
            profiles,
            skippedFiles: ["RGBDevice.ini", "DPS.ini"],
            loaderWarnings: Array.Empty<string>(),
            builtInCount: 2,
            iniCount: 1);

        Assert.True(report.AllPassed);
        Assert.Equal(3, report.PassCount);
        Assert.Equal(0, report.FailCount);
        Assert.Equal(0, report.WarningCount);
        Assert.Equal(2, report.UniqueArchetypeCount);

        var markdown = report.FormatMarkdown();

        Assert.Contains("# N-Helper Simulation Smoke Report", markdown, StringComparison.Ordinal);
        Assert.Contains("- **Total models tested:** 3 (2 built-in + 1 INI)", markdown, StringComparison.Ordinal);
        Assert.Contains("- **Unique archetypes:** 2", markdown, StringComparison.Ordinal);
        Assert.Contains(
            "| Archetype | Gen | Channel | Modes | Keyboard | BootLogo | MUX | Models | Status | Sample Models |",
            markdown,
            StringComparison.Ordinal);
        Assert.Contains("| 2 | PASS | Nitro ANV16-41, Nitro ANV16-41 Clone |", markdown, StringComparison.Ordinal);
        Assert.Contains("Nitro AN515-45", markdown, StringComparison.Ordinal);
        Assert.Contains("### Failures", markdown, StringComparison.Ordinal);
        Assert.Contains("### Warnings / Anomalies", markdown, StringComparison.Ordinal);
        Assert.Contains("### Skipped Non-Model INI Files (2)", markdown, StringComparison.Ordinal);
        Assert.Contains("`RGBDevice.ini`", markdown, StringComparison.Ordinal);
        Assert.Contains("`DPS.ini`", markdown, StringComparison.Ordinal);
    }

    [Fact]
    public void Priority3_Wmi0BFallback_When0AUnsupportedOnModernSmbios_SelectsWmiAndPassesSmoke()
    {
        var profile = SimulationCatalog.An515_58 with
        {
            Id = "an515-58-priority3",
            SupportedProfiles = SupportedProfilesSpec.Unsupported()
        };

        var result = SimulationSmokeRunner.SmokeTestProfile(profile);

        Assert.True(
            result.Passed,
            $"Priority 3 WMI 0x0B fallback smoke test failed: {string.Join(" | ", result.Failures)}");
        Assert.Empty(result.Failures);
        Assert.Empty(result.Warnings);
        Assert.Equal(PowerModeChannel.Wmi, result.Channel);
        Assert.False(result.SupportedProfilesStatusOk);
        Assert.True(result.Wmi0BWrites > 0);
        Assert.Contains(PowerProfile.Quiet, result.ExposedModes);
        Assert.Contains(PowerProfile.Balanced, result.ExposedModes);
        Assert.Contains(PowerProfile.Performance, result.ExposedModes);
        Assert.DoesNotContain(PowerProfile.Turbo, result.ExposedModes);
    }

    [Fact]
    public void SmokeTestProfile_CapturesLoggerWarnAndError_IntoWarningsAndFailures_WithDeduplication()
    {
        var prevHook = SimulationSmokeRunner.OnSmokeProfileBeforeLogCollectForTest;
        try
        {
            SimulationSmokeRunner.OnSmokeProfileBeforeLogCollectForTest = () =>
            {
                Logger.Warn("Synthetic smoke poll warning A");
                Logger.Warn("Synthetic smoke poll warning A");
                Logger.Warn("Synthetic smoke warning B");
                Logger.Error("Synthetic smoke fatal error", new InvalidOperationException("boom"));
                Logger.Error("Synthetic smoke fatal error", new InvalidOperationException("boom"));
            };

            var result = SimulationSmokeRunner.SmokeTestProfile(SimulationCatalog.Anv15_41);

            Assert.False(result.Passed);
            Assert.Contains(result.Warnings, w => w == "Logger WARN: Synthetic smoke poll warning A");
            Assert.Contains(result.Warnings, w => w == "Logger WARN: Synthetic smoke warning B");
            Assert.Equal(1, result.Warnings.Count(w => w == "Logger WARN: Synthetic smoke poll warning A"));
            Assert.Single(result.Failures, f =>
                f.StartsWith("Logger ERROR: Synthetic smoke fatal error", StringComparison.Ordinal) &&
                f.Contains("InvalidOperationException: boom", StringComparison.Ordinal));
        }
        finally
        {
            SimulationSmokeRunner.OnSmokeProfileBeforeLogCollectForTest = prevHook;
        }
    }

    [Fact]
    public void TryParseSmokeReplayZips_And_SmokeRunWithReplayZip_PassesAndReportsDetails()
    {
        Assert.True(Program.TryParseSmokeReplayZips(
            ["--simulate-smoke", "--replay-zip", @"C:\tmp\a.zip", @"--replay-zip=C:\tmp\b.zip"],
            out var parsedZips,
            out var parseError));
        Assert.Null(parseError);
        Assert.Equal([@"C:\tmp\a.zip", @"C:\tmp\b.zip"], parsedZips);

        Assert.False(Program.TryParseSmokeReplayZips(["--simulate-smoke", "--replay-zip"], out _, out var missingErr));
        Assert.NotNull(missingErr);

        string tempZip = Path.Combine(Path.GetTempPath(), $"nhelper-smoke-replay-{Guid.NewGuid():N}.zip");
        try
        {
            using (var zip = ZipFile.Open(tempZip, ZipArchiveMode.Create))
            {
                var summary = zip.CreateEntry("summary.txt");
                using (var sw = new StreamWriter(summary.Open()))
                {
                    sw.WriteLine("Model: Nitro ANV15-41 (V1.14)");
                    sw.WriteLine("CPU: AMD Ryzen 7 7735HS");
                    sw.WriteLine("GPU: NVIDIA GeForce RTX 4050 Laptop GPU");
                    sw.WriteLine("OS: Windows 11");
                    sw.WriteLine("Mode: Balanced | Channel: Wmi");
                    sw.WriteLine("Telemetry: CPU 48C / 2100 RPM; GPU 41C / 1900 RPM");
                }

                var wmi = zip.CreateEntry("acer-wmi.json");
                using (var sw = new StreamWriter(wmi.Open()))
                {
                    sw.Write("""
                        {
                          "hardwareSupported": true,
                          "gamingClassAvailable": true,
                          "gamingMethods": [
                            "GetGamingMiscSetting",
                            "SetGamingMiscSetting",
                            "GetGamingFanBehavior",
                            "SetGamingFanBehavior",
                            "SetGamingFanSpeed",
                            "GetGamingSysInfo",
                            "GetGamingProfile",
                            "SetGamingProfile"
                          ],
                          "batteryClassAvailable": true,
                          "batteryMethods": ["SetBatteryHealthControl", "GetBatteryHealthControlStatus"],
                          "supportedProfiles": { "raw": 4864, "statusOk": true, "bitmap": 19 },
                          "telemetry": { "cpuTemperatureC": 48, "cpuFanRpm": 2100, "gpuTemperatureC": 41, "gpuFanRpm": 1900 }
                        }
                        """);
                }
            }

            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            int exitCode = SimulationSmokeRunner.Run(Array.Empty<string>(), [tempZip], stdout, stderr);
            string md = stdout.ToString();

            Assert.True(exitCode == 0, $"Smoke run returned {exitCode}. stderr='{stderr}'\n{md}");
            Assert.Equal(string.Empty, stderr.ToString());
            Assert.Contains("10 built-in + 0 INI + 1 replay ZIP", md, StringComparison.Ordinal);
            Assert.Contains("### Replay ZIP Resolved Details (1)", md, StringComparison.Ordinal);
            Assert.Contains("Nitro ANV15-41", md, StringComparison.Ordinal);
        }
        finally
        {
            try { if (File.Exists(tempZip)) File.Delete(tempZip); }
            catch { }
        }
    }

    private static (PowerModeChannel Channel, bool BootLogo, bool RowA1b) GetExpectedContract(string id) => id switch
    {
        "an515-45" => (PowerModeChannel.WindowsPowerPlan, false, true),
        "an515-42" => (PowerModeChannel.WindowsPowerPlan, false, false),
        "an515-58" => (PowerModeChannel.Wmi, false, true),
        "anv15-41" => (PowerModeChannel.Wmi, false, false),
        "anv16-41" => (PowerModeChannel.Wmi, true, false),
        "an16-41" => (PowerModeChannel.Wmi, true, true),
        "ph16-71" => (PowerModeChannel.Wmi, true, false),
        "ptx17-71" => (PowerModeChannel.Wmi, true, false),
        "ph315-55" => (PowerModeChannel.Wmi, true, false),
        "an16s-61" => (PowerModeChannel.EcHid, true, false),
        _ => throw new InvalidOperationException($"Unmapped built-in archetype ID '{id}' in matrix expectations.")
    };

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

    private static ExtraForm CreateOffscreenExtraForm(NHelperEngine engine)
    {
        var extra = new ExtraForm(engine, () => { })
        {
            StartPosition = FormStartPosition.Manual,
            Location = new Point(-32000, -32000),
            ShowInTaskbar = false
        };
        extra.Show();
        extra.PerformLayout();
        extra.Refresh();
        Application.DoEvents();
        return extra;
    }

    private static void DisposeFormSafely(Form? form)
    {
        if (form == null || form.IsDisposed) return;
        form.Hide();
        form.Dispose();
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
        })
        {
            IsBackground = true,
            Name = "SimulationMatrixTest-STA"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        captured?.Throw();
    }

    private static void PumpUntilComplete(Task task, int timeoutMs = 15_000)
    {
        var sw = Stopwatch.StartNew();
        while (!task.IsCompleted)
        {
            Application.DoEvents();
            if (task.IsCompleted)
                break;

            if (sw.ElapsedMilliseconds >= timeoutMs)
                throw new TimeoutException($"Timed out after {timeoutMs} ms waiting for async operation.");

            Thread.Sleep(5);
        }

        Application.DoEvents();
        task.GetAwaiter().GetResult();
    }

    [Fact]
    public async Task BatteryCalibration_InSimulation_RoutesExclusivelyToSimulatedPowerBackend_AndHandlesSeededBackupRecovery()
    {
        var schemeGuid = CpuPowerManager.BalancedSchemeGuid;
        string acStandbyKey = $"{BatteryCalibrationManager.PowerBackupPrefix}{schemeGuid:D}_AC_STANDBYIDLE";
        string dcStandbyKey = $"{BatteryCalibrationManager.PowerBackupPrefix}{schemeGuid:D}_DC_STANDBYIDLE";

        var profile = SimulationCatalog.Anv16_41 with
        {
            SeedSettings = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                [acStandbyKey] = 600,
                [dcStandbyKey] = 300
            }
        };

        using var session = new SimulationSession(profile);

        var recovery = await BatteryCalibrationManager.RecoverPowerSchemeIfIdleAsync();
        Assert.True(recovery.Completed);
        Assert.True(session.Backend.PowerPlanWriteCount > 0);
        Assert.Contains(session.Backend.CommandLog, c => c.Contains("[SIM PowerPlan]", StringComparison.Ordinal));
        Assert.DoesNotContain(SettingsManager.GetValueNames(), n => n.StartsWith(BatteryCalibrationManager.PowerBackupPrefix, StringComparison.OrdinalIgnoreCase));

        Assert.Equal(0u, session.Backend.PowerSchemeBackend.ReadAcValueIndex(
            schemeGuid, BatteryCalibrationManager.SleepSubgroupGuid, BatteryCalibrationManager.StandbyIdleGuid, out var restoredAc));
        Assert.Equal(600u, restoredAc);

        int writesBeforeStart = session.Backend.PowerPlanWriteCount;
        var started = await BatteryCalibrationManager.StartAsync();
        Assert.True(started.Ok, started.Message);
        Assert.True(session.Backend.PowerPlanWriteCount > writesBeforeStart);

        session.Backend.IsAcOnline = true;
        session.Backend.BatteryPercent = 72;
        var progressText = BatteryCalibrationManager.GetLiveProgressText(running: true);
        Assert.Contains("72%", progressText, StringComparison.Ordinal);

        int writesBeforeStop = session.Backend.PowerPlanWriteCount;
        var stopped = await BatteryCalibrationManager.StopAsync();
        Assert.True(stopped.Ok, stopped.Message);
        Assert.True(session.Backend.PowerPlanWriteCount > writesBeforeStop);
        Assert.DoesNotContain(SettingsManager.GetValueNames(), n => n.StartsWith(BatteryCalibrationManager.PowerBackupPrefix, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AcerBiosManager_LoadDefaults_IsBlockedInSimulationMode()
    {
        using var session = new SimulationSession(SimulationCatalog.Anv16_41);

        var direct = AcerBiosManager.LoadDefaults(password: "", bitlockerWarningConfirmed: true);
        Assert.Equal(BiosChangeResult.NotAllowed, direct.Result);

        bool prompted = false;
        var confirmed = await AcerBiosManager.LoadDefaultsWithConfirmationAsync(
            (_, _) =>
            {
                prompted = true;
                return true;
            });

        Assert.False(prompted);
        Assert.Equal(BiosChangeResult.NotAllowed, confirmed.Result);
    }

    [Fact]
    public async Task DiagnosticsCollector_AndSnapshots_AreIsolatedInSimulationMode()
    {
        using var session = new SimulationSession(SimulationCatalog.Anv16_41);

        await Assert.ThrowsAsync<InvalidOperationException>(() => DiagnosticsCollector.ExportAsync());

        var sysSnap = SystemInfoManager.GetDiagnosticsSnapshot();
        Assert.Single(sysSnap);
        Assert.True(sysSnap.TryGetValue("simulated", out var sysSim) && sysSim is true);

        var dispSnap = DisplayManager.GetDiagnosticsSnapshot();
        Assert.Single(dispSnap);
        Assert.True(dispSnap.TryGetValue("simulated", out var dispSim) && dispSim is true);

        var dtsSnap = DtsTrueHarmony.GetDiagnosticsSnapshot();
        Assert.Single(dtsSnap);
        Assert.True(dtsSnap.TryGetValue("simulated", out var dtsSim) && dtsSim is true);

        RunOnSta(() =>
        {
            NHelperEngine? engine = null;
            ExtraForm? extra = null;
            try
            {
                engine = new NHelperEngine(previewMode: false);
                engine.Start();
                PumpUntilComplete(engine.WaitForStartupPipelineForTestAsync());

                extra = CreateOffscreenExtraForm(engine);
                var btnDiagField = typeof(ExtraForm).GetField("_btnDiag", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
                Assert.NotNull(btnDiagField);
                var btnDiag = Assert.IsType<Control>(btnDiagField!.GetValue(extra), exactMatch: false);
                Assert.False(btnDiag.Enabled);
            }
            finally
            {
                DisposeFormSafely(extra);
                engine?.Dispose();
            }
        });
    }
}
