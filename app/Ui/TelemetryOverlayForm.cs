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

public enum OverlayStyle
{
    Compact = 0,
    Card = 1
}

public enum OverlayColorMode
{
    ThemeAccent = 0,
    Thermal = 1,
    Monochrome = 2
}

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
    public const string StyleSettingKey = "TelemetryOverlayStyle";
    public const string ColorModeSettingKey = "TelemetryOverlayColorMode";
    public const string ShowGraphSettingKey = "TelemetryOverlayShowGraph";
    public const string ShowLoadBarsSettingKey = "TelemetryOverlayShowLoadBars";

    internal const int MinOpacityPercent = 0;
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
    private const float CardMainFontDip = 11.0f;
    private const float CardUnitFontDip = 9.5f;
    private const int LoadBarSegmentCount = 10;
    private const int ShadowOverhangPx = 1;

    internal static readonly Color ThermalNormalColor = Color.FromArgb(6, 180, 138);    // #06B48A
    internal static readonly Color ThermalAmberColor = Color.FromArgb(245, 158, 11);    // #F59E0B
    internal static readonly Color ThermalRedColor = Color.FromArgb(239, 68, 68);       // #EF4444
    private static readonly Color ValueInkColor = Color.FromArgb(242, 245, 250);        // #F2F5FA
    private static readonly Color LabelInkColor = Color.FromArgb(152, 161, 179);        // #98A1B3
    private static readonly Color MonoBarColor = Color.FromArgb(200, 208, 220);         // #C8D0DC
    private static readonly Color EmptyBarColor = Color.FromArgb(58, 63, 75);           // #3A3F4B
    private static readonly Color BadgeBgColor = Color.FromArgb(26, 31, 43);            // #1A1F2B
    private static readonly Color BadgeBorderColor = Color.FromArgb(58, 66, 82);        // #3A4252
    private static readonly Color DividerColor = Color.FromArgb(72, 255, 255, 255);
    private static readonly Color SparklineBaselineColor = Color.FromArgb(52, 255, 255, 255);
    private static readonly Color TextShadowColor = Color.FromArgb(190, 0, 0, 0);

    private readonly NvidiaGpuManager? _gpuManager;
    private readonly System.Windows.Forms.Timer _refreshTimer;
    private readonly System.Windows.Forms.Timer _settleTimer;
    private readonly WinEventDelegate _winEventDelegate;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly CancellationToken _disposeToken;
    private readonly object _cpuTimesLock = new();
    private readonly SparklineBuffer _cpuSparkline = new(SparklineBuffer.DefaultCapacity);
    private readonly SparklineBuffer _gpuSparkline = new(SparklineBuffer.DefaultCapacity);

    private IntPtr _foregroundHook;
    private IntPtr _higherBandHwnd;
    private volatile bool _sampling;
    private bool _resamplePending;
    private bool _resampleFromPeriodicTimer;
    private volatile bool _isActive;
    private bool _updateFailed;
    private bool _hasPrevCpuTimes;
    private ulong _prevCpuIdle;
    private ulong _prevCpuKernel;
    private ulong _prevCpuUser;

    private OverlaySettings _settings = OverlaySettings.Default;
    private OverlayTelemetryInput _lastSample;
    private bool _lastIsAntiCheatPaused;
    private bool _hasLastSample;
    private RenderSignature? _lastRenderSignature;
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
        bool ShowPowerClock,
        OverlayStyle Style = OverlayStyle.Card,
        OverlayColorMode ColorMode = OverlayColorMode.Thermal,
        bool ShowGraph = true,
        bool ShowLoadBars = true)
    {
        public static OverlaySettings Default => new(
            DefaultOpacityPercent,
            DefaultScalePercent,
            ShowCpu: true,
            ShowGpu: true,
            ShowIgpu: true,
            ShowFans: true,
            ShowPowerClock: true,
            Style: OverlayStyle.Card,
            ColorMode: OverlayColorMode.Thermal,
            ShowGraph: true,
            ShowLoadBars: true);

        public OverlaySettings Normalize()
        {
            int opacity = Math.Clamp(OpacityPercent, MinOpacityPercent, MaxOpacityPercent);
            int scale = Math.Clamp(ScalePercent, MinScalePercent, MaxScalePercent);
            bool showCpu = ShowCpu;
            if (!showCpu && !ShowGpu && !ShowIgpu && !ShowFans && !ShowPowerClock)
                showCpu = true;
            var style = Enum.IsDefined(Style) ? Style : OverlayStyle.Card;
            var colorMode = Enum.IsDefined(ColorMode) ? ColorMode : OverlayColorMode.Thermal;
            return new OverlaySettings(
                opacity,
                scale,
                showCpu,
                ShowGpu,
                ShowIgpu,
                ShowFans,
                ShowPowerClock,
                style,
                colorMode,
                ShowGraph,
                ShowLoadBars);
        }

        public static OverlaySettings Create(
            int opacityPercent,
            int scalePercent,
            bool showCpu,
            bool showGpu,
            bool showIgpu,
            bool showFans,
            bool showPowerClock,
            OverlayStyle style = OverlayStyle.Card,
            OverlayColorMode colorMode = OverlayColorMode.Thermal,
            bool showGraph = true,
            bool showLoadBars = true) =>
            new OverlaySettings(
                opacityPercent,
                scalePercent,
                showCpu,
                showGpu,
                showIgpu,
                showFans,
                showPowerClock,
                style,
                colorMode,
                showGraph,
                showLoadBars).Normalize();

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
            SettingsManager.Get(ShowPowerClockSettingKey, 1) == 1,
            (OverlayStyle)SettingsManager.Get(StyleSettingKey, (int)OverlayStyle.Card),
            (OverlayColorMode)SettingsManager.Get(ColorModeSettingKey, (int)OverlayColorMode.Thermal),
            SettingsManager.Get(ShowGraphSettingKey, 1) == 1,
            SettingsManager.Get(ShowLoadBarsSettingKey, 1) == 1);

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
            SettingsManager.Save(StyleSettingKey, (int)normalized.Style);
            SettingsManager.Save(ColorModeSettingKey, (int)normalized.ColorMode);
            SettingsManager.Save(ShowGraphSettingKey, normalized.ShowGraph ? 1 : 0);
            SettingsManager.Save(ShowLoadBarsSettingKey, normalized.ShowLoadBars ? 1 : 0);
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
        int GpuFanRpm,
        int? CpuLoadPct = null,
        int? DgpuClockMhz = null);

    internal readonly record struct OverlayTargetArea(Rectangle Area, Size MonitorSize, int Dpi, bool IsFullscreen);
    internal readonly record struct OverlayPlacement(int X, int Y, int Width, int Height, int PadX, int PadY, float Scale, float FontPx);

    internal enum CompactTokenKind
    {
        Label,
        Value,
        CpuTemp,
        GpuTemp,
        Separator,
        MutedBadge
    }

    internal readonly record struct CompactToken(
        string Text,
        CompactTokenKind Kind,
        string? SlotTemplate = null,
        int? RawTempC = null);

    internal sealed class CompactSection
    {
        public IReadOnlyList<CompactToken> Tokens { get; }

        public CompactSection(IReadOnlyList<CompactToken> tokens) => Tokens = tokens;

        public string PlainText
        {
            get
            {
                var sb = new StringBuilder();
                AppendPlainText(sb);
                return sb.ToString();
            }
        }

        public void AppendPlainText(StringBuilder sb)
        {
            for (int i = 0; i < Tokens.Count; i++)
                sb.Append(Tokens[i].Text);
        }
    }

    internal sealed class SparklineBuffer
    {
        public const int DefaultCapacity = 40;
        internal const long SleepGapResetMs = 60_000;
        internal const long MinOffCadenceIntervalMs = 1_200;

        private readonly float[] _ring;
        private int _head;
        private int _count;
        private long _revision;
        private bool _hasLastTick;
        private long _lastTickMs;

        public SparklineBuffer(int capacity = DefaultCapacity)
        {
            if (capacity <= 0)
                throw new ArgumentOutOfRangeException(nameof(capacity));
            _ring = new float[capacity];
        }

        public int Capacity => _ring.Length;
        public int Count => _count;
        public long Revision => _revision;

        public bool HasValidPoint
        {
            get
            {
                for (int i = 0; i < _count; i++)
                {
                    if (float.IsFinite(_ring[(_head + i) % _ring.Length]))
                        return true;
                }
                return false;
            }
        }

        public void Clear()
        {
            bool hadState = _count > 0 || _hasLastTick;
            _head = 0;
            _count = 0;
            _hasLastTick = false;
            _lastTickMs = 0;
            if (hadState)
                _revision++;
        }

        public void Push(float value)
        {
            float sanitized = float.IsFinite(value) ? value : float.NaN;
            if (_count < _ring.Length)
            {
                _ring[(_head + _count) % _ring.Length] = sanitized;
                _count++;
            }
            else
            {
                _ring[_head] = sanitized;
                _head = (_head + 1) % _ring.Length;
            }
            _revision++;
        }

        internal bool TryRecord(float value, long nowTickMs, bool fromPeriodicTimer = false)
        {
            if (_hasLastTick)
            {
                long elapsed = nowTickMs - _lastTickMs;
                if (elapsed > SleepGapResetMs || elapsed < 0)
                {
                    Clear();
                }
                else if (!fromPeriodicTimer && elapsed < MinOffCadenceIntervalMs)
                {
                    return false;
                }
            }

            Push(value);
            _lastTickMs = nowTickMs;
            _hasLastTick = true;
            return true;
        }

        public float[] Snapshot()
        {
            if (_count == 0)
                return Array.Empty<float>();
            var copy = new float[_count];
            CopyTo(copy);
            return copy;
        }

        public int CopyTo(Span<float> destination)
        {
            if (destination.Length < _count)
                throw new ArgumentException("Destination span is shorter than buffer count.", nameof(destination));

            for (int i = 0; i < _count; i++)
                destination[i] = _ring[(_head + i) % _ring.Length];

            return _count;
        }
    }

    private readonly record struct RenderSignature(
        OverlaySettings Settings,
        int BrandAccentArgb,
        bool UseFahrenheit,
        OverlayTelemetryInput Data,
        bool IsAntiCheatPaused,
        long CpuSparklineRev,
        long GpuSparklineRev,
        string Corner,
        Rectangle Area,
        int Dpi,
        bool IsFullscreen);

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
            PrimeCpuTimesSampler();
            InvalidateLayout();
            InstallForegroundHook();
            _refreshTimer.Start();
            TriggerRefresh(fromPeriodicTimer: false);
            Logger.Info("Telemetry OSD: enabled.");
        }
        else
        {
            _resamplePending = false;
            _resampleFromPeriodicTimer = false;
            _refreshTimer.Stop();
            _settleTimer.Stop();
            UninstallForegroundHook();
            ResetCpuTimesSampler();
            _cpuSparkline.Clear();
            _gpuSparkline.Clear();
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

        if (_hasLastSample)
            RenderBar(targetOverride: null, forceRaise: false);

        if (metricsChanged || !_hasLastSample)
            TriggerRefresh(fromPeriodicTimer: false);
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
            if (_hasLastSample)
            {
                var target = ResolveTargetArea();
                var corner = NormalizeCorner(GetCorner());
                if (target.Area != _lastArea ||
                    target.Dpi != _lastDpi ||
                    target.IsFullscreen != _lastFullscreen ||
                    !string.Equals(corner, _lastCorner, StringComparison.OrdinalIgnoreCase))
                {
                    RenderBar(target, forceRaise: true);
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
        _lastRenderSignature = null;
    }

    private void OnRefreshTick(object? sender, EventArgs e)
    {
        if (!_isActive || IsDisposed) return;
        TriggerRefresh(fromPeriodicTimer: true);
    }

    private void TriggerRefresh(bool fromPeriodicTimer)
    {
        if (!_isActive || IsDisposed) return;
        if (_sampling)
        {
            _resamplePending = true;
            if (fromPeriodicTimer)
                _resampleFromPeriodicTimer = true;
            return;
        }

        _sampling = true;
        _resamplePending = false;
        _resampleFromPeriodicTimer = false;
        var settingsSnapshot = _settings;
        var ct = _disposeToken;

        _ = Task.Run(async () =>
        {
            (OverlayTelemetryInput Data, bool IsAntiCheatPaused)? sample = null;
            try
            {
                sample = await CollectTelemetrySampleAsync(settingsSnapshot, ct).ConfigureAwait(false);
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
                BeginInvoke(new Action(() => OnSampleCompleted(sample, settingsSnapshot, fromPeriodicTimer)));
            }
            catch
            {
                _sampling = false;
            }
        });
    }

    private void OnSampleCompleted(
        (OverlayTelemetryInput Data, bool IsAntiCheatPaused)? sample,
        OverlaySettings sampledSettings,
        bool fromPeriodicTimer)
    {
        _sampling = false;
        bool resample = _resamplePending;
        bool resampleFromPeriodic = _resampleFromPeriodicTimer;
        _resamplePending = false;
        _resampleFromPeriodicTimer = false;

        if (IsDisposed || !_isActive) return;

        bool metricsMatch = _settings.HasSameMetrics(sampledSettings);
        if (sample is { } result)
        {
            var data = result.Data;
            var isAntiCheatPaused = result.IsAntiCheatPaused;
            _lastSample = data;
            _lastIsAntiCheatPaused = isAntiCheatPaused;
            _hasLastSample = true;

            long nowTickMs = Environment.TickCount64;
            var currentSettings = _settings.Normalize();

            if (isAntiCheatPaused)
            {
                _cpuSparkline.Clear();
            }
            else if (sampledSettings.ShowPowerClock && currentSettings.ShowPowerClock)
            {
                float cpuVal = data.CpuWatts is { } cw && cw > 0.5 ? (float)cw : float.NaN;
                _cpuSparkline.TryRecord(cpuVal, nowTickMs, fromPeriodicTimer);
            }

            if (data.HasDgpu && data.DgpuSleepingD3)
            {
                _gpuSparkline.TryRecord(float.NaN, nowTickMs, fromPeriodicTimer);
            }
            else if (data.HasDgpu && sampledSettings.ShowPowerClock && currentSettings.ShowPowerClock)
            {
                float gpuVal = data.DgpuWatts is { } gw && gw > 0.5 ? (float)gw : float.NaN;
                _gpuSparkline.TryRecord(gpuVal, nowTickMs, fromPeriodicTimer);
            }

            if (metricsMatch || !_lastRenderSignature.HasValue)
                RenderBar(targetOverride: null, forceRaise: false);
        }

        if (resample || !metricsMatch)
            TriggerRefresh(fromPeriodicTimer: resampleFromPeriodic);
    }

    internal static int ComputeBackgroundAlpha(int opacityPercent) =>
        (int)Math.Round(255.0 * Math.Clamp(opacityPercent, MinOpacityPercent, MaxOpacityPercent) / 100.0);

    internal static int ComputeBorderAlpha(int opacityPercent)
    {
        int clamped = Math.Clamp(opacityPercent, MinOpacityPercent, MaxOpacityPercent);
        return clamped == 0 ? 0 : (int)Math.Round(96.0 * clamped / 100.0);
    }

    internal static bool ShouldDrawTextShadow(int opacityPercent) =>
        Math.Clamp(opacityPercent, MinOpacityPercent, MaxOpacityPercent) <= 25;

    internal static bool ShouldDrawAccentStrip(OverlaySettings settings) =>
        settings.OpacityPercent > 0 && settings.ColorMode != OverlayColorMode.Monochrome;

    internal static Color ResolveThermalColor(double? tempC)
    {
        if (!tempC.HasValue || double.IsNaN(tempC.Value) || tempC.Value < 80.0)
            return ThermalNormalColor;
        if (tempC.Value >= 90.0)
            return ThermalRedColor;
        return ThermalAmberColor;
    }

    internal static int? ComputeCpuLoadPercent(
        ulong prevIdle, ulong prevKernel, ulong prevUser,
        ulong curIdle, ulong curKernel, ulong curUser)
    {
        if (curIdle < prevIdle || curKernel < prevKernel || curUser < prevUser)
            return null;

        ulong idleDelta = curIdle - prevIdle;
        ulong kernelDelta = curKernel - prevKernel;
        ulong userDelta = curUser - prevUser;

        // In Windows GetSystemTimes, kernelTime already includes idleTime.
        ulong total = kernelDelta + userDelta;
        if (total < kernelDelta || total == 0 || idleDelta > total)
            return null;

        ulong busy = total - idleDelta;
        int pct = (int)Math.Round(busy * 100.0 / total);
        return Math.Clamp(pct, 0, 100);
    }

    private void PrimeCpuTimesSampler()
    {
        lock (_cpuTimesLock)
        {
            if (GetSystemTimes(out var idle, out var kernel, out var user))
            {
                _prevCpuIdle = idle.ToUInt64();
                _prevCpuKernel = kernel.ToUInt64();
                _prevCpuUser = user.ToUInt64();
                _hasPrevCpuTimes = true;
            }
            else
            {
                _hasPrevCpuTimes = false;
            }
        }
    }

    private void ResetCpuTimesSampler()
    {
        lock (_cpuTimesLock)
        {
            _hasPrevCpuTimes = false;
            _prevCpuIdle = 0;
            _prevCpuKernel = 0;
            _prevCpuUser = 0;
        }
    }

    private int? SampleCpuLoadPercent()
    {
        if (!GetSystemTimes(out var idleFt, out var kernelFt, out var userFt))
            return null;

        ulong curIdle = idleFt.ToUInt64();
        ulong curKernel = kernelFt.ToUInt64();
        ulong curUser = userFt.ToUInt64();

        lock (_cpuTimesLock)
        {
            if (!_hasPrevCpuTimes)
            {
                _prevCpuIdle = curIdle;
                _prevCpuKernel = curKernel;
                _prevCpuUser = curUser;
                _hasPrevCpuTimes = true;
                return null;
            }

            int? pct = ComputeCpuLoadPercent(
                _prevCpuIdle, _prevCpuKernel, _prevCpuUser,
                curIdle, curKernel, curUser);

            _prevCpuIdle = curIdle;
            _prevCpuKernel = curKernel;
            _prevCpuUser = curUser;
            return pct;
        }
    }

    internal static List<CompactSection> BuildCompactSections(
        OverlayTelemetryInput data,
        OverlaySettings settings,
        bool isAntiCheatPaused)
    {
        var s = settings.Normalize();
        var sections = new List<CompactSection>(4);
        string tempTemplate = TemperatureDisplay.UseFahrenheit ? "212\u00b0F" : "100\u00b0C";

        List<CompactToken>? gpuTokens = null;
        if (data.HasDgpu && !data.DgpuSleepingD3)
        {
            if (s.ShowGpu)
            {
                gpuTokens = new List<CompactToken>(9);
                gpuTokens.Add(new CompactToken("GPU", CompactTokenKind.Label));
                gpuTokens.Add(new CompactToken(" ", CompactTokenKind.Separator));

                var gTempText = data.DgpuTempC > 0 ? TemperatureDisplay.Short(data.DgpuTempC) : "--";
                gpuTokens.Add(new CompactToken(
                    gTempText,
                    CompactTokenKind.GpuTemp,
                    SlotTemplate: tempTemplate,
                    RawTempC: data.DgpuTempC > 0 ? data.DgpuTempC : null));

                if (s.ShowPowerClock && data.DgpuWatts is { } gw && gw > 0.5)
                {
                    gpuTokens.Add(new CompactToken(" \u00b7 ", CompactTokenKind.Separator));
                    gpuTokens.Add(new CompactToken(
                        $"{gw.ToString("0", CultureInfo.InvariantCulture)}W",
                        CompactTokenKind.Value,
                        SlotTemplate: "150W"));
                }

                if (s.ShowPowerClock && data.DgpuClockMhz is { } gclk && gclk > 0)
                {
                    gpuTokens.Add(new CompactToken(" \u00b7 ", CompactTokenKind.Separator));
                    gpuTokens.Add(new CompactToken(
                        $"{gclk.ToString(CultureInfo.InvariantCulture)}MHz",
                        CompactTokenKind.Value,
                        SlotTemplate: "3000MHz"));
                }

                if (data.DgpuLoadPct is { } gl && gl >= 0)
                {
                    gpuTokens.Add(new CompactToken(" \u00b7 ", CompactTokenKind.Separator));
                    gpuTokens.Add(new CompactToken(
                        $"{gl}%",
                        CompactTokenKind.Value,
                        SlotTemplate: "100%"));
                }
            }
            else if (s.ShowIgpu && data.IgpuLoadPct is { } il)
            {
                gpuTokens = new List<CompactToken>(3)
                {
                    new(ShortenIgpuName(data.IgpuName), CompactTokenKind.Label),
                    new(" ", CompactTokenKind.Separator),
                    new($"{il}%", CompactTokenKind.Value, SlotTemplate: "100%")
                };
            }
        }
        else if (data.HasDgpu && data.DgpuSleepingD3)
        {
            if (s.ShowGpu && s.ShowIgpu)
            {
                if (data.IgpuLoadPct is { } il)
                {
                    gpuTokens = new List<CompactToken>(5)
                    {
                        new(ShortenIgpuName(data.IgpuName), CompactTokenKind.Label),
                        new(" ", CompactTokenKind.Separator),
                        new($"{il}%", CompactTokenKind.Value, SlotTemplate: "100%"),
                        new(" \u00b7 ", CompactTokenKind.Separator),
                        new("dGPU D3", CompactTokenKind.MutedBadge)
                    };
                }
                else
                {
                    gpuTokens = new List<CompactToken>(1)
                    {
                        new("dGPU D3", CompactTokenKind.MutedBadge)
                    };
                }
            }
            else if (s.ShowGpu)
            {
                gpuTokens = new List<CompactToken>(1)
                {
                    new("dGPU D3", CompactTokenKind.MutedBadge)
                };
            }
            else if (s.ShowIgpu && data.IgpuLoadPct is { } il)
            {
                gpuTokens = new List<CompactToken>(3)
                {
                    new(ShortenIgpuName(data.IgpuName), CompactTokenKind.Label),
                    new(" ", CompactTokenKind.Separator),
                    new($"{il}%", CompactTokenKind.Value, SlotTemplate: "100%")
                };
            }
        }
        else
        {
            if (s.ShowIgpu && data.IgpuLoadPct is { } il)
            {
                gpuTokens = new List<CompactToken>(3)
                {
                    new(ShortenIgpuName(data.IgpuName), CompactTokenKind.Label),
                    new(" ", CompactTokenKind.Separator),
                    new($"{il}%", CompactTokenKind.Value, SlotTemplate: "100%")
                };
            }
        }

        if (gpuTokens is { Count: > 0 })
            sections.Add(new CompactSection(gpuTokens));

        if (s.ShowCpu)
        {
            var tokens = new List<CompactToken>(7);
            tokens.Add(new CompactToken("CPU", CompactTokenKind.Label));
            tokens.Add(new CompactToken(" ", CompactTokenKind.Separator));

            var cpuTemp = data.CpuTempC > 0 ? TemperatureDisplay.Short(data.CpuTempC) : "--";
            tokens.Add(new CompactToken(
                cpuTemp,
                CompactTokenKind.CpuTemp,
                SlotTemplate: tempTemplate,
                RawTempC: data.CpuTempC > 0 ? data.CpuTempC : null));

            if (s.ShowPowerClock && !isAntiCheatPaused && data.CpuWatts is { } pw)
            {
                tokens.Add(new CompactToken(" \u00b7 ", CompactTokenKind.Separator));
                tokens.Add(new CompactToken(
                    $"{pw.ToString("0", CultureInfo.InvariantCulture)}W",
                    CompactTokenKind.Value,
                    SlotTemplate: "150W"));
            }

            if (s.ShowPowerClock && data.CpuClockMhz is { } clk && clk > 0)
            {
                tokens.Add(new CompactToken(" \u00b7 ", CompactTokenKind.Separator));
                tokens.Add(new CompactToken(
                    $"{(clk / 1000.0).ToString("0.0", CultureInfo.InvariantCulture)}GHz",
                    CompactTokenKind.Value,
                    SlotTemplate: "5.5GHz"));
            }

            sections.Add(new CompactSection(tokens));
        }

        if (s.ShowPowerClock && !s.ShowCpu && !s.ShowGpu)
        {
            var pwrTokens = new List<CompactToken>(8);
            if (!isAntiCheatPaused && data.CpuWatts is { } pw)
            {
                pwrTokens.Add(new CompactToken("CPU", CompactTokenKind.Label));
                pwrTokens.Add(new CompactToken(" ", CompactTokenKind.Separator));
                pwrTokens.Add(new CompactToken(
                    $"{pw.ToString("0", CultureInfo.InvariantCulture)}W",
                    CompactTokenKind.Value,
                    SlotTemplate: "150W"));
            }

            if (data.CpuClockMhz is { } clk && clk > 0)
            {
                if (pwrTokens.Count > 0)
                    pwrTokens.Add(new CompactToken(" \u00b7 ", CompactTokenKind.Separator));
                pwrTokens.Add(new CompactToken(
                    $"{(clk / 1000.0).ToString("0.0", CultureInfo.InvariantCulture)}GHz",
                    CompactTokenKind.Value,
                    SlotTemplate: "5.5GHz"));
            }

            if (data.HasDgpu && !data.DgpuSleepingD3 && data.DgpuWatts is { } gw && gw > 0.5)
            {
                if (pwrTokens.Count > 0)
                    pwrTokens.Add(new CompactToken(" \u00b7 ", CompactTokenKind.Separator));
                pwrTokens.Add(new CompactToken("GPU", CompactTokenKind.Label));
                pwrTokens.Add(new CompactToken(" ", CompactTokenKind.Separator));
                pwrTokens.Add(new CompactToken(
                    $"{gw.ToString("0", CultureInfo.InvariantCulture)}W",
                    CompactTokenKind.Value,
                    SlotTemplate: "150W"));
            }

            if (pwrTokens.Count > 0)
                sections.Add(new CompactSection(pwrTokens));
        }

        if (s.ShowFans)
        {
            var fanTokens = new List<CompactToken>(5)
            {
                new("FAN", CompactTokenKind.Label),
                new(" ", CompactTokenKind.Separator),
                new(data.CpuFanRpm.ToString(CultureInfo.InvariantCulture), CompactTokenKind.Value, SlotTemplate: "9999")
            };
            if (data.GpuFanRpm > 0)
            {
                fanTokens.Add(new CompactToken("/", CompactTokenKind.Separator));
                fanTokens.Add(new CompactToken(
                    data.GpuFanRpm.ToString(CultureInfo.InvariantCulture),
                    CompactTokenKind.Value,
                    SlotTemplate: "9999"));
            }
            sections.Add(new CompactSection(fanTokens));
        }

        return sections;
    }

    internal static string FormatTelemetryLine(
        OverlayTelemetryInput data,
        OverlaySettings settings,
        bool isAntiCheatPaused)
    {
        var sections = BuildCompactSections(data, settings, isAntiCheatPaused);
        if (sections.Count == 0) return "--";

        var sb = new StringBuilder();
        for (int i = 0; i < sections.Count; i++)
        {
            if (i > 0) sb.Append("   |   ");
            sections[i].AppendPlainText(sb);
        }
        return sb.ToString();
    }

    private async Task<(OverlayTelemetryInput Data, bool IsAntiCheatPaused)> CollectTelemetrySampleAsync(
        OverlaySettings settings,
        CancellationToken ct)
    {
        var s = settings.Normalize();

        (int CpuTemp, int CpuRpm, int GpuTemp, int GpuRpm) ec = default;
        if (s.ShowCpu || s.ShowGpu || s.ShowFans)
            ec = AcerWmiManager.GetSystemTelemetry();

        int cpuTempVal = ec.CpuTemp;
        double? cpuWatts = null;
        int? cpuClockMhz = null;
        int? cpuLoadPct = s.ShowCpu ? SampleCpuLoadPercent() : null;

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
        int? dgpuClockMhz = null;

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
                    if (nvml.HasData && nvml.CurrentCoreClock > 0)
                        dgpuClockMhz = nvml.CurrentCoreClock;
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
            GpuFanRpm: ec.GpuRpm,
            CpuLoadPct: cpuLoadPct,
            DgpuClockMhz: dgpuClockMhz);

        return (input, PawnIo.IsAntiCheatPaused);
    }

    private void RenderBar(OverlayTargetArea? targetOverride, bool forceRaise)
    {
        if (IsDisposed || !_isActive || Handle == IntPtr.Zero || !_hasLastSample) return;

        var corner = NormalizeCorner(GetCorner());
        var target = targetOverride ?? ResolveTargetArea();
        var normalizedSettings = _settings.Normalize();
        var signature = new RenderSignature(
            Settings: normalizedSettings,
            BrandAccentArgb: NTheme.BrandAccent.ToArgb(),
            UseFahrenheit: TemperatureDisplay.UseFahrenheit,
            Data: _lastSample,
            IsAntiCheatPaused: _lastIsAntiCheatPaused,
            CpuSparklineRev: _cpuSparkline.Revision,
            GpuSparklineRev: _gpuSparkline.Revision,
            Corner: corner,
            Area: target.Area,
            Dpi: target.Dpi,
            IsFullscreen: target.IsFullscreen);

        var layoutChanged =
            !_lastRenderSignature.HasValue ||
            target.Area != _lastArea ||
            target.Dpi != _lastDpi ||
            target.IsFullscreen != _lastFullscreen;

        if (_lastRenderSignature.HasValue && _lastRenderSignature.Value == signature)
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

        try
        {
            Span<float> cpuHistBuf = stackalloc float[SparklineBuffer.DefaultCapacity];
            Span<float> gpuHistBuf = stackalloc float[SparklineBuffer.DefaultCapacity];
            int cpuHistLen = _cpuSparkline.CopyTo(cpuHistBuf);
            int gpuHistLen = _gpuSparkline.CopyTo(gpuHistBuf);

            var (bitmap, placement) = RenderOverlayInternal(
                normalizedSettings,
                _lastSample,
                cpuHistBuf[..cpuHistLen],
                gpuHistBuf[..gpuHistLen],
                _lastIsAntiCheatPaused,
                target.Dpi,
                target.Area,
                corner,
                allowShrink: true);

            _lastRenderSignature = signature;
            _lastCorner = corner;
            _lastArea = target.Area;
            _lastDpi = target.Dpi;
            _lastFullscreen = target.IsFullscreen;
            _lastMonitorSize = target.MonitorSize;

            using (bitmap)
            {
                _lastOverlayRect = new Rectangle(placement.X, placement.Y, placement.Width, placement.Height);
                PushLayeredBitmap(bitmap, placement.X, placement.Y);
            }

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

    internal static Bitmap RenderPreviewBitmap(
        OverlaySettings settings,
        OverlayTelemetryInput data,
        ReadOnlySpan<float> cpuWattsHistory,
        ReadOnlySpan<float> gpuWattsHistory,
        bool isAntiCheatPaused = false,
        int dpi = 96,
        Rectangle? targetArea = null,
        string corner = "TopLeft")
    {
        var area = targetArea ?? new Rectangle(0, 0, 1920, 1080);
        var (bitmap, _) = RenderOverlayInternal(
            settings.Normalize(),
            data,
            cpuWattsHistory,
            gpuWattsHistory,
            isAntiCheatPaused,
            dpi,
            area,
            NormalizeCorner(corner),
            allowShrink: true);
        return bitmap;
    }

    internal static OverlayPlacement ComputePlacementForPreview(
        OverlaySettings settings,
        OverlayTelemetryInput data,
        ReadOnlySpan<float> cpuHistory,
        ReadOnlySpan<float> gpuHistory,
        Rectangle area,
        int dpi,
        string corner,
        bool isAntiCheatPaused = false,
        bool allowShrink = true)
    {
        var s = settings.Normalize();
        using var probeBmp = new Bitmap(1, 1, PixelFormat.Format32bppPArgb);
        using var probeG = Graphics.FromImage(probeBmp);
        probeG.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var sf = CreateMeasureFormat();

        var (_, placement) = ResolveLayoutAndPlacement(
            probeG, sf, s, data, cpuHistory, gpuHistory, isAntiCheatPaused,
            area, dpi, NormalizeCorner(corner), allowShrink);
        return placement;
    }

    internal static OverlayPlacement ComputePlacementForContent(
        Rectangle area,
        int dpi,
        string corner,
        SizeF contentSize,
        int scalePercent,
        bool allowShrink = true)
    {
        var safeArea = area.Width > 0 && area.Height > 0 ? area : new Rectangle(0, 0, 1920, 1080);
        var dpiScale = Math.Max(0.75f, (dpi > 0 ? dpi : 96) / 96f);
        var userScale = Math.Clamp(scalePercent, MinScalePercent, MaxScalePercent) / 100f;
        var contentScale = dpiScale * userScale;

        var margin = (int)Math.Round(14 * dpiScale);
        var maxWidth = Math.Max(120, safeArea.Width - margin * 2);
        var maxHeight = Math.Max(24, safeArea.Height - margin * 2);

        float rawW = Math.Max(1f, contentSize.Width);
        float rawH = Math.Max(1f, contentSize.Height);

        float fit = 1.0f;
        if (allowShrink && (rawW > maxWidth || rawH > maxHeight))
        {
            float fitW = maxWidth / rawW;
            float fitH = maxHeight / rawH;
            fit = Math.Clamp(Math.Min(fitW, fitH), 0.35f, 1.0f);
        }

        float effectiveScale = contentScale * fit;
        int width = Math.Clamp((int)Math.Ceiling(rawW * fit), 1, maxWidth);
        int height = Math.Clamp((int)Math.Ceiling(rawH * fit), 1, maxHeight);

        return BuildPlacementFromRect(safeArea, margin, NormalizeCorner(corner), width, height, effectiveScale);
    }

    private static OverlayPlacement BuildPlacementFromRect(
        Rectangle safeArea,
        int margin,
        string corner,
        int width,
        int height,
        float effectiveScale)
    {
        var (x, y) = corner switch
        {
            "TopRight" => (safeArea.Right - width - margin, safeArea.Top + margin),
            "BottomLeft" => (safeArea.Left + margin, safeArea.Bottom - height - margin),
            "BottomRight" => (safeArea.Right - width - margin, safeArea.Bottom - height - margin),
            _ => (safeArea.Left + margin, safeArea.Top + margin)
        };

        x = Math.Clamp(x, safeArea.Left, Math.Max(safeArea.Left, safeArea.Right - width));
        y = Math.Clamp(y, safeArea.Top, Math.Max(safeArea.Top, safeArea.Bottom - height));

        int padX = (int)Math.Round(10 * effectiveScale);
        int padY = (int)Math.Round(6 * effectiveScale);
        float fontPx = Math.Max(8f, BaseFontDip * effectiveScale);
        return new OverlayPlacement(x, y, width, height, padX, padY, effectiveScale, fontPx);
    }

    private static (Bitmap Bitmap, OverlayPlacement Placement) RenderOverlayInternal(
        OverlaySettings s,
        OverlayTelemetryInput data,
        ReadOnlySpan<float> cpuWattsHistory,
        ReadOnlySpan<float> gpuWattsHistory,
        bool isAntiCheatPaused,
        int dpi,
        Rectangle targetArea,
        string corner,
        bool allowShrink)
    {
        using var probeBmp = new Bitmap(1, 1, PixelFormat.Format32bppPArgb);
        using var probeG = Graphics.FromImage(probeBmp);
        probeG.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        using var sf = CreateMeasureFormat();

        var (effectiveScale, placement) = ResolveLayoutAndPlacement(
            probeG, sf, s, data, cpuWattsHistory, gpuWattsHistory, isAntiCheatPaused,
            targetArea, dpi, corner, allowShrink);

        var bitmap = new Bitmap(placement.Width, placement.Height, PixelFormat.Format32bppPArgb);
        try
        {
            using var g = Graphics.FromImage(bitmap);
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);

            PaintOverlayChrome(g, s, placement.Width, placement.Height, effectiveScale);

            if (s.Style == OverlayStyle.Compact)
                PaintCompactContent(g, sf, s, data, isAntiCheatPaused, placement.Height, effectiveScale);
            else
                PaintCardContent(g, sf, s, data, cpuWattsHistory, gpuWattsHistory, isAntiCheatPaused, placement.Height, effectiveScale);

            return (bitmap, placement);
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    private static (float EffectiveScale, OverlayPlacement Placement) ResolveLayoutAndPlacement(
        Graphics probeG,
        StringFormat sf,
        OverlaySettings s,
        OverlayTelemetryInput data,
        ReadOnlySpan<float> cpuWattsHistory,
        ReadOnlySpan<float> gpuWattsHistory,
        bool isAntiCheatPaused,
        Rectangle area,
        int dpi,
        string corner,
        bool allowShrink)
    {
        var safeArea = area.Width > 0 && area.Height > 0 ? area : new Rectangle(0, 0, 1920, 1080);
        var dpiScale = Math.Max(0.75f, (dpi > 0 ? dpi : 96) / 96f);
        var userScale = Math.Clamp(s.ScalePercent, MinScalePercent, MaxScalePercent) / 100f;
        var contentScale = dpiScale * userScale;
        var margin = (int)Math.Round(14 * dpiScale);
        var maxWidth = Math.Max(120, safeArea.Width - margin * 2);
        var maxHeight = Math.Max(24, safeArea.Height - margin * 2);

        SizeF naturalSize = MeasureOverlayContent(probeG, sf, s, data, cpuWattsHistory, gpuWattsHistory, isAntiCheatPaused, contentScale);
        var placement = ComputePlacementForContent(safeArea, dpi, corner, naturalSize, s.ScalePercent, allowShrink);
        float effectiveScale = placement.Scale;

        if (allowShrink && (naturalSize.Width > maxWidth || naturalSize.Height > maxHeight))
        {
            SizeF shrunkSize = MeasureOverlayContent(probeG, sf, s, data, cpuWattsHistory, gpuWattsHistory, isAntiCheatPaused, effectiveScale);
            for (int attempt = 0; attempt < 2 && (shrunkSize.Width > maxWidth || shrunkSize.Height > maxHeight); attempt++)
            {
                float corr = Math.Min(maxWidth / Math.Max(1f, shrunkSize.Width), maxHeight / Math.Max(1f, shrunkSize.Height)) * 0.985f;
                effectiveScale = Math.Max(0.35f * contentScale, effectiveScale * corr);
                shrunkSize = MeasureOverlayContent(probeG, sf, s, data, cpuWattsHistory, gpuWattsHistory, isAntiCheatPaused, effectiveScale);
            }

            int finalW = Math.Clamp((int)Math.Ceiling(shrunkSize.Width), 1, maxWidth);
            int finalH = Math.Clamp((int)Math.Ceiling(shrunkSize.Height), 1, maxHeight);
            placement = BuildPlacementFromRect(safeArea, margin, corner, finalW, finalH, effectiveScale);
        }

        return (effectiveScale, placement);
    }

    private static SizeF MeasureOverlayContent(
        Graphics g,
        StringFormat sf,
        OverlaySettings s,
        OverlayTelemetryInput data,
        ReadOnlySpan<float> cpuWattsHistory,
        ReadOnlySpan<float> gpuWattsHistory,
        bool isAntiCheatPaused,
        float scale)
    {
        return s.Style == OverlayStyle.Compact
            ? MeasureCompactLayout(g, sf, s, data, isAntiCheatPaused, scale)
            : MeasureCardLayout(g, sf, s, data, cpuWattsHistory, gpuWattsHistory, isAntiCheatPaused, scale).TotalSize;
    }

    private static void PaintOverlayChrome(
        Graphics g,
        OverlaySettings s,
        int width,
        int height,
        float effectiveScale)
    {
        int bgAlpha = ComputeBackgroundAlpha(s.OpacityPercent);
        int borderAlpha = ComputeBorderAlpha(s.OpacityPercent);
        bool drawStrip = ShouldDrawAccentStrip(s);

        if (bgAlpha <= 0 && borderAlpha <= 0 && !drawStrip)
            return;

        var boxRect = new RectangleF(0.5f, 0.5f, Math.Max(1f, width - 1f), Math.Max(1f, height - 1f));
        float radius = Math.Max(2f, 6f * effectiveScale);
        using var path = RoundedRect(boxRect, radius);

        if (bgAlpha > 0)
        {
            using var bgBrush = new SolidBrush(Color.FromArgb(bgAlpha, 12, 13, 18));
            g.FillPath(bgBrush, path);
        }

        if (drawStrip)
        {
            var saved = g.Save();
            g.SetClip(path, CombineMode.Intersect);
            float stripW = Math.Max(2f, 3f * effectiveScale);
            using var stripBrush = new SolidBrush(NTheme.BrandAccent);
            g.FillRectangle(stripBrush, 0f, 0f, stripW, height);
            g.ResetClip();
            g.Restore(saved);
        }

        if (borderAlpha > 0)
        {
            using var borderPen = new Pen(Color.FromArgb(borderAlpha, 226, 232, 240), 1f);
            g.DrawPath(borderPen, path);
        }
    }

    private static SizeF MeasureCompactLayout(
        Graphics g,
        StringFormat sf,
        OverlaySettings s,
        OverlayTelemetryInput data,
        bool isAntiCheatPaused,
        float scale)
    {
        var sections = BuildCompactSections(data, s, isAntiCheatPaused);
        float fontPx = Math.Max(8f, BaseFontDip * scale);
        using var font = new Font("Cascadia Mono", fontPx, FontStyle.Bold, GraphicsUnit.Pixel);

        float stripReserve = Math.Max(2f, 3f * scale);
        float padLeft = stripReserve + 9f * scale;
        float padRight = 10f * scale + ShadowOverhangPx;
        float padTop = 6f * scale;
        float padBottom = 6f * scale + ShadowOverhangPx;
        float sectionGap = 8f * scale;
        float lineHeight = MeasureGlyphSize(g, "0°C%", font, sf).Height;

        float contentW = 0f;
        if (sections.Count == 0)
        {
            contentW = MeasureGlyphSize(g, "--", font, sf).Width;
        }
        else
        {
            for (int i = 0; i < sections.Count; i++)
            {
                if (i > 0)
                    contentW += sectionGap * 2f + 1f;

                var tokens = sections[i].Tokens;
                for (int t = 0; t < tokens.Count; t++)
                    contentW += MeasureCompactTokenWidth(g, tokens[t], font, sf, fontPx);
            }
        }

        float totalW = MathF.Ceiling(padLeft + contentW + padRight);
        float totalH = MathF.Ceiling(Math.Max(26f * scale, padTop + lineHeight + padBottom));
        return new SizeF(totalW, totalH);
    }

    private static void PaintCompactContent(
        Graphics g,
        StringFormat sf,
        OverlaySettings s,
        OverlayTelemetryInput data,
        bool isAntiCheatPaused,
        int height,
        float scale)
    {
        var sections = BuildCompactSections(data, s, isAntiCheatPaused);
        float fontPx = Math.Max(8f, BaseFontDip * scale);
        using var font = new Font("Cascadia Mono", fontPx, FontStyle.Bold, GraphicsUnit.Pixel);

        float stripReserve = Math.Max(2f, 3f * scale);
        float padLeft = stripReserve + 9f * scale;
        float padTop = 6f * scale;
        float padBottom = 6f * scale + ShadowOverhangPx;
        float sectionGap = 8f * scale;
        float lineHeight = MeasureGlyphSize(g, "0°C%", font, sf).Height;
        float textY = padTop + Math.Max(0f, (height - padTop - padBottom - lineHeight) / 2f);
        bool drawShadow = ShouldDrawTextShadow(s.OpacityPercent);

        using var shadowBrush = new SolidBrush(TextShadowColor);
        using var dividerPen = new Pen(DividerColor, 1f);

        float x = padLeft;
        if (sections.Count == 0)
        {
            DrawText(g, "--", font, LabelInkColor, shadowBrush, x, textY, drawShadow, sf);
            return;
        }

        float divTop = Math.Max(3f, padTop + 1.5f * scale);
        float divBottom = Math.Max(divTop + 4f, height - padBottom - 1.5f * scale);

        for (int i = 0; i < sections.Count; i++)
        {
            if (i > 0)
            {
                float divX = x + sectionGap + 0.5f;
                g.DrawLine(dividerPen, divX, divTop, divX, divBottom);
                x += sectionGap * 2f + 1f;
            }

            var tokens = sections[i].Tokens;
            for (int t = 0; t < tokens.Count; t++)
            {
                var token = tokens[t];
                float textW = MeasureTokenTextWidth(g, token.Text, font, sf, fontPx);
                float slotW = token.SlotTemplate != null
                    ? Math.Max(textW, MeasureTokenTextWidth(g, token.SlotTemplate, font, sf, fontPx))
                    : textW;

                if (!string.IsNullOrWhiteSpace(token.Text))
                {
                    Color ink = token.Kind switch
                    {
                        CompactTokenKind.Label or CompactTokenKind.Separator or CompactTokenKind.MutedBadge => LabelInkColor,
                        CompactTokenKind.CpuTemp or CompactTokenKind.GpuTemp => ResolveTempTextColor(s.ColorMode, token.RawTempC),
                        _ => ValueInkColor
                    };

                    float drawX = token.SlotTemplate != null ? x + (slotW - textW) : x;
                    DrawText(g, token.Text, font, ink, shadowBrush, drawX, textY, drawShadow, sf);
                }

                x += slotW;
            }
        }
    }

    private static float MeasureCompactTokenWidth(Graphics g, CompactToken token, Font font, StringFormat sf, float fontPx)
    {
        float textW = MeasureTokenTextWidth(g, token.Text, font, sf, fontPx);
        if (token.SlotTemplate == null)
            return textW;
        float tmplW = MeasureTokenTextWidth(g, token.SlotTemplate, font, sf, fontPx);
        return Math.Max(textW, tmplW);
    }

    private static float MeasureTokenTextWidth(Graphics g, string text, Font font, StringFormat sf, float fontPx)
    {
        if (string.IsNullOrEmpty(text))
            return 0f;
        float w = MeasureGlyphSize(g, text, font, sf).Width;
        if (text == " ")
            return Math.Max(w, fontPx * 0.42f);
        return w;
    }

    private readonly struct CardRowModel
    {
        public bool Visible { get; init; }
        public string? Label { get; init; }
        public bool UseShortLabelSlot { get; init; }
        public string? TempText { get; init; }
        public int? RawTempC { get; init; }
        public int? LoadPct { get; init; }
        public bool ShowLoadBar { get; init; }
        public int? FanRpm { get; init; }
        public string? WattsText { get; init; }
        public string? ClockText { get; init; }
        public bool UseMhzClockSlot { get; init; }
        public bool ShowDgpuD3Badge { get; init; }
        public bool GraphActive { get; init; }
    }

    private readonly struct CardLayoutMetrics
    {
        public SizeF TotalSize { get; init; }
        public CardRowModel GpuRow { get; init; }
        public CardRowModel CpuRow { get; init; }
        public bool ShowSparklinePanel { get; init; }
        public float PadLeft { get; init; }
        public float PadTop { get; init; }
        public float RowHeight { get; init; }
        public float DividerBand { get; init; }
        public float DataAreaWidth { get; init; }
        public float SparkDividerGap { get; init; }
        public float SparkWidth { get; init; }
        public float ShortLabelSlotW { get; init; }
        public float TempSlotW { get; init; }
        public float PctSlotW { get; init; }
        public float FanNumSlotW { get; init; }
        public float RpmUnitW { get; init; }
        public float WattsSlotW { get; init; }
        public float ClockSlotW { get; init; }
        public float GpuClockSlotW { get; init; }
        public float MidDotW { get; init; }
        public float BarTotalW { get; init; }
        public float BarSegW { get; init; }
        public float BarSegGap { get; init; }
        public float BarSegH { get; init; }
        public float ItemGap { get; init; }
        public float BadgeW { get; init; }
        public float BadgeH { get; init; }
        public float MainLineH { get; init; }
        public float UnitLineH { get; init; }
        public float MainFontPx { get; init; }
        public float UnitFontPx { get; init; }
    }

    private static (CardRowModel GpuRow, CardRowModel CpuRow, bool ShowSparklinePanel) BuildCardModel(
        OverlayTelemetryInput data,
        OverlaySettings s,
        ReadOnlySpan<float> cpuHistory,
        ReadOnlySpan<float> gpuHistory,
        bool isAntiCheatPaused)
    {
        bool standalonePower = s.ShowPowerClock && !s.ShowCpu && !s.ShowGpu;

        // --- GPU row (top) ---
        CardRowModel gpuRow = default;
        if (data.HasDgpu && !data.DgpuSleepingD3)
        {
            if (s.ShowGpu)
            {
                int? loadPct = data.DgpuLoadPct is { } gl && gl >= 0 ? Math.Clamp(gl, 0, 100) : null;
                int? fanRpm = s.ShowFans && data.GpuFanRpm > 0 ? data.GpuFanRpm : null;
                string? watts = s.ShowPowerClock && data.DgpuWatts is { } gw && gw > 0.5
                    ? $"{gw.ToString("0", CultureInfo.InvariantCulture)}W"
                    : null;
                string? clock = s.ShowPowerClock && data.DgpuClockMhz is { } gclk && gclk > 0
                    ? $"{gclk.ToString(CultureInfo.InvariantCulture)}MHz"
                    : null;
                bool graphActive = (data.DgpuWatts is { } gwp && gwp > 0.5) || HasAnyFinitePoint(gpuHistory);

                gpuRow = new CardRowModel
                {
                    Visible = true,
                    Label = "GPU",
                    UseShortLabelSlot = true,
                    TempText = data.DgpuTempC > 0 ? TemperatureDisplay.Short(data.DgpuTempC) : "--",
                    RawTempC = data.DgpuTempC > 0 ? data.DgpuTempC : null,
                    LoadPct = loadPct,
                    ShowLoadBar = s.ShowLoadBars && loadPct.HasValue,
                    FanRpm = fanRpm,
                    WattsText = watts,
                    ClockText = clock,
                    UseMhzClockSlot = clock != null,
                    GraphActive = graphActive
                };
            }
            else
            {
                bool showIgpu = s.ShowIgpu && data.IgpuLoadPct is { } il && il >= 0;
                int? fanRpm = s.ShowFans && data.GpuFanRpm > 0 ? data.GpuFanRpm : null;
                string? watts = standalonePower && data.DgpuWatts is { } gw && gw > 0.5
                    ? $"{gw.ToString("0", CultureInfo.InvariantCulture)}W"
                    : null;
                bool visible = showIgpu || fanRpm.HasValue || watts != null;
                bool graphActive = visible && standalonePower && ((data.DgpuWatts is { } gwp && gwp > 0.5) || HasAnyFinitePoint(gpuHistory));

                if (visible)
                {
                    int? loadPct = showIgpu ? Math.Clamp(data.IgpuLoadPct!.Value, 0, 100) : null;
                    gpuRow = new CardRowModel
                    {
                        Visible = true,
                        Label = showIgpu ? ShortenIgpuName(data.IgpuName) : "GPU",
                        UseShortLabelSlot = !showIgpu,
                        LoadPct = loadPct,
                        ShowLoadBar = s.ShowLoadBars && loadPct.HasValue,
                        FanRpm = fanRpm,
                        WattsText = watts,
                        GraphActive = graphActive
                    };
                }
            }
        }
        else if (data.HasDgpu && data.DgpuSleepingD3)
        {
            bool showIgpu = s.ShowIgpu && data.IgpuLoadPct is { } il && il >= 0;
            bool showD3Badge = s.ShowGpu;
            int? fanRpm = s.ShowFans && data.GpuFanRpm > 0 ? data.GpuFanRpm : null;
            bool visible = showIgpu || showD3Badge || fanRpm.HasValue;

            if (visible)
            {
                int? loadPct = showIgpu ? Math.Clamp(data.IgpuLoadPct!.Value, 0, 100) : null;
                string? label = showIgpu
                    ? ShortenIgpuName(data.IgpuName)
                    : (fanRpm.HasValue ? "GPU" : null);

                gpuRow = new CardRowModel
                {
                    Visible = true,
                    Label = label,
                    UseShortLabelSlot = !showIgpu && label != null,
                    LoadPct = loadPct,
                    ShowLoadBar = s.ShowLoadBars && loadPct.HasValue,
                    FanRpm = fanRpm,
                    ShowDgpuD3Badge = showD3Badge,
                    GraphActive = false
                };
            }
        }
        else
        {
            bool showIgpu = s.ShowIgpu && data.IgpuLoadPct is { } il && il >= 0;
            int? fanRpm = s.ShowFans && data.GpuFanRpm > 0 ? data.GpuFanRpm : null;
            bool visible = showIgpu || fanRpm.HasValue;

            if (visible)
            {
                int? loadPct = showIgpu ? Math.Clamp(data.IgpuLoadPct!.Value, 0, 100) : null;
                gpuRow = new CardRowModel
                {
                    Visible = true,
                    Label = showIgpu ? ShortenIgpuName(data.IgpuName) : "GPU",
                    UseShortLabelSlot = !showIgpu,
                    LoadPct = loadPct,
                    ShowLoadBar = s.ShowLoadBars && loadPct.HasValue,
                    FanRpm = fanRpm,
                    ShowDgpuD3Badge = false,
                    GraphActive = false
                };
            }
        }

        // --- CPU row (bottom) ---
        CardRowModel cpuRow = default;
        bool includeCpuPower = s.ShowPowerClock && (s.ShowCpu || standalonePower);
        string? cpuWatts = includeCpuPower && !isAntiCheatPaused && data.CpuWatts is { } cw && cw > 0.5
            ? $"{cw.ToString("0", CultureInfo.InvariantCulture)}W"
            : null;
        string? cpuClock = includeCpuPower && data.CpuClockMhz is { } clk && clk > 0
            ? $"{(clk / 1000.0).ToString("0.0", CultureInfo.InvariantCulture)}GHz"
            : null;
        int? cpuFan = s.ShowFans && data.CpuFanRpm > 0 ? data.CpuFanRpm : null;
        bool cpuVisible = s.ShowCpu || cpuFan.HasValue || cpuWatts != null || cpuClock != null;

        if (cpuVisible)
        {
            int? cpuLoad = s.ShowCpu && data.CpuLoadPct is { } cl && cl >= 0 ? Math.Clamp(cl, 0, 100) : null;
            bool cpuGraphActive = !isAntiCheatPaused &&
                                  (s.ShowCpu || standalonePower) &&
                                  ((data.CpuWatts is { } cwp && cwp > 0.5) || HasAnyFinitePoint(cpuHistory));

            cpuRow = new CardRowModel
            {
                Visible = true,
                Label = "CPU",
                UseShortLabelSlot = true,
                TempText = s.ShowCpu ? (data.CpuTempC > 0 ? TemperatureDisplay.Short(data.CpuTempC) : "--") : null,
                RawTempC = s.ShowCpu && data.CpuTempC > 0 ? data.CpuTempC : null,
                LoadPct = cpuLoad,
                ShowLoadBar = s.ShowLoadBars && cpuLoad.HasValue,
                FanRpm = cpuFan,
                WattsText = cpuWatts,
                ClockText = cpuClock,
                GraphActive = cpuGraphActive
            };
        }

        bool showSparklinePanel = s.ShowGraph && s.ShowPowerClock && (gpuRow.GraphActive || cpuRow.GraphActive);
        return (gpuRow, cpuRow, showSparklinePanel);
    }

    private static CardLayoutMetrics MeasureCardLayout(
        Graphics g,
        StringFormat sf,
        OverlaySettings s,
        OverlayTelemetryInput data,
        ReadOnlySpan<float> cpuHistory,
        ReadOnlySpan<float> gpuHistory,
        bool isAntiCheatPaused,
        float scale)
    {
        var (gpuRow, cpuRow, showSparklinePanel) = BuildCardModel(data, s, cpuHistory, gpuHistory, isAntiCheatPaused);

        float mainFontPx = Math.Max(8f, CardMainFontDip * scale);
        float unitFontPx = Math.Max(7.5f, CardUnitFontDip * scale);
        using var mainFont = new Font("Cascadia Mono", mainFontPx, FontStyle.Bold, GraphicsUnit.Pixel);
        using var unitFont = new Font("Cascadia Mono", unitFontPx, FontStyle.Bold, GraphicsUnit.Pixel);

        float stripReserve = Math.Max(2f, 3f * scale);
        float padLeft = stripReserve + 9f * scale;
        float padRight = 10f * scale + ShadowOverhangPx;
        float padTop = 6f * scale;
        float padBottom = 6f * scale + ShadowOverhangPx;

        var mainSample = MeasureGlyphSize(g, "0°C%", mainFont, sf);
        var unitSample = MeasureGlyphSize(g, "RPM", unitFont, sf);
        float mainLineH = mainSample.Height;
        float unitLineH = unitSample.Height;

        float rowH = Math.Max(mainLineH + 4f * scale, 20f * scale);
        float dividerBand = 5f * scale;
        float itemGap = 7f * scale;

        float shortLabelSlotW = Math.Max(
            MeasureGlyphSize(g, "GPU", mainFont, sf).Width,
            MeasureGlyphSize(g, "CPU", mainFont, sf).Width);
        string tempTemplate = TemperatureDisplay.UseFahrenheit ? "212\u00b0F" : "100\u00b0C";
        float tempSlotW = MeasureGlyphSize(g, tempTemplate, mainFont, sf).Width;
        float pctSlotW = MeasureGlyphSize(g, "100%", mainFont, sf).Width;
        float fanNumSlotW = MeasureGlyphSize(g, "9999", mainFont, sf).Width;
        float rpmUnitW = MeasureGlyphSize(g, "RPM", unitFont, sf).Width;
        float wattsSlotW = MeasureGlyphSize(g, "150W", mainFont, sf).Width;
        float clockSlotW = MeasureGlyphSize(g, "5.5GHz", mainFont, sf).Width;
        float gpuClockSlotW = MeasureGlyphSize(g, "3000MHz", mainFont, sf).Width;
        float midDotW = MeasureGlyphSize(g, " \u00b7 ", mainFont, sf).Width;

        float barSegW = Math.Max(2f, 4f * scale);
        float barSegGap = Math.Max(1f, 1.5f * scale);
        float barSegH = Math.Max(4f, 8f * scale);
        float barTotalW = LoadBarSegmentCount * barSegW + (LoadBarSegmentCount - 1) * barSegGap;

        float badgePadX = 5f * scale;
        float badgePadY = 2f * scale;
        float badgeTextW = MeasureGlyphSize(g, "dGPU D3", unitFont, sf).Width;
        float badgeW = badgeTextW + badgePadX * 2f;
        float badgeH = Math.Min(rowH - 2f * scale, unitLineH + badgePadY * 2f);

        float sparkDividerGap = 8f * scale;
        float sparkWidth = 72f * scale;

        float MeasureRowWidth(in CardRowModel row)
        {
            if (!row.Visible) return 0f;
            float leftW = 0f;
            bool hasPrev = false;

            void AddItem(float w, float? customGap = null)
            {
                if (hasPrev)
                    leftW += customGap ?? itemGap;
                leftW += w;
                hasPrev = true;
            }

            if (row.Label != null)
            {
                float lw = row.UseShortLabelSlot
                    ? shortLabelSlotW
                    : MeasureGlyphSize(g, row.Label, mainFont, sf).Width;
                AddItem(lw);
            }

            if (row.TempText != null)
            {
                float tw = Math.Max(tempSlotW, MeasureGlyphSize(g, row.TempText, mainFont, sf).Width);
                AddItem(tw);
            }

            if (row.ShowLoadBar)
                AddItem(barTotalW);

            if (row.LoadPct.HasValue)
            {
                float pw = Math.Max(pctSlotW, MeasureGlyphSize(g, $"{row.LoadPct.Value}%", mainFont, sf).Width);
                AddItem(pw, row.ShowLoadBar ? 5f * scale : itemGap);
            }

            if (row.FanRpm.HasValue)
            {
                float nw = Math.Max(fanNumSlotW, MeasureGlyphSize(g, row.FanRpm.Value.ToString(CultureInfo.InvariantCulture), mainFont, sf).Width);
                AddItem(nw + 2f * scale + rpmUnitW);
            }

            if (row.WattsText != null || row.ClockText != null)
            {
                float pwrW = 0f;
                if (row.WattsText != null)
                    pwrW += Math.Max(wattsSlotW, MeasureGlyphSize(g, row.WattsText, mainFont, sf).Width);
                if (row.WattsText != null && row.ClockText != null)
                    pwrW += midDotW;
                if (row.ClockText != null)
                {
                    float baseSlotW = row.UseMhzClockSlot ? gpuClockSlotW : clockSlotW;
                    pwrW += Math.Max(baseSlotW, MeasureGlyphSize(g, row.ClockText, mainFont, sf).Width);
                }
                AddItem(pwrW);
            }

            if (row.ShowDgpuD3Badge)
                return hasPrev ? leftW + itemGap + badgeW : badgeW;

            return leftW;
        }

        float gpuW = MeasureRowWidth(gpuRow);
        float cpuW = MeasureRowWidth(cpuRow);
        float dataAreaW;
        int visibleRows = (gpuRow.Visible ? 1 : 0) + (cpuRow.Visible ? 1 : 0);

        if (visibleRows == 0)
            dataAreaW = Math.Max(28f * scale, MeasureGlyphSize(g, "--", mainFont, sf).Width);
        else
            dataAreaW = Math.Max(gpuW, cpuW);

        float sparkBlockW = showSparklinePanel ? (sparkDividerGap * 2f + 1f + sparkWidth) : 0f;
        float totalW = MathF.Ceiling(padLeft + dataAreaW + sparkBlockW + padRight);

        float rowsTotalH = visibleRows == 2 ? (rowH * 2f + dividerBand) : rowH;
        float totalH = MathF.Ceiling(padTop + rowsTotalH + padBottom);

        return new CardLayoutMetrics
        {
            TotalSize = new SizeF(totalW, totalH),
            GpuRow = gpuRow,
            CpuRow = cpuRow,
            ShowSparklinePanel = showSparklinePanel,
            PadLeft = padLeft,
            PadTop = padTop,
            RowHeight = rowH,
            DividerBand = dividerBand,
            DataAreaWidth = dataAreaW,
            SparkDividerGap = sparkDividerGap,
            SparkWidth = sparkWidth,
            ShortLabelSlotW = shortLabelSlotW,
            TempSlotW = tempSlotW,
            PctSlotW = pctSlotW,
            FanNumSlotW = fanNumSlotW,
            RpmUnitW = rpmUnitW,
            WattsSlotW = wattsSlotW,
            ClockSlotW = clockSlotW,
            GpuClockSlotW = gpuClockSlotW,
            MidDotW = midDotW,
            BarTotalW = barTotalW,
            BarSegW = barSegW,
            BarSegGap = barSegGap,
            BarSegH = barSegH,
            ItemGap = itemGap,
            BadgeW = badgeW,
            BadgeH = badgeH,
            MainLineH = mainLineH,
            UnitLineH = unitLineH,
            MainFontPx = mainFontPx,
            UnitFontPx = unitFontPx
        };
    }

    private static void PaintCardContent(
        Graphics g,
        StringFormat sf,
        OverlaySettings s,
        OverlayTelemetryInput data,
        ReadOnlySpan<float> cpuHistory,
        ReadOnlySpan<float> gpuHistory,
        bool isAntiCheatPaused,
        int height,
        float scale)
    {
        var m = MeasureCardLayout(g, sf, s, data, cpuHistory, gpuHistory, isAntiCheatPaused, scale);

        using var mainFont = new Font("Cascadia Mono", m.MainFontPx, FontStyle.Bold, GraphicsUnit.Pixel);
        using var unitFont = new Font("Cascadia Mono", m.UnitFontPx, FontStyle.Bold, GraphicsUnit.Pixel);
        using var shadowBrush = new SolidBrush(TextShadowColor);
        using var dividerPen = new Pen(DividerColor, 1f);

        bool drawShadow = ShouldDrawTextShadow(s.OpacityPercent);

        if (!m.GpuRow.Visible && !m.CpuRow.Visible)
        {
            float y = m.PadTop + Math.Max(0f, (m.RowHeight - m.MainLineH) / 2f);
            DrawText(g, "--", mainFont, LabelInkColor, shadowBrush, m.PadLeft, y, drawShadow, sf);
            return;
        }

        float dataLeft = m.PadLeft;
        float dataRight = dataLeft + m.DataAreaWidth;
        float sparkX = dataRight + m.SparkDividerGap * 2f + 1f;

        if (m.ShowSparklinePanel)
        {
            float vDivX = dataRight + m.SparkDividerGap + 0.5f;
            float vTop = Math.Max(3f, m.PadTop);
            float vBottom = Math.Max(vTop + 4f, height - m.PadTop - ShadowOverhangPx);
            g.DrawLine(dividerPen, vDivX, vTop, vDivX, vBottom);
        }

        float curY = m.PadTop;
        if (m.GpuRow.Visible)
        {
            PaintCardRow(g, sf, s, m, m.GpuRow, mainFont, unitFont, shadowBrush, drawShadow, dataLeft, dataRight, curY, scale);
            if (m.ShowSparklinePanel && m.GpuRow.GraphActive)
            {
                var plotRect = new RectangleF(sparkX, curY + 2f * scale, m.SparkWidth, Math.Max(6f, m.RowHeight - 4f * scale));
                Color sparkColor = ResolveAccentMetricColor(s.ColorMode, m.GpuRow.RawTempC);
                PaintSparkline(g, plotRect, gpuHistory, sparkColor, scale);
            }

            curY += m.RowHeight;
            if (m.CpuRow.Visible)
            {
                float hDivY = curY + m.DividerBand / 2f;
                g.DrawLine(dividerPen, dataLeft, hDivY, dataRight, hDivY);
                curY += m.DividerBand;
            }
        }

        if (m.CpuRow.Visible)
        {
            PaintCardRow(g, sf, s, m, m.CpuRow, mainFont, unitFont, shadowBrush, drawShadow, dataLeft, dataRight, curY, scale);
            if (m.ShowSparklinePanel && m.CpuRow.GraphActive)
            {
                var plotRect = new RectangleF(sparkX, curY + 2f * scale, m.SparkWidth, Math.Max(6f, m.RowHeight - 4f * scale));
                Color sparkColor = ResolveAccentMetricColor(s.ColorMode, m.CpuRow.RawTempC);
                PaintSparkline(g, plotRect, cpuHistory, sparkColor, scale);
            }
        }
    }

    private static void PaintCardRow(
        Graphics g,
        StringFormat sf,
        OverlaySettings s,
        in CardLayoutMetrics m,
        in CardRowModel row,
        Font mainFont,
        Font unitFont,
        SolidBrush shadowBrush,
        bool drawShadow,
        float dataLeft,
        float dataRight,
        float rowTop,
        float scale)
    {
        float x = dataLeft;
        bool hasPrev = false;
        float defaultGap = m.ItemGap;
        float mainY = rowTop + Math.Max(0f, (m.RowHeight - m.MainLineH) / 2f);
        float unitY = mainY + Math.Max(0f, (m.MainLineH - m.UnitLineH) * 0.72f);

        void AdvanceGap(float? customGap = null)
        {
            if (hasPrev)
                x += customGap ?? defaultGap;
            hasPrev = true;
        }

        if (row.Label != null)
        {
            AdvanceGap();
            float lw = row.UseShortLabelSlot
                ? m.ShortLabelSlotW
                : MeasureGlyphSize(g, row.Label, mainFont, sf).Width;
            DrawText(g, row.Label, mainFont, LabelInkColor, shadowBrush, x, mainY, drawShadow, sf);
            x += lw;
        }

        if (row.TempText != null)
        {
            AdvanceGap();
            float textW = MeasureGlyphSize(g, row.TempText, mainFont, sf).Width;
            float slotW = Math.Max(m.TempSlotW, textW);
            Color tempColor = ResolveTempTextColor(s.ColorMode, row.RawTempC);
            DrawText(g, row.TempText, mainFont, tempColor, shadowBrush, x + (slotW - textW), mainY, drawShadow, sf);
            x += slotW;
        }

        if (row.ShowLoadBar && row.LoadPct.HasValue)
        {
            AdvanceGap();
            float barY = rowTop + (m.RowHeight - m.BarSegH) / 2f;
            Color fillColor = ResolveAccentMetricColor(s.ColorMode, row.RawTempC);
            PaintSegmentedLoadBar(g, x, barY, m.BarSegW, m.BarSegGap, m.BarSegH, row.LoadPct.Value, fillColor);
            x += m.BarTotalW;
        }

        if (row.LoadPct.HasValue)
        {
            AdvanceGap(row.ShowLoadBar ? 5f * scale : m.ItemGap);
            string pctText = $"{row.LoadPct.Value}%";
            float textW = MeasureGlyphSize(g, pctText, mainFont, sf).Width;
            float slotW = Math.Max(m.PctSlotW, textW);
            DrawText(g, pctText, mainFont, ValueInkColor, shadowBrush, x + (slotW - textW), mainY, drawShadow, sf);
            x += slotW;
        }

        if (row.FanRpm.HasValue)
        {
            AdvanceGap();
            string numText = row.FanRpm.Value.ToString(CultureInfo.InvariantCulture);
            float numW = MeasureGlyphSize(g, numText, mainFont, sf).Width;
            float numSlotW = Math.Max(m.FanNumSlotW, numW);
            DrawText(g, numText, mainFont, ValueInkColor, shadowBrush, x + (numSlotW - numW), mainY, drawShadow, sf);
            x += numSlotW + 2f * scale;
            DrawText(g, "RPM", unitFont, LabelInkColor, shadowBrush, x, unitY, drawShadow, sf);
            x += m.RpmUnitW;
        }

        if (row.WattsText != null || row.ClockText != null)
        {
            AdvanceGap();
            if (row.WattsText != null)
            {
                float wW = MeasureGlyphSize(g, row.WattsText, mainFont, sf).Width;
                float slotW = Math.Max(m.WattsSlotW, wW);
                DrawText(g, row.WattsText, mainFont, ValueInkColor, shadowBrush, x + (slotW - wW), mainY, drawShadow, sf);
                x += slotW;
            }

            if (row.WattsText != null && row.ClockText != null)
            {
                DrawText(g, " \u00b7 ", mainFont, LabelInkColor, shadowBrush, x, mainY, drawShadow, sf);
                x += m.MidDotW;
            }

            if (row.ClockText != null)
            {
                float cW = MeasureGlyphSize(g, row.ClockText, mainFont, sf).Width;
                float baseSlotW = row.UseMhzClockSlot ? m.GpuClockSlotW : m.ClockSlotW;
                float slotW = Math.Max(baseSlotW, cW);
                DrawText(g, row.ClockText, mainFont, ValueInkColor, shadowBrush, x + (slotW - cW), mainY, drawShadow, sf);
                x += slotW;
            }
        }

        if (row.ShowDgpuD3Badge)
        {
            float badgeX = Math.Max(hasPrev ? x + m.ItemGap : dataLeft, dataRight - m.BadgeW);
            float badgeY = rowTop + (m.RowHeight - m.BadgeH) / 2f;
            var badgeRect = new RectangleF(badgeX, badgeY, m.BadgeW, m.BadgeH);
            float badgeRadius = Math.Max(1.5f, 3f * scale);

            using var badgePath = RoundedRect(badgeRect, badgeRadius);
            using var badgeBg = new SolidBrush(BadgeBgColor);
            using var badgePen = new Pen(BadgeBorderColor, 1f);
            g.FillPath(badgeBg, badgePath);
            g.DrawPath(badgePen, badgePath);

            float textW = MeasureGlyphSize(g, "dGPU D3", unitFont, sf).Width;
            float textX = badgeX + (m.BadgeW - textW) / 2f;
            float textY = badgeY + (m.BadgeH - m.UnitLineH) / 2f;
            DrawText(g, "dGPU D3", unitFont, LabelInkColor, shadowBrush, textX, textY, drawShadow: false, sf);
        }
    }

    private static void PaintSegmentedLoadBar(
        Graphics g,
        float x,
        float y,
        float segW,
        float segGap,
        float segH,
        int loadPct,
        Color fillColor)
    {
        int filled = (int)Math.Round(Math.Clamp(loadPct, 0, 100) / 10.0, MidpointRounding.AwayFromZero);
        using var filledBrush = new SolidBrush(fillColor);
        using var emptyBrush = new SolidBrush(EmptyBarColor);

        for (int i = 0; i < LoadBarSegmentCount; i++)
        {
            float sx = x + i * (segW + segGap);
            g.FillRectangle(i < filled ? filledBrush : emptyBrush, sx, y, segW, segH);
        }
    }

    private static void PaintSparkline(
        Graphics g,
        RectangleF plotRect,
        ReadOnlySpan<float> history,
        Color strokeColor,
        float scale)
    {
        float innerTop = plotRect.Top + 1.5f * scale;
        float innerBottom = plotRect.Bottom - 1.5f * scale;
        float innerHeight = Math.Max(2f, innerBottom - innerTop);

        using (var basePen = new Pen(SparklineBaselineColor, 1f))
            g.DrawLine(basePen, plotRect.Left, innerBottom, plotRect.Right, innerBottom);

        float maxVal = 0f;
        bool hasAny = false;
        for (int i = 0; i < history.Length; i++)
        {
            float v = history[i];
            if (float.IsFinite(v))
            {
                hasAny = true;
                if (v > maxVal) maxVal = v;
            }
        }

        if (!hasAny)
            return;

        float ceiling = Math.Max(maxVal * 1.15f, 15f);
        int totalSlots = Math.Max(SparklineBuffer.DefaultCapacity, history.Length);
        float stepX = plotRect.Width / Math.Max(1, totalSlots - 1);

        using var linePen = new Pen(strokeColor, Math.Max(1f, 1.5f * scale))
        {
            LineJoin = LineJoin.Round,
            StartCap = LineCap.Round,
            EndCap = LineCap.Round
        };
        using var fillBrush = new SolidBrush(Color.FromArgb(51, strokeColor.R, strokeColor.G, strokeColor.B));
        using var dotBrush = new SolidBrush(strokeColor);

        var run = new List<PointF>(history.Length);
        float dotDiameter = Math.Max(2.5f, 3f * scale);

        void FlushRun()
        {
            if (run.Count == 1)
            {
                var pt = run[0];
                float cx = Math.Clamp(pt.X, plotRect.Left + dotDiameter * 0.5f, plotRect.Right - dotDiameter * 0.5f);
                g.FillEllipse(dotBrush, cx - dotDiameter * 0.5f, pt.Y - dotDiameter * 0.5f, dotDiameter, dotDiameter);
            }
            else if (run.Count >= 2)
            {
                var poly = new PointF[run.Count + 2];
                poly[0] = new PointF(run[0].X, innerBottom);
                for (int k = 0; k < run.Count; k++)
                    poly[k + 1] = run[k];
                poly[run.Count + 1] = new PointF(run[^1].X, innerBottom);

                g.FillPolygon(fillBrush, poly);
                g.DrawLines(linePen, run.ToArray());
            }
            run.Clear();
        }

        for (int i = 0; i < history.Length; i++)
        {
            float v = history[i];
            if (!float.IsFinite(v))
            {
                FlushRun();
                continue;
            }

            float x = plotRect.Right - (history.Length - 1 - i) * stepX;
            float norm = Math.Clamp(v / ceiling, 0f, 1f);
            float y = innerBottom - norm * innerHeight;
            run.Add(new PointF(x, y));
        }

        FlushRun();
    }

    private static bool HasAnyFinitePoint(ReadOnlySpan<float> history)
    {
        for (int i = 0; i < history.Length; i++)
        {
            if (float.IsFinite(history[i]))
                return true;
        }
        return false;
    }

    private static Color ResolveAccentMetricColor(OverlayColorMode colorMode, int? rawTempC) => colorMode switch
    {
        OverlayColorMode.ThemeAccent => NTheme.BrandAccent,
        OverlayColorMode.Thermal => ResolveThermalColor(rawTempC is > 0 ? rawTempC.Value : null),
        OverlayColorMode.Monochrome => MonoBarColor,
        _ => ResolveThermalColor(rawTempC is > 0 ? rawTempC.Value : null)
    };

    private static Color ResolveTempTextColor(OverlayColorMode colorMode, int? rawTempC) =>
        colorMode == OverlayColorMode.Thermal && rawTempC is > 0
            ? ResolveThermalColor(rawTempC.Value)
            : ValueInkColor;

    private static void DrawText(
        Graphics g,
        string text,
        Font font,
        Color color,
        SolidBrush shadowBrush,
        float x,
        float y,
        bool drawShadow,
        StringFormat sf)
    {
        if (drawShadow)
            g.DrawString(text, font, shadowBrush, x + 1f, y + 1f, sf);

        using var brush = new SolidBrush(color);
        g.DrawString(text, font, brush, x, y, sf);
    }

    private static StringFormat CreateMeasureFormat()
    {
        var sf = (StringFormat)StringFormat.GenericTypographic.Clone();
        sf.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap;
        return sf;
    }

    private static SizeF MeasureGlyphSize(Graphics g, string text, Font font, StringFormat sf)
    {
        var sz = g.MeasureString(text, font, 2400, sf);
        return new SizeF(sz.Width, sz.Height);
    }

    private static string NormalizeCorner(string? corner) => corner switch
    {
        var c when string.Equals(c, "TopRight", StringComparison.OrdinalIgnoreCase) => "TopRight",
        var c when string.Equals(c, "BottomLeft", StringComparison.OrdinalIgnoreCase) => "BottomLeft",
        var c when string.Equals(c, "BottomRight", StringComparison.OrdinalIgnoreCase) => "BottomRight",
        _ => "TopLeft"
    };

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
        var d = Math.Max(0.5f, Math.Min(radius * 2f, Math.Min(bounds.Width, bounds.Height)));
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
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
        public ulong ToUInt64() => ((ulong)dwHighDateTime << 32) | dwLowDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO { public BITMAPINFOHEADER bmiHeader; public int bmiColors; }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FILETIME lpIdleTime, out FILETIME lpKernelTime, out FILETIME lpUserTime);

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
