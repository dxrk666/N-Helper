using System;
using System.Collections.Generic;
using System.Security;
using System.Threading.Tasks;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;
using NHelper.Managers;
using Xunit;

namespace NHelper.Tests;

[Collection("AppEventsStatic")]
public class PawnIoTests
{
    private const uint ServiceStopped = 1;
    private const uint ServiceRunning = 4;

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
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public void ChannelEnsureOpen_LoadModuleFailure_BacksOffDuringCooldown_LogsOnce_AndResetsOnCloseAndSuccess()
    {
        var channel = new PawnIo.Channel("Test.bin", "TestModule");
        var t0 = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        int openCalls = 0;
        int loadCalls = 0;
        var logFlags = new List<bool>();
        var openedHandles = new List<SafeFileHandle>();
        bool shouldLoadSucceed = false;

        SafeFileHandle? OpenFakeDevice()
        {
            openCalls++;
            var h = new SafeFileHandle(new IntPtr(0x100 + openedHandles.Count), ownsHandle: false);
            openedHandles.Add(h);
            return h;
        }

        bool LoadFakeModule(SafeFileHandle _, bool logOnError)
        {
            loadCalls++;
            logFlags.Add(logOnError);
            return shouldLoadSucceed;
        }

        // 1. Initial failure: opens device, attempts LoadModule with logOnError=true, disposes handle, enters 45s cooldown.
        Assert.False(channel.EnsureOpenCore(t0, OpenFakeDevice, LoadFakeModule));
        Assert.Equal(1, openCalls);
        Assert.Equal(1, loadCalls);
        Assert.Equal(new[] { true }, logFlags);
        Assert.True(openedHandles[0].IsClosed);
        Assert.True(channel.IsInLoadCooldown(t0));
        Assert.True(channel.LoadFailureLogged);
        Assert.Null(channel.Device);

        // 2. Calls inside cooldown window skip OpenDevice and LoadModule without logging.
        Assert.False(channel.EnsureOpenCore(t0.AddSeconds(10), OpenFakeDevice, LoadFakeModule));
        Assert.False(channel.EnsureOpenCore(t0.AddSeconds(44), OpenFakeDevice, LoadFakeModule));
        Assert.Equal(1, openCalls);
        Assert.Equal(1, loadCalls);

        // 3. After cooldown expires, retries once with logOnError=false (no repeated Logger.Warn spam).
        var tRetry = t0 + PawnIo.LoadModuleFailureCooldown;
        Assert.False(channel.IsInLoadCooldown(tRetry));
        Assert.False(channel.EnsureOpenCore(tRetry, OpenFakeDevice, LoadFakeModule));
        Assert.Equal(2, openCalls);
        Assert.Equal(2, loadCalls);
        Assert.Equal(new[] { true, false }, logFlags);
        Assert.True(openedHandles[1].IsClosed);
        Assert.True(channel.IsInLoadCooldown(tRetry.AddSeconds(1)));

        // 4. Channel.Close() clears cooldown and _loadFailureLogged so next failure logs once again.
        channel.Close();
        Assert.False(channel.IsInLoadCooldown(tRetry.AddSeconds(1)));
        Assert.False(channel.LoadFailureLogged);

        var tAfterClose = tRetry.AddSeconds(2);
        Assert.False(channel.EnsureOpenCore(tAfterClose, OpenFakeDevice, LoadFakeModule));
        Assert.Equal(3, openCalls);
        Assert.Equal(3, loadCalls);
        Assert.Equal(new[] { true, false, true }, logFlags);
        Assert.True(openedHandles[2].IsClosed);

        // 5. After cooldown expires and LoadModule succeeds, backoff resets and Device stays cached.
        shouldLoadSucceed = true;
        var tSuccess = tAfterClose + PawnIo.LoadModuleFailureCooldown;
        Assert.True(channel.EnsureOpenCore(tSuccess, OpenFakeDevice, LoadFakeModule));
        Assert.Equal(4, openCalls);
        Assert.Equal(4, loadCalls);
        Assert.False(channel.IsInLoadCooldown(tSuccess));
        Assert.False(channel.LoadFailureLogged);
        Assert.NotNull(channel.Device);
        Assert.False(openedHandles[3].IsClosed);

        // Cached open device returns true immediately without opening again.
        Assert.True(channel.EnsureOpenCore(tSuccess.AddSeconds(1), OpenFakeDevice, LoadFakeModule));
        Assert.Equal(4, openCalls);
        Assert.Equal(4, loadCalls);

        channel.Close();
        Assert.True(openedHandles[3].IsClosed);
        Assert.Null(channel.Device);
    }

    [Fact]
    public void CloseAllChannels_And_SetAntiCheatPausedTrue_ResetAmdSmuVerificationCache()
    {
        using var regGuard = new RegistryValueGuard(PawnIo.AntiCheatPausedKey);
        var prevMp1 = AmdRyzenSmuManager.Mp1VerifiedForTest;

        try
        {
            AmdRyzenSmuManager.Mp1VerifiedForTest = true;
            Assert.True(AmdRyzenSmuManager.Mp1VerifiedForTest);

            PawnIo.CloseAllChannels();
            Assert.Null(AmdRyzenSmuManager.Mp1VerifiedForTest);

            AmdRyzenSmuManager.Mp1VerifiedForTest = true;
            PawnIo.SetAntiCheatPaused(true);
            Assert.Null(AmdRyzenSmuManager.Mp1VerifiedForTest);
        }
        finally
        {
            AmdRyzenSmuManager.Mp1VerifiedForTest = prevMp1;
            PawnIo.ReloadAntiCheatPausedCache();
        }
    }

