using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using NHelper.Diagnostics;
using NHelper.Helpers;
using NHelper.Simulation;

namespace NHelper.Managers;

public enum PawnIoDriverState
{
    NotInstalled,
    Running,
    Stopped,
    PausedForAntiCheat,
    PausedHandlesOnly
}

public readonly record struct PawnIoToggleResult(bool Ok, PawnIoDriverState State, string Detail);

/// <summary>
/// Manages the installed PawnIO kernel driver service via Win32 SCM (advapi32.dll, zero extra
/// NuGet dependencies) to support 1-click Anti-Cheat Mode: closes all \Device\PawnIO handles
/// across tray and dashboard, stops PawnIO.sys cleanly, and switches seamlessly to EC WMI.
/// </summary>
public static class PawnIoServiceController
{
    private const string ServiceName = "PawnIO";
    public const string OfficialDownloadUrl = "https://github.com/namazso/PawnIO.Setup/releases/latest";

    private const uint ScManagerConnect = 0x0001;
    private const uint ServiceQueryStatus = 0x0004;
    private const uint ServiceStart = 0x0010;
    private const uint ServiceStop = 0x0020;
    private const uint ServiceControlStop = 0x00000001;

    private const uint ServiceStopped = 1;
    private const uint ServiceStartPending = 2;
    private const uint ServiceStopPending = 3;
    private const uint ServiceRunning = 4;

    public static PawnIoDriverState GetState()
    {
        if (SimulationRuntime.ActiveBackend is { } sim)
            return sim.Smu.GetPawnIoDriverState(PawnIo.IsAntiCheatPaused);

        var paused = PawnIo.IsAntiCheatPaused;
        var raw = QueryRawServiceState();
        if (raw is null) return PawnIoDriverState.NotInstalled;

        if (paused)
            return raw == ServiceStopped ? PawnIoDriverState.PausedForAntiCheat : PawnIoDriverState.PausedHandlesOnly;

        return raw == ServiceRunning ? PawnIoDriverState.Running : PawnIoDriverState.Stopped;
    }

    public static Task<PawnIoToggleResult> PauseForAntiCheatAsync() => Task.Run(async () =>
    {
        if (SimulationRuntime.ActiveBackend is { } sim)
        {
            PawnIo.SetAntiCheatPaused(true);
            sim.Smu.SetDriverRunning(false);
            AppEvents.RaisePawnIoStateChanged();
            return new PawnIoToggleResult(true, PawnIoDriverState.PausedForAntiCheat,
                "[SIM SMU] PawnIO paused cleanly for Anti-Cheat Mode.");
        }

        try
        {
            Logger.Info("PawnIO: engaging Anti-Cheat Mode (closing handles and stopping PawnIO driver).");
            PawnIo.SetAntiCheatPaused(true);
            AppEvents.RaisePawnIoStateChanged();

            // Brief settle window so any in-flight handle close finishes before stopping the driver.
            await Task.Delay(50).ConfigureAwait(false);

            var raw = QueryRawServiceState();
            if (raw is null)
                return new PawnIoToggleResult(true, PawnIoDriverState.NotInstalled,
                    "PawnIO is not installed; operating in driverless EC WMI mode.");

            if (raw == ServiceStopped)
                return new PawnIoToggleResult(true, PawnIoDriverState.PausedForAntiCheat,
                    "PawnIO driver is already stopped. Driverless EC WMI active.");

            var (stopped, error) = StopService(TimeSpan.FromSeconds(5));
            var finalState = GetState();
            // Notify sibling processes AFTER StopService settles so Dashboard/Tray refresh to the
            // final stopped state (PausedForAntiCheat) instead of latching PausedHandlesOnly from
            // the pre-stop signal.
            AppEvents.RaisePawnIoStateChanged();
            if (stopped)
            {
                Logger.Info("PawnIO: kernel driver stopped cleanly for Anti-Cheat Mode.");
                return new PawnIoToggleResult(true, PawnIoDriverState.PausedForAntiCheat,
                    "PawnIO.sys unloaded. Operating in driverless EC WMI mode.");
            }

            if (error == 1052)
            {
                Logger.Info("PawnIO: app handles closed for Anti-Cheat Mode (driver does not accept STOP / error 1052).");
                return new PawnIoToggleResult(true, finalState,
                    "N-Helper closed all PawnIO handles (operating in driverless EC WMI mode).");
            }

            Logger.Warn($"PawnIO: could not stop driver (Win32 error {error}); app handles remain closed.");
            return new PawnIoToggleResult(false, finalState,
                $"N-Helper closed its PawnIO handles, but another app may still hold the driver open (error {error}).");
        }
        catch (Exception ex)
        {
            Logger.Warn("PawnIO: PauseForAntiCheatAsync failed.", ex);
            return new PawnIoToggleResult(false, GetState(), ex.Message);
        }
    });

