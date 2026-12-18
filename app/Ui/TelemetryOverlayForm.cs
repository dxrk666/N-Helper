using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using NHelper.Diagnostics;
using NHelper.Helpers;
using NHelper.Managers;

namespace NHelper.Ui;

/// <summary>
/// Lightweight, non-injected live telemetry bar rendered via Win32 UpdateLayeredWindow.
/// Click-through, topmost over desktop, Borderless, DX12, and FSO fullscreen games,
/// tracks active monitor and live resolution changes (e.g. 1920x1200 <-> 1280x960),
/// uses zero DLL injection (100% anti-cheat safe), and strictly respects dGPU D3 sleep.
/// </summary>
public sealed class TelemetryOverlayForm : Form
{
    public const string VisibleSettingKey = "TelemetryOverlayVisible";
    public const string CornerSettingKey = "TelemetryOverlayCorner";
    public const string OpacitySettingKey = "TelemetryOverlayOpacity";
    public const string ScaleSettingKey = "TelemetryOverlayScale";
    public const string ShowCpuSettingKey = "TelemetryOverlayShowCpu";
    public const string ShowGpuSettingKey = "TelemetryOverlayShowGpu";
    public const string ShowIgpuSettingKey = "TelemetryOverlayShowIgpu";
    public const string ShowFansSettingKey = "TelemetryOverlayShowFans";
    public const string ShowPowerClockSettingKey = "TelemetryOverlayShowPowerClock";

    internal const int MinOpacityPercent = 40;
    internal const int MaxOpacityPercent = 100;
    internal const int DefaultOpacityPercent = 85;
    internal const int MinScalePercent = 80;
    internal const int MaxScalePercent = 150;
    internal const int DefaultScalePercent = 100;

    private const byte AC_SRC_OVER = 0x00;
    private const byte AC_SRC_ALPHA = 0x01;
    private const int ULW_ALPHA = 0x00000002;
    private const int WS_EX_TOPMOST = 0x00000008;
    private const int WS_EX_TRANSPARENT = 0x00000020;
    private const int WS_EX_TOOLWINDOW = 0x00000080;
    private const int WS_EX_LAYERED = 0x00080000;
    private const int WS_EX_NOACTIVATE = 0x08000000;
    private const int GWL_EXSTYLE = -20;

    private static readonly IntPtr HWND_TOPMOST = new(-1);
    private static readonly IntPtr HWND_NOTOPMOST = new(-2);
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const uint SWP_NOOWNERZORDER = 0x0200;
    private const uint GW_HWNDPREV = 3;
    private const int DWMWA_CLOAKED = 14;

    private const uint MONITOR_DEFAULTTOPRIMARY = 0x00000001;
    private const uint MONITOR_DEFAULTTONEAREST = 0x00000002;
    private const int MDT_EFFECTIVE_DPI = 0;

    private const int WM_DISPLAYCHANGE = 0x007E;
    private const int WM_DPICHANGED = 0x02E0;
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint WINEVENT_SKIPOWNPROCESS = 0x0002;
    private const float BaseFontDip = 11.5f;

    private readonly NvidiaGpuManager? _gpuManager;
    private readonly System.Windows.Forms.Timer _refreshTimer;
    private readonly System.Windows.Forms.Timer _settleTimer;
    private readonly WinEventDelegate _winEventDelegate;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly CancellationToken _disposeToken;

    private IntPtr _foregroundHook;
    private IntPtr _higherBandHwnd;
    private volatile bool _sampling;
    private bool _resamplePending;
    private volatile bool _isActive;
    private bool _updateFailed;
    private OverlaySettings _settings = OverlaySettings.Default;
    private OverlaySettings _lastRenderedSettings;
    private bool _hasRenderedSettings;
    private string _lastLine = "";
    private string _lastCorner = "";
    private Rectangle _lastArea = Rectangle.Empty;
    private Rectangle _lastOverlayRect = Rectangle.Empty;
    private int _lastDpi;
    private bool _lastFullscreen;
    private Size _lastMonitorSize = Size.Empty;