    [Fact]
    public async Task ResumeDriverCoreAsync_WhenProbeFails_DoesNotClearAntiCheatPausedAndClosesChannels()
    {
        bool paused = true;
        var callLog = new List<string>();

        var deps = new PawnIoServiceController.ResumeDriverDependencies(
            QueryRawServiceState: () => ServiceStopped,
            StartService: () =>
            {
                callLog.Add("StartService");
                return (true, 0);
            },
            DelayAfterStartAsync: () =>
            {
                callLog.Add("Delay");
                return Task.CompletedTask;
            },
            ResetSmuCache: () => callLog.Add("ResetSmuCache"),
            VerifyCurrentCpuForResume: () =>
            {
                callLog.Add("VerifyCurrentCpuForResume");
                return false;
            },
            SetAntiCheatPaused: p =>
            {
                paused = p;
                callLog.Add($"SetAntiCheatPaused({p})");
            },
            CloseAllChannels: () => callLog.Add("CloseAllChannels"),
            RaiseStateChanged: () => callLog.Add("RaiseStateChanged"),
            GetState: () => paused ? PawnIoDriverState.PausedHandlesOnly : PawnIoDriverState.Running);

        var result = await PawnIoServiceController.ResumeDriverCoreAsync(deps);

        Assert.False(result.Ok);
        Assert.Equal(PawnIoDriverState.PausedHandlesOnly, result.State);
        Assert.True(paused);
        Assert.Contains("ResetSmuCache", callLog);
        Assert.Contains("VerifyCurrentCpuForResume", callLog);
        Assert.Contains("CloseAllChannels", callLog);
        Assert.DoesNotContain("SetAntiCheatPaused(False)", callLog);
        Assert.DoesNotContain("RaiseStateChanged", callLog);
    }

    [Fact]
    public async Task ResumeDriverCoreAsync_WhenServiceStopsAfterProbe_DoesNotClearAntiCheatPaused()
    {
        bool paused = true;
        int queryCount = 0;
        var callLog = new List<string>();

        var deps = new PawnIoServiceController.ResumeDriverDependencies(
            QueryRawServiceState: () => ++queryCount == 1 ? ServiceRunning : ServiceStopped,
            StartService: () => (true, 0),
            DelayAfterStartAsync: () => Task.CompletedTask,
            ResetSmuCache: () => callLog.Add("ResetSmuCache"),
            VerifyCurrentCpuForResume: () =>
            {
                callLog.Add("VerifyCurrentCpuForResume");
                return true;
            },
            SetAntiCheatPaused: p =>
            {
                paused = p;
                callLog.Add($"SetAntiCheatPaused({p})");
            },
            CloseAllChannels: () => callLog.Add("CloseAllChannels"),
            RaiseStateChanged: () => callLog.Add("RaiseStateChanged"),
            GetState: () => paused ? PawnIoDriverState.PausedForAntiCheat : PawnIoDriverState.Stopped);

        var result = await PawnIoServiceController.ResumeDriverCoreAsync(deps);

        Assert.False(result.Ok);
        Assert.Equal(PawnIoDriverState.PausedForAntiCheat, result.State);
        Assert.True(paused);
        Assert.Contains("CloseAllChannels", callLog);
        Assert.DoesNotContain("SetAntiCheatPaused(False)", callLog);
        Assert.DoesNotContain("RaiseStateChanged", callLog);
    }

    [Fact]
    public async Task ResumeDriverCoreAsync_WhenRunningAndProbeSucceeds_ClearsPausedOnlyAfterProbe()
    {
        bool paused = true;
        var callLog = new List<string>();

        var deps = new PawnIoServiceController.ResumeDriverDependencies(
            QueryRawServiceState: () => ServiceRunning,
            StartService: () =>
            {
                callLog.Add("StartService");
                return (true, 0);
            },
            DelayAfterStartAsync: () =>
            {
                callLog.Add("Delay");
                return Task.CompletedTask;
            },
            ResetSmuCache: () => callLog.Add("ResetSmuCache"),
            VerifyCurrentCpuForResume: () =>
            {
                Assert.True(paused); // Must probe while Anti-Cheat Mode is still paused.
                callLog.Add("VerifyCurrentCpuForResume");
                return true;
            },
            SetAntiCheatPaused: p =>
            {
                paused = p;
                callLog.Add($"SetAntiCheatPaused({p})");
            },
            CloseAllChannels: () => callLog.Add("CloseAllChannels"),
            RaiseStateChanged: () => callLog.Add("RaiseStateChanged"),
            GetState: () => paused ? PawnIoDriverState.PausedHandlesOnly : PawnIoDriverState.Running);

        var result = await PawnIoServiceController.ResumeDriverCoreAsync(deps);

        Assert.True(result.Ok);
        Assert.Equal(PawnIoDriverState.Running, result.State);
        Assert.False(paused);
        Assert.Equal(
            new[]
            {
                "Delay",
                "ResetSmuCache",
                "VerifyCurrentCpuForResume",
                "SetAntiCheatPaused(False)",
                "RaiseStateChanged"
            },
            callLog);
    }
}