    internal readonly record struct ResumeDriverDependencies(
        Func<uint?> QueryRawServiceState,
        Func<(bool Ok, int Error)> StartService,
        Func<Task> DelayAfterStartAsync,
        Action ResetSmuCache,
        Func<bool> VerifyCurrentCpuForResume,
        Action<bool> SetAntiCheatPaused,
        Action CloseAllChannels,
        Action RaiseStateChanged,
        Func<PawnIoDriverState> GetState);

    public static Task<PawnIoToggleResult> ResumeDriverAsync()
    {
        if (SimulationRuntime.ActiveBackend is { } sim)
        {
            sim.Smu.SetDriverRunning(true);
            PawnIo.SetAntiCheatPaused(false);
            AmdRyzenSmuManager.ResetVerificationCache();
            AppEvents.RaisePawnIoStateChanged();
            return Task.FromResult(new PawnIoToggleResult(true, PawnIoDriverState.Running,
                "[SIM SMU] PawnIO resumed cleanly."));
        }

        return ResumeDriverCoreAsync(new ResumeDriverDependencies(
            QueryRawServiceState: QueryRawServiceState,
            StartService: () => StartService(TimeSpan.FromSeconds(5)),
            DelayAfterStartAsync: () => Task.Delay(150),
            ResetSmuCache: AmdRyzenSmuManager.ResetVerificationCache,
            VerifyCurrentCpuForResume: PawnIo.VerifyCurrentCpuForResume,
            SetAntiCheatPaused: PawnIo.SetAntiCheatPaused,
            CloseAllChannels: PawnIo.CloseAllChannels,
            RaiseStateChanged: AppEvents.RaisePawnIoStateChanged,
            GetState: GetState));
    }

    internal static Task<PawnIoToggleResult> ResumeDriverCoreAsync(ResumeDriverDependencies deps) => Task.Run(async () =>
    {
        try
        {
            Logger.Info("PawnIO: resuming PawnIO driver.");

            var raw = deps.QueryRawServiceState();
            if (raw is null)
            {
                return new PawnIoToggleResult(false, PawnIoDriverState.NotInstalled,
                    "PawnIO driver is not installed on this system.");
            }

            if (raw != ServiceRunning)
            {
                var (started, error) = deps.StartService();
                if (!started)
                {
                    Logger.Warn($"PawnIO: could not start driver (Win32 error {error}).");
                    return new PawnIoToggleResult(false, deps.GetState(),
                        $"Failed to start PawnIO driver (error {error}).");
                }
            }

            await deps.DelayAfterStartAsync().ConfigureAwait(false);
            deps.ResetSmuCache();

            var live = deps.VerifyCurrentCpuForResume();
            var postProbeRaw = deps.QueryRawServiceState();
            var serviceRunning = postProbeRaw == ServiceRunning;

            if (!serviceRunning || !live)
            {
                deps.CloseAllChannels();
                var failedState = deps.GetState();
                Logger.Warn($"PawnIO: driver resume probe failed (serviceRunning={serviceRunning}, answers={live}, state={failedState}); keeping Anti-Cheat Mode paused.");
                return new PawnIoToggleResult(false, failedState,
                    serviceRunning
                        ? "PawnIO service is running, but the driver did not respond to CPU probe."
                        : $"PawnIO service did not stay running (state: {failedState}).");
            }

            deps.SetAntiCheatPaused(false);
            deps.RaiseStateChanged();

            var actualState = deps.GetState();
            Logger.Info($"PawnIO: driver resume completed (state={actualState}, answers={live}).");
            return new PawnIoToggleResult(actualState == PawnIoDriverState.Running, actualState,
                actualState == PawnIoDriverState.Running
                    ? "PawnIO active (direct Ryzen SMU telemetry enabled)."
                    : $"PawnIO service did not stay running (state: {actualState}).");
        }
        catch (Exception ex)
        {
            Logger.Warn("PawnIO: ResumeDriverAsync failed.", ex);
            return new PawnIoToggleResult(false, deps.GetState(), ex.Message);
        }
    });

    private static uint? QueryRawServiceState()
    {
        var scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero) return null;

