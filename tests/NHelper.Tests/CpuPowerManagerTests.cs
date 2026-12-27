using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using NHelper.Engine;
using NHelper.Enums;
using NHelper.Localization;
using NHelper.Managers;
using NHelper.Ui;
using NHelper.Ui.Controls;
using Xunit;

namespace NHelper.Tests;

[Collection("AppEventsStatic")]
public class CpuPowerManagerTests
{
    private static readonly Guid TestSchemeGuid = new("381b4222-f694-41f0-9685-ff5bb260df2e");

    private sealed class FakePowerSchemeBackend : CpuPowerManager.IPowerSchemeBackend
    {
        public Guid ActiveScheme { get; set; } = TestSchemeGuid;
        public uint GetActiveSchemeResult { get; set; }
        public uint SetActiveSchemeResult { get; set; }
        public uint? ReadErrorOverride { get; set; }
        public uint? WritePrimaryAcErrorOverride { get; set; }
        public uint? WritePrimaryDcErrorOverride { get; set; }
        public uint WriteSecondaryError { get; set; } = 2; // ERROR_FILE_NOT_FOUND (AMD default)
        public bool IgnoreWritesOnReadback { get; set; }

        public Dictionary<(Guid Setting, bool IsAc), uint> Values { get; } = new();
        public List<(Guid Scheme, Guid Subgroup, Guid Setting, bool IsAc, uint Value)> WriteCalls { get; } = new();
        public List<Guid> SetActiveCalls { get; } = new();
        public List<Guid> EnumeratedSchemes { get; } = new();
        public List<Guid> SetOverlayCalls { get; } = new();
        public uint SetOverlayResult { get; set; }
        public uint GetActualOverlayResult { get; set; } = 1168;
        public uint GetEffectiveOverlayResult { get; set; } = 1168;
        public Guid ActiveOverlay { get; set; } = Guid.Empty;
        public List<string> PowerCfgCalls { get; } = new();
        public int GetActiveSchemeCallCount { get; private set; }
        public int ReadCallCount { get; private set; }

        public Func<string, (int ExitCode, string StdOut, string StdErr)>? PowerCfgHandler { get; set; }

        public void SetValue(Guid setting, uint ac, uint dc)
        {
            Values[(setting, true)] = ac;
            Values[(setting, false)] = dc;
        }

        public uint GetActiveScheme(out Guid schemeGuid)
        {
            GetActiveSchemeCallCount++;
            schemeGuid = GetActiveSchemeResult == 0 ? ActiveScheme : Guid.Empty;
            return GetActiveSchemeResult;
        }

        public uint ReadAcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid powerSettingGuid, out uint valueIndex)
        {
            ReadCallCount++;
            if (ReadErrorOverride.HasValue)
            {
                valueIndex = 0;
                return ReadErrorOverride.Value;
            }

            if (Values.TryGetValue((powerSettingGuid, true), out valueIndex))
                return 0;

            valueIndex = 0;
            return 2;
        }