    internal readonly record struct OverlaySettings(
        int OpacityPercent,
        int ScalePercent,
        bool ShowCpu,
        bool ShowGpu,
        bool ShowIgpu,
        bool ShowFans,
        bool ShowPowerClock)
    {
        public static OverlaySettings Default => new(
            DefaultOpacityPercent,
            DefaultScalePercent,
            ShowCpu: true,
            ShowGpu: true,
            ShowIgpu: true,
            ShowFans: true,
            ShowPowerClock: true);

        public OverlaySettings Normalize()
        {
            int opacity = Math.Clamp(OpacityPercent, MinOpacityPercent, MaxOpacityPercent);
            int scale = Math.Clamp(ScalePercent, MinScalePercent, MaxScalePercent);
            bool showCpu = ShowCpu;
            if (!showCpu && !ShowGpu && !ShowIgpu && !ShowFans && !ShowPowerClock)
                showCpu = true;
            return new OverlaySettings(opacity, scale, showCpu, ShowGpu, ShowIgpu, ShowFans, ShowPowerClock);
        }

        public static OverlaySettings Create(
            int opacityPercent,
            int scalePercent,
            bool showCpu,
            bool showGpu,
            bool showIgpu,
            bool showFans,
            bool showPowerClock) =>
            new OverlaySettings(opacityPercent, scalePercent, showCpu, showGpu, showIgpu, showFans, showPowerClock).Normalize();

        public bool HasSameMetrics(OverlaySettings other) =>
            ShowCpu == other.ShowCpu &&
            ShowGpu == other.ShowGpu &&
            ShowIgpu == other.ShowIgpu &&
            ShowFans == other.ShowFans &&
            ShowPowerClock == other.ShowPowerClock;

        public static OverlaySettings Load() => Create(
            SettingsManager.Get(OpacitySettingKey, DefaultOpacityPercent),
            SettingsManager.Get(ScaleSettingKey, DefaultScalePercent),
            SettingsManager.Get(ShowCpuSettingKey, 1) == 1,
            SettingsManager.Get(ShowGpuSettingKey, 1) == 1,
            SettingsManager.Get(ShowIgpuSettingKey, 1) == 1,
            SettingsManager.Get(ShowFansSettingKey, 1) == 1,
            SettingsManager.Get(ShowPowerClockSettingKey, 1) == 1);

        public void Save()
        {
            var normalized = Normalize();
            SettingsManager.Save(OpacitySettingKey, normalized.OpacityPercent);
            SettingsManager.Save(ScaleSettingKey, normalized.ScalePercent);
            SettingsManager.Save(ShowCpuSettingKey, normalized.ShowCpu ? 1 : 0);
            SettingsManager.Save(ShowGpuSettingKey, normalized.ShowGpu ? 1 : 0);
            SettingsManager.Save(ShowIgpuSettingKey, normalized.ShowIgpu ? 1 : 0);
            SettingsManager.Save(ShowFansSettingKey, normalized.ShowFans ? 1 : 0);
            SettingsManager.Save(ShowPowerClockSettingKey, normalized.ShowPowerClock ? 1 : 0);
        }
    }

    internal readonly record struct OverlayTelemetryInput(
        int CpuTempC,
        double? CpuWatts,
        int? CpuClockMhz,
        bool HasDgpu,
        bool DgpuSleepingD3,
        int DgpuTempC,
        double? DgpuWatts,
        int? DgpuLoadPct,
        string? IgpuName,
        int? IgpuLoadPct,
        int CpuFanRpm,
        int GpuFanRpm);

    internal readonly record struct OverlayTargetArea(Rectangle Area, Size MonitorSize, int Dpi, bool IsFullscreen);
    internal readonly record struct OverlayPlacement(int X, int Y, int Width, int Height, int PadX, int PadY, float Scale, float FontPx);

    public TelemetryOverlayForm(NvidiaGpuManager? gpuManager)
    {
        _gpuManager = gpuManager;
        _disposeToken = _disposeCts.Token;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        Size = new Size(1, 1);
        SetStyle(ControlStyles.Opaque | ControlStyles.UserPaint | ControlStyles.Selectable, false);

        _winEventDelegate = OnForegroundChanged;

        _refreshTimer = new System.Windows.Forms.Timer { Interval = 1500 };
        _refreshTimer.Tick += OnRefreshTick;

        _settleTimer = new System.Windows.Forms.Timer { Interval = 220 };
        _settleTimer.Tick += OnSettleTick;
    }