        try
        {
            var svc = OpenServiceW(scm, ServiceName, ServiceQueryStatus);
            if (svc == IntPtr.Zero) return null;

            try
            {
                return QueryServiceStatus(svc, out var status) ? status.dwCurrentState : (uint?)null;
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    private static (bool Ok, int Error) StopService(TimeSpan timeout)
    {
        var scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero) return (false, Marshal.GetLastWin32Error());

        try
        {
            var svc = OpenServiceW(scm, ServiceName, ServiceQueryStatus | ServiceStop);
            if (svc == IntPtr.Zero) return (false, Marshal.GetLastWin32Error());

            try
            {
                if (!ControlService(svc, ServiceControlStop, out var status))
                {
                    var err = Marshal.GetLastWin32Error();
                    // ERROR_SERVICE_NOT_ACTIVE = 1062
                    if (err == 1062) return (true, 0);
                    // ERROR_SERVICE_CANNOT_ACCEPT_CTRL = 1061 (e.g., already SERVICE_STOP_PENDING)
                    if (err == 1061 && QueryServiceStatus(svc, out status))
                    {
                        if (status.dwCurrentState == ServiceStopped) return (true, 0);
                        if (status.dwCurrentState != ServiceStopPending) return (false, err);
                    }
                    else
                    {
                        return (false, err);
                    }
                }

                var deadline = DateTime.UtcNow + timeout;
                var queryErr = 0;
                while (status.dwCurrentState != ServiceStopped && DateTime.UtcNow < deadline)
                {
                    System.Threading.Thread.Sleep(100);
                    if (!QueryServiceStatus(svc, out status))
                    {
                        queryErr = Marshal.GetLastWin32Error();
                        break;
                    }
                }

                if (status.dwCurrentState == ServiceStopped)
                    return (true, 0);

                return (false, queryErr != 0 ? queryErr : 1460); // ERROR_TIMEOUT
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    private static (bool Ok, int Error) StartService(TimeSpan timeout)
    {
        var scm = OpenSCManagerW(null, null, ScManagerConnect);
        if (scm == IntPtr.Zero) return (false, Marshal.GetLastWin32Error());

        try
        {
            var svc = OpenServiceW(scm, ServiceName, ServiceQueryStatus | ServiceStart);
            if (svc == IntPtr.Zero) return (false, Marshal.GetLastWin32Error());

            try
            {
                if (!StartServiceW(svc, 0, IntPtr.Zero))
                {
                    var err = Marshal.GetLastWin32Error();
                    // ERROR_SERVICE_ALREADY_RUNNING = 1056 — also returned during SERVICE_STOP_PENDING,
                    // so inspect the actual state before assuming the driver is running.
                    if (err == 1056 && QueryServiceStatus(svc, out var existing))
                    {
                        if (existing.dwCurrentState == ServiceRunning) return (true, 0);
                        if (existing.dwCurrentState != ServiceStartPending) return (false, err);
                    }
                    else
                    {
                        return (false, err);
                    }
                }

                var deadline = DateTime.UtcNow + timeout;
                SERVICE_STATUS status = default;
                var queryErr = 0;
                while (DateTime.UtcNow < deadline)
                {
                    if (!QueryServiceStatus(svc, out status))
                    {
                        queryErr = Marshal.GetLastWin32Error();
                        break;
                    }
                    if (status.dwCurrentState == ServiceRunning) return (true, 0);
                    if (status.dwCurrentState != ServiceStartPending) break;
                    System.Threading.Thread.Sleep(100);
                }

                if (status.dwCurrentState == ServiceRunning)
                    return (true, 0);

                var finalError = queryErr != 0
                    ? queryErr
                    : (status.dwWin32ExitCode != 0 ? unchecked((int)status.dwWin32ExitCode) : 1460); // ERROR_TIMEOUT
                return (false, finalError);
            }
            finally
            {
                CloseServiceHandle(svc);
            }
        }
        finally
        {
            CloseServiceHandle(scm);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SERVICE_STATUS
    {
        public uint dwServiceType;
        public uint dwCurrentState;
        public uint dwControlsAccepted;
        public uint dwWin32ExitCode;
        public uint dwServiceSpecificExitCode;
        public uint dwCheckPoint;
        public uint dwWaitHint;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr scManager, string serviceName, uint desiredAccess);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool QueryServiceStatus(IntPtr service, out SERVICE_STATUS status);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool ControlService(IntPtr service, uint control, out SERVICE_STATUS status);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool StartServiceW(IntPtr service, uint numServiceArgs, IntPtr serviceArgVectors);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr handle);
}