        public uint ReadDcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid powerSettingGuid, out uint valueIndex)
        {
            ReadCallCount++;
            if (ReadErrorOverride.HasValue)
            {
                valueIndex = 0;
                return ReadErrorOverride.Value;
            }

            if (Values.TryGetValue((powerSettingGuid, false), out valueIndex))
                return 0;

            valueIndex = 0;
            return 2;
        }

        public uint WriteAcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid powerSettingGuid, uint valueIndex)
        {
            WriteCalls.Add((schemeGuid, subGroupGuid, powerSettingGuid, true, valueIndex));

            if (IsSecondary(powerSettingGuid))
            {
                if (WriteSecondaryError != 0)
                    return WriteSecondaryError;
                if (!IgnoreWritesOnReadback)
                    Values[(powerSettingGuid, true)] = valueIndex;
                return 0;
            }

            if (WritePrimaryAcErrorOverride.HasValue && WritePrimaryAcErrorOverride.Value != 0)
                return WritePrimaryAcErrorOverride.Value;

            if (!IgnoreWritesOnReadback)
                Values[(powerSettingGuid, true)] = valueIndex;
            return 0;
        }

        public uint WriteDcValueIndex(Guid schemeGuid, Guid subGroupGuid, Guid powerSettingGuid, uint valueIndex)
        {
            WriteCalls.Add((schemeGuid, subGroupGuid, powerSettingGuid, false, valueIndex));

            if (IsSecondary(powerSettingGuid))
            {
                if (WriteSecondaryError != 0)
                    return WriteSecondaryError;
                if (!IgnoreWritesOnReadback)
                    Values[(powerSettingGuid, false)] = valueIndex;
                return 0;
            }

            if (WritePrimaryDcErrorOverride.HasValue && WritePrimaryDcErrorOverride.Value != 0)
                return WritePrimaryDcErrorOverride.Value;

            if (!IgnoreWritesOnReadback)
                Values[(powerSettingGuid, false)] = valueIndex;
            return 0;
        }

        public uint SetActiveScheme(Guid schemeGuid)
        {
            SetActiveCalls.Add(schemeGuid);
            if (SetActiveSchemeResult == 0)
                ActiveScheme = schemeGuid;
            return SetActiveSchemeResult;
        }

        public IReadOnlyList<Guid> EnumerateSchemes() => EnumeratedSchemes.ToArray();

        public uint SetActiveOverlayScheme(Guid overlayGuid)
        {
            SetOverlayCalls.Add(overlayGuid);
            if (SetOverlayResult == 0)
                ActiveOverlay = overlayGuid;
            return SetOverlayResult;
        }

        public uint GetActualOverlayScheme(out Guid overlayGuid)
        {
            overlayGuid = GetActualOverlayResult == 0 ? ActiveOverlay : Guid.Empty;
            return GetActualOverlayResult;
        }

        public uint GetEffectiveOverlayScheme(out Guid overlayGuid)
        {
            overlayGuid = GetEffectiveOverlayResult == 0 ? ActiveOverlay : Guid.Empty;
            return GetEffectiveOverlayResult;
        }

        public (int ExitCode, string StdOut, string StdErr) RunPowerCfg(string arguments)
        {
            PowerCfgCalls.Add(arguments);
            if (PowerCfgHandler != null)
                return PowerCfgHandler(arguments);

            return (1, string.Empty, "powercfg mock not configured");
        }

        private static bool IsSecondary(Guid settingGuid) =>
            settingGuid == CpuPowerManager.Epp1SettingGuid ||
            settingGuid == CpuPowerManager.Boost1SettingGuid;
    }

    private sealed class FailingBackupStore : CpuPowerManager.IPowerBackupStore
    {
        public string[] GetValueNames() => Array.Empty<string>();
        public int GetInt(string key, int defaultValue) => defaultValue;
        public bool TrySaveInt(string key, int value) => false;
        public void Delete(string key) { }
    }

    private static void RunOnStaAsync(Func<Task> action)
    {
        Exception? caught = null;
        var thread = new Thread(() =>
        {
            var prevCtx = SynchronizationContext.Current;
            var wfCtx = new WindowsFormsSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(wfCtx);
            try
            {
                var task = action();
                while (!task.IsCompleted)
                {
                    Application.DoEvents();
                    Thread.Sleep(5);
                }
                task.GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                caught = ex;
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prevCtx);
                wfCtx.Dispose();
            }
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

    private static void SetPrivateProperty(object instance, string propName, object value)
    {
        var prop = instance.GetType().GetProperty(propName, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert.NotNull(prop);
        prop!.SetValue(instance, value);
    }

    [Fact]
    public void ProcessorPowerSettingGuids_MatchExactWindowsConstants()
    {
        Assert.Equal(new Guid("54533251-82be-4824-96c1-47b60b740d00"), CpuPowerManager.ProcessorSubgroupGuid);
        Assert.Equal(new Guid("36687f9e-e3a5-4dbf-b1dc-15eb381c6863"), CpuPowerManager.EppSettingGuid);
        Assert.Equal(new Guid("36687f9e-e3a5-4dbf-b1dc-15eb381c6864"), CpuPowerManager.Epp1SettingGuid);
        Assert.Equal(new Guid("be337238-0d82-4146-a960-4f3749d470c7"), CpuPowerManager.BoostSettingGuid);
        Assert.Equal(new Guid("be337238-0d82-4146-a960-4f3749d470c8"), CpuPowerManager.Boost1SettingGuid);
    }

    [Fact]
    public void ApplyEpp_WritesBothAcAndDc_UpdatesHybridPerfEpp1_ActivatesAndVerifies()
    {
        var backend = new FakePowerSchemeBackend { WriteSecondaryError = 0 };
        backend.SetValue(CpuPowerManager.EppSettingGuid, ac: 50, dc: 60);
        backend.SetValue(CpuPowerManager.Epp1SettingGuid, ac: 50, dc: 60);

        var result = CpuPowerManager.ApplyEpp(0, backend);

        Assert.True(result.Success, result.Message);
        Assert.Equal(0, result.Value);
        Assert.Equal(0u, backend.Values[(CpuPowerManager.EppSettingGuid, true)]);
        Assert.Equal(0u, backend.Values[(CpuPowerManager.EppSettingGuid, false)]);
        Assert.Equal(0u, backend.Values[(CpuPowerManager.Epp1SettingGuid, true)]);
        Assert.Equal(0u, backend.Values[(CpuPowerManager.Epp1SettingGuid, false)]);
        Assert.Contains(TestSchemeGuid, backend.SetActiveCalls);
        Assert.Empty(backend.PowerCfgCalls);
    }

    [Fact]
    public void ApplyEpp_DoesNotFailWhenPerfEpp1MissingOnAmd_AndIgnoresBackupFailure()
    {
        var backend = new FakePowerSchemeBackend { WriteSecondaryError = 2 }; // ERROR_FILE_NOT_FOUND
        backend.SetValue(CpuPowerManager.EppSettingGuid, ac: 50, dc: 60);

        var result = CpuPowerManager.ApplyEpp(33, backend, new FailingBackupStore());

        Assert.True(result.Success, result.Message);
        Assert.Equal(33u, backend.Values[(CpuPowerManager.EppSettingGuid, true)]);
        Assert.Equal(33u, backend.Values[(CpuPowerManager.EppSettingGuid, false)]);
        Assert.Contains(backend.WriteCalls, c => c.Setting == CpuPowerManager.Epp1SettingGuid && c.IsAc);
        Assert.Contains(backend.WriteCalls, c => c.Setting == CpuPowerManager.Epp1SettingGuid && !c.IsAc);
        Assert.Single(backend.SetActiveCalls);
        Assert.Empty(backend.PowerCfgCalls);
    }

    [Fact]
    public async Task ApplyEppAsync_BoolOverloadWritesActiveSideOnly_AndSingleArgWritesBoth()
    {
        var backend = new FakePowerSchemeBackend { WriteSecondaryError = 0 };
        backend.SetValue(CpuPowerManager.EppSettingGuid, ac: 50, dc: 80);
        backend.SetValue(CpuPowerManager.Epp1SettingGuid, ac: 50, dc: 80);

        using var scope = CpuPowerManager.UseBackendForTests(backend);

        // DC-only write: AC stays 50, DC becomes 0 (including PERFEPP1).
        var rDc = await CpuPowerManager.ApplyEppAsync(isOnline: false, percent: 0);
        Assert.True(rDc.Success, rDc.Message);
        Assert.Equal(50u, backend.Values[(CpuPowerManager.EppSettingGuid, true)]);
        Assert.Equal(0u, backend.Values[(CpuPowerManager.EppSettingGuid, false)]);
        Assert.Equal(50u, backend.Values[(CpuPowerManager.Epp1SettingGuid, true)]);
        Assert.Equal(0u, backend.Values[(CpuPowerManager.Epp1SettingGuid, false)]);
        Assert.DoesNotContain(backend.WriteCalls, c => c.IsAc);

        // AC-only write: AC becomes 33, DC stays 0.
        backend.WriteCalls.Clear();
        var rAc = await CpuPowerManager.ApplyEppAsync(isOnline: true, percent: 33);
        Assert.True(rAc.Success, rAc.Message);
        Assert.Equal(33u, backend.Values[(CpuPowerManager.EppSettingGuid, true)]);
        Assert.Equal(0u, backend.Values[(CpuPowerManager.EppSettingGuid, false)]);
        Assert.Equal(33u, backend.Values[(CpuPowerManager.Epp1SettingGuid, true)]);
        Assert.Equal(0u, backend.Values[(CpuPowerManager.Epp1SettingGuid, false)]);
        Assert.DoesNotContain(backend.WriteCalls, c => !c.IsAc);

        // Single-arg legacy overload still writes BOTH AC and DC.
        var rBoth = await CpuPowerManager.ApplyEppAsync(80);
        Assert.True(rBoth.Success, rBoth.Message);
        Assert.Equal(80u, backend.Values[(CpuPowerManager.EppSettingGuid, true)]);
        Assert.Equal(80u, backend.Values[(CpuPowerManager.EppSettingGuid, false)]);
        Assert.Equal(80u, backend.Values[(CpuPowerManager.Epp1SettingGuid, true)]);
        Assert.Equal(80u, backend.Values[(CpuPowerManager.Epp1SettingGuid, false)]);
    }

    [Fact]
    public void ApplyBoostMode_WritesBothAcAndDc_HandlesHybridAndAmd_ValidatesRange()
    {
        var amdBackend = new FakePowerSchemeBackend { WriteSecondaryError = 2 };
        amdBackend.SetValue(CpuPowerManager.BoostSettingGuid, ac: 4, dc: 2);

        // Reject invalid boost values before touching the backend
        var negative = CpuPowerManager.ApplyBoostMode(-1, amdBackend);
        var tooHigh = CpuPowerManager.ApplyBoostMode(99, amdBackend);
        Assert.False(negative.Success);
        Assert.False(tooHigh.Success);
        Assert.Empty(amdBackend.WriteCalls);
        Assert.Empty(amdBackend.SetActiveCalls);

        // Valid boost mode succeeds on AMD (PERFBOOSTMODE1 absent) even if backup fails
        var okAmd = CpuPowerManager.ApplyBoostMode(3, amdBackend, new FailingBackupStore());
        Assert.True(okAmd.Success, okAmd.Message);
        Assert.Equal(3u, amdBackend.Values[(CpuPowerManager.BoostSettingGuid, true)]);
        Assert.Equal(3u, amdBackend.Values[(CpuPowerManager.BoostSettingGuid, false)]);
        Assert.Contains(amdBackend.WriteCalls, c => c.Setting == CpuPowerManager.Boost1SettingGuid && c.IsAc);
        Assert.Contains(amdBackend.WriteCalls, c => c.Setting == CpuPowerManager.Boost1SettingGuid && !c.IsAc);
        Assert.Single(amdBackend.SetActiveCalls);

        // Hybrid Intel updates both PERFBOOSTMODE and PERFBOOSTMODE1
        var intelBackend = new FakePowerSchemeBackend { WriteSecondaryError = 0 };
        intelBackend.SetValue(CpuPowerManager.BoostSettingGuid, ac: 4, dc: 4);
        intelBackend.SetValue(CpuPowerManager.Boost1SettingGuid, ac: 4, dc: 4);

        var okIntel = CpuPowerManager.ApplyBoostMode(2, intelBackend);
        Assert.True(okIntel.Success, okIntel.Message);
        Assert.Equal(2u, intelBackend.Values[(CpuPowerManager.BoostSettingGuid, true)]);
        Assert.Equal(2u, intelBackend.Values[(CpuPowerManager.BoostSettingGuid, false)]);
        Assert.Equal(2u, intelBackend.Values[(CpuPowerManager.Boost1SettingGuid, true)]);
        Assert.Equal(2u, intelBackend.Values[(CpuPowerManager.Boost1SettingGuid, false)]);
    }

    [Fact]
    public void ApplyEpp_FallsBackToPowerCfgOnPowrprofWriteAndActivationFailure()
    {
        var backend = new FakePowerSchemeBackend
        {
            WritePrimaryAcErrorOverride = 5, // ERROR_ACCESS_DENIED
            WritePrimaryDcErrorOverride = 5,
            SetActiveSchemeResult = 5,
            WriteSecondaryError = 2
        };
        backend.SetValue(CpuPowerManager.EppSettingGuid, ac: 50, dc: 50);

        backend.PowerCfgHandler = args =>
        {
            if (args.StartsWith("/setacvalueindex ", StringComparison.OrdinalIgnoreCase))
            {
                backend.Values[(CpuPowerManager.EppSettingGuid, true)] = 0;
                return (0, string.Empty, string.Empty);
            }
            if (args.StartsWith("/setdcvalueindex ", StringComparison.OrdinalIgnoreCase))
            {
                backend.Values[(CpuPowerManager.EppSettingGuid, false)] = 0;
                return (0, string.Empty, string.Empty);
            }
            if (args.StartsWith("/setactive ", StringComparison.OrdinalIgnoreCase))
            {
                return (0, string.Empty, string.Empty);
            }
            return (1, string.Empty, "unexpected args");
        };

        var result = CpuPowerManager.ApplyEpp(0, backend);

        Assert.True(result.Success, result.Message);
        Assert.Contains(backend.PowerCfgCalls, c =>
            c.Equals($"/setacvalueindex {TestSchemeGuid:D} {CpuPowerManager.ProcessorSubgroupGuid:D} {CpuPowerManager.EppSettingGuid:D} 0",
                StringComparison.OrdinalIgnoreCase));
        Assert.Contains(backend.PowerCfgCalls, c =>
            c.Equals($"/setdcvalueindex {TestSchemeGuid:D} {CpuPowerManager.ProcessorSubgroupGuid:D} {CpuPowerManager.EppSettingGuid:D} 0",
                StringComparison.OrdinalIgnoreCase));
        Assert.Contains(backend.PowerCfgCalls, c =>
            c.Equals($"/setactive {TestSchemeGuid:D}", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ApplyEppAndBoost_ReportClearFailureWhenBothPowrprofAndPowerCfgFail()
    {
        // Case 1: Both powrprof write and powercfg write fail
        var writeFailBackend = new FakePowerSchemeBackend
        {
            WritePrimaryAcErrorOverride = 5,
            PowerCfgHandler = _ => (1, string.Empty, "Access is denied.")
        };
        writeFailBackend.SetValue(CpuPowerManager.EppSettingGuid, ac: 50, dc: 60);

        var eppFail = CpuPowerManager.ApplyEpp(0, writeFailBackend);
        Assert.False(eppFail.Success);
        Assert.Contains("Access is denied", eppFail.Message, StringComparison.OrdinalIgnoreCase);

        // Case 2: Writes succeed, but BOTH PowerSetActiveScheme and powercfg /setactive fail -> must fail and roll back
        var activateFailBackend = new FakePowerSchemeBackend
        {
            SetActiveSchemeResult = 5,
            PowerCfgHandler = _ => (1, string.Empty, "Unable to activate scheme")
        };
        activateFailBackend.SetValue(CpuPowerManager.BoostSettingGuid, ac: 4, dc: 2);

        var boostFail = CpuPowerManager.ApplyBoostMode(0, activateFailBackend);
        Assert.False(boostFail.Success);
        Assert.Contains("activate", boostFail.Message, StringComparison.OrdinalIgnoreCase);
        // Primary values rolled back to original AC=4, DC=2
        Assert.Equal(4u, activateFailBackend.Values[(CpuPowerManager.BoostSettingGuid, true)]);
        Assert.Equal(2u, activateFailBackend.Values[(CpuPowerManager.BoostSettingGuid, false)]);

        // Case 3: Readback verification mismatch -> fails cleanly
        var mismatchBackend = new FakePowerSchemeBackend { IgnoreWritesOnReadback = true };
        mismatchBackend.SetValue(CpuPowerManager.EppSettingGuid, ac: 50, dc: 50);

        var mismatch = CpuPowerManager.ApplyEpp(0, mismatchBackend);
        Assert.False(mismatch.Success);
        Assert.Contains("did not keep", mismatch.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ParsePowerCfgQueryIndexes_WorksForRussianAndEnglishFormats_AndFallbackRead()
    {
        const string russianEpp =
            "GUID схемы питания: 381b4222-f694-41f0-9685-ff5bb260df2e  (Сбалансированная)\r\n" +
            "  Псевдоним GUID: SCHEME_BALANCED\r\n" +
            "  GUID подгруппы: 54533251-82be-4824-96c1-47b60b740d00  (Управление питанием процессора)\r\n" +
            "    GUID настройки питания: 36687f9e-e3a5-4dbf-b1dc-15eb381c6863  (PERFEPP)\r\n" +
            "      Минимальная возможная настройка: 0x00000000\r\n" +
            "      Максимальная возможная настройка: 0x00000064\r\n" +
            "      Инкремент возможных настроек: 0x00000001\r\n" +
            "      Единицы возможных настроек: %\r\n" +
            "    Текущий индекс настройки питания от сети: 0x00000032\r\n" +
            "    Текущий индекс настройки питания от батарей: 0x0000003c\r\n";

        const string russianBoost =
            "GUID схемы питания: 381b4222-f694-41f0-9685-ff5bb260df2e  (Сбалансированная)\r\n" +
            "    GUID настройки питания: be337238-0d82-4146-a960-4f3749d470c7  (PERFBOOSTMODE)\r\n" +
            "      Индекс возможной настройки: 000\r\n" +
            "      Понятное имя возможной настройки: Отключен\r\n" +
            "    Текущий индекс настройки питания от сети: 0x00000004\r\n" +
            "    Текущий индекс настройки питания от батарей: 0x00000002\r\n";

        const string englishEpp =
            "Power Scheme GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (Balanced)\r\n" +
            "    Power Setting GUID: 36687f9e-e3a5-4dbf-b1dc-15eb381c6863\r\n" +
            "      Minimum Possible Setting: 0x00000000\r\n" +
            "      Maximum Possible Setting: 0x00000064\r\n" +
            "      Possible Settings increment: 0x00000001\r\n" +
            "    Current AC Power Setting Index: 0x00000000\r\n" +
            "    Current DC Power Setting Index: 0x00000050\r\n";

        Assert.Equal((50, 60), CpuPowerManager.ParsePowerCfgQueryIndexes(russianEpp));
        Assert.Equal((4, 2), CpuPowerManager.ParsePowerCfgQueryIndexes(russianBoost));
        Assert.Equal((0, 80), CpuPowerManager.ParsePowerCfgQueryIndexes(englishEpp));
        Assert.Equal((null, null), CpuPowerManager.ParsePowerCfgQueryIndexes(""));
        Assert.Equal((null, null), CpuPowerManager.ParsePowerCfgQueryIndexes("Single value: 0x00000001"));

        // End-to-end fallback when powrprof read fails -> uses /qh with Russian output
        var fallbackBackend = new FakePowerSchemeBackend
        {
            ReadErrorOverride = 5,
            PowerCfgHandler = args =>
            {
                if (args.Contains(CpuPowerManager.EppSettingGuid.ToString("D"), StringComparison.OrdinalIgnoreCase))
                    return (0, russianEpp, string.Empty);
                if (args.Contains(CpuPowerManager.BoostSettingGuid.ToString("D"), StringComparison.OrdinalIgnoreCase))
                    return (0, russianBoost, string.Empty);
                return (1, string.Empty, "not found");
            }
        };

        var eppSnap = CpuPowerManager.GetEppSnapshot(fallbackBackend);
        var boostSnap = CpuPowerManager.GetBoostModeSnapshot(fallbackBackend);
        Assert.Equal(50, eppSnap.AcPercent);
        Assert.Equal(60, eppSnap.DcPercent);
        Assert.Equal(4, boostSnap.AcValue);
        Assert.Equal(2, boostSnap.DcValue);
        Assert.All(fallbackBackend.PowerCfgCalls, c => Assert.StartsWith("/qh ", c, StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void GetSnapshots_ReadDistinctAcAndDcValuesViaPowrprof()
    {
        var backend = new FakePowerSchemeBackend();
        backend.SetValue(CpuPowerManager.EppSettingGuid, ac: 33, dc: 60);
        backend.SetValue(CpuPowerManager.BoostSettingGuid, ac: 2, dc: 3);

        var eppSnap = CpuPowerManager.GetEppSnapshot(backend);
        var boostSnap = CpuPowerManager.GetBoostModeSnapshot(backend);

        Assert.Equal(33, eppSnap.AcPercent);
        Assert.Equal(60, eppSnap.DcPercent);
        Assert.Equal(TestSchemeGuid.ToString("D"), eppSnap.SchemeGuid);
        Assert.Null(eppSnap.Error);

        Assert.Equal(2, boostSnap.AcValue);
        Assert.Equal(3, boostSnap.DcValue);
        Assert.Equal(TestSchemeGuid.ToString("D"), boostSnap.SchemeGuid);
        Assert.Null(boostSnap.Error);
        Assert.Empty(backend.PowerCfgCalls);
    }

    [Fact]
    public void FansPowerForm_SyncsDropdownsFromRealOsSnapshots_HandlesNonPresetsAndAcDcSwitch()
    {
        Loc.SetCaptureOverride(Loc.English);
        try
        {
            RunOnStaAsync(async () =>
            {
                var backend = new FakePowerSchemeBackend();
                backend.SetValue(CpuPowerManager.EppSettingGuid, ac: 0, dc: 60);
                backend.SetValue(CpuPowerManager.BoostSettingGuid, ac: 2, dc: 3);

                using var scope = CpuPowerManager.UseBackendForTests(backend);
                using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
                var actions = new FansPowerForm.CpuPowerActions(
                    GetEppSnapshot: CpuPowerManager.GetEppSnapshot,
                    GetBoostModeSnapshot: CpuPowerManager.GetBoostModeSnapshot,
                    ApplyEppAsync: CpuPowerManager.ApplyEppAsync,
                    ApplyBoostModeAsync: CpuPowerManager.ApplyBoostModeAsync,
                    ApplyAmdSmuAsync: (_, _, l, _) => Task.FromResult(new AmdSmuApplyResult(true, "SMU OK", l)),
                    ApplyIntelCapAsync: (_, _, _) => Task.FromResult(new CpuPowerCap.Result(true, "PL OK")),
                    SkipPreviewPowerShortCircuit: true);

                using var form = new FansPowerForm(engine, actions);
                await form.RefreshWindowsPowerStateAsync();

                var cmbEpp = GetPrivateField<NComboBox>(form, "_cmbEpp");
                var cmbBoost = GetPrivateField<NComboBox>(form, "_cmbBoost");

                // AC power: EPP=0% preset, Boost=2 (Aggressive) preset — NOT hardcoded 50%/4!
                Assert.Equal(0, form.GetSelectedEppPercent());
                Assert.Equal(2, form.GetSelectedBoostMode());
                Assert.Equal(4, cmbEpp.Items.Count);
                Assert.Equal(4, cmbBoost.Items.Count);

                // Switch to DC power (non-preset EPP=60% and Boost=3 "Efficient Enabled (3)")
                SetPrivateProperty(engine, nameof(NHelperEngine.IsAcPower), false);
                await form.RefreshWindowsPowerStateAsync();

                Assert.Equal(60, form.GetSelectedEppPercent());
                Assert.Equal(3, form.GetSelectedBoostMode());
                Assert.Equal(5, cmbEpp.Items.Count);
                Assert.Equal(5, cmbBoost.Items.Count);
                Assert.Contains("60%", cmbEpp.SelectedItem?.ToString() ?? string.Empty);
                Assert.Equal("Efficient Enabled (3)", cmbBoost.SelectedItem?.ToString());

                // Switching dropdowns alone must NEVER fire-and-forget write to Windows power scheme
                cmbEpp.SelectedIndex = 0;
                cmbBoost.SelectedIndex = 0;
                Assert.Empty(backend.WriteCalls);

                // Subsequent reload back to AC presets cleanly removes stale dynamic items
                SetPrivateProperty(engine, nameof(NHelperEngine.IsAcPower), true);
                await form.RefreshWindowsPowerStateAsync();

                Assert.Equal(0, form.GetSelectedEppPercent());
                Assert.Equal(2, form.GetSelectedBoostMode());
                Assert.Equal(4, cmbEpp.Items.Count);
                Assert.Equal(4, cmbBoost.Items.Count);
            });
        }
        finally
        {
            Loc.SetCaptureOverride(null);
        }
    }

    [Fact]
    public void FansPowerForm_ApplyCpu_WritesEppAndBoostAndReReads_EvenWhenIntelMsrLocked()
    {
        Loc.SetCaptureOverride(Loc.English);
        try
        {
            RunOnStaAsync(async () =>
            {
                var backend = new FakePowerSchemeBackend { WriteSecondaryError = 0 };
                backend.SetValue(CpuPowerManager.EppSettingGuid, ac: 80, dc: 80);
                backend.SetValue(CpuPowerManager.Epp1SettingGuid, ac: 80, dc: 80);
                backend.SetValue(CpuPowerManager.BoostSettingGuid, ac: 0, dc: 0);
                backend.SetValue(CpuPowerManager.Boost1SettingGuid, ac: 0, dc: 0);

                int intelApplyCalls = 0;
                using var scope = CpuPowerManager.UseBackendForTests(backend);
                using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.IntelNitroRgbRed);
                var actions = new FansPowerForm.CpuPowerActions(
                    GetEppSnapshot: CpuPowerManager.GetEppSnapshot,
                    GetBoostModeSnapshot: CpuPowerManager.GetBoostModeSnapshot,
                    ApplyEppAsync: CpuPowerManager.ApplyEppAsync,
                    ApplyBoostModeAsync: CpuPowerManager.ApplyBoostModeAsync,
                    ApplyAmdSmuAsync: (_, _, l, _) => Task.FromResult(new AmdSmuApplyResult(true, "OK", l)),
                    ApplyIntelCapAsync: (_, _, _) =>
                    {
                        intelApplyCalls++;
                        return Task.FromResult(new CpuPowerCap.Result(true, "PL OK"));
                    },
                    SkipPreviewPowerShortCircuit: true);

                using var form = new FansPowerForm(engine, actions);
                await form.RefreshWindowsPowerStateAsync();

                // Simulate Intel MSR locked / PawnIO unavailable
                form.ApplyIntelCapUi(65, 115, 45, 80, writable: false, "MSR 0x610 locked");

                var sldPl1 = GetPrivateField<NSlider>(form, "_sldPl1");
                var sldPl2 = GetPrivateField<NSlider>(form, "_sldPl2");
                var btnReset = GetPrivateField<NTileButton>(form, "_btnResetCpu");
                var btnApply = GetPrivateField<NTileButton>(form, "_btnApplyCpu");
                var cmbEpp = GetPrivateField<NComboBox>(form, "_cmbEpp");
                var cmbBoost = GetPrivateField<NComboBox>(form, "_cmbBoost");
                var lblFeedback = GetPrivateField<Label>(form, "_lblCpuFeedback");

                Assert.False(sldPl1.Enabled);
                Assert.False(sldPl2.Enabled);
                Assert.False(btnReset.Enabled);
                Assert.True(btnApply.Enabled);

                // User picks EPP=0% and Boost=Aggressive (2) and clicks Apply
                cmbEpp.SelectedIndex = 0;   // 0%
                cmbBoost.SelectedIndex = 2; // 2 (Aggressive)
                int readsBeforeApply = backend.ReadCallCount;

                await form.ApplyCpuSettingsAsync();

                Assert.Equal(0, intelApplyCalls);
                Assert.Equal(0u, backend.Values[(CpuPowerManager.EppSettingGuid, true)]);
                Assert.Equal(0u, backend.Values[(CpuPowerManager.EppSettingGuid, false)]);
                Assert.Equal(2u, backend.Values[(CpuPowerManager.BoostSettingGuid, true)]);
                Assert.Equal(2u, backend.Values[(CpuPowerManager.BoostSettingGuid, false)]);
                Assert.True(backend.ReadCallCount > readsBeforeApply, "Expected immediate OS read-back after Apply.");
                Assert.Equal(0, form.GetSelectedEppPercent());
                Assert.Equal(2, form.GetSelectedBoostMode());
                Assert.True(btnApply.Enabled);
                Assert.Equal(NTheme.Current.Success, lblFeedback.ForeColor);
                Assert.Contains("EPP 0%", lblFeedback.Text);
                Assert.Contains("Aggressive (2)", lblFeedback.Text);
            });
        }
        finally
        {
            Loc.SetCaptureOverride(null);
        }
    }

    [Fact]
    public void FansPowerForm_ApplyCpu_WritesEppAndBoostEvenWhenAmdSmuFails_AndShowsWarning()
    {
        Loc.SetCaptureOverride(Loc.English);
        try
        {
            RunOnStaAsync(async () =>
            {
                var backend = new FakePowerSchemeBackend { WriteSecondaryError = 2 };
                backend.SetValue(CpuPowerManager.EppSettingGuid, ac: 50, dc: 50);
                backend.SetValue(CpuPowerManager.BoostSettingGuid, ac: 4, dc: 4);

                using var scope = CpuPowerManager.UseBackendForTests(backend);
                using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
                var actions = new FansPowerForm.CpuPowerActions(
                    GetEppSnapshot: CpuPowerManager.GetEppSnapshot,
                    GetBoostModeSnapshot: CpuPowerManager.GetBoostModeSnapshot,
                    ApplyEppAsync: CpuPowerManager.ApplyEppAsync,
                    ApplyBoostModeAsync: CpuPowerManager.ApplyBoostModeAsync,
                    ApplyAmdSmuAsync: (_, _, l, _) => Task.FromResult(new AmdSmuApplyResult(false, "PawnIO paused", l)),
                    ApplyIntelCapAsync: (_, _, _) => Task.FromResult(new CpuPowerCap.Result(true, "PL OK")),
                    SkipPreviewPowerShortCircuit: true);

                using var form = new FansPowerForm(engine, actions);
                await form.RefreshWindowsPowerStateAsync();

                var cmbEpp = GetPrivateField<NComboBox>(form, "_cmbEpp");
                var cmbBoost = GetPrivateField<NComboBox>(form, "_cmbBoost");
                var lblFeedback = GetPrivateField<Label>(form, "_lblCpuFeedback");

                cmbEpp.SelectedIndex = 1;   // 33%
                cmbBoost.SelectedIndex = 0; // 0 (Disabled)

                await form.ApplyCpuSettingsAsync();

                // EPP + Boost were STILL applied despite SMU failure
                Assert.Equal(33u, backend.Values[(CpuPowerManager.EppSettingGuid, true)]);
                Assert.Equal(33u, backend.Values[(CpuPowerManager.EppSettingGuid, false)]);
                Assert.Equal(0u, backend.Values[(CpuPowerManager.BoostSettingGuid, true)]);
                Assert.Equal(0u, backend.Values[(CpuPowerManager.BoostSettingGuid, false)]);
                Assert.Equal(33, form.GetSelectedEppPercent());
                Assert.Equal(0, form.GetSelectedBoostMode());
                Assert.Equal(NTheme.Current.Warning, lblFeedback.ForeColor);
                Assert.Contains("PawnIO paused", lblFeedback.Text);
                Assert.Contains("EPP 33%", lblFeedback.Text);
                Assert.Contains("Disabled (0)", lblFeedback.Text);
            });
        }
        finally
        {
            Loc.SetCaptureOverride(null);
        }
    }

    [Fact]
    public async Task ApplyBoostModeAsync_BoolOverloadWritesActiveSideOnly_AndSingleArgWritesBoth()
    {
        var backend = new FakePowerSchemeBackend { WriteSecondaryError = 0 };
        backend.SetValue(CpuPowerManager.BoostSettingGuid, ac: 4, dc: 4);
        backend.SetValue(CpuPowerManager.Boost1SettingGuid, ac: 4, dc: 4);

        using var scope = CpuPowerManager.UseBackendForTests(backend);

        // AC-only write: AC becomes 2, DC stays 4 (including PERFBOOSTMODE1).
        var rAc = await CpuPowerManager.ApplyBoostModeAsync(isOnline: true, value: 2);
        Assert.True(rAc.Success, rAc.Message);
        Assert.Equal(2u, backend.Values[(CpuPowerManager.BoostSettingGuid, true)]);
        Assert.Equal(4u, backend.Values[(CpuPowerManager.BoostSettingGuid, false)]);
        Assert.Equal(2u, backend.Values[(CpuPowerManager.Boost1SettingGuid, true)]);
        Assert.Equal(4u, backend.Values[(CpuPowerManager.Boost1SettingGuid, false)]);
        Assert.DoesNotContain(backend.WriteCalls, c => !c.IsAc);

        // DC-only write: AC stays 2, DC becomes 1.
        backend.WriteCalls.Clear();
        var rDc = await CpuPowerManager.ApplyBoostModeAsync(isOnline: false, value: 1);
        Assert.True(rDc.Success, rDc.Message);
        Assert.Equal(2u, backend.Values[(CpuPowerManager.BoostSettingGuid, true)]);
        Assert.Equal(1u, backend.Values[(CpuPowerManager.BoostSettingGuid, false)]);
        Assert.Equal(2u, backend.Values[(CpuPowerManager.Boost1SettingGuid, true)]);
        Assert.Equal(1u, backend.Values[(CpuPowerManager.Boost1SettingGuid, false)]);
        Assert.DoesNotContain(backend.WriteCalls, c => c.IsAc);

        // Single-arg legacy overload still writes BOTH AC and DC.
        var rBoth = await CpuPowerManager.ApplyBoostModeAsync(0);
        Assert.True(rBoth.Success, rBoth.Message);
        Assert.Equal(0u, backend.Values[(CpuPowerManager.BoostSettingGuid, true)]);
        Assert.Equal(0u, backend.Values[(CpuPowerManager.BoostSettingGuid, false)]);
        Assert.Equal(0u, backend.Values[(CpuPowerManager.Boost1SettingGuid, true)]);
        Assert.Equal(0u, backend.Values[(CpuPowerManager.Boost1SettingGuid, false)]);
    }

    [Fact]
    public void IsBestPerformanceAcOverlayActive_EvaluatesAcStateAndGuidSafely()
    {
        const string bestPerf = "ded574b5-45a0-4f42-8737-46345c09c238";
        const string betterPerf = "3af9b8d9-7c97-431d-ad78-34a8bfea439f";

        Assert.True(CpuPowerManager.IsBestPerformanceAcOverlayActive(isAcPower: true, () => bestPerf));
        Assert.True(CpuPowerManager.IsBestPerformanceAcOverlayActive(isAcPower: true, () => $"  {{{bestPerf.ToUpperInvariant()}}}  "));
        Assert.False(CpuPowerManager.IsBestPerformanceAcOverlayActive(isAcPower: false, () => bestPerf));
        Assert.False(CpuPowerManager.IsBestPerformanceAcOverlayActive(isAcPower: true, () => betterPerf));
        Assert.False(CpuPowerManager.IsBestPerformanceAcOverlayActive(isAcPower: true, () => null));
        Assert.False(CpuPowerManager.IsBestPerformanceAcOverlayActive(isAcPower: true, () => "not-a-guid"));
        Assert.False(CpuPowerManager.IsBestPerformanceAcOverlayActive(isAcPower: true, () => throw new InvalidOperationException("boom")));

        var prevReader = CpuPowerManager.ActiveAcOverlayReaderForTest;
        try
        {
            CpuPowerManager.ActiveAcOverlayReaderForTest = () => bestPerf;
            Assert.True(CpuPowerManager.IsBestPerformanceAcOverlayActive(isAcPower: true));
            Assert.False(CpuPowerManager.IsBestPerformanceAcOverlayActive(isAcPower: false));
        }
        finally
        {
            CpuPowerManager.ActiveAcOverlayReaderForTest = prevReader;
        }
    }

    [Theory]
    [InlineData(ThemePreference.Dark, Loc.English)]
    [InlineData(ThemePreference.Light, Loc.English)]
    [InlineData(ThemePreference.Dark, Loc.Russian)]
    [InlineData(ThemePreference.Light, Loc.Russian)]
    public void FansPowerForm_OverlayWarningBanner_ShowsWithWcagContrastAndNoClipping_AndSourceScopedApply(
        ThemePreference theme,
        string lang)
    {
        NTheme.SetCaptureOverride(theme);
        Loc.SetCaptureOverride(lang);
        try
        {
            RunOnStaAsync(async () =>
            {
                var backend = new FakePowerSchemeBackend { WriteSecondaryError = 2 };
                backend.SetValue(CpuPowerManager.EppSettingGuid, ac: 50, dc: 80);
                backend.SetValue(CpuPowerManager.BoostSettingGuid, ac: 4, dc: 1);

                using var scope = CpuPowerManager.UseBackendForTests(backend);
                using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
                var actions = new FansPowerForm.CpuPowerActions(
                    GetEppSnapshot: CpuPowerManager.GetEppSnapshot,
                    GetBoostModeSnapshot: CpuPowerManager.GetBoostModeSnapshot,
                    ApplyEppAsync: CpuPowerManager.ApplyEppAsync,
                    ApplyBoostModeAsync: CpuPowerManager.ApplyBoostModeAsync,
                    ApplyAmdSmuAsync: (_, _, l, _) => Task.FromResult(new AmdSmuApplyResult(true, "SMU OK", l)),
                    ApplyIntelCapAsync: (_, _, _) => Task.FromResult(new CpuPowerCap.Result(true, "PL OK")),
                    SkipPreviewPowerShortCircuit: true,
                    ApplyEppForSourceAsync: CpuPowerManager.ApplyEppAsync,
                    ApplyBoostModeForSourceAsync: CpuPowerManager.ApplyBoostModeAsync,
                    IsBestPerformanceAcOverlayActive: isAc => isAc);

                using var form = new FansPowerForm(engine, actions);
                _ = form.Handle;
                await form.RefreshWindowsPowerStateAsync();

                // Warning banner visible on AC, meets WCAG AA >= 4.5 contrast even after ApplyTheme, and does not overlap or clip.
                Assert.True(form.IsWindowsOverlayWarningVisibleForTest);
                Assert.Equal(Loc.Get("NH_WinOverlayBestPerfWarn"), form.WindowsOverlayWarningTextForTest);

                var pnlCpu = GetPrivateField<Panel>(form, "_pnlCpu");
                var cmbBoost = GetPrivateField<NComboBox>(form, "_cmbBoost");
                var lblWarn = GetPrivateField<Label>(form, "_lblWinOverlayWarn");
                var chkSmuAuto = GetPrivateField<CheckBox>(form, "_chkSmuAuto");
                var btnApply = GetPrivateField<NTileButton>(form, "_btnApplyCpu");
                var lblFeedback = GetPrivateField<Label>(form, "_lblCpuFeedback");
                var sldAtTemp = GetPrivateField<NSlider>(form, "_sldAtTemp");

                Assert.Equal(100, sldAtTemp.Maximum);

                form.ApplyTheme();
                Assert.Equal(NTheme.WarningOnSurface(NTheme.Current), lblWarn.ForeColor);
                Assert.True(NTheme.GetContrastRatio(lblWarn.ForeColor, NTheme.Current.Surface) >= 4.5);

                Assert.True(lblWarn.Top >= cmbBoost.Bottom);
                Assert.True(chkSmuAuto.Top >= lblWarn.Bottom);
                Assert.True(btnApply.Top >= chkSmuAuto.Bottom);
                Assert.True(lblFeedback.Top >= btnApply.Bottom);
                Assert.True(lblFeedback.Bottom <= pnlCpu.Height);

                var measuredWarn = TextRenderer.MeasureText(
                    lblWarn.Text,
                    lblWarn.Font,
                    new System.Drawing.Size(lblWarn.Width, int.MaxValue),
                    TextFormatFlags.WordBreak);
                Assert.True(
                    lblWarn.Height >= measuredWarn.Height,
                    $"Expected overlay warning height ({lblWarn.Height}) >= measured wrapped height ({measuredWarn.Height}).");

                // Changing EPP on AC updates AC only and leaves DC untouched.
                var cmbEpp = GetPrivateField<NComboBox>(form, "_cmbEpp");
                cmbEpp.SelectedIndex = 0; // 0%
                await form.ApplyCpuSettingsAsync();
                Assert.Equal(0u, backend.Values[(CpuPowerManager.EppSettingGuid, true)]);
                Assert.Equal(80u, backend.Values[(CpuPowerManager.EppSettingGuid, false)]);

                // Switching to DC hides the AC overlay warning banner.
                SetPrivateProperty(engine, nameof(NHelperEngine.IsAcPower), false);
                await form.RefreshWindowsPowerStateAsync();
                Assert.False(form.IsWindowsOverlayWarningVisibleForTest);
            });
        }
        finally
        {
            NTheme.SetCaptureOverride(null);
            Loc.SetCaptureOverride(null);
        }
    }

    [Fact]
    public void FansPowerForm_SwitchBackToCpuTab_RefreshesUpdatedOsValues_AndRejectedApplySnapsBack()
    {
        RunOnStaAsync(async () =>
        {
            var backend = new FakePowerSchemeBackend { WriteSecondaryError = 2 };
            backend.SetValue(CpuPowerManager.EppSettingGuid, ac: 50, dc: 50);
            backend.SetValue(CpuPowerManager.BoostSettingGuid, ac: 4, dc: 4);

            using var scope = CpuPowerManager.UseBackendForTests(backend);
            using var engine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
            var actions = new FansPowerForm.CpuPowerActions(
                GetEppSnapshot: CpuPowerManager.GetEppSnapshot,
                GetBoostModeSnapshot: CpuPowerManager.GetBoostModeSnapshot,
                ApplyEppAsync: CpuPowerManager.ApplyEppAsync,
                ApplyBoostModeAsync: CpuPowerManager.ApplyBoostModeAsync,
                ApplyAmdSmuAsync: (_, _, l, _) => Task.FromResult(new AmdSmuApplyResult(true, "SMU OK", l)),
                ApplyIntelCapAsync: (_, _, _) => Task.FromResult(new CpuPowerCap.Result(true, "PL OK")),
                SkipPreviewPowerShortCircuit: true);

            using var form = new FansPowerForm(engine, actions);
            await form.RefreshWindowsPowerStateAsync();
            Assert.Equal(50, form.GetSelectedEppPercent());
            Assert.Equal(4, form.GetSelectedBoostMode());

            // Switch to GPU tab, externally mutate OS power scheme, switch back to CPU tab
            form.SelectTab(1);
            backend.SetValue(CpuPowerManager.EppSettingGuid, ac: 100, dc: 100);
            backend.SetValue(CpuPowerManager.BoostSettingGuid, ac: 5, dc: 5);
            form.SelectTab(0);

            // Pump STA queue briefly for the async refresh triggered by SwitchLeftTab(0)
            var deadline = DateTime.UtcNow.AddSeconds(2);
            while (DateTime.UtcNow < deadline && (form.GetSelectedEppPercent() != 100 || form.GetSelectedBoostMode() != 5))
            {
                Application.DoEvents();
                await Task.Delay(10);
            }

            Assert.Equal(100, form.GetSelectedEppPercent());
            Assert.Equal(5, form.GetSelectedBoostMode());

            // Now simulate Windows refusing to keep EPP/Boost on Apply -> dropdowns must snap back to real OS values
            var cmbEpp = GetPrivateField<NComboBox>(form, "_cmbEpp");
            var cmbBoost = GetPrivateField<NComboBox>(form, "_cmbBoost");
            var lblFeedback = GetPrivateField<Label>(form, "_lblCpuFeedback");
            backend.IgnoreWritesOnReadback = true;
            cmbEpp.SelectedIndex = 0;   // user tries 0%
            cmbBoost.SelectedIndex = 0; // user tries Disabled (0)

            await form.ApplyCpuSettingsAsync();

            Assert.Equal(100, form.GetSelectedEppPercent());
            Assert.Equal(5, form.GetSelectedBoostMode());
            Assert.Equal(NTheme.Current.Warning, lblFeedback.ForeColor);
        });
    }

    [Fact]
    public void FansPowerForm_GenericCpuHasApplyButton_AndPreviewModeNeverTouchesBackend()
    {
        RunOnStaAsync(async () =>
        {
            var backend = new FakePowerSchemeBackend();
            backend.SetValue(CpuPowerManager.EppSettingGuid, ac: 50, dc: 50);
            backend.SetValue(CpuPowerManager.BoostSettingGuid, ac: 4, dc: 4);

            using var scope = CpuPowerManager.UseBackendForTests(backend);

            // 1) Preview mode must initialize safe defaults without touching OS backend
            using (var previewEngine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange))
            using (var previewForm = new FansPowerForm(previewEngine))
            {
                Assert.Equal(50, previewForm.GetSelectedEppPercent());
                Assert.Equal(4, previewForm.GetSelectedBoostMode());
                Assert.Equal(0, backend.ReadCallCount);
                Assert.Empty(backend.WriteCalls);
            }

            // 2) Generic CPU (!IsAmdCpu && !IsIntelCpu) must still create _btnApplyCpu and apply EPP + Boost
            using var genericEngine = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
            SetPrivateProperty(genericEngine, nameof(NHelperEngine.IsAmdCpu), false);
            SetPrivateProperty(genericEngine, nameof(NHelperEngine.IsIntelCpu), false);

            var actions = new FansPowerForm.CpuPowerActions(
                GetEppSnapshot: CpuPowerManager.GetEppSnapshot,
                GetBoostModeSnapshot: CpuPowerManager.GetBoostModeSnapshot,
                ApplyEppAsync: CpuPowerManager.ApplyEppAsync,
                ApplyBoostModeAsync: CpuPowerManager.ApplyBoostModeAsync,
                ApplyAmdSmuAsync: (_, _, l, _) => Task.FromResult(new AmdSmuApplyResult(true, "OK", l)),
                ApplyIntelCapAsync: (_, _, _) => Task.FromResult(new CpuPowerCap.Result(true, "OK")),
                SkipPreviewPowerShortCircuit: true);

            using var genericForm = new FansPowerForm(genericEngine, actions);
            await genericForm.RefreshWindowsPowerStateAsync();

            var btnApply = GetPrivateField<NTileButton>(genericForm, "_btnApplyCpu");
            Assert.NotNull(btnApply);
            Assert.True(btnApply.Enabled);

            var cmbEpp = GetPrivateField<NComboBox>(genericForm, "_cmbEpp");
            var cmbBoost = GetPrivateField<NComboBox>(genericForm, "_cmbBoost");
            cmbEpp.SelectedIndex = 0;   // 0%
            cmbBoost.SelectedIndex = 1; // 1 (Enabled)

            await genericForm.ApplyCpuSettingsAsync();

            Assert.Equal(0u, backend.Values[(CpuPowerManager.EppSettingGuid, true)]);
            Assert.Equal(0u, backend.Values[(CpuPowerManager.EppSettingGuid, false)]);
            Assert.Equal(1u, backend.Values[(CpuPowerManager.BoostSettingGuid, true)]);
            Assert.Equal(1u, backend.Values[(CpuPowerManager.BoostSettingGuid, false)]);
            Assert.Equal(0, genericForm.GetSelectedEppPercent());
            Assert.Equal(1, genericForm.GetSelectedBoostMode());
        });
    }

    [Fact]
    public void ReadPossibleBoostValueCore_NormalReadAndErrorMoreDataResize_ReturnsValueAndHandlesErrors()
    {
        // Normal single-call read
        int calls = 0;
        var normal = CpuPowerManager.ReadPossibleBoostValueCore((IntPtr buf, ref uint size) =>
        {
            calls++;
            Assert.Equal((uint)sizeof(int), size);
            Marshal.WriteInt32(buf, 4);
            size = sizeof(int);
            return 0u;
        });
        Assert.Equal(1, calls);
        Assert.Equal(4, normal);

        // ERROR_MORE_DATA (234) resize to larger buffer
        calls = 0;
        var resized = CpuPowerManager.ReadPossibleBoostValueCore((IntPtr buf, ref uint size) =>
        {
            calls++;
            if (calls == 1)
            {
                size = 8;
                return 234u;
            }
            Assert.Equal(8u, size);
            Marshal.WriteInt32(buf, 2);
            size = sizeof(int);
            return 0u;
        });
        Assert.Equal(2, calls);
        Assert.Equal(2, resized);

        // ERROR_NO_MORE_ITEMS (259) returns null
        Assert.Null(CpuPowerManager.ReadPossibleBoostValueCore((IntPtr _, ref uint _) => 259u));

        // Unexpected Win32 error returns null
        Assert.Null(CpuPowerManager.ReadPossibleBoostValueCore((IntPtr _, ref uint _) => 5u));

        // Short buffer returned with status 0 returns null
        Assert.Null(CpuPowerManager.ReadPossibleBoostValueCore((IntPtr _, ref uint size) =>
        {
            size = 2;
            return 0u;
        }));
    }

    [Fact]
    public void ReadPossibleBoostValueCore_OverflowSizeOnErrorMoreData_ThrowsWithoutDoubleFree()
    {
        int calls = 0;
        Assert.Throws<OverflowException>(() =>
            CpuPowerManager.ReadPossibleBoostValueCore((IntPtr _, ref uint size) =>
            {
                calls++;
                size = uint.MaxValue;
                return 234u;
            }));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void ReadPossibleBoostNameCore_NormalReadAndErrorMoreDataResize_PreservesUtf16NullTerminator()
    {
        // Normal read where writer omits trailing UTF-16 NUL terminator (relies on zeroed +2 bytes)
        int calls = 0;
        var normal = CpuPowerManager.ReadPossibleBoostNameCore((IntPtr buf, ref uint size) =>
        {
            calls++;
            Assert.Equal(512u, size);
            var bytes = Encoding.Unicode.GetBytes("  Aggressive  ");
            Marshal.Copy(bytes, 0, buf, bytes.Length);
            size = (uint)bytes.Length;
            return 0u;
        });
        Assert.Equal(1, calls);
        Assert.Equal("Aggressive", normal);

        // ERROR_MORE_DATA resize > 512 bytes where writer fills exact byte count WITHOUT trailing NUL
        var longName = new string('B', 300); // 600 UTF-16 bytes > 512
        var longBytes = Encoding.Unicode.GetBytes(longName);
        Assert.Equal(600, longBytes.Length);

        calls = 0;
        var resized = CpuPowerManager.ReadPossibleBoostNameCore((IntPtr buf, ref uint size) =>
        {
            calls++;
            if (calls == 1)
            {
                Assert.Equal(512u, size);
                size = (uint)longBytes.Length;
                return 234u;
            }

            Assert.Equal((uint)longBytes.Length, size);
            Marshal.Copy(longBytes, 0, buf, longBytes.Length);
            return 0u;
        });
        Assert.Equal(2, calls);
        Assert.Equal(longName, resized);

        // Non-zero error and whitespace-only strings return null
        Assert.Null(CpuPowerManager.ReadPossibleBoostNameCore((IntPtr _, ref uint _) => 259u));
        Assert.Null(CpuPowerManager.ReadPossibleBoostNameCore((IntPtr buf, ref uint size) =>
        {
            var ws = Encoding.Unicode.GetBytes("   ");
            Marshal.Copy(ws, 0, buf, ws.Length);
            size = (uint)ws.Length;
            return 0u;
        }));
    }

    [Theory]
    [InlineData(uint.MaxValue)]
    [InlineData((uint)int.MaxValue)]
    public void ReadPossibleBoostNameCore_OverflowSizeOnErrorMoreData_ThrowsWithoutDoubleFree(uint overflowSize)
    {
        int calls = 0;
        Assert.Throws<OverflowException>(() =>
            CpuPowerManager.ReadPossibleBoostNameCore((IntPtr _, ref uint size) =>
            {
                calls++;
                size = overflowSize;
                return 234u;
            }));
        Assert.Equal(1, calls);
    }

    [Fact]
    public void ApplyProfileCore_StaleOrAlreadyAppliedVersion_ExitsBeforeAcquiringMutex()
    {
        var backend = new FakePowerSchemeBackend();
        using var scope = CpuPowerManager.UseBackendForTests(backend);
        long previousLastApplied = CpuPowerManager.GetLastAppliedVersionForTests();

        try
        {
            int staleVersion = CpuPowerManager.EnqueueProfileRequest(PowerProfile.Balanced, isOnline: true);
            int latestVersion = CpuPowerManager.EnqueueProfileRequest(PowerProfile.Performance, isOnline: true);

            int lockAcquireAttempts = 0;

            // Superseded request (v1 != _pendingVersion) must skip mutex acquisition entirely.
            CpuPowerManager.ApplyProfileCore(staleVersion, (_, _) =>
            {
                lockAcquireAttempts++;
                return null;
            });
            Assert.Equal(0, lockAcquireAttempts);

            // Already-applied request (version <= _lastAppliedVersion) must also skip mutex acquisition.
            CpuPowerManager.SetLastAppliedVersionForTests(latestVersion);
            CpuPowerManager.ApplyProfileCore(latestVersion, (_, _) =>
            {
                lockAcquireAttempts++;
                return null;
            });
            Assert.Equal(0, lockAcquireAttempts);

            // Fresh pending request (> _lastAppliedVersion) proceeds to acquire the mutex.
            int freshVersion = CpuPowerManager.EnqueueProfileRequest(PowerProfile.Turbo, isOnline: true);
            CpuPowerManager.ApplyProfileCore(freshVersion, (_, _) =>
            {
                lockAcquireAttempts++;
                return null; // Simulate lock timeout without touching Windows power settings.
            });
            Assert.Equal(1, lockAcquireAttempts);
        }
        finally
        {
            CpuPowerManager.SetLastAppliedVersionForTests(previousLastApplied);
        }
    }

    [Fact]
    public async Task ApplyProfileLimitsAsync_ManageCpuPowerDisabled_IsNoOp()
    {
        var backend = new FakePowerSchemeBackend();
        var store = new CpuPowerManager.InMemoryPowerBackupStore();
        using var scope = CpuPowerManager.UseBackendForTests(backend, store);
        long previousLastApplied = CpuPowerManager.GetLastAppliedVersionForTests();

        try
        {
            // Default ManageCpuPower == 0 (opt-in disabled): switching Scenario Mode must not touch powrprof or powercfg.
            await CpuPowerManager.ApplyProfileLimitsAsync(PowerProfile.Turbo, isOnline: true);
            await CpuPowerManager.ApplyProfileLimitsAsync(PowerProfile.Quiet, isOnline: false);

            // Explicitly saved 0 also remains a complete no-op.
            store.TrySaveInt("ManageCpuPower", 0);
            await CpuPowerManager.ApplyProfileLimitsAsync(PowerProfile.Performance, isOnline: true);

            Assert.Equal(0, backend.GetActiveSchemeCallCount);
            Assert.Equal(0, backend.ReadCallCount);
            Assert.Empty(backend.WriteCalls);
            Assert.Empty(backend.SetActiveCalls);
            Assert.Empty(backend.PowerCfgCalls);
        }
        finally
        {
            CpuPowerManager.SetLastAppliedVersionForTests(previousLastApplied);
        }
    }

    // -------------------------------------------------------------------------
    // Test #5: Legacy NitroSense 3.1 WindowsPowerPlan GUID mapping, reverse
    // readback, S0ix Modern Standby Power Overlay fallback & PERFEPP fallback
    // -------------------------------------------------------------------------

    [Fact]
    public async Task WindowsPowerPlan_GuidMapping_ReverseReadback_AndS0ixModernStandbyFallback()
    {
        // Exact NitroSense 3.1 Windows Power Plan GUIDs
        Assert.Equal(new Guid("a1841308-3541-4fab-bc81-f71556f20b4a"), CpuPowerManager.MapProfileToWindowsSchemeGuid(PowerProfile.Quiet));
        Assert.Equal(new Guid("381b4222-f694-41f0-9685-ff5bb260df2e"), CpuPowerManager.MapProfileToWindowsSchemeGuid(PowerProfile.Balanced));
        Assert.Equal(new Guid("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c"), CpuPowerManager.MapProfileToWindowsSchemeGuid(PowerProfile.Performance));

        Assert.Equal(PowerProfile.Quiet, CpuPowerManager.MapWindowsSchemeGuidToProfile(CpuPowerManager.PowerSaverSchemeGuid));
        Assert.Equal(PowerProfile.Balanced, CpuPowerManager.MapWindowsSchemeGuidToProfile(CpuPowerManager.BalancedSchemeGuid));
        Assert.Equal(PowerProfile.Performance, CpuPowerManager.MapWindowsSchemeGuidToProfile(CpuPowerManager.HighPerformanceSchemeGuid));
        Assert.Null(CpuPowerManager.MapWindowsSchemeGuidToProfile(Guid.NewGuid()));

        // Exact Windows 11 Power Overlay GUIDs
        Assert.Equal(new Guid("961cc777-2547-4f9d-8174-7d86181b8a7a"), CpuPowerManager.MapProfileToOverlayGuid(PowerProfile.Quiet));
        Assert.Equal(Guid.Empty, CpuPowerManager.MapProfileToOverlayGuid(PowerProfile.Balanced));
        Assert.Equal(new Guid("ded574b5-45a0-4f42-8737-46345c09c238"), CpuPowerManager.MapProfileToOverlayGuid(PowerProfile.Performance));

        // 1. Classic OS where Power Saver, Balanced, High Performance are all enumerated
        var classicBackend = new FakePowerSchemeBackend();
        classicBackend.EnumeratedSchemes.AddRange(new[]
        {
            CpuPowerManager.PowerSaverSchemeGuid,
            CpuPowerManager.BalancedSchemeGuid,
            CpuPowerManager.HighPerformanceSchemeGuid
        });

        Assert.True(CpuPowerManager.SetWindowsPowerPlan(PowerProfile.Quiet, classicBackend));
        Assert.Equal(CpuPowerManager.PowerSaverSchemeGuid, classicBackend.ActiveScheme);
        Assert.Equal(PowerProfile.Quiet, CpuPowerManager.GetActiveWindowsPowerPlanProfile(classicBackend));
        Assert.Empty(classicBackend.SetOverlayCalls);

        Assert.True(CpuPowerManager.SetWindowsPowerPlan(PowerProfile.Performance, classicBackend));
        Assert.Equal(CpuPowerManager.HighPerformanceSchemeGuid, classicBackend.ActiveScheme);
        Assert.Equal(PowerProfile.Performance, CpuPowerManager.GetActiveWindowsPowerPlanProfile(classicBackend));

        Assert.True(CpuPowerManager.SetWindowsPowerPlan(PowerProfile.Balanced, classicBackend));
        Assert.Equal(CpuPowerManager.BalancedSchemeGuid, classicBackend.ActiveScheme);
        Assert.Equal(PowerProfile.Balanced, CpuPowerManager.GetActiveWindowsPowerPlanProfile(classicBackend));

        // 2. Windows 11 Modern Standby (S0ix): only Balanced is present in PowerEnumerate -> Power Overlay fallback
        var s0ixBackend = new FakePowerSchemeBackend
        {
            ActiveScheme = CpuPowerManager.BalancedSchemeGuid,
            SetOverlayResult = 0,
            GetActualOverlayResult = 0
        };
        s0ixBackend.EnumeratedSchemes.Add(CpuPowerManager.BalancedSchemeGuid);

        Assert.True(CpuPowerManager.SetWindowsPowerPlan(PowerProfile.Performance, s0ixBackend));
        Assert.Equal(CpuPowerManager.BestPerformanceOverlayGuid, s0ixBackend.SetOverlayCalls[^1]);
        Assert.Equal(PowerProfile.Performance, CpuPowerManager.GetActiveWindowsPowerPlanProfile(s0ixBackend));

        Assert.True(CpuPowerManager.SetWindowsPowerPlan(PowerProfile.Quiet, s0ixBackend));
        Assert.Equal(CpuPowerManager.BetterBatteryOverlayGuid, s0ixBackend.SetOverlayCalls[^1]);
        Assert.Equal(PowerProfile.Quiet, CpuPowerManager.GetActiveWindowsPowerPlanProfile(s0ixBackend));

        // Returning to Balanced on S0ix also resets the Power Overlay back to Guid.Empty
        Assert.True(CpuPowerManager.SetWindowsPowerPlan(PowerProfile.Balanced, s0ixBackend));
        Assert.Equal(CpuPowerManager.BalancedOverlayGuid, s0ixBackend.SetOverlayCalls[^1]);
        Assert.Equal(PowerProfile.Balanced, CpuPowerManager.GetActiveWindowsPowerPlanProfile(s0ixBackend));

        // 3. Double fallback when classic plans are hidden AND PowerSetActiveOverlayScheme fails -> PERFEPP fallback without crashing
        var eppFallbackBackend = new FakePowerSchemeBackend
        {
            ActiveScheme = CpuPowerManager.BalancedSchemeGuid,
            SetOverlayResult = 1168 // ERROR_NOT_FOUND
        };
        eppFallbackBackend.EnumeratedSchemes.Add(CpuPowerManager.BalancedSchemeGuid);
        eppFallbackBackend.SetValue(CpuPowerManager.EppSettingGuid, ac: 50, dc: 50);

        Assert.True(CpuPowerManager.SetWindowsPowerPlan(PowerProfile.Performance, eppFallbackBackend));
        Assert.Equal(0u, eppFallbackBackend.Values[(CpuPowerManager.EppSettingGuid, true)]);
        Assert.Equal(0u, eppFallbackBackend.Values[(CpuPowerManager.EppSettingGuid, false)]);

        Assert.True(CpuPowerManager.SetWindowsPowerPlan(PowerProfile.Quiet, eppFallbackBackend));
        Assert.Equal(75u, eppFallbackBackend.Values[(CpuPowerManager.EppSettingGuid, true)]);
        Assert.Equal(75u, eppFallbackBackend.Values[(CpuPowerManager.EppSettingGuid, false)]);

        // Returning to Balanced when overlay is unavailable also restores PERFEPP back to 50% on AC & DC
        Assert.True(CpuPowerManager.SetWindowsPowerPlan(PowerProfile.Balanced, eppFallbackBackend));
        Assert.Equal(50u, eppFallbackBackend.Values[(CpuPowerManager.EppSettingGuid, true)]);
        Assert.Equal(50u, eppFallbackBackend.Values[(CpuPowerManager.EppSettingGuid, false)]);

        // 4. Engine read-only external Windows power scheme sync: updates CurrentProfile without writeback,
        // ignores unchanged profile, and never deadlocks when _powerGate is already held.
        using var engine = NHelperEngine.CreateUninitializedForTest(hasNvidiaGpu: false);
        int hardwareWrites = 0;
        int stateChanges = 0;
        engine.SetPowerModeOverrideForTest = _ => { hardwareWrites++; return Task.CompletedTask; };
        engine.StateChanged += () => stateChanges++;
        PowerProfile livePlan = PowerProfile.Performance;
        engine.GetWindowsPowerPlanModeOverrideForTest = () => livePlan;

        Assert.True(engine.SyncWindowsPowerPlanReadOnly("test-os-change"));
        Assert.Equal(PowerProfile.Performance, engine.CurrentProfile);
        Assert.Equal(1, stateChanges);
        Assert.Equal(0, hardwareWrites);

        // Repeated notification with unchanged profile does not spam StateChanged
        Assert.False(engine.SyncWindowsPowerPlanReadOnly("test-os-repeat"));
        Assert.Equal(1, stateChanges);

        // Busy _powerGate skips immediately without blocking/deadlocking
        livePlan = PowerProfile.Quiet;
        Assert.True(engine.PowerGateForTest.Wait(0));
        try
        {
            Assert.False(engine.SyncWindowsPowerPlanReadOnly("test-busy-gate"));
            Assert.Equal(PowerProfile.Performance, engine.CurrentProfile);
        }
        finally
        {
            engine.PowerGateForTest.Release();
        }

        // 5. Self-write guard: within 600ms of SetPowerModeAsync (e.g. PERFEPP fallback activating Balanced),
        // SyncWindowsPowerPlanReadOnly does not overwrite CurrentProfile; after >= 600ms it syncs normally.
        long nowMs = 20_000;
        engine.TickCountMsProviderForTest = () => Volatile.Read(ref nowMs);
        engine.SetFansWithSettleOverrideForTest = (_, _, _) => Task.FromResult(true);
        await engine.SetPowerModeAsync(PowerProfile.Performance, showOsd: false, trigger: "user");
        livePlan = PowerProfile.Balanced;

        nowMs += 200; // within 600ms self-trigger window -> skipped
        Assert.False(engine.SyncWindowsPowerPlanReadOnly("self-triggered-balanced"));
        Assert.Equal(PowerProfile.Performance, engine.CurrentProfile);

        nowMs += NHelperEngine.WindowsPowerPlanSelfTriggerGuardMs; // past guard window -> syncs externally
        Assert.True(engine.SyncWindowsPowerPlanReadOnly("external-balanced"));
        Assert.Equal(PowerProfile.Balanced, engine.CurrentProfile);
    }
}