    public bool IsOverlayActive => _isActive;
    internal bool AreTimersRunning => _refreshTimer.Enabled || _settleTimer.Enabled;

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= WS_EX_TOPMOST | WS_EX_LAYERED | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT;
            return cp;
        }
    }

    public void SetOverlayActive(bool active)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action(() => SetOverlayActive(active))); }
            catch { }
            return;
        }

        if (_isActive == active)
        {
            if (active)
                RefreshFromSettings();
            return;
        }

        _isActive = active;
        if (active)
        {
            _ = Handle;
            _updateFailed = false;
            _higherBandHwnd = IntPtr.Zero;
            _lastOverlayRect = Rectangle.Empty;
            _settings = OverlaySettings.Load();
            InvalidateLayout();
            InstallForegroundHook();
            _refreshTimer.Start();
            TriggerRefresh();
            Logger.Info("Telemetry OSD: enabled.");
        }
        else
        {
            _resamplePending = false;
            _refreshTimer.Stop();
            _settleTimer.Stop();
            UninstallForegroundHook();
            _higherBandHwnd = IntPtr.Zero;
            if (Visible) Hide();
            Logger.Info("Telemetry OSD: disabled.");
        }
    }

    public void RefreshFromSettings()
    {
        if (IsDisposed || !_isActive) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action(RefreshFromSettings)); }
            catch { }
            return;
        }

        var next = OverlaySettings.Load();
        bool metricsChanged = !_settings.HasSameMetrics(next);
        _settings = next;
        InvalidateLayout();

        if (!string.IsNullOrEmpty(_lastLine))
            RenderBar(_lastLine, targetOverride: null, forceRaise: false);

        if (metricsChanged || string.IsNullOrEmpty(_lastLine))
            TriggerRefresh();
    }

    protected override void WndProc(ref Message m)
    {
        base.WndProc(ref m);

        if (!_isActive || IsDisposed) return;

        if (m.Msg is WM_DISPLAYCHANGE or WM_DPICHANGED)
        {
            _higherBandHwnd = IntPtr.Zero;
            InvalidateLayout();
            SyncLayoutAndZOrder(forceRaise: true);
            ScheduleSettleCheck();
        }
    }

    private void InstallForegroundHook()
    {
        if (_foregroundHook != IntPtr.Zero) return;
        try
        {
            _foregroundHook = SetWinEventHook(
                EVENT_SYSTEM_FOREGROUND,
                EVENT_SYSTEM_FOREGROUND,
                IntPtr.Zero,
                _winEventDelegate,
                0,
                0,
                WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS);
        }
        catch (Exception ex)
        {
            Logger.Warn("Telemetry OSD: could not hook foreground events.", ex);
        }
    }

    private void UninstallForegroundHook()
    {
        if (_foregroundHook == IntPtr.Zero) return;
        try { UnhookWinEvent(_foregroundHook); }
        catch { }
        _foregroundHook = IntPtr.Zero;
    }

    private void OnForegroundChanged(
        IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        if (!_isActive || IsDisposed) return;

        if (hwnd != _higherBandHwnd)
            _higherBandHwnd = IntPtr.Zero;

        SyncLayoutAndZOrder(forceRaise: true);
        ScheduleSettleCheck();
    }

    private void ScheduleSettleCheck()
    {
        if (!_isActive || IsDisposed) return;
        _settleTimer.Stop();
        _settleTimer.Start();
    }

    private void OnSettleTick(object? sender, EventArgs e)
    {
        _settleTimer.Stop();
        if (!_isActive || IsDisposed) return;
        SyncLayoutAndZOrder(forceRaise: true);
    }

    private void SyncLayoutAndZOrder(bool forceRaise)
    {
        if (!_isActive || IsDisposed || Handle == IntPtr.Zero) return;

        try
        {
            if (!string.IsNullOrEmpty(_lastLine))
            {
                var target = ResolveTargetArea();
                var corner = GetCorner();
                if (target.Area != _lastArea ||
                    target.Dpi != _lastDpi ||
                    target.IsFullscreen != _lastFullscreen ||
                    !string.Equals(corner, _lastCorner, StringComparison.OrdinalIgnoreCase))
                {
                    RenderBar(_lastLine, target, forceRaise: true);
                    return;
                }
            }

            if (Visible && (forceRaise || IsOccludedByVisibleWindow()))
                RaiseToTop(allowRePromote: true);
        }
        catch { }
    }

    private void InvalidateLayout()
    {
        _lastArea = Rectangle.Empty;
        _lastDpi = 0;
        _lastCorner = "";
        _lastFullscreen = false;
        _hasRenderedSettings = false;
    }

    private void OnRefreshTick(object? sender, EventArgs e)
    {
        if (!_isActive || IsDisposed) return;
        TriggerRefresh();
    }

    private void TriggerRefresh()
    {
        if (!_isActive || IsDisposed) return;
        if (_sampling)
        {
            _resamplePending = true;
            return;
        }

        _sampling = true;
        _resamplePending = false;
        var settingsSnapshot = _settings;
        var ct = _disposeToken;

        _ = Task.Run(async () =>
        {
            string? text = null;
            try
            {
                text = await CollectTelemetryLineAsync(settingsSnapshot, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                if (!IsDisposed && !ct.IsCancellationRequested)
                    Logger.Warn("Telemetry OSD: sample failed.", ex);
            }

            if (IsDisposed || ct.IsCancellationRequested)
            {
                _sampling = false;
                return;
            }

            try
            {
                BeginInvoke(new Action(() => OnSampleCompleted(text, settingsSnapshot)));
            }
            catch
            {
                _sampling = false;
            }
        });
    }

    private void OnSampleCompleted(string? text, OverlaySettings sampledSettings)
    {
        _sampling = false;
        bool resample = _resamplePending;
        _resamplePending = false;

        if (IsDisposed || !_isActive) return;

        bool metricsMatch = _settings.HasSameMetrics(sampledSettings);
        if (!string.IsNullOrEmpty(text) && (metricsMatch || string.IsNullOrEmpty(_lastLine)))
            RenderBar(text, targetOverride: null, forceRaise: false);

        if (resample || !metricsMatch)
            TriggerRefresh();
    }

    internal static int ComputeBackgroundAlpha(int opacityPercent) =>
        (int)Math.Round(255.0 * Math.Clamp(opacityPercent, MinOpacityPercent, MaxOpacityPercent) / 100.0);

    internal static string FormatTelemetryLine(
        OverlayTelemetryInput data,
        OverlaySettings settings,
        bool isAntiCheatPaused)
    {
        var s = settings.Normalize();
        var segments = new List<string>(4);

        if (s.ShowCpu)
        {
            var cpuTemp = data.CpuTempC > 0 ? TemperatureDisplay.Short(data.CpuTempC) : "--";
            var cpuParts = $"CPU {cpuTemp}";
            if (s.ShowPowerClock && !isAntiCheatPaused && data.CpuWatts is { } pw)
                cpuParts += $" · {pw.ToString("0", CultureInfo.InvariantCulture)}W";
            if (s.ShowPowerClock && data.CpuClockMhz is { } clk && clk > 0)
                cpuParts += $" · {(clk / 1000.0).ToString("0.0", CultureInfo.InvariantCulture)}GHz";
            segments.Add(cpuParts);
        }

        string? gpuParts = null;
        if (data.HasDgpu && !data.DgpuSleepingD3)
        {
            if (s.ShowGpu)
            {
                var gTempText = data.DgpuTempC > 0 ? TemperatureDisplay.Short(data.DgpuTempC) : "--";
                gpuParts = $"GPU {gTempText}";
                if (s.ShowPowerClock && data.DgpuWatts is { } gw && gw > 0.5)
                    gpuParts += $" · {gw.ToString("0", CultureInfo.InvariantCulture)}W";
                if (data.DgpuLoadPct is { } gl && gl >= 0)
                    gpuParts += $" · {gl}%";
            }
            else if (s.ShowIgpu && data.IgpuLoadPct is { } il)
            {
                gpuParts = $"{ShortenIgpuName(data.IgpuName)} {il}%";
            }
        }
        else if (data.HasDgpu && data.DgpuSleepingD3)
        {
            if (s.ShowGpu && s.ShowIgpu)
            {
                gpuParts = data.IgpuLoadPct is { } il
                    ? $"{ShortenIgpuName(data.IgpuName)} {il}% · dGPU D3"
                    : "dGPU D3";
            }
            else if (s.ShowGpu)
            {
                gpuParts = "dGPU D3";
            }
            else if (s.ShowIgpu && data.IgpuLoadPct is { } il)
            {
                gpuParts = $"{ShortenIgpuName(data.IgpuName)} {il}%";
            }
        }
        else
        {
            if (s.ShowIgpu && data.IgpuLoadPct is { } il)
                gpuParts = $"{ShortenIgpuName(data.IgpuName)} {il}%";
        }

        if (!string.IsNullOrWhiteSpace(gpuParts))
            segments.Add(gpuParts);

        if (s.ShowPowerClock && !s.ShowCpu && !s.ShowGpu)
        {
            var pwrParts = new List<string>(3);
            if (!isAntiCheatPaused && data.CpuWatts is { } pw)
                pwrParts.Add($"CPU {pw.ToString("0", CultureInfo.InvariantCulture)}W");
            if (data.CpuClockMhz is { } clk && clk > 0)
                pwrParts.Add($"{(clk / 1000.0).ToString("0.0", CultureInfo.InvariantCulture)}GHz");
            if (data.HasDgpu && !data.DgpuSleepingD3 && data.DgpuWatts is { } gw && gw > 0.5)
                pwrParts.Add($"GPU {gw.ToString("0", CultureInfo.InvariantCulture)}W");
            if (pwrParts.Count > 0)
                segments.Add(string.Join(" · ", pwrParts));
        }

        if (s.ShowFans)
            segments.Add(data.GpuFanRpm > 0 ? $"FAN {data.CpuFanRpm}/{data.GpuFanRpm}" : $"FAN {data.CpuFanRpm}");

        return segments.Count > 0 ? string.Join("   |   ", segments) : "--";
    }

    private async Task<string> CollectTelemetryLineAsync(OverlaySettings settings, CancellationToken ct)
    {
        var s = settings.Normalize();

        (int CpuTemp, int CpuRpm, int GpuTemp, int GpuRpm) ec = default;
        if (s.ShowCpu || s.ShowGpu || s.ShowFans)
            ec = AcerWmiManager.GetSystemTelemetry();

        int cpuTempVal = ec.CpuTemp;
        double? cpuWatts = null;
        int? cpuClockMhz = null;

        if (s.ShowCpu || s.ShowPowerClock)
        {
            if (PawnIo.HasAmdCpu)
            {
                var cpu = AmdCpuTelemetry.ReadSample(ec.CpuTemp);
                if (cpu.TempC > 0) cpuTempVal = (int)Math.Round(cpu.TempC);
                cpuWatts = cpu.PowerWatts;
                cpuClockMhz = cpu.ClockMhz;
            }
            else if (s.ShowPowerClock && CpuClock.TryRead(out var mhz) && mhz > 100)
            {
                cpuClockMhz = (int)Math.Round(mhz);
            }
        }

        bool hasDgpu = _gpuManager != null;
        bool dgpuSleepingD3 = false;
        int dgpuTempC = 0;
        double? dgpuWatts = null;
        int? dgpuLoadPct = null;

        if (_gpuManager != null && (s.ShowGpu || s.ShowIgpu || (s.ShowPowerClock && !s.ShowCpu)))
        {
            bool gpuAwake = _gpuManager.IsGpuAwake;
            dgpuSleepingD3 = !gpuAwake;

            if (gpuAwake && (s.ShowGpu || (s.ShowPowerClock && !s.ShowCpu)))
            {
                var nvml = await _gpuManager.GetNvmlTelemetryAsync(ct).ConfigureAwait(false);
                if (!nvml.HasData && _gpuManager.IsGpuSleeping)
                {
                    dgpuSleepingD3 = true;
                }
                else
                {
                    dgpuTempC = nvml.HasData && nvml.CoreTemp > 0 ? nvml.CoreTemp : ec.GpuTemp;
                    if (nvml.HasData && nvml.PowerDrawW > 0.5)
                        dgpuWatts = nvml.PowerDrawW;
                    if (nvml.HasData && nvml.GpuLoad >= 0)
                        dgpuLoadPct = nvml.GpuLoad;
                }
            }
        }

        string? igpuName = null;
        int? igpuLoadPct = null;
        if (s.ShowIgpu && PawnIo.HasAmdCpu && (!hasDgpu || dgpuSleepingD3 || !s.ShowGpu))
        {
            var igpu = AmdIgpuTelemetry.ReadSample();
            if (igpu.HasValue)
            {
                igpuName = igpu.Value.Name;
                igpuLoadPct = igpu.Value.LoadPercent;
            }
        }

        var input = new OverlayTelemetryInput(
            CpuTempC: cpuTempVal,
            CpuWatts: cpuWatts,
            CpuClockMhz: cpuClockMhz,
            HasDgpu: hasDgpu,
            DgpuSleepingD3: dgpuSleepingD3,
            DgpuTempC: dgpuTempC,
            DgpuWatts: dgpuWatts,
            DgpuLoadPct: dgpuLoadPct,
            IgpuName: igpuName,
            IgpuLoadPct: igpuLoadPct,
            CpuFanRpm: ec.CpuRpm,
            GpuFanRpm: ec.GpuRpm);

        return FormatTelemetryLine(input, s, PawnIo.IsAntiCheatPaused);
    }

    private void RenderBar(string line, OverlayTargetArea? targetOverride, bool forceRaise)
    {
        if (IsDisposed || !_isActive || Handle == IntPtr.Zero) return;

        var corner = GetCorner();
        var target = targetOverride ?? ResolveTargetArea();
        var layoutChanged =
            target.Area != _lastArea ||
            target.Dpi != _lastDpi ||
            target.IsFullscreen != _lastFullscreen;
        var appearanceChanged =
            !_hasRenderedSettings ||
            _lastRenderedSettings.OpacityPercent != _settings.OpacityPercent ||
            _lastRenderedSettings.ScalePercent != _settings.ScalePercent;

        if (string.Equals(line, _lastLine, StringComparison.Ordinal) &&
            string.Equals(corner, _lastCorner, StringComparison.OrdinalIgnoreCase) &&
            !layoutChanged &&
            !appearanceChanged)
        {
            if (forceRaise || IsOccludedByVisibleWindow())
                RaiseToTop(allowRePromote: true);
            return;
        }

        if (_lastMonitorSize != Size.Empty && _lastMonitorSize != target.MonitorSize)
        {
            Logger.Info(
                $"Telemetry OSD: display mode changed to {target.MonitorSize.Width}x{target.MonitorSize.Height} " +
                $"(dpi={target.Dpi}, fullscreen={target.IsFullscreen}).");
        }

        _lastLine = line;
        _lastCorner = corner;
        _lastArea = target.Area;
        _lastDpi = target.Dpi;
        _lastFullscreen = target.IsFullscreen;
        _lastMonitorSize = target.MonitorSize;
        _lastRenderedSettings = _settings;
        _hasRenderedSettings = true;

        try
        {
            var dpiScale = Math.Max(0.75f, target.Dpi / 96f);
            var userScale = Math.Clamp(_settings.ScalePercent, MinScalePercent, MaxScalePercent) / 100f;
            var contentScale = dpiScale * userScale;
            var baseFontPx = BaseFontDip * contentScale;
            var measured = MeasureText(line, baseFontPx);
            var placement = ComputePlacement(
                target.Area,
                target.Dpi,
                corner,
                measured.Width,
                measured.Height,
                BaseFontDip,
                allowShrink: true,
                scalePercent: _settings.ScalePercent);

            if (Math.Abs(placement.FontPx - baseFontPx) > 0.25f)
            {
                var fixedFontPx = placement.FontPx;
                measured = MeasureText(line, fixedFontPx);
                placement = ComputePlacement(
                    target.Area,
                    target.Dpi,
                    corner,
                    measured.Width,
                    measured.Height,
                    fixedFontPx / contentScale,
                    allowShrink: false,
                    scalePercent: _settings.ScalePercent);
            }

            using var font = new Font("Cascadia Mono", placement.FontPx, FontStyle.Bold, GraphicsUnit.Pixel);
            using var bitmap = new Bitmap(placement.Width, placement.Height, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(bitmap))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                g.Clear(Color.Transparent);

                var radius = 9f * placement.Scale;
                using var path = RoundedRect(new RectangleF(0.5f, 0.5f, placement.Width - 1f, placement.Height - 1f), radius);
                var bgAlpha = ComputeBackgroundAlpha(_settings.OpacityPercent);
                using var bg = new SolidBrush(Color.FromArgb(bgAlpha, 12, 13, 18));
                var accent = NTheme.BrandAccent;
                using var border = new Pen(Color.FromArgb(88, accent.R, accent.G, accent.B), Math.Max(1f, placement.Scale));
                g.FillPath(bg, path);
                g.DrawPath(border, path);

                // Subtle accent dot on the left edge.
                var dotSize = 6f * placement.Scale;
                using var dotBrush = new SolidBrush(NTheme.BrandAccent);
                g.FillEllipse(dotBrush, placement.PadX * 0.7f, (placement.Height - dotSize) / 2f, dotSize, dotSize);

                using var textBrush = new SolidBrush(Color.FromArgb(245, 240, 244, 250));
                var textX = placement.PadX + (int)Math.Round(8 * placement.Scale);
                var textY = Math.Max(1f, (placement.Height - measured.Height) / 2f);
                g.DrawString(line, font, textBrush, textX, textY, StringFormat.GenericTypographic);
            }

            _lastOverlayRect = new Rectangle(placement.X, placement.Y, placement.Width, placement.Height);
            PushLayeredBitmap(bitmap, placement.X, placement.Y);

            var justShown = !Visible;
            if (justShown) Show();

            if (justShown || forceRaise || layoutChanged || IsOccludedByVisibleWindow())
                RaiseToTop(allowRePromote: true);
        }
        catch (Exception ex)
        {
            Logger.Warn("Telemetry OSD: render failed.", ex);
        }
    }

    private static SizeF MeasureText(string line, float fontPx)
    {
        using var font = new Font("Cascadia Mono", fontPx, FontStyle.Bold, GraphicsUnit.Pixel);
        using var probeBmp = new Bitmap(1, 1, PixelFormat.Format32bppPArgb);
        using var probeG = Graphics.FromImage(probeBmp);
        probeG.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        return probeG.MeasureString(line, font, 2400, StringFormat.GenericTypographic);
    }

    internal static OverlayPlacement ComputePlacement(
        Rectangle area,
        int dpi,
        string corner,
        float measuredTextWidth,
        float measuredTextHeight,
        float baseFontDip = BaseFontDip,
        bool allowShrink = true,
        int scalePercent = DefaultScalePercent)
    {
        var safeArea = area.Width > 0 && area.Height > 0 ? area : new Rectangle(0, 0, 1920, 1080);
        var dpiScale = Math.Max(0.75f, (dpi > 0 ? dpi : 96) / 96f);
        var userScale = Math.Clamp(scalePercent, MinScalePercent, MaxScalePercent) / 100f;
        var contentScale = dpiScale * userScale;

        var margin = (int)Math.Round(14 * dpiScale);
        var padX = (int)Math.Round(14 * contentScale);
        var padY = (int)Math.Round(7 * contentScale);
        var dotReserve = (int)Math.Round(10 * contentScale);

        var maxWidth = Math.Max(160, safeArea.Width - margin * 2);
        var maxTextWidth = Math.Max(80f, maxWidth - padX * 2 - dotReserve);
        var baseFontPx = Math.Max(8f, baseFontDip * contentScale);
        var fit = allowShrink && measuredTextWidth > maxTextWidth
            ? Math.Clamp(maxTextWidth / Math.Max(1f, measuredTextWidth), 0.50f, 1.0f)
            : 1.0f;
        var fontPx = Math.Max(8f, baseFontPx * fit);

        var rawWidth = (int)Math.Ceiling(measuredTextWidth * fit) + padX * 2 + dotReserve;
        var width = Math.Clamp(rawWidth, Math.Min(180, maxWidth), maxWidth);
        var maxHeight = Math.Max(24, safeArea.Height - margin * 2);
        var minHeight = Math.Max(24, (int)Math.Round(26 * contentScale));
        var height = Math.Clamp(Math.Max(minHeight, (int)Math.Ceiling(measuredTextHeight * fit) + padY * 2), 24, maxHeight);

        var (x, y) = corner switch
        {
            "TopRight" => (safeArea.Right - width - margin, safeArea.Top + margin),
            "BottomLeft" => (safeArea.Left + margin, safeArea.Bottom - height - margin),
            "BottomRight" => (safeArea.Right - width - margin, safeArea.Bottom - height - margin),
            _ => (safeArea.Left + margin, safeArea.Top + margin)
        };

        x = Math.Clamp(x, safeArea.Left, Math.Max(safeArea.Left, safeArea.Right - width));
        y = Math.Clamp(y, safeArea.Top, Math.Max(safeArea.Top, safeArea.Bottom - height));

        return new OverlayPlacement(x, y, width, height, padX, padY, contentScale, fontPx);
    }

    internal static bool IsWindowCoveringMonitor(Rectangle windowRect, Rectangle monitorRect, int tolerancePx = 2)
    {
        if (windowRect.Width <= 0 || windowRect.Height <= 0 || monitorRect.Width <= 0 || monitorRect.Height <= 0)
            return false;

        return windowRect.Left <= monitorRect.Left + tolerancePx &&
               windowRect.Top <= monitorRect.Top + tolerancePx &&
               windowRect.Right >= monitorRect.Right - tolerancePx &&
               windowRect.Bottom >= monitorRect.Bottom - tolerancePx;
    }

    private OverlayTargetArea ResolveTargetArea()
    {
        try
        {
            var fg = GetForegroundWindow();
            var hMon = IntPtr.Zero;
            var isFullscreen = false;

            if (fg != IntPtr.Zero && !IsOwnProcessWindow(fg))
            {
                hMon = MonitorFromWindow(fg, MONITOR_DEFAULTTONEAREST);
                if (hMon != IntPtr.Zero && TryGetMonitorRects(hMon, out var fgMonRect, out var fgWorkRect))
                {
                    if (!IsDesktopOrShellWindow(fg) && !IsIconic(fg) && GetWindowRect(fg, out var fgRect))
                        isFullscreen = IsWindowCoveringMonitor(fgRect.ToRectangle(), fgMonRect);

                    var chosen = isFullscreen ? fgMonRect : fgWorkRect;
                    return new OverlayTargetArea(chosen, fgMonRect.Size, GetMonitorDpi(hMon), isFullscreen);
                }
            }

            if (hMon == IntPtr.Zero)
            {
                var pt = new POINT { X = Cursor.Position.X, Y = Cursor.Position.Y };
                hMon = MonitorFromPoint(pt, MONITOR_DEFAULTTONEAREST);
            }

            if (hMon == IntPtr.Zero)
                hMon = MonitorFromPoint(new POINT { X = 0, Y = 0 }, MONITOR_DEFAULTTOPRIMARY);

            if (hMon != IntPtr.Zero && TryGetMonitorRects(hMon, out var monRect, out var workRect))
                return new OverlayTargetArea(workRect, monRect.Size, GetMonitorDpi(hMon), IsFullscreen: false);
        }
        catch { }

        var fallback = Screen.PrimaryScreen;
        if (fallback is null)
        {
            var screens = Screen.AllScreens;
            if (screens.Length > 0) fallback = screens[0];
        }

        if (fallback is not null)
            return new OverlayTargetArea(fallback.WorkingArea, fallback.Bounds.Size, 96, IsFullscreen: false);

        return new OverlayTargetArea(new Rectangle(0, 0, 1920, 1080), new Size(1920, 1080), 96, IsFullscreen: false);
    }

    private static string ShortenIgpuName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return "iGPU";
        var cleaned = name
            .Replace("AMD ", "", StringComparison.OrdinalIgnoreCase)
            .Replace(" Graphics", "", StringComparison.OrdinalIgnoreCase)
            .Trim();
        return cleaned.Length is > 0 and <= 18 ? cleaned : "iGPU";
    }

    private bool IsOccludedByVisibleWindow()
    {
        if (Handle == IntPtr.Zero) return false;

        try
        {
            var exStyle = GetWindowExStyle(Handle);
            if ((exStyle & WS_EX_TOPMOST) == 0)
                return true;

            var fg = GetForegroundWindow();
            if (fg != IntPtr.Zero && fg == _higherBandHwnd)
                return false;

            var blocker = FindOccludingWindowAbove(Handle, _lastOverlayRect);
            return blocker != IntPtr.Zero && blocker != _higherBandHwnd;
        }
        catch
        {
            return false;
        }
    }

    private void RaiseToTop(bool allowRePromote)
    {
        if (Handle == IntPtr.Zero) return;

        try
        {
            const uint flags = SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER | SWP_SHOWWINDOW;
            SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, flags);

            if (!allowRePromote) return;

            var blocker = FindOccludingWindowAbove(Handle, _lastOverlayRect);
            if (blocker == IntPtr.Zero || blocker == _higherBandHwnd) return;

            // If Windows previously demoted our already-topmost window behind a newly promoted
            // fullscreen window in the desktop band, a single NOTOPMOST -> TOPMOST cycle restores it.
            SetWindowPos(Handle, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE | SWP_NOOWNERZORDER);
            SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, flags);

            // If the blocking window is still above us, it lives in a higher OS Z-order band
            // (e.g. Start Menu, UAC, Game Bar); remember it so we do not churn DWM.
            if (FindOccludingWindowAbove(Handle, _lastOverlayRect) == blocker)
                _higherBandHwnd = blocker;
        }
        catch { }
    }

    private static IntPtr FindOccludingWindowAbove(IntPtr overlayHwnd, Rectangle overlayRect)
    {
        var current = GetWindow(overlayHwnd, GW_HWNDPREV);
        var steps = 0;
        while (current != IntPtr.Zero && steps++ < 48)
        {
            if (IsWindowVisible(current) &&
                !IsOwnProcessWindow(current) &&
                !IsCloakedWindow(current) &&
                GetWindowRect(current, out var r))
            {
                var rect = r.ToRectangle();
                if (rect.Width > 0 && rect.Height > 0 &&
                    (overlayRect.IsEmpty || rect.IntersectsWith(overlayRect)))
                {
                    return current;
                }
            }

            current = GetWindow(current, GW_HWNDPREV);
        }

        return IntPtr.Zero;
    }

    private static bool IsOwnProcessWindow(IntPtr hwnd)
    {
        GetWindowThreadProcessId(hwnd, out var pid);
        return pid == (uint)Environment.ProcessId;
    }

    private static bool IsDesktopOrShellWindow(IntPtr hwnd)
    {
        if (hwnd == GetShellWindow() || hwnd == GetDesktopWindow())
            return true;

        var sb = new StringBuilder(64);
        var len = GetClassName(hwnd, sb, sb.Capacity);
        if (len <= 0) return false;
        var cls = sb.ToString();
        return cls.Equals("Progman", StringComparison.OrdinalIgnoreCase) ||
               cls.Equals("WorkerW", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCloakedWindow(IntPtr hwnd)
    {
        try
        {
            return DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out var cloaked, sizeof(int)) == 0 && cloaked != 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryGetMonitorRects(IntPtr hMonitor, out Rectangle monitorRect, out Rectangle workRect)
    {
        var mi = new MONITORINFO { cbSize = Marshal.SizeOf<MONITORINFO>() };
        if (GetMonitorInfo(hMonitor, ref mi))
        {
            monitorRect = mi.rcMonitor.ToRectangle();
            workRect = mi.rcWork.ToRectangle();
            return monitorRect.Width > 0 && monitorRect.Height > 0;
        }

        monitorRect = Rectangle.Empty;
        workRect = Rectangle.Empty;
        return false;
    }

    private static int GetMonitorDpi(IntPtr hMonitor)
    {
        try
        {
            if (hMonitor != IntPtr.Zero &&
                GetDpiForMonitor(hMonitor, MDT_EFFECTIVE_DPI, out var dpiX, out _) == 0 &&
                dpiX > 0)
            {
                return (int)dpiX;
            }
        }
        catch { }

        return 96;
    }

    private static long GetWindowExStyle(IntPtr hwnd)
    {
        return IntPtr.Size == 8
            ? GetWindowLongPtr64(hwnd, GWL_EXSTYLE).ToInt64()
            : GetWindowLong32(hwnd, GWL_EXSTYLE);
    }

    private void PushLayeredBitmap(Bitmap bitmap, int x, int y)
    {
        var width = bitmap.Width;
        var height = bitmap.Height;

        var info = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = width,
                biHeight = -height,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            }
        };

        var hBitmap = CreateDIBSection(IntPtr.Zero, ref info, 0, out var bits, IntPtr.Zero, 0);
        if (hBitmap == IntPtr.Zero || bits == IntPtr.Zero)
        {
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            return;
        }

        var memDc = IntPtr.Zero;
        var oldObj = IntPtr.Zero;
        try
        {
            var data = bitmap.LockBits(new Rectangle(0, 0, width, height), ImageLockMode.ReadOnly, PixelFormat.Format32bppPArgb);
            try
            {
                var rowBytes = width * 4;
                unsafe
                {
                    var src = (byte*)data.Scan0;
                    var dst = (byte*)bits;
                    if (data.Stride == rowBytes)
                        Buffer.MemoryCopy(src, dst, rowBytes * (long)height, rowBytes * (long)height);
                    else
                    {
                        for (var r = 0; r < height; r++)
                            Buffer.MemoryCopy(src + (r * data.Stride), dst + (r * rowBytes), rowBytes, rowBytes);
                    }
                }
            }
            finally
            {
                bitmap.UnlockBits(data);
            }

            memDc = CreateCompatibleDC(IntPtr.Zero);
            if (memDc == IntPtr.Zero) return;
            oldObj = SelectObject(memDc, hBitmap);

            var dest = new POINT { X = x, Y = y };
            var size = new SIZE { CX = width, CY = height };
            var srcPt = new POINT { X = 0, Y = 0 };
            var blend = new BLENDFUNCTION
            {
                BlendOp = AC_SRC_OVER,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = AC_SRC_ALPHA
            };

            if (!UpdateLayeredWindow(Handle, IntPtr.Zero, ref dest, ref size, memDc, ref srcPt, 0, ref blend, ULW_ALPHA))
            {
                if (!_updateFailed)
                {
                    _updateFailed = true;
                    Logger.Warn($"Telemetry OSD: UpdateLayeredWindow failed (error {Marshal.GetLastWin32Error()}).");
                }
            }
        }
        finally
        {
            if (memDc != IntPtr.Zero)
            {
                if (oldObj != IntPtr.Zero) SelectObject(memDc, oldObj);
                DeleteDC(memDc);
            }
            DeleteObject(hBitmap);
        }
    }

    private static string GetCorner() => SettingsManager.Get(CornerSettingKey, "TopLeft");

    private static GraphicsPath RoundedRect(RectangleF bounds, float radius)
    {
        var path = new GraphicsPath();
        var d = Math.Min(radius * 2f, Math.Min(bounds.Width, bounds.Height));
        path.AddArc(bounds.X, bounds.Y, d, d, 180, 90);
        path.AddArc(bounds.Right - d, bounds.Y, d, d, 270, 90);
        path.AddArc(bounds.Right - d, bounds.Bottom - d, d, d, 0, 90);
        path.AddArc(bounds.X, bounds.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void OnPaintBackground(PaintEventArgs e) { }
    protected override void OnPaint(PaintEventArgs e) { }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _isActive = false;
        _refreshTimer.Stop();
        _settleTimer.Stop();
        UninstallForegroundHook();
        base.OnFormClosed(e);
    }

    protected override void Dispose(bool disposing)
    {
        _isActive = false;
        if (disposing)
        {
            // Cancel only; an in-flight background sample may still hold _disposeToken and
            // cancelling unblocks it without throwing ObjectDisposedException on Dispose().
            try { _disposeCts.Cancel(); } catch { }
            _refreshTimer.Stop();
            _refreshTimer.Dispose();
            _settleTimer.Stop();
            _settleTimer.Dispose();
        }

        UninstallForegroundHook();
        base.Dispose(disposing);
    }

    private delegate void WinEventDelegate(
        IntPtr hWinEventHook, uint eventType, IntPtr hwnd,
        int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int CX; public int CY; }
    [StructLayout(LayoutKind.Sequential)] private struct BLENDFUNCTION { public byte BlendOp; public byte BlendFlags; public byte SourceConstantAlpha; public byte AlphaFormat; }
    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left, Top, Right, Bottom;
        public Rectangle ToRectangle() => Rectangle.FromLTRB(Left, Top, Right, Bottom);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MONITORINFO
    {
        public int cbSize;
        public RECT rcMonitor;
        public RECT rcWork;
        public uint dwFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public int biSize; public int biWidth; public int biHeight; public short biPlanes;
        public short biBitCount; public int biCompression; public int biSizeImage;
        public int biXPelsPerMeter; public int biYPelsPerMeter; public int biClrUsed; public int biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO { public BITMAPINFOHEADER bmiHeader; public int bmiColors; }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref POINT pptDst, ref SIZE psize,
        IntPtr hdcSrc, ref POINT pptSrc, int crKey, ref BLENDFUNCTION pblend, int dwFlags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint flags);

    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);
    [DllImport("user32.dll")] private static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] private static extern IntPtr GetDesktopWindow();
    [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr hWnd, uint uCmd);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetWindowRect(IntPtr hWnd, out RECT lpRect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(POINT pt, uint dwFlags);
    [DllImport("user32.dll", CharSet = CharSet.Auto)] private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MONITORINFO lpmi);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)] private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)] private static extern int GetWindowLong32(IntPtr hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(IntPtr hWinEventHook);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(IntPtr hmonitor, int dpiType, out uint dpiX, out uint dpiY);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern IntPtr CreateCompatibleDC(IntPtr hdc);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern IntPtr SelectObject(IntPtr hdc, IntPtr hgdiobj);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern bool DeleteObject(IntPtr hObject);
    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint iUsage, out IntPtr ppvBits, IntPtr hSection, uint dwOffset);
}
