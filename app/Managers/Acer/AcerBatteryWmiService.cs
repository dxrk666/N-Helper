using System;
using System.Linq;
using System.Threading.Tasks;
using NHelper.Diagnostics;

namespace NHelper.Managers.Acer;

internal sealed class AcerBatteryWmiService
{
    private readonly IAcerWmiTransport _transport;
    private bool _batteryFailureLogged;

    public AcerBatteryWmiService(IAcerWmiTransport transport)
    {
        _transport = transport ?? throw new ArgumentNullException(nameof(transport));
    }

    internal void ResetCacheForSimulation()
    {
        _batteryFailureLogged = false;
    }

    public Task<bool> SetChargeLimitAsync(bool enable)
    {
        return Task.Run(() =>
        {
            return _transport.ExecuteLocked(() =>
            {
                try
                {
                    var write = _transport.TrySetBatteryHealthControl(
                        AcerWmiProtocol.BatteryNumber,
                        AcerWmiProtocol.BatteryFunctionMask,
                        (byte)(enable ? 1 : 0));

                    if (!write.ClassAvailable)
                    {
                        if (!_batteryFailureLogged)
                        {
                            Logger.Warn("WMI: BatteryControl is not available; charge limit was not applied.");
                            _batteryFailureLogged = true;
                        }
                        return false;
                    }

                    if (!write.Invoked) return false;

                    var status = BatteryCalibrationManager.ParseReturnCode(write.ReturnCode);
                    Logger.Info($"Battery charge limit: {(enable ? "80%" : "full")} requested" +
                                (status == 0 ? "." : $"; the EC answered {status}."));
                    return status == 0;
                }
                catch (Exception ex)
                {
                    Logger.Warn("WMI: failed to set the battery charge limit.", ex);
                    _transport.InvalidateBattery();
                    return false;
                }
            });
        });
    }

    /// <summary>
    /// Reads both the 80% battery charge limit (bit 0, slot 0) and battery calibration (bit 1, slot 1)
    /// capabilities and active states from a single <c>GetBatteryHealthControlStatus</c> WMI call,
    /// or returns <see langword="null"/> when <c>BatteryControl</c> is absent or fails.
    /// </summary>
    public BatteryHealthStatus? GetBatteryHealthControlStatus()
    {
        return _transport.ExecuteLocked<BatteryHealthStatus?>(() =>
        {
            try
            {
                var status = _transport.GetBatteryHealthControlStatus(AcerWmiProtocol.BatteryNumber, 1);
                if (status is not { } raw) return null;

                return BatteryCalibrationManager.ParseBatteryHealthStatus(
                    rawReturn: null,
                    rawList: raw.FunctionList,
                    rawStatus: raw.FunctionStatuses);
            }
            catch (Exception ex)
            {
                Logger.Warn("WMI: could not read the battery health control status.", ex);
                _transport.InvalidateBattery();
                return null;
            }
        });
    }

    /// <summary>
    /// Whether the first battery can calibrate and whether it is doing so now, or null when the
    /// model does not answer. The function list carries one bit per feature: bit 0 is the 80 %
    /// charge limit and bit 1 is calibration. Calibration itself runs in the embedded controller:
    /// enabling it drains the pack to empty and charges it back to full, which relearns capacity.
    /// </summary>
    public (bool Supported, bool Active)? GetBatteryCalibration() =>
        GetBatteryHealthControlStatus() is { ProbeSucceeded: true } status
            ? (status.CalibrationSupported, status.CalibrationRunning)
            : null;

    /// <summary>Starts or stops the controller's own calibration. The write is the same call as the
    /// charge limit, with the calibration bit instead of the health bit.</summary>
    public Task<bool> SetBatteryCalibrationAsync(bool enable)
    {
        return Task.Run(() =>
        {
            return _transport.ExecuteLocked(() =>
            {
                try
                {
                    var write = _transport.TrySetBatteryHealthControl(
                        AcerWmiProtocol.BatteryNumber,
                        AcerWmiProtocol.BatteryCalibrationMask,
                        (byte)(enable ? 1 : 0));

                    if (!write.ClassAvailable)
                    {
                        if (!_batteryFailureLogged)
                        {
                            Logger.Warn("WMI: BatteryControl is not available; calibration was not applied.");
                            _batteryFailureLogged = true;
                        }
                        return false;
                    }

                    if (!write.Invoked) return false;

                    var status = BatteryCalibrationManager.ParseReturnCode(write.ReturnCode);
                    Logger.Info($"Battery calibration: {(enable ? "started" : "stopped")}" +
                                (status == 0 ? "." : $"; the EC answered {status}."));
                    return status == 0;
                }
                catch (Exception ex)
                {
                    Logger.Warn("WMI: failed to change the battery calibration state.", ex);
                    _transport.InvalidateBattery();
                    return false;
                }
            });
        });
    }

    /// <summary>
    /// Power-off USB charging as the firmware has it; null when this model does not answer
    /// (the APGeAction class is only partly implemented on some BIOSes).
    /// </summary>
    public UsbChargingState? GetUsbCharging()
    {
        if (!_transport.TryReadActionFunction(AcerWmiProtocol.UsbChargingQuery, out var value))
            return null;

        if ((value & AcerWmiProtocol.ByteMask) != 0)
        {
            Logger.Info($"WMI: USB charging answered non-zero status 0x{value:X}; treating it as unsupported.");
            return null;
        }

        var state = (int)((value >> 8) & 0xFF);
        var floor = (int)((value >> 16) & 0xFF);

        // The firmware answers 0x0F or 0x1F for this function. Anything else means it
        // does not implement it, and reading that as "off" would offer a toggle that
        // cannot do anything. A BIOS that answers a constant for every function does
        // exactly this.
        if (state != AcerWmiProtocol.UsbChargingOn &&
            state != AcerWmiProtocol.UsbChargingOff)
        {
            Logger.Info($"WMI: USB charging answered 0x{value:X} " +
                        $"(state 0x{state:X2}); treating it as unsupported.");
            return null;
        }

        return new UsbChargingState(
            state == AcerWmiProtocol.UsbChargingOn,
            AcerWmiProtocol.UsbChargingFloors.Contains(floor) ? floor : null);
    }

    /// <summary>Enables or disables power-off USB charging, stopping at the given battery level.</summary>
    public bool SetUsbCharging(bool on, int floor)
    {
        if (!AcerWmiProtocol.UsbChargingFloors.Contains(floor)) return false;

        return _transport.TryWriteActionFunction(AcerWmiProtocol.UsbChargingPayload(on, floor));
    }
}
