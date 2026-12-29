using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using NHelper.Diagnostics;
using NHelper.Engine;
using NHelper.Enums;
using NHelper.Helpers;
using NHelper.Localization;
using NHelper.Managers;
using NHelper.Ui.Controls;

namespace NHelper.Ui;

/// <summary>
/// Compact, zero-scroll, hardware-adaptive bottom-right tray popup for Acer Nitro &amp; Predator laptops.
/// Dynamically adapts modes, GPU/MUX/Advanced Optimus, refresh rates, 4-Zone RGB vs Single-Color keyboard,
/// CoolBoost, DTS Audio, and Battery Calibration to whatever hardware the host laptop actually supports.
/// </summary>
public sealed class MainPopupForm : NForm
{
    private readonly NHelperEngine _engine;
    private readonly Action _openFansPower;
    private readonly Action _openExtra;
    private readonly Action<int>? _openExtraAtTab;
    private readonly Action _requestQuit;
    private readonly Func<bool> _hasOwnedChildFocused;
    private readonly Action? _onHidden;

    private bool _pinned;
    private bool _suppressUiEvents;
    private volatile bool _isVisible;
    private bool? _cachedStartupChecked;
    private bool _startupCheckInFlight;
    private bool _acerBannerDismissedForSession;
    private int _acerRunningCount;
    private string _acerRunningNames = "";
    private bool _acerCheckInFlight;
    private bool _acerCheckPending;
    private Task? _acerCheckTask;
    private readonly CancellationTokenSource _disposeCts = new();
    internal Func<AcerServiceManager.AcerServiceState>? AcerServicesStateReaderOverride { get; set; }
    private DateTime _suppressAutoHideUntilUtc = DateTime.MinValue;
    private readonly ToolTip _toolTip = new();
    private readonly System.Windows.Forms.Timer _fadeTimer = new() { Interval = 15 };
    private long _fadeStartTick;
    private bool _fadeArmed;
    internal const double FadeDurationMs = 165.0;
    internal bool BypassPreviewModeForFadeTests { get; set; }
    internal bool IsFadeTimerRunning => _fadeTimer.Enabled;
    internal bool IsFadeArmed => _fadeArmed;
    internal bool IsRgbQuickBrightnessRowVisibleForTest =>
        _lblRgbBrightness is { Visible: true } && _rgbBrightnessSteps.Any(b => b.Visible);
    internal IReadOnlyList<PowerProfile> ExposedPowerModeTilesForTest
    {
        get
        {
            var result = new List<PowerProfile>(_tblModes.ColumnCount);
            for (int i = 0; i < _tblModes.ColumnCount; i++)
            {
                var ctrl = _tblModes.GetControlFromPosition(i, 0);
                if (ctrl == null || !ctrl.Visible)
                    continue;
                if (ReferenceEquals(ctrl, _btnEco)) result.Add(PowerProfile.Eco);
                else if (ReferenceEquals(ctrl, _btnQuiet)) result.Add(PowerProfile.Quiet);
                else if (ReferenceEquals(ctrl, _btnBalanced)) result.Add(PowerProfile.Balanced);
                else if (ReferenceEquals(ctrl, _btnPerf)) result.Add(PowerProfile.Performance);
                else if (ReferenceEquals(ctrl, _btnTurbo)) result.Add(PowerProfile.Turbo);
            }
            return result;
        }
    }
    internal string HeaderSubtitleTextForTest => GetHeaderSubtitleText();
    internal bool IsWinLockButtonActiveForTest => _btnWinLock.Active;
    internal Task LastEngineActionTaskForTest { get; private set; } = Task.CompletedTask;
    internal void InvokeWinLockClickForTest() => OnWinLockButtonClicked();

    private IReadOnlyList<PowerProfile> _displayedModes = Array.Empty<PowerProfile>();
    private PopupLayoutState? _lastDynamicLayout;
    private int _lowRefreshHz = 60;
    private int _highRefreshHz = 165;
    private bool _hasMultiRefresh = true;

    private readonly record struct PopupLayoutState(
        bool ShowAcerBanner,
        bool ShowGpu,
        int GpuLayoutVariant,
        bool ShowScreen,
        bool HasMultiRefresh,
        bool ShowOverdrive,
        bool ShowDts,
        bool ShowCoolBoost,
        bool ShowBatteryLimit80,
        bool ShowCalibrate,
        bool ShowRgbPerZoneToggle,
        bool ShowRgbQuickSteps,
        bool ShowRgbZonesRow,
        int RgbZoneCount,
        bool ShowAutoOff,
        int LogicalWidth,
        int Pad);

    public DateTime LastHiddenUtc { get; private set; } = DateTime.MinValue;
    public DateTime LastDeactivatedHideUtc { get; private set; } = DateTime.MinValue;
    internal void MarkDeactivatedHideForTest(DateTime utc) => LastDeactivatedHideUtc = utc;

    public void HoldOpenBriefly(int milliseconds = 1500)
    {
        var target = DateTime.UtcNow.AddMilliseconds(milliseconds);
        if (target > _suppressAutoHideUntilUtc)
            _suppressAutoHideUntilUtc = target;
    }

    // Header
    private Panel _headerPanel = null!;
    private NTileButton _btnPin = null!;

    // Optional session-dismissible Acer services warning banner
    private Panel _bannerAcerServices = null!;
    private Label _lblAcerBanner = null!;
    private Label _btnDismissAcerBanner = null!;

    // Section 1: Performance Mode
    private Panel _secPerf = null!;
    private NSectionHeader _hdrPerf = null!;
    private TableLayoutPanel _tblModes = null!;
    private NTileButton _btnEco = null!;
    private NTileButton _btnQuiet = null!;
    private NTileButton _btnBalanced = null!;
    private NTileButton _btnPerf = null!;
    private NTileButton _btnTurbo = null!;
    private NTileButton _btnFansPower = null!;

    // Section 2: GPU Mode (auto-hidden on iGPU-only laptops)
    private Panel _secGpu = null!;
    private NSectionHeader _hdrGpu = null!;
    private TableLayoutPanel _tblGpu = null!;
    private NTileButton _btnGpuHybrid = null!;
    private NTileButton _btnGpuDiscrete = null!;
    private NTileButton _btnGpuOptimus = null!;
    private NTileButton _btnWhisper = null!;

    // Section 3: Screen (auto-adapts Hz & Overdrive)
    private Panel _secScreen = null!;
    private NSectionHeader _hdrScreen = null!;
    private TableLayoutPanel _tblScreen = null!;
    private NTileButton _btnScreenAuto = null!;
    private NTileButton _btnScreenLow = null!;
    private NTileButton _btnScreenHigh = null!;
    private NTileButton _btnOverdrive = null!;

    // Section 4: Keyboard, CoolBoost & Audio
    private Panel _secKbdAudio = null!;
    private NSectionHeader _hdrKbdAudio = null!;
    private Label _lblBacklight = null!;
    private int[] _kbdLevels = { 0, 25, 50, 75, 100 };
    private NTileButton[] _kbdSteps = Array.Empty<NTileButton>();
    private NTileButton _btnAutoOff = null!;
    private NComboBox? _cmbRgbEffect;
    private NTileButton? _btnRgbColor;
    private NTileButton? _btnRgbPerZone;
    private NTileButton? _btnRgbLevel;
    private Label? _lblRgbBrightness;
    private NTileButton[] _rgbBrightnessSteps = Array.Empty<NTileButton>();
    private Label? _lblRgbZones;
    private NTileButton[] _btnRgbZones = Array.Empty<NTileButton>();
    private Label? _lblRgbAutoOff;
    private Label _lblDts = null!;
    private NComboBox _cmbDts = null!;
    private NTileButton _btnCoolBoost = null!;

    // Section 5: Battery Care
    private Panel _secBattery = null!;
    private NSectionHeader _hdrBattery = null!;
    private Panel _batteryCard = null!;
    private Label _lblBatLimit = null!;
    private NToggle _tglBat80 = null!;
    private NTileButton _btnCalibrate = null!;

    // Bottom Status + Quick Strip + Footer
    private Panel _secFooter = null!;
    private Panel _divider = null!;
    private Label _lblStatus = null!;
    private NTileButton _btnOsd = null!;
    private NTileButton _btnWinLock = null!;
    private CheckBox _chkStartup = null!;
    private Label _lblVersion = null!;
    private NTileButton _btnExtra = null!;
    private NTileButton _btnQuit = null!;

    private static readonly int[] RgbQuickBrightnessLevels = { 0, 25, 50, 75, 100 };

    private static readonly KeyboardEffect[] RgbEffects =
    {
        KeyboardEffect.Static,
        KeyboardEffect.Breathing,
        KeyboardEffect.Wave,
        KeyboardEffect.Zoom,
        KeyboardEffect.Neon,
        KeyboardEffect.Shifting
    };

    public MainPopupForm(
        NHelperEngine engine,
        Action openFansPower,
        Action openExtra,
        Action requestQuit,
        Func<bool> hasOwnedChildFocused,
        Action? onHidden = null,
        Action<int>? openExtraAtTab = null)
    {
        _engine = engine;
        _openFansPower = openFansPower;
        _openExtra = openExtra;
        _openExtraAtTab = openExtraAtTab;
        _requestQuit = requestQuit;
        _hasOwnedChildFocused = hasOwnedChildFocused;
        _onHidden = onHidden;

        _pinned = SettingsManager.Get(NTheme.PinMainPopupKey, 0) == 1;
        ShowInTaskbar = false;
        Text = _engine.IsSimulationMode && !string.IsNullOrWhiteSpace(_engine.SimulationTag)
            ? $"{AppIdentity.ProductName} {_engine.SimulationTag}"
            : AppIdentity.ProductName;

        if (_engine.IsPreviewMode)
            ApplyAcerServiceList(_engine.PreviewAcerServices);

        BuildLayout();
        ApplyLocalization();
        ApplyTheme();
        RefreshFromEngine();

        _fadeTimer.Tick += OnFadeTimerTick;
        _engine.TelemetryUpdated += OnEngineTelemetryUpdated;
        _engine.StateChanged += OnEngineStateChanged;
        AppEvents.AppearanceChanged += OnAppearanceOrLangChanged;
        AppEvents.LanguageChanged += OnAppearanceOrLangChanged;
        AppEvents.AcerServicesChanged += OnAcerServicesChanged;
    }

    internal static int NextRgbBrightnessStep(int current) => current switch
    {
        < 25 => 25,
        < 50 => 50,
        < 75 => 75,
        < 100 => 100,
        _ => 0
    };

    internal static int NearestRgbQuickStep(int percent)
    {
        int clamped = Math.Clamp(percent, 0, 100);
        int best = RgbQuickBrightnessLevels[0];
        int bestDist = Math.Abs(clamped - best);
        for (int i = 1; i < RgbQuickBrightnessLevels.Length; i++)
        {
            int candidate = RgbQuickBrightnessLevels[i];
            int dist = Math.Abs(clamped - candidate);
            if (dist < bestDist)
            {
                bestDist = dist;
                best = candidate;
            }
        }
        return best;
    }

    public bool Pinned
    {
        get => _pinned;
        set
        {
            _pinned = value;
            SettingsManager.Save(NTheme.PinMainPopupKey, value ? 1 : 0);
            UpdatePinButton();
        }
    }

    public void PositionNearTray()
    {
        var screen = Screen.FromPoint(Cursor.Position);
        var wa = screen.WorkingArea;
        int margin = S(10);
        var target = new Point(
            Math.Max(wa.Left + margin, wa.Right - Width - margin),
            Math.Max(wa.Top + margin, wa.Bottom - Height - margin));
        if (Location != target)
            Location = target;
    }

    internal static int ComputeAnchoredTop(int currentTop, int prevHeight, int newHeight, Rectangle workingArea, int margin)
    {
        int deltaH = newHeight - prevHeight;
        int minTop = workingArea.Top + margin;
        int maxTop = Math.Max(minTop, workingArea.Bottom - newHeight - margin);
        return Math.Clamp(currentTop - deltaH, minTop, maxTop);
    }

    internal static double ComputeFadeOpacity(double elapsedMs, double durationMs)
    {
        if (durationMs <= 0.0) return 1.0;
        double t = Math.Clamp(elapsedMs / durationMs, 0.0, 1.0);
        return 1.0 - (1.0 - t) * (1.0 - t);
    }

    internal void PrepareForFadeInIfEnabled(bool? enabledOverride = null)
    {
        _fadeTimer.Stop();
        bool allowFade = !_engine.IsPreviewMode || BypassPreviewModeForFadeTests;
        bool settingEnabled = enabledOverride ?? (SettingsManager.Get(NTheme.PopupFadeInKey, 0) == 1);
        bool enabled = allowFade && settingEnabled;
        if (!enabled)
        {
            _fadeArmed = false;
            if (Opacity != 1.0) Opacity = 1.0;
            return;
        }

        _fadeArmed = true;
        Opacity = 0.0;
    }

    internal void CancelFadeInAndResetOpacity()
    {
        _fadeTimer.Stop();
        _fadeArmed = false;
        if (!IsDisposed && Opacity != 1.0)
            Opacity = 1.0;
    }

    private void OnFadeTimerTick(object? sender, EventArgs e)
    {
        bool allowFade = !_engine.IsPreviewMode || BypassPreviewModeForFadeTests;
        if (IsDisposed || !Visible || !_fadeArmed || !allowFade)
        {
            CancelFadeInAndResetOpacity();
            return;
        }

        double elapsedMs = (Stopwatch.GetTimestamp() - _fadeStartTick) * 1000.0 / Stopwatch.Frequency;
        Opacity = ComputeFadeOpacity(elapsedMs, FadeDurationMs);
        if (elapsedMs >= FadeDurationMs)
        {
            _fadeTimer.Stop();
            _fadeArmed = false;
            Opacity = 1.0;
        }
    }

    protected override void OnLoad(EventArgs e)
    {
        base.OnLoad(e);
        if (!_engine.IsPreviewMode)
            _ = RefreshAcerServicesStatusAsync();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        _isVisible = Visible;
        if (Visible)
        {
            LastDeactivatedHideUtc = DateTime.MinValue;
            bool allowFade = !_engine.IsPreviewMode || BypassPreviewModeForFadeTests;
            if (_fadeArmed && allowFade)
            {
                _fadeStartTick = Stopwatch.GetTimestamp();
                _fadeTimer.Start();
            }
        }
        else
        {
            CancelFadeInAndResetOpacity();
            if (!_engine.IsPreviewMode)
            {
                LastHiddenUtc = DateTime.UtcNow;
                _onHidden?.Invoke();
            }
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape)
        {
            CancelFadeInAndResetOpacity();
            Hide();
            e.Handled = true;
        }
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        bool autoHide = SettingsManager.Get(NTheme.AutoHidePopupKey, 1) == 1;
        if (!autoHide || _pinned || _engine.IsPreviewMode) return;
        if (DateTime.UtcNow < _suppressAutoHideUntilUtc) return;

        BeginInvoke(new Action(() =>
        {
            if (IsDisposed || !Visible || _pinned) return;
            if (DateTime.UtcNow < _suppressAutoHideUntilUtc) return;
            if (ContainsFocus || _hasOwnedChildFocused()) return;
            if (Bounds.Contains(Cursor.Position)) return;
            CancelFadeInAndResetOpacity();
            LastDeactivatedHideUtc = DateTime.UtcNow;
            Hide();
        }));
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing && !_engine.IsPreviewMode)
        {
            e.Cancel = true;
            CancelFadeInAndResetOpacity();
            Hide();
            return;
        }
        CancelFadeInAndResetOpacity();
        base.OnFormClosing(e);
    }

    private void BuildLayout()
    {
        int w = S(448);
        int pad = S(14);
        int cw = w - pad * 2;

        // --- Header Strip ---
        _headerPanel = new NBufferedPanel { Location = new Point(pad, S(10)), Size = new Size(cw, S(30)), BackColor = Color.Transparent };
        _headerPanel.Paint += OnPaintHeader;
        _btnPin = new NTileButton
        {
            Location = new Point(cw - S(30), S(1)),
            Size = new Size(S(28), S(28)),
            IconKind = _pinned ? NIconKind.PinFilled : NIconKind.Pin,
            TileLayout = NTileLayout.IconLeft,
            Text = "",
            CornerRadius = 7,
            Secondary = true,
            ActiveColor = Color.Empty
        };
        _btnPin.Click += (_, _) => Pinned = !Pinned;
        _headerPanel.Controls.Add(_btnPin);
        Controls.Add(_headerPanel);

        // --- Optional Session-Dismissible Acer Services Warning Banner ---
        _bannerAcerServices = new NBufferedPanel
        {
            Location = new Point(pad, S(46)),
            Size = new Size(cw, S(30)),
            BackColor = Color.Transparent,
            Cursor = Cursors.Hand,
            Visible = false
        };
        _bannerAcerServices.Paint += OnPaintAcerBanner;
        _bannerAcerServices.Click += (_, _) => OpenAcerServicesTab();

        _lblAcerBanner = new Label
        {
            Location = new Point(S(10), S(3)),
            Size = new Size(cw - S(40), S(24)),
            Font = Font,
            BackColor = Color.Transparent,
            TextAlign = ContentAlignment.MiddleLeft,
            AutoEllipsis = true,
            Cursor = Cursors.Hand
        };
        _lblAcerBanner.Click += (_, _) => OpenAcerServicesTab();

        _btnDismissAcerBanner = new Label
        {
            Location = new Point(cw - S(26), S(4)),
            Size = new Size(S(22), S(22)),
            Font = Font,
            Text = "×",
            TextAlign = ContentAlignment.MiddleCenter,
            BackColor = Color.Transparent,
            Cursor = Cursors.Hand
        };
        _btnDismissAcerBanner.Click += (_, _) =>
        {
            HoldOpenBriefly(800);
            _acerBannerDismissedForSession = true;
            RebuildDynamicSections();
            if (Visible)
                PositionNearTray();
        };

        _bannerAcerServices.Controls.Add(_lblAcerBanner);
        _bannerAcerServices.Controls.Add(_btnDismissAcerBanner);
        Controls.Add(_bannerAcerServices);

        // --- Section 1: Performance Mode ---
        _secPerf = MakeSectionPanel(pad, cw, S(94));
        _hdrPerf = new NSectionHeader { Location = new Point(0, 0), Size = new Size(cw, S(20)), IconKind = NIconKind.Performance };
        _secPerf.Controls.Add(_hdrPerf);

        _tblModes = new NBufferedTableLayoutPanel
        {
            Location = new Point(0, S(24)),
            Size = new Size(cw, S(64)),
            RowCount = 1,
            ColumnCount = 5,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        _tblModes.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        _btnEco = MakeModeTile(NIconKind.Eco, NTheme.EcoColor, () => _ = _engine.SetPowerModeAsync(PowerProfile.Eco));
        _btnQuiet = MakeModeTile(NIconKind.Quiet, NTheme.QuietColor, () => _ = _engine.SetPowerModeAsync(PowerProfile.Quiet));
        _btnBalanced = MakeModeTile(NIconKind.Balanced, NTheme.BalancedColor, () => _ = _engine.SetPowerModeAsync(PowerProfile.Balanced));
        _btnPerf = MakeModeTile(NIconKind.Performance, NTheme.PerformanceColor, () => _ = _engine.SetPowerModeAsync(PowerProfile.Performance));
        _btnTurbo = MakeModeTile(NIconKind.Turbo, NTheme.TurboColor, () => _ = _engine.SetPowerModeAsync(PowerProfile.Turbo));
        _btnFansPower = MakeModeTile(NIconKind.Fans, Color.Empty, () => _openFansPower());
        _btnFansPower.Secondary = true;

        _secPerf.Controls.Add(_tblModes);

        _btnCoolBoost = new NTileButton
        {
            Location = new Point(0, S(92)),
            Size = new Size(cw, S(28)),
            IconKind = NIconKind.Fans,
            TileLayout = NTileLayout.IconLeft,
            CornerRadius = 6,
            Secondary = true,
            ActiveColor = NTheme.InfoBlue,
            Visible = false
        };
        _btnCoolBoost.Click += (_, _) =>
        {
            HoldOpenBriefly(1200);
            _ = _engine.SetCoolBoostAsync(!_engine.CoolBoostEnabled);
        };
        _secPerf.Controls.Add(_btnCoolBoost);
        Controls.Add(_secPerf);

        // --- Section 2: GPU Mode ---
        _secGpu = MakeSectionPanel(pad, cw, S(84));
        _hdrGpu = new NSectionHeader { Location = new Point(0, 0), Size = new Size(cw, S(20)), IconKind = NIconKind.Gpu };
        _secGpu.Controls.Add(_hdrGpu);

        _tblGpu = new NBufferedTableLayoutPanel
        {
            Location = new Point(0, S(24)),
            Size = new Size(cw, S(54)),
            RowCount = 1,
            ColumnCount = 3,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        _tblGpu.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        _btnGpuHybrid = MakeTile(NIconKind.Eco, NTheme.InfoBlue, NTileLayout.IconTop, OnGpuHybridClick);
        _btnGpuDiscrete = MakeTile(NIconKind.Gpu, NTheme.HotRed, NTileLayout.IconTop, OnGpuDiscreteClick);
        _btnGpuOptimus = MakeTile(NIconKind.Spark, NTheme.InfoBlue, NTileLayout.IconTop, () => NvidiaTools.Open());
        _btnWhisper = MakeTile(NIconKind.Quiet, Color.Empty, NTileLayout.IconTop, () =>
        {
            bool target = !_engine.WhisperModeEnabled;
            RunEngineAction(() => _engine.SetWhisperMode(target));
        });

        _secGpu.Controls.Add(_tblGpu);
        Controls.Add(_secGpu);

        // --- Section 3: Laptop Screen ---
        var distinctRates = _engine.SupportedRefreshRates.Where(r => r > 0).Distinct().OrderBy(r => r).ToList();
        _lowRefreshHz = distinctRates.Count > 0 ? distinctRates[0] : 60;
        _highRefreshHz = distinctRates.Count > 1 ? distinctRates[^1] : _lowRefreshHz;
        _hasMultiRefresh = distinctRates.Count > 1 && _highRefreshHz > _lowRefreshHz;

        _secScreen = MakeSectionPanel(pad, cw, S(68));
        _hdrScreen = new NSectionHeader { Location = new Point(0, 0), Size = new Size(cw, S(20)), IconKind = NIconKind.Screen };
        _secScreen.Controls.Add(_hdrScreen);

        _tblScreen = new NBufferedTableLayoutPanel
        {
            Location = new Point(0, S(24)),
            Size = new Size(cw, S(38)),
            RowCount = 1,
            ColumnCount = 4,
            Margin = Padding.Empty,
            Padding = Padding.Empty
        };
        _tblScreen.RowStyles.Add(new RowStyle(SizeType.Percent, 100f));

        _btnScreenAuto = MakeTile(NIconKind.None, NTheme.InfoBlue, NTileLayout.TextOnly, () => _engine.SetRefreshAuto());
        _btnScreenLow = MakeTile(NIconKind.None, NTheme.EcoColor, NTileLayout.TextOnly, () => _engine.SetRefreshFixed(_lowRefreshHz));
        _btnScreenHigh = MakeTile(NIconKind.None, Color.Empty, NTileLayout.TextOnly, () => _engine.SetRefreshFixed(_highRefreshHz));
        _btnOverdrive = MakeTile(NIconKind.Spark, Color.Empty, NTileLayout.IconLeft, () =>
        {
            bool target = !_engine.LcdOverdriveEnabled;
            RunEngineAction(() => _engine.SetLcdOverdrive(target));
        });

        _secScreen.Controls.Add(_tblScreen);
        Controls.Add(_secScreen);

        // --- Section 4: Keyboard, CoolBoost & Audio ---
        _secKbdAudio = MakeSectionPanel(pad, cw, S(94));
        _hdrKbdAudio = new NSectionHeader { Location = new Point(0, 0), Size = new Size(cw, S(20)), IconKind = NIconKind.Keyboard };
        _secKbdAudio.Controls.Add(_hdrKbdAudio);

        int ky = S(25);
        _lblBacklight = new Label
        {
            Location = new Point(0, ky + S(5)),
            Size = new Size(S(78), S(20)),
            Font = TrackFont(new Font("Segoe UI", 8.5f, FontStyle.Regular, GraphicsUnit.Point)),
            BackColor = Color.Transparent
        };
        _secKbdAudio.Controls.Add(_lblBacklight);

        int bx = S(80);
        int availW = cw - bx;
        if (_engine.IsRgbKeyboard)
        {
            int gap = S(5);
            int effectW = S(128);
            int colorW = S(66);
            int perZoneW = S(74);
            int lvlW = Math.Max(S(50), availW - effectW - colorW - perZoneW - gap * 3);

            _cmbRgbEffect = new NComboBox { Location = new Point(bx, ky), Size = new Size(effectW, S(28)) };
            foreach (var eff in RgbEffects)
                _cmbRgbEffect.Items.Add(eff == KeyboardEffect.Shifting ? "Ripple" : eff.ToString());
            _cmbRgbEffect.SelectedIndexChanged += (_, _) =>
            {
                if (_suppressUiEvents || _cmbRgbEffect.SelectedIndex < 0) return;
                HoldOpenBriefly(1200);
                var effect = RgbEffects[_cmbRgbEffect.SelectedIndex];
                var color = _engine.CurrentRgbColor;
                int brightness = _engine.RgbBrightness;
                RunEngineAction(() => _engine.SetRgbKeyboard(effect, color, brightness, preservePerZone: true));
            };
            _secKbdAudio.Controls.Add(_cmbRgbEffect);

            _btnRgbColor = new NTileButton
            {
                Location = new Point(bx + effectW + gap, ky),
                Size = new Size(colorW, S(28)),
                TileLayout = NTileLayout.TextOnly,
                CornerRadius = 6,
                Active = true,
                ActiveColor = _engine.CurrentRgbColor
            };
            _btnRgbColor.Click += OnPickRgbColorClick;
            _secKbdAudio.Controls.Add(_btnRgbColor);

            _btnRgbPerZone = new NTileButton
            {
                Location = new Point(bx + effectW + gap + colorW + gap, ky),
                Size = new Size(perZoneW, S(28)),
                TileLayout = NTileLayout.TextOnly,
                CornerRadius = 6,
                Secondary = true,
                ActiveColor = Color.Empty
            };
            _btnRgbPerZone.Click += (_, _) =>
            {
                HoldOpenBriefly(1200);
                bool isPerZoneActive = _engine.RgbPerZoneMode &&
                    (_engine.CurrentRgbEffect == KeyboardEffect.Static || !_engine.RgbEffectsWritable);
                bool target = !isPerZoneActive;
                RunEngineAction(() => _engine.SetRgbPerZoneMode(target));
            };
            _secKbdAudio.Controls.Add(_btnRgbPerZone);

            _btnRgbLevel = new NTileButton
            {
                Location = new Point(bx + effectW + gap + colorW + gap + perZoneW + gap, ky),
                Size = new Size(lvlW, S(28)),
                TileLayout = NTileLayout.TextOnly,
                CornerRadius = 6,
                Secondary = true,
                ActiveColor = Color.Empty
            };
            _btnRgbLevel.Click += (_, _) =>
            {
                HoldOpenBriefly(1200);
                int next = NextRgbBrightnessStep(_engine.RgbBrightness);
                var effect = _engine.CurrentRgbEffect;
                var color = _engine.CurrentRgbColor;
                RunEngineAction(() => _engine.SetRgbKeyboard(effect, color, next, preservePerZone: true));
            };
            _secKbdAudio.Controls.Add(_btnRgbLevel);

            // Row A1b: 4-Zone WMI RGB quick brightness steps (0% / 25 / 50 / 75 / 100)
            _lblRgbBrightness = new Label
            {
                Location = new Point(0, ky + S(34) + S(5)),
                Size = new Size(S(78), S(20)),
                Font = _lblBacklight.Font,
                BackColor = Color.Transparent,
                Visible = false
            };
            _secKbdAudio.Controls.Add(_lblRgbBrightness);

            _rgbBrightnessSteps = new NTileButton[RgbQuickBrightnessLevels.Length];
            for (int i = 0; i < RgbQuickBrightnessLevels.Length; i++)
            {
                int lvl = RgbQuickBrightnessLevels[i];
                var btn = new NTileButton
                {
                    Location = new Point(bx, ky + S(34)),
                    Size = new Size(S(50), S(28)),
                    Text = lvl == 0 ? "0%" : $"{lvl}",
                    TileLayout = NTileLayout.TextOnly,
                    CornerRadius = 6,
                    ActiveColor = Color.Empty,
                    Visible = false,
                    Enabled = false
                };
                btn.Click += (_, _) =>
                {
                    HoldOpenBriefly(1200);
                    RunEngineAction(() => _engine.SetRgbBrightness(lvl));
                };
                _rgbBrightnessSteps[i] = btn;
                _secKbdAudio.Controls.Add(btn);
            }

            // Row A2: 4-Zone RGB color swatches (visible & enabled only in Static + 4-Zone mode)
            _lblRgbZones = new Label
            {
                Location = new Point(0, ky + S(34) + S(5)),
                Size = new Size(S(78), S(20)),
                Font = _lblBacklight.Font,
                BackColor = Color.Transparent,
                Visible = false
            };
            _secKbdAudio.Controls.Add(_lblRgbZones);

            _btnRgbZones = new NTileButton[AcerKeyboard.DefaultZoneCount];
            for (int i = 0; i < _btnRgbZones.Length; i++)
            {
                int zoneIndex = i;
                var zoneColor = i < _engine.CurrentRgbZoneColors.Length
                    ? _engine.CurrentRgbZoneColors[i]
                    : _engine.CurrentRgbColor;
                var btnZone = new NTileButton
                {
                    Location = new Point(bx, ky + S(34)),
                    Size = new Size(S(78), S(28)),
                    TileLayout = NTileLayout.TextOnly,
                    CornerRadius = 6,
                    Active = true,
                    ActiveColor = zoneColor,
                    Visible = false,
                    Enabled = false
                };
                btnZone.Click += (_, _) => OnPickRgbZoneColorClick(zoneIndex);
                _btnRgbZones[i] = btnZone;
                _secKbdAudio.Controls.Add(btnZone);
            }

            // Row A3: Unified 30s backlight auto-off toggle for supported RGB models
            _lblRgbAutoOff = new Label
            {
                Location = new Point(0, ky + S(34) + S(5)),
                Size = new Size(S(78), S(20)),
                Font = _lblBacklight.Font,
                BackColor = Color.Transparent,
                Visible = false
            };
            _secKbdAudio.Controls.Add(_lblRgbAutoOff);

            _btnAutoOff = new NTileButton
            {
                Location = new Point(bx, ky + S(34)),
                Size = new Size(availW, S(28)),
                TileLayout = NTileLayout.TextOnly,
                CornerRadius = 6,
                Secondary = true,
                ActiveColor = Color.Empty,
                Visible = false,
                Enabled = false
            };
            _btnAutoOff.Click += (_, _) =>
            {
                HoldOpenBriefly(1200);
                bool target = !_engine.KeyboardAutoOff;
                RunEngineAction(() => _engine.SetKeyboardAutoOff(target));
            };
            _secKbdAudio.Controls.Add(_btnAutoOff);
        }
        else
        {
            _kbdLevels = _engine.KeyboardBrightnessSteps.Count >= 2
                ? _engine.KeyboardBrightnessSteps.ToArray()
                : new[] { 0, 25, 50, 75, 100 };
            _kbdSteps = new NTileButton[_kbdLevels.Length];

            int autoW = S(86);
            int gap = S(4);
            int stepsTotalW = availW - autoW - S(6);
            int stepW = Math.Max(S(34), (stepsTotalW - gap * (_kbdLevels.Length - 1)) / _kbdLevels.Length);

            for (int i = 0; i < _kbdLevels.Length; i++)
            {
                int lvl = _kbdLevels[i];
                var btn = new NTileButton
                {
                    Location = new Point(bx + i * (stepW + gap), ky),
                    Size = new Size(stepW, S(28)),
                    Text = lvl == 0 ? "0%" : $"{lvl}",
                    TileLayout = NTileLayout.TextOnly,
                    CornerRadius = 6,
                    ActiveColor = Color.Empty
                };
                btn.Click += (_, _) =>
                {
                    HoldOpenBriefly(1200);
                    RunEngineAction(() => _engine.SetKeyboardBrightness(lvl));
                };
                _kbdSteps[i] = btn;
                _secKbdAudio.Controls.Add(btn);
            }

            int autoX = bx + _kbdLevels.Length * (stepW + gap) + S(2);
            _btnAutoOff = new NTileButton
            {
                Location = new Point(autoX, ky),
                Size = new Size(cw - autoX, S(28)),
                TileLayout = NTileLayout.TextOnly,
                CornerRadius = 6,
                Secondary = true,
                ActiveColor = Color.Empty
            };
            _btnAutoOff.Click += (_, _) =>
            {
                HoldOpenBriefly(1200);
                bool target = !_engine.KeyboardAutoOff;
                RunEngineAction(() => _engine.SetKeyboardAutoOff(target));
            };
            _secKbdAudio.Controls.Add(_btnAutoOff);
        }

        ky += S(34);

        // Row B: DTS Audio
        _lblDts = new Label
        {
            Location = new Point(0, ky + S(5)),
            Size = new Size(S(78), S(20)),
            Font = TrackFont(new Font("Segoe UI", 8.5f, FontStyle.Regular, GraphicsUnit.Point)),
            BackColor = Color.Transparent
        };
        _secKbdAudio.Controls.Add(_lblDts);

        _cmbDts = new NComboBox
        {
            Location = new Point(S(80), ky),
            Size = new Size(cw - S(80), S(28))
        };
        foreach (var preset in DtsTrueHarmony.Presets)
            _cmbDts.Items.Add(DtsTrueHarmony.LocalizedLabelFor(preset.Key));
        _cmbDts.SelectedIndexChanged += (_, _) =>
        {
            if (_suppressUiEvents || _cmbDts.SelectedIndex < 0 || _cmbDts.SelectedIndex >= DtsTrueHarmony.Presets.Length) return;
            HoldOpenBriefly(1500);
            _ = _engine.SetDtsPresetAsync(DtsTrueHarmony.Presets[_cmbDts.SelectedIndex].Key);
        };
        _secKbdAudio.Controls.Add(_cmbDts);
        Controls.Add(_secKbdAudio);

        // --- Section 5: Battery Care ---
        _secBattery = MakeSectionPanel(pad, cw, S(70));
        _hdrBattery = new NSectionHeader { Location = new Point(0, 0), Size = new Size(cw, S(20)), IconKind = NIconKind.Battery };
        _secBattery.Controls.Add(_hdrBattery);

        _batteryCard = new NBufferedPanel
        {
            Location = new Point(0, S(24)),
            Size = new Size(cw, S(42)),
            Tag = "card"
        };
        _batteryCard.Paint += OnPaintCardBorder;

        _lblBatLimit = new Label
        {
            Location = new Point(S(10), S(11)),
            Size = new Size(S(195), S(20)),
            Font = TrackFont(new Font("Segoe UI", 8.8f, FontStyle.Regular, GraphicsUnit.Point)),
            BackColor = Color.Transparent
        };
        _tglBat80 = new NToggle
        {
            Location = new Point(S(212), S(10)),
            Size = new Size(S(40), S(22))
        };
        _tglBat80.CheckedChanged += (_, _) =>
        {
            if (_suppressUiEvents) return;
            HoldOpenBriefly(1200);
            _ = _engine.SetBatteryLimit80Async(_tglBat80.Checked);
        };

        _btnCalibrate = new NTileButton
        {
            Location = new Point(cw - S(136), S(6)),
            Size = new Size(S(128), S(30)),
            IconKind = NIconKind.Refresh,
            TileLayout = NTileLayout.IconLeft,
            CornerRadius = 6,
            Secondary = true,
            ActiveColor = Color.Empty
        };
        _btnCalibrate.Click += OnCalibrateClick;

        _batteryCard.Controls.Add(_lblBatLimit);
        _batteryCard.Controls.Add(_tglBat80);
        _batteryCard.Controls.Add(_btnCalibrate);
        _secBattery.Controls.Add(_batteryCard);
        Controls.Add(_secBattery);

        // --- Section 6: Divider + Status + Footer ---
        _secFooter = MakeSectionPanel(pad, cw, S(86));
        _divider = new NBufferedPanel { Location = new Point(0, 0), Size = new Size(cw, 1) };
        _secFooter.Controls.Add(_divider);

        int fy = S(9);
        _lblStatus = new Label
        {
            Location = new Point(0, fy + S(5)),
            Size = new Size(cw - S(172), S(20)),
            Font = TrackFont(new Font("Segoe UI", 8.2f, FontStyle.Regular, GraphicsUnit.Point)),
            BackColor = Color.Transparent,
            AutoEllipsis = true,
            Cursor = Cursors.Hand
        };
        _lblStatus.Click += (_, _) => _openFansPower();
        _secFooter.Controls.Add(_lblStatus);

        _btnOsd = new NTileButton
        {
            Location = new Point(cw - S(166), fy),
            Size = new Size(S(72), S(28)),
            IconKind = NIconKind.Overlay,
            TileLayout = NTileLayout.IconLeft,
            CornerRadius = 6,
            Secondary = true,
            ActiveColor = Color.Empty
        };
        _btnOsd.Click += (_, _) => { HoldOpenBriefly(1200); _engine.SetOverlayEnabled(!_engine.OverlayEnabled); };

        _btnWinLock = new NTileButton
        {
            Location = new Point(cw - S(90), fy),
            Size = new Size(S(90), S(28)),
            IconKind = NIconKind.Lock,
            TileLayout = NTileLayout.IconLeft,
            CornerRadius = 6,
            Secondary = true,
            ActiveColor = Color.Empty
        };
        _btnWinLock.Click += (_, _) => OnWinLockButtonClicked();

        _secFooter.Controls.Add(_btnOsd);
        _secFooter.Controls.Add(_btnWinLock);
        fy += S(36);

        _chkStartup = new CheckBox
        {
            Location = new Point(0, fy + S(6)),
            Size = new Size(S(104), S(22)),
            Font = TrackFont(new Font("Segoe UI", 8.5f, FontStyle.Regular, GraphicsUnit.Point)),
            AutoSize = false
        };
        _chkStartup.CheckedChanged += OnStartupCheckedChanged;

        _lblVersion = new Label
        {
            Location = new Point(S(106), fy + S(8)),
            Size = new Size(S(56), S(18)),
            Font = TrackFont(new Font("Segoe UI", 7.8f, FontStyle.Underline, GraphicsUnit.Point)),
            Text = $"v{AppVersion.Display}",
            BackColor = Color.Transparent,
            Cursor = Cursors.Hand
        };
        _lblVersion.Click += (_, _) =>
        {
            HoldOpenBriefly(3000);
            _ = UpdateManager.CheckForUpdatesInteractiveAsync(this);
        };

        _btnExtra = new NTileButton
        {
            Location = new Point(cw - S(230), fy),
            Size = new Size(S(142), S(32)),
            IconKind = NIconKind.Settings,
            TileLayout = NTileLayout.IconLeft,
            CornerRadius = 7,
            Secondary = true,
            ActiveColor = Color.Empty
        };
        _btnExtra.Click += (_, _) => _openExtra();

        _btnQuit = new NTileButton
        {
            Location = new Point(cw - S(82), fy),
            Size = new Size(S(82), S(32)),
            IconKind = NIconKind.Power,
            TileLayout = NTileLayout.IconLeft,
            CornerRadius = 7,
            Secondary = true,
            ActiveColor = NTheme.HotRed
        };
        _btnQuit.Click += (_, _) => _requestQuit();

        _secFooter.Controls.Add(_chkStartup);
        _secFooter.Controls.Add(_lblVersion);
        _secFooter.Controls.Add(_btnExtra);
        _secFooter.Controls.Add(_btnQuit);
        Controls.Add(_secFooter);

        RebuildModeGrid(_engine.IsAcPower);
        RebuildDynamicSections();
    }

    private static Panel MakeSectionPanel(int x, int w, int h) => new NBufferedPanel
    {
        Location = new Point(x, 0),
        Size = new Size(w, h),
        BackColor = Color.Transparent
    };

    private NTileButton MakeModeTile(NIconKind icon, Color activeColor, Action onClick) =>
        MakeTile(icon, activeColor, NTileLayout.IconTop, onClick);

    private NTileButton MakeTile(NIconKind icon, Color activeColor, NTileLayout layout, Action onClick)
    {
        var btn = new NTileButton
        {
            Dock = DockStyle.Fill,
            Margin = new Padding(S(2), 0, S(2), 0),
            IconKind = icon,
            TileLayout = layout,
            ActiveColor = activeColor,
            CornerRadius = 8
        };
        btn.Click += (_, _) =>
        {
            HoldOpenBriefly(1500);
            onClick();
        };
        return btn;
    }

    internal static bool GridRowMatches(TableLayoutPanel tbl, IReadOnlyList<Control> desired)
    {
        if (tbl.Controls.Count != desired.Count) return false;
        if (tbl.ColumnCount != Math.Max(1, desired.Count)) return false;
        if (tbl.ColumnStyles.Count != desired.Count) return false;
        for (int i = 0; i < desired.Count; i++)
        {
            if (!ReferenceEquals(tbl.GetControlFromPosition(i, 0), desired[i]))
                return false;
        }
        return true;
    }

    internal static bool SetGridRow(TableLayoutPanel tbl, params Control[] controls)
    {
        if (GridRowMatches(tbl, controls))
            return false;

        tbl.SuspendLayout();
        try
        {
            tbl.Controls.Clear();
            tbl.ColumnStyles.Clear();
            tbl.ColumnCount = Math.Max(1, controls.Length);
            float pct = 100f / tbl.ColumnCount;
            for (int i = 0; i < controls.Length; i++)
            {
                tbl.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, pct));
                tbl.Controls.Add(controls[i], i, 0);
            }
        }
        finally
        {
            tbl.ResumeLayout(true);
        }
        return true;
    }

    private void RebuildModeGrid(bool isAc)
    {
        var allowed = _engine.GetAllowedModes(isAc);
        _displayedModes = allowed;

        var tiles = new List<NTileButton>(allowed.Count + 1);
        foreach (var m in allowed)
        {
            tiles.Add(m switch
            {
                PowerProfile.Eco => _btnEco,
                PowerProfile.Quiet => _btnQuiet,
                PowerProfile.Balanced => _btnBalanced,
                PowerProfile.Performance => _btnPerf,
                PowerProfile.Turbo => _btnTurbo,
                _ => _btnBalanced
            });
        }
        tiles.Add(_btnFansPower);
        SetGridRow(_tblModes, tiles.ToArray());
    }

    private void RebuildDynamicSections()
    {
        int w = S(448);
        int pad = S(14);
        int cw = w - pad * 2;

        bool showGpu = _engine.HasNvidiaGpu || _engine.GpuMuxSupported;
        int gpuVariant = !showGpu
            ? 0
            : _engine.GpuMuxSupported
                ? 1
                : _engine.IsAdvancedOptimus
                    ? 2
                    : 3;

        Control[] gpuTiles = !showGpu
            ? Array.Empty<Control>()
            : gpuVariant switch
            {
                1 => new Control[] { _btnGpuHybrid, _btnGpuDiscrete, _btnWhisper },
                2 => new Control[] { _btnGpuOptimus, _btnWhisper },
                _ => new Control[] { _btnWhisper }
            };

        bool showOverdrive = _engine.LcdOverdriveSupported;
        bool showScreen = _hasMultiRefresh || showOverdrive;
        Control[] screenTiles;
        if (!showScreen)
        {
            screenTiles = Array.Empty<Control>();
        }
        else
        {
            var tiles = new List<Control>(4);
            if (_hasMultiRefresh)
            {
                tiles.Add(_btnScreenAuto);
                tiles.Add(_btnScreenLow);
                tiles.Add(_btnScreenHigh);
            }
            if (showOverdrive)
                tiles.Add(_btnOverdrive);
            screenTiles = tiles.ToArray();
        }

        bool showAcerBanner = !_acerBannerDismissedForSession && _acerRunningCount > 0;
        bool showDts = _engine.DtsAvailable;
        bool showCb = _engine.CoolBoostSupported;
        bool showBatLimit80 = _engine.BatteryLimit80Supported;
        bool showCal = _engine.CalibrationSupported;
        bool showRgbPerZoneToggle = _engine.IsRgbKeyboard && _engine.RgbZoneCount >= 2;
        bool showRgbQuickSteps = _engine.IsRgbKeyboard && _engine.IsWmiRgbKeyboard && _engine.RgbEffectsWritable;
        bool showRgbZonesRow = showRgbPerZoneToggle &&
            _engine.RgbPerZoneMode &&
            (_engine.CurrentRgbEffect == KeyboardEffect.Static || !_engine.RgbEffectsWritable);
        int rgbZoneCount = _engine.IsRgbKeyboard ? Math.Clamp(_engine.RgbZoneCount, 1, AcerKeyboard.DefaultZoneCount) : 0;
        bool showAutoOff = _engine.IsKeyboardAutoOffAvailable;

        UpdateAcerBannerText(showAcerBanner);

        var next = new PopupLayoutState(
            ShowAcerBanner: showAcerBanner,
            ShowGpu: showGpu,
            GpuLayoutVariant: gpuVariant,
            ShowScreen: showScreen,
            HasMultiRefresh: _hasMultiRefresh,
            ShowOverdrive: showOverdrive,
            ShowDts: showDts,
            ShowCoolBoost: showCb,
            ShowBatteryLimit80: showBatLimit80,
            ShowCalibrate: showCal,
            ShowRgbPerZoneToggle: showRgbPerZoneToggle,
            ShowRgbQuickSteps: showRgbQuickSteps,
            ShowRgbZonesRow: showRgbZonesRow,
            RgbZoneCount: rgbZoneCount,
            ShowAutoOff: showAutoOff,
            LogicalWidth: w,
            Pad: pad);

        if (_lastDynamicLayout == next &&
            (!showGpu || GridRowMatches(_tblGpu, gpuTiles)) &&
            (!showScreen || GridRowMatches(_tblScreen, screenTiles)))
        {
            return;
        }

        SuspendLayout();
        try
        {
            // Performance section CoolBoost row
            _secPerf.SuspendLayout();
            try
            {
                _btnCoolBoost.Visible = showCb;
                if (showCb)
                {
                    var cbBounds = new Rectangle(0, S(92), cw, S(28));
                    if (_btnCoolBoost.Bounds != cbBounds) _btnCoolBoost.Bounds = cbBounds;
                    int perfH = S(124);
                    if (_secPerf.Height != perfH) _secPerf.Height = perfH;
                }
                else
                {
                    int perfH = S(94);
                    if (_secPerf.Height != perfH) _secPerf.Height = perfH;
                }
            }
            finally
            {
                _secPerf.ResumeLayout(true);
            }

            // GPU section visibility & tiles
            _secGpu.Visible = showGpu;
            if (showGpu)
                SetGridRow(_tblGpu, gpuTiles);

            // Screen section visibility & tiles
            _secScreen.Visible = showScreen;
            if (showScreen)
                SetGridRow(_tblScreen, screenTiles);

            // Keyboard & Audio dynamic rows (RGB / 4-Zone / Auto-Off / DTS Audio)
            _hdrKbdAudio.Title = showDts
                ? Loc.Get("NH_KeyboardAudioSection")
                : Loc.Get("NH_BacklightLabel");
            int ky = S(25);
            int bx = S(80);
            int availW = cw - bx;
            int rowY = ky + S(34);

            _secKbdAudio.SuspendLayout();
            try
            {
                if (_engine.IsRgbKeyboard)
                {
                    if (showRgbQuickSteps)
                    {
                        if (_btnRgbLevel != null) _btnRgbLevel.Visible = false;

                        if (showRgbPerZoneToggle)
                        {
                            int gap = S(5);
                            int effectW = S(162);
                            int colorW = S(86);
                            int perZoneW = Math.Max(S(74), availW - effectW - colorW - gap * 2);

                            var effBounds = new Rectangle(bx, ky, effectW, S(28));
                            if (_cmbRgbEffect != null && _cmbRgbEffect.Bounds != effBounds) _cmbRgbEffect.Bounds = effBounds;

                            var colBounds = new Rectangle(bx + effectW + gap, ky, colorW, S(28));
                            if (_btnRgbColor != null && _btnRgbColor.Bounds != colBounds) _btnRgbColor.Bounds = colBounds;

                            if (_btnRgbPerZone != null)
                            {
                                var pzBounds = new Rectangle(bx + effectW + gap + colorW + gap, ky, perZoneW, S(28));
                                if (_btnRgbPerZone.Bounds != pzBounds) _btnRgbPerZone.Bounds = pzBounds;
                                _btnRgbPerZone.Visible = true;
                                _btnRgbPerZone.Enabled = true;
                            }
                        }
                        else
                        {
                            int gap = S(5);
                            int effectW = S(210);
                            int colorW = Math.Max(S(96), availW - effectW - gap);

                            var effBounds = new Rectangle(bx, ky, effectW, S(28));
                            if (_cmbRgbEffect != null && _cmbRgbEffect.Bounds != effBounds) _cmbRgbEffect.Bounds = effBounds;

                            var colBounds = new Rectangle(bx + effectW + gap, ky, colorW, S(28));
                            if (_btnRgbColor != null && _btnRgbColor.Bounds != colBounds) _btnRgbColor.Bounds = colBounds;

                            if (_btnRgbPerZone != null)
                            {
                                _btnRgbPerZone.Visible = false;
                                _btnRgbPerZone.Enabled = false;
                            }
                        }

                        // Row A1b: 4-Zone WMI RGB quick brightness steps (0% / 25 / 50 / 75 / 100)
                        if (_lblRgbBrightness != null && _rgbBrightnessSteps.Length > 0)
                        {
                            var lblBrBounds = new Rectangle(0, rowY + S(5), S(78), S(20));
                            if (_lblRgbBrightness.Bounds != lblBrBounds) _lblRgbBrightness.Bounds = lblBrBounds;
                            _lblRgbBrightness.Visible = true;

                            int bGap = S(4);
                            int totalGap = bGap * (_rgbBrightnessSteps.Length - 1);
                            int bStepW = Math.Max(S(36), (availW - totalGap) / _rgbBrightnessSteps.Length);
                            for (int i = 0; i < _rgbBrightnessSteps.Length; i++)
                            {
                                int x = bx + i * (bStepW + bGap);
                                int bw = i == _rgbBrightnessSteps.Length - 1 ? Math.Max(bStepW, cw - x) : bStepW;
                                var sb = new Rectangle(x, rowY, bw, S(28));
                                if (_rgbBrightnessSteps[i].Bounds != sb) _rgbBrightnessSteps[i].Bounds = sb;
                                _rgbBrightnessSteps[i].Visible = true;
                                _rgbBrightnessSteps[i].Enabled = _engine.RgbEffectsWritable;
                            }
                            rowY += S(34);
                        }
                    }
                    else
                    {
                        if (_lblRgbBrightness != null) _lblRgbBrightness.Visible = false;
                        for (int i = 0; i < _rgbBrightnessSteps.Length; i++)
                        {
                            _rgbBrightnessSteps[i].Visible = false;
                            _rgbBrightnessSteps[i].Enabled = false;
                        }

                        if (showRgbPerZoneToggle)
                        {
                            int gap = S(5);
                            int effectW = S(128);
                            int colorW = S(66);
                            int perZoneW = S(74);
                            int lvlW = Math.Max(S(50), availW - effectW - colorW - perZoneW - gap * 3);

                            var effBounds = new Rectangle(bx, ky, effectW, S(28));
                            if (_cmbRgbEffect != null && _cmbRgbEffect.Bounds != effBounds) _cmbRgbEffect.Bounds = effBounds;

                            var colBounds = new Rectangle(bx + effectW + gap, ky, colorW, S(28));
                            if (_btnRgbColor != null && _btnRgbColor.Bounds != colBounds) _btnRgbColor.Bounds = colBounds;

                            if (_btnRgbPerZone != null)
                            {
                                var pzBounds = new Rectangle(bx + effectW + gap + colorW + gap, ky, perZoneW, S(28));
                                if (_btnRgbPerZone.Bounds != pzBounds) _btnRgbPerZone.Bounds = pzBounds;
                                _btnRgbPerZone.Visible = true;
                                _btnRgbPerZone.Enabled = true;
                            }

                            if (_btnRgbLevel != null)
                            {
                                var lvlBounds = new Rectangle(bx + effectW + gap + colorW + gap + perZoneW + gap, ky, lvlW, S(28));
                                if (_btnRgbLevel.Bounds != lvlBounds) _btnRgbLevel.Bounds = lvlBounds;
                                _btnRgbLevel.Visible = true;
                            }
                        }
                        else
                        {
                            int gap = S(6);
                            int effectW = S(162);
                            int colorW = S(86);
                            int lvlW = Math.Max(S(64), availW - effectW - colorW - gap * 2);

                            var effBounds = new Rectangle(bx, ky, effectW, S(28));
                            if (_cmbRgbEffect != null && _cmbRgbEffect.Bounds != effBounds) _cmbRgbEffect.Bounds = effBounds;

                            var colBounds = new Rectangle(bx + effectW + gap, ky, colorW, S(28));
                            if (_btnRgbColor != null && _btnRgbColor.Bounds != colBounds) _btnRgbColor.Bounds = colBounds;

                            if (_btnRgbPerZone != null)
                            {
                                _btnRgbPerZone.Visible = false;
                                _btnRgbPerZone.Enabled = false;
                            }

                            if (_btnRgbLevel != null)
                            {
                                var lvlBounds = new Rectangle(bx + effectW + gap + colorW + gap, ky, lvlW, S(28));
                                if (_btnRgbLevel.Bounds != lvlBounds) _btnRgbLevel.Bounds = lvlBounds;
                                _btnRgbLevel.Visible = true;
                            }
                        }
                    }

                    // Row A2: 4-zone swatches (ONLY when per-zone mode is ON and effect is Static / !RgbEffectsWritable)
                    if (showRgbZonesRow && _lblRgbZones != null && _btnRgbZones.Length > 0)
                    {
                        var lblZoneBounds = new Rectangle(0, rowY + S(5), S(78), S(20));
                        if (_lblRgbZones.Bounds != lblZoneBounds) _lblRgbZones.Bounds = lblZoneBounds;
                        _lblRgbZones.Visible = true;

                        int activeZones = Math.Clamp(rgbZoneCount, 1, _btnRgbZones.Length);
                        int zGap = S(6);
                        int zW = Math.Max(S(40), (availW - zGap * (activeZones - 1)) / activeZones);
                        for (int i = 0; i < _btnRgbZones.Length; i++)
                        {
                            var btn = _btnRgbZones[i];
                            if (i < activeZones)
                            {
                                int x = bx + i * (zW + zGap);
                                int bw = i == activeZones - 1 ? Math.Max(zW, cw - x) : zW;
                                var zb = new Rectangle(x, rowY, bw, S(28));
                                if (btn.Bounds != zb) btn.Bounds = zb;
                                btn.Visible = true;
                                btn.Enabled = true;
                            }
                            else
                            {
                                btn.Visible = false;
                                btn.Enabled = false;
                            }
                        }
                        rowY += S(34);
                    }
                    else
                    {
                        if (_lblRgbZones != null) _lblRgbZones.Visible = false;
                        for (int i = 0; i < _btnRgbZones.Length; i++)
                        {
                            _btnRgbZones[i].Visible = false;
                            _btnRgbZones[i].Enabled = false;
                        }
                    }

                    // Row A3: Unified 30s backlight auto-off toggle on supported RGB models
                    if (showAutoOff && _lblRgbAutoOff != null && _btnAutoOff != null)
                    {
                        var lblAoBounds = new Rectangle(0, rowY + S(5), S(78), S(20));
                        if (_lblRgbAutoOff.Bounds != lblAoBounds) _lblRgbAutoOff.Bounds = lblAoBounds;
                        _lblRgbAutoOff.Visible = true;

                        var aoBounds = new Rectangle(bx, rowY, availW, S(28));
                        if (_btnAutoOff.Bounds != aoBounds) _btnAutoOff.Bounds = aoBounds;
                        _btnAutoOff.Visible = true;
                        _btnAutoOff.Enabled = true;
                        rowY += S(34);
                    }
                    else
                    {
                        if (_lblRgbAutoOff != null) _lblRgbAutoOff.Visible = false;
                        if (_btnAutoOff != null)
                        {
                            _btnAutoOff.Visible = false;
                            _btnAutoOff.Enabled = false;
                        }
                    }
                }
                else
                {
                    // Single-color branch: keep exact original layout when Auto-Off is available;
                    // hide Auto-Off and expand brightness steps cleanly when unsupported or refused.
                    if (showAutoOff)
                    {
                        int autoW = S(86);
                        int gap = S(4);
                        int stepsTotalW = availW - autoW - S(6);
                        int stepW = Math.Max(S(34), (stepsTotalW - gap * (_kbdSteps.Length - 1)) / Math.Max(1, _kbdSteps.Length));

                        for (int i = 0; i < _kbdSteps.Length; i++)
                        {
                            var b = new Rectangle(bx + i * (stepW + gap), ky, stepW, S(28));
                            if (_kbdSteps[i].Bounds != b) _kbdSteps[i].Bounds = b;
                        }

                        int autoX = bx + _kbdSteps.Length * (stepW + gap) + S(2);
                        if (_btnAutoOff != null)
                        {
                            var autoBounds = new Rectangle(autoX, ky, cw - autoX, S(28));
                            if (_btnAutoOff.Bounds != autoBounds) _btnAutoOff.Bounds = autoBounds;
                            _btnAutoOff.Visible = true;
                            _btnAutoOff.Enabled = true;
                        }
                    }
                    else
                    {
                        if (_btnAutoOff != null)
                        {
                            _btnAutoOff.Visible = false;
                            _btnAutoOff.Enabled = false;
                        }

                        if (_kbdSteps.Length > 0)
                        {
                            int gap = S(4);
                            int totalGap = gap * (_kbdSteps.Length - 1);
                            int stepW = Math.Max(S(34), (availW - totalGap) / _kbdSteps.Length);
                            for (int i = 0; i < _kbdSteps.Length; i++)
                            {
                                int x = bx + i * (stepW + gap);
                                int bw = i == _kbdSteps.Length - 1 ? Math.Max(stepW, cw - x) : stepW;
                                var b = new Rectangle(x, ky, bw, S(28));
                                if (_kbdSteps[i].Bounds != b) _kbdSteps[i].Bounds = b;
                            }
                        }
                    }
                }

                _lblDts.Visible = showDts;
                _cmbDts.Visible = showDts;

                if (showDts)
                {
                    var lblDtsBounds = new Rectangle(0, rowY + S(5), S(78), S(20));
                    if (_lblDts.Bounds != lblDtsBounds) _lblDts.Bounds = lblDtsBounds;
                    var dtsBounds = new Rectangle(S(80), rowY, cw - S(80), S(28));
                    if (_cmbDts.Bounds != dtsBounds) _cmbDts.Bounds = dtsBounds;
                    rowY += S(34);
                }

                int kbdH = showDts ? rowY + S(1) : rowY - S(1);
                if (_secKbdAudio.Height != kbdH) _secKbdAudio.Height = kbdH;
            }
            finally
            {
                _secKbdAudio.ResumeLayout(true);
            }

            // Battery card visibility & layout (80% charge limit and calibration independently gated)
            bool showBatteryCard = showBatLimit80 || showCal;
            _secBattery.SuspendLayout();
            _batteryCard.SuspendLayout();
            try
            {
                _batteryCard.Visible = showBatteryCard;
                _lblBatLimit.Visible = showBatLimit80;
                _tglBat80.Visible = showBatLimit80;
                _tglBat80.Enabled = showBatLimit80;
                _btnCalibrate.Visible = showCal;
                _btnCalibrate.Enabled = showCal;

                if (showBatLimit80 && showCal)
                {
                    int lblW = S(195);
                    int tglL = S(212);
                    var calBounds = new Rectangle(cw - S(136), S(6), S(128), S(30));
                    if (_lblBatLimit.Width != lblW) _lblBatLimit.Width = lblW;
                    if (_tglBat80.Left != tglL) _tglBat80.Left = tglL;
                    if (_btnCalibrate.Bounds != calBounds) _btnCalibrate.Bounds = calBounds;
                }
                else if (showBatLimit80)
                {
                    int lblW = cw - S(70);
                    int tglL = cw - S(52);
                    if (_lblBatLimit.Width != lblW) _lblBatLimit.Width = lblW;
                    if (_tglBat80.Left != tglL) _tglBat80.Left = tglL;
                }
                else if (showCal)
                {
                    var calBounds = new Rectangle(S(8), S(6), cw - S(16), S(30));
                    if (_btnCalibrate.Bounds != calBounds) _btnCalibrate.Bounds = calBounds;
                }

                int batSecH = showBatteryCard ? S(70) : S(24);
                if (_secBattery.Height != batSecH) _secBattery.Height = batSecH;
            }
            finally
            {
                _batteryCard.ResumeLayout(true);
                _secBattery.ResumeLayout(true);
            }

            // Stack visible sections cleanly with zero gaps (use explicit booleans because Control.Visible is false before Form.Show())
            int y = S(46);
            _bannerAcerServices.Visible = showAcerBanner;
            if (showAcerBanner)
            {
                var bannerBounds = new Rectangle(pad, y, cw, S(30));
                if (_bannerAcerServices.Bounds != bannerBounds) _bannerAcerServices.Bounds = bannerBounds;
                var dismissBounds = new Rectangle(cw - S(26), S(4), S(22), S(22));
                if (_btnDismissAcerBanner.Bounds != dismissBounds) _btnDismissAcerBanner.Bounds = dismissBounds;
                var lblBounds = new Rectangle(S(10), S(3), cw - S(40), S(24));
                if (_lblAcerBanner.Bounds != lblBounds) _lblAcerBanner.Bounds = lblBounds;
                y += _bannerAcerServices.Height + S(6);
            }

            (Panel Panel, bool Show)[] sections =
            {
                (_secPerf, true),
                (_secGpu, showGpu),
                (_secScreen, showScreen),
                (_secKbdAudio, true),
                (_secBattery, true),
                (_secFooter, true)
            };
            foreach (var (sec, show) in sections)
            {
                if (!show) continue;
                var targetLoc = new Point(pad, y);
                if (sec.Location != targetLoc)
                    sec.Location = targetLoc;
                y += sec.Height + S(4);
            }

            var targetSize = new Size(w, y + S(4));
            if (ClientSize != targetSize)
            {
                int prevHeight = Height;
                int chromeW = Width - ClientSize.Width;
                int chromeH = Height - ClientSize.Height;
                int newWidth = targetSize.Width + chromeW;
                int newHeight = targetSize.Height + chromeH;

                if (Visible && !IsDisposed && newHeight != prevHeight && Location.X > -10000 && Location.Y > -10000)
                {
                    var wa = Screen.FromControl(this).WorkingArea;
                    int targetTop = ComputeAnchoredTop(Top, prevHeight, newHeight, wa, S(10));
                    SetBounds(Left, targetTop, newWidth, newHeight);
                }
                else
                {
                    ClientSize = targetSize;
                }
            }

            _lastDynamicLayout = next;
        }
        finally
        {
            ResumeLayout(true);
        }
    }

    private void OnPaintHeader(object? sender, PaintEventArgs e)
    {
        var g = e.Graphics;
        var p = NTheme.Current;
        float scale = DpiScale;

        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;

        float badgeSz = 24f * scale;
        var badgeRect = new RectangleF(0f, (_headerPanel.Height - badgeSz) / 2f, badgeSz, badgeSz);
        NLogoRenderer.DrawBadge(g, badgeRect, NTheme.BrandAccent);

        using var titleFont = new Font("Segoe UI", 10.5f, FontStyle.Bold, GraphicsUnit.Point);
        using var modelFont = new Font("Segoe UI", 8.8f, FontStyle.Regular, GraphicsUnit.Point);
        using var titleBrush = new SolidBrush(p.TextPrimary);
        using var modelBrush = new SolidBrush(p.TextSecondary);

        float x = badgeRect.Right + 8f * scale;
        var titleSz = g.MeasureString(AppIdentity.ProductName, titleFont);
        g.DrawString(AppIdentity.ProductName, titleFont, titleBrush, x, (_headerPanel.Height - titleSz.Height) / 2f);

        float modelX = x + titleSz.Width + 2f * scale;
        float maxModelW = Math.Max(40f, _btnPin.Left - modelX - 6f * scale);
        var modelRect = new RectangleF(modelX, 0f, maxModelW, _headerPanel.Height);
        using var sf = new StringFormat
        {
            Alignment = StringAlignment.Near,
            LineAlignment = StringAlignment.Center,
            Trimming = StringTrimming.EllipsisCharacter,
            FormatFlags = StringFormatFlags.NoWrap
        };
        var headerSubtitle = GetHeaderSubtitleText();
        g.DrawString(headerSubtitle, modelFont, modelBrush, modelRect, sf);
    }

    private string GetHeaderSubtitleText() =>
        _engine.IsSimulationMode && !string.IsNullOrWhiteSpace(_engine.SimulationTag)
            ? $"· {_engine.SimulationTag}"
            : $"· {_engine.ModelName}";

    private void OnPaintAcerBanner(object? sender, PaintEventArgs e)
    {
        if (sender is not Panel pnl) return;
        var p = NTheme.Current;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var bg = new SolidBrush(p.Surface);
        g.FillRectangle(bg, pnl.ClientRectangle);

        var bannerFill = NTheme.Blend(p.Card, p.Warning, p.IsDark ? 0.16f : 0.12f);
        var borderColor = NTheme.WithAlpha(p.Warning, p.IsDark ? 170 : 190);
        using var path = NTheme.CreateRoundedRect(new RectangleF(0.5f, 0.5f, pnl.Width - 1.5f, pnl.Height - 1.5f), 7f * DpiScale);
        using var fill = new SolidBrush(bannerFill);
        using var pen = new Pen(borderColor, 1f);
        g.FillPath(fill, path);
        g.DrawPath(pen, path);
    }

    private void OnPaintCardBorder(object? sender, PaintEventArgs e)
    {
        if (sender is not Panel pnl) return;
        var p = NTheme.Current;
        var g = e.Graphics;
        g.SmoothingMode = SmoothingMode.AntiAlias;
        using var bg = new SolidBrush(p.Surface);
        g.FillRectangle(bg, pnl.ClientRectangle);
        using var path = NTheme.CreateRoundedRect(new RectangleF(0.5f, 0.5f, pnl.Width - 1.5f, pnl.Height - 1.5f), 8f * DpiScale);
        using var fill = new SolidBrush(p.Card);
        using var pen = new Pen(p.BorderSubtle, 1f);
        g.FillPath(fill, path);
        g.DrawPath(pen, path);
    }

    public void ApplyLocalization()
    {
        _hdrPerf.Title = Loc.Get("NH_PerfSection");
        _btnEco.Text = Loc.Get("NH_ModeEco");
        _btnQuiet.Text = Loc.Get("NH_ModeQuiet");
        _btnBalanced.Text = Loc.Get("NH_ModeBalanced");
        _btnPerf.Text = Loc.Get("NH_ModePerformance");
        _btnTurbo.Text = Loc.Get("NH_ModeTurbo");
        _btnFansPower.Text = Loc.Get("NH_FansPowerBtn");
        _btnFansPower.SubText = Loc.Get("NH_FansPowerSub");

        _hdrGpu.Title = $"{Loc.Get("NH_GpuSection")} · {_engine.GpuName}";
        _btnGpuHybrid.Text = Loc.Get("NH_GpuHybrid");
        _btnGpuDiscrete.Text = Loc.Get("NH_GpuDiscrete");
        _btnGpuOptimus.Text = Loc.Get("NH_GpuAdvancedOptimus");
        _btnWhisper.Text = Loc.Get("NH_GpuWhisper");

        _btnScreenAuto.Text = Loc.Get("NH_ScreenAuto");
        _btnScreenLow.Text = $"{_lowRefreshHz} Hz";
        _btnScreenHigh.Text = $"{_highRefreshHz} Hz";
        _btnOverdrive.Text = Loc.Get("NH_ScreenOverdrive");

        _hdrKbdAudio.Title = _engine.DtsAvailable
            ? Loc.Get("NH_KeyboardAudioSection")
            : Loc.Get("NH_BacklightLabel");
        _lblBacklight.Text = Loc.Get("NH_BacklightLabel");
        if (_lblRgbAutoOff != null) _lblRgbAutoOff.Text = Loc.Get("NH_BacklightAutoOffLabel");
        if (_btnAutoOff != null)
        {
            _btnAutoOff.Text = _engine.IsRgbKeyboard
                ? Loc.Get("NH_BacklightAutoOffLong")
                : Loc.Get("NH_BacklightAutoOff");
        }
        if (_btnRgbColor != null) _btnRgbColor.Text = Loc.Get("NH_RgbColor");
        if (_btnRgbPerZone != null) _btnRgbPerZone.Text = Loc.Get("NH_RgbPerZone");
        if (_lblRgbBrightness != null) _lblRgbBrightness.Text = Loc.Get("NH_RgbBrightnessLabel");
        if (_lblRgbZones != null) _lblRgbZones.Text = Loc.Get("NH_RgbZonesLabel");
        if (_btnRgbZones.Length > 0)
        {
            string[] zoneKeys = { "NH_RgbZone1", "NH_RgbZone2", "NH_RgbZone3", "NH_RgbZone4" };
            for (int i = 0; i < _btnRgbZones.Length && i < zoneKeys.Length; i++)
                _btnRgbZones[i].Text = Loc.Get(zoneKeys[i]);
        }
        if (_cmbRgbEffect != null)
        {
            int prevRgbIdx = _cmbRgbEffect.SelectedIndex;
            bool prevSuppress = _suppressUiEvents;
            _suppressUiEvents = true;
            try
            {
                _cmbRgbEffect.Items.Clear();
                foreach (var eff in RgbEffects)
                {
                    string effKey = eff switch
                    {
                        KeyboardEffect.Static => "NH_RgbEffectStatic",
                        KeyboardEffect.Breathing => "NH_RgbEffectBreathing",
                        KeyboardEffect.Wave => "NH_RgbEffectWave",
                        KeyboardEffect.Zoom => "NH_RgbEffectZoom",
                        KeyboardEffect.Neon => "NH_RgbEffectNeon",
                        KeyboardEffect.Shifting => "NH_RgbEffectRipple",
                        _ => "NH_RgbEffectStatic"
                    };
                    _cmbRgbEffect.Items.Add(Loc.Get(effKey));
                }
                int engineIdx = Array.IndexOf(RgbEffects, _engine.CurrentRgbEffect);
                int targetIdx = prevRgbIdx >= 0 && prevRgbIdx < _cmbRgbEffect.Items.Count
                    ? prevRgbIdx
                    : (engineIdx >= 0 ? engineIdx : 0);
                if (_cmbRgbEffect.Items.Count > 0)
                    _cmbRgbEffect.SelectedIndex = targetIdx;
            }
            finally
            {
                _suppressUiEvents = prevSuppress;
            }
        }
        _lblDts.Text = Loc.Get("NH_AudioDtsLabel");
        {
            int prevDtsIdx = _cmbDts.SelectedIndex;
            bool prevSuppress = _suppressUiEvents;
            _suppressUiEvents = true;
            try
            {
                _cmbDts.Items.Clear();
                foreach (var preset in DtsTrueHarmony.Presets)
                    _cmbDts.Items.Add(DtsTrueHarmony.LocalizedLabelFor(preset.Key));
                if (prevDtsIdx >= 0 && prevDtsIdx < _cmbDts.Items.Count)
                    _cmbDts.SelectedIndex = prevDtsIdx;
            }
            finally
            {
                _suppressUiEvents = prevSuppress;
            }
        }
        _btnCoolBoost.Text = Loc.Get("NH_CoolBoost");

        _hdrBattery.Title = Loc.Get("NH_BatterySection");
        _lblBatLimit.Text = Loc.Get("NH_BatteryLimit80");

        _btnOsd.Text = Loc.Get("NH_BtnOsd");
        _btnWinLock.Text = Loc.Get("NH_BtnWinLock");
        _chkStartup.Text = Loc.Get("NH_RunOnStartup");
        _btnExtra.Text = Loc.Get("NH_BtnExtra");
        _btnQuit.Text = Loc.Get("NH_BtnQuit");

        if (_btnEco != null) _toolTip.SetToolTip(_btnEco, Loc.Get("NH_TipModeEco"));
        if (_btnQuiet != null) _toolTip.SetToolTip(_btnQuiet, Loc.Get("NH_TipModeQuiet"));
        if (_btnBalanced != null) _toolTip.SetToolTip(_btnBalanced, Loc.Get("NH_TipModeBalanced"));
        if (_btnPerf != null) _toolTip.SetToolTip(_btnPerf, Loc.Get("NH_TipModePerformance"));
        if (_btnTurbo != null) _toolTip.SetToolTip(_btnTurbo, Loc.Get("NH_TipModeTurbo"));
        _toolTip.SetToolTip(_btnPin, Loc.Get("NH_PinTooltip"));
        _toolTip.SetToolTip(_lblVersion, Loc.Get("NH_VersionCheckTooltip"));
        _toolTip.SetToolTip(_btnFansPower, Loc.Get("NH_TipFansPower"));
        _toolTip.SetToolTip(_btnCoolBoost, Loc.Get("Loc_CoolBoostTip"));
        _toolTip.SetToolTip(_btnGpuHybrid, Loc.Get("NH_TipGpuHybrid"));
        _toolTip.SetToolTip(_btnGpuDiscrete, Loc.Get("NH_TipGpuDiscrete"));
        _toolTip.SetToolTip(_btnGpuOptimus, Loc.Get("NH_TipGpuOptimus"));
        _toolTip.SetToolTip(_btnWhisper, Loc.Get("NH_TipGpuWhisper"));
        _toolTip.SetToolTip(_btnScreenAuto, Loc.Get("NH_TipScreenAuto"));
        _toolTip.SetToolTip(_btnOverdrive, Loc.Get("NH_TipScreenOverdrive"));
        if (_cmbRgbEffect != null) _toolTip.SetToolTip(_cmbRgbEffect, Loc.Get("NH_TipRgbEffect"));
        if (_btnRgbColor != null) _toolTip.SetToolTip(_btnRgbColor, Loc.Get("NH_TipRgbColor"));
        if (_btnRgbPerZone != null) _toolTip.SetToolTip(_btnRgbPerZone, Loc.Get("NH_TipRgbPerZone"));
        if (_btnRgbLevel != null) _toolTip.SetToolTip(_btnRgbLevel, Loc.Get("NH_TipRgbLevel"));
        for (int i = 0; i < _rgbBrightnessSteps.Length; i++)
            _toolTip.SetToolTip(_rgbBrightnessSteps[i], Loc.Get("NH_TipRgbLevel"));
        for (int i = 0; i < _btnRgbZones.Length; i++)
            _toolTip.SetToolTip(_btnRgbZones[i], string.Format(Loc.Get("NH_TipRgbZone"), i + 1));
        if (_btnAutoOff != null) _toolTip.SetToolTip(_btnAutoOff, Loc.Get("NH_TipKbdAutoOff"));
        _toolTip.SetToolTip(_cmbDts, Loc.Get("NH_TipDts"));
        _toolTip.SetToolTip(_tglBat80, Loc.Get("NH_TipBatLimit80"));
        _toolTip.SetToolTip(_btnCalibrate, Loc.Get("NH_TipBatCalibrate"));
        _toolTip.SetToolTip(_btnOsd, Loc.Get("NH_TipOsd"));
        _toolTip.SetToolTip(_btnWinLock, Loc.Get("NH_TipWinLock"));
        _toolTip.SetToolTip(_chkStartup, Loc.Get("NH_TipStartup"));
        _toolTip.SetToolTip(_btnExtra, Loc.Get("NH_TipExtra"));
        _toolTip.SetToolTip(_btnQuit, Loc.Get("NH_TipQuit"));
        _toolTip.SetToolTip(_bannerAcerServices, Loc.Get("NH_AcerBannerTip"));
        _toolTip.SetToolTip(_lblAcerBanner, Loc.Get("NH_AcerBannerTip"));
        _toolTip.SetToolTip(_btnDismissAcerBanner, Loc.Get("NH_AcerBannerDismissTip"));

        RefreshFromEngine();
    }

    public override void ApplyTheme()
    {
        base.ApplyTheme();
        var p = NTheme.Current;
        if (_headerPanel != null) _headerPanel.BackColor = p.Surface;
        if (_bannerAcerServices != null)
        {
            _bannerAcerServices.BackColor = p.Surface;
            var bannerFill = NTheme.Blend(p.Card, p.Warning, p.IsDark ? 0.16f : 0.12f);
            if (_lblAcerBanner != null)
                _lblAcerBanner.ForeColor = NTheme.EnsureContrast(p.Warning, bannerFill, 4.5);
            if (_btnDismissAcerBanner != null)
                _btnDismissAcerBanner.ForeColor = NTheme.EnsureContrast(p.TextSecondary, bannerFill, 4.5);
            _bannerAcerServices.Invalidate();
        }
        if (_secPerf != null) _secPerf.BackColor = p.Surface;
        if (_secGpu != null) _secGpu.BackColor = p.Surface;
        if (_secScreen != null) _secScreen.BackColor = p.Surface;
        if (_secKbdAudio != null) _secKbdAudio.BackColor = p.Surface;
        if (_secBattery != null) _secBattery.BackColor = p.Surface;
        if (_secFooter != null) _secFooter.BackColor = p.Surface;
        if (_divider != null) _divider.BackColor = p.Divider;
        if (_lblBacklight != null) _lblBacklight.ForeColor = p.TextSecondary;
        if (_lblRgbBrightness != null) _lblRgbBrightness.ForeColor = p.TextSecondary;
        if (_lblRgbZones != null) _lblRgbZones.ForeColor = p.TextSecondary;
        if (_lblRgbAutoOff != null) _lblRgbAutoOff.ForeColor = p.TextSecondary;
        if (_lblDts != null) _lblDts.ForeColor = p.TextSecondary;
        if (_lblBatLimit != null) _lblBatLimit.ForeColor = p.TextPrimary;
        if (_lblVersion != null) _lblVersion.ForeColor = p.TextMuted;
        if (_lblStatus != null) _lblStatus.ForeColor = p.TextSecondary;
        _headerPanel?.Invalidate();
        _batteryCard?.Invalidate();
    }

    private void UpdatePinButton()
    {
        if (_btnPin == null) return;
        _btnPin.Active = _pinned;
        _btnPin.IconKind = _pinned ? NIconKind.PinFilled : NIconKind.Pin;
    }

    public void RefreshFromEngine() => RefreshFromEngine(refreshStartup: false);

    public void RefreshFromEngine(bool refreshStartup)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action(() => RefreshFromEngine(refreshStartup))); } catch { }
            return;
        }

        _suppressUiEvents = true;
        try
        {
            UpdatePinButton();

            var allowedNow = _engine.GetAllowedModes(_engine.IsAcPower);
            if (!allowedNow.SequenceEqual(_displayedModes))
                RebuildModeGrid(_engine.IsAcPower);

            if (_engine.IsPreviewMode)
                ApplyAcerServiceList(_engine.PreviewAcerServices);
            if (refreshStartup)
                RefreshAsyncStateOnPopupShown();

            RebuildDynamicSections();

            var mode = _engine.CurrentProfile;
            _btnEco.Active = mode == PowerProfile.Eco;
            _btnQuiet.Active = mode == PowerProfile.Quiet;
            _btnBalanced.Active = mode == PowerProfile.Balanced;
            _btnPerf.Active = mode == PowerProfile.Performance;
            _btnTurbo.Active = mode == PowerProfile.Turbo;

            bool customPower = _engine.CurrentFanMode != AppFanMode.Auto ||
                               (_engine.IsAmdCpu && AmdRyzenSmuManager.HasSavedFor(mode, !_engine.IsAcPower)) ||
                               (_engine.IsIntelCpu && CpuPowerCap.SavedFor(mode) is { Pl1: > 0 } or { Pl2: > 0 });
            _btnFansPower.ShowDot = customPower;

            // GPU MUX / Advanced Optimus + Whisper
            _btnGpuHybrid.Enabled = _engine.GpuMuxSupported;
            _btnGpuDiscrete.Enabled = _engine.GpuMuxSupported;
            _btnGpuHybrid.Active = _engine.GpuMuxSupported && _engine.CurrentMuxMode == GpuMuxMode.Hybrid;
            _btnGpuDiscrete.Active = _engine.GpuMuxSupported && _engine.CurrentMuxMode == GpuMuxMode.Discrete;
            _btnGpuOptimus.Active = _engine.IsAdvancedOptimus;
            _btnWhisper.Active = _engine.WhisperModeEnabled;

            // Screen
            _hdrScreen.Title = $"{Loc.Get("NH_ScreenSection")} · {_engine.CurrentRefreshHz} Hz";
            _btnScreenAuto.Active = _engine.CurrentRefreshMode == RefreshMode.Auto;
            _btnScreenLow.Active = _engine.CurrentRefreshMode == RefreshMode.Fixed && _engine.CurrentRefreshHz <= _lowRefreshHz + 5;
            _btnScreenHigh.Active = _engine.CurrentRefreshMode == RefreshMode.Fixed && _engine.CurrentRefreshHz > _lowRefreshHz + 5;
            _btnOverdrive.Enabled = _engine.LcdOverdriveSupported;
            _btnOverdrive.Active = _engine.LcdOverdriveSupported && _engine.LcdOverdriveEnabled;

            // Keyboard (RGB vs Single-Color)
            if (_engine.IsRgbKeyboard)
            {
                if (_cmbRgbEffect != null)
                {
                    int idx = Array.IndexOf(RgbEffects, _engine.CurrentRgbEffect);
                    _cmbRgbEffect.SelectedIndex = idx >= 0 ? idx : 0;
                    _cmbRgbEffect.Enabled = _engine.RgbEffectsWritable;
                }
                bool isPerZoneActive = _engine.RgbZoneCount >= 2 &&
                    _engine.RgbPerZoneMode &&
                    (_engine.CurrentRgbEffect == KeyboardEffect.Static || !_engine.RgbEffectsWritable);

                if (_btnRgbColor != null)
                {
                    _btnRgbColor.ActiveColor = _engine.CurrentRgbColor;
                    _btnRgbColor.Active = !isPerZoneActive;
                }

                if (_btnRgbPerZone != null)
                {
                    _btnRgbPerZone.Active = isPerZoneActive;
                }
                if (_btnRgbLevel != null)
                {
                    _btnRgbLevel.Text = $"{_engine.RgbBrightness}%";
                    _btnRgbLevel.Active = _engine.RgbBrightness > 0;
                    _btnRgbLevel.Enabled = _engine.RgbEffectsWritable;
                }

                bool showRgbQuickSteps = _engine.IsWmiRgbKeyboard && _engine.RgbEffectsWritable;
                int activeRgbStep = NearestRgbQuickStep(_engine.RgbBrightness);
                for (int i = 0; i < _rgbBrightnessSteps.Length && i < RgbQuickBrightnessLevels.Length; i++)
                {
                    _rgbBrightnessSteps[i].Active = showRgbQuickSteps && activeRgbStep == RgbQuickBrightnessLevels[i];
                    _rgbBrightnessSteps[i].Enabled = showRgbQuickSteps;
                }

                for (int i = 0; i < _btnRgbZones.Length; i++)
                {
                    var btnZone = _btnRgbZones[i];
                    bool showZone = isPerZoneActive && i < _engine.RgbZoneCount;
                    btnZone.Visible = showZone;
                    btnZone.Enabled = showZone;
                    if (showZone)
                    {
                        btnZone.Active = true;
                        btnZone.ActiveColor = i < _engine.CurrentRgbZoneColors.Length
                            ? _engine.CurrentRgbZoneColors[i]
                            : _engine.CurrentRgbColor;
                    }
                }
                if (_lblRgbZones != null)
                    _lblRgbZones.Visible = isPerZoneActive;

                bool showRgbAutoOff = _engine.IsKeyboardAutoOffAvailable;
                if (_lblRgbAutoOff != null)
                    _lblRgbAutoOff.Visible = showRgbAutoOff;
                if (_btnAutoOff != null)
                {
                    _btnAutoOff.Visible = showRgbAutoOff;
                    _btnAutoOff.Enabled = showRgbAutoOff;
                    _btnAutoOff.Active = showRgbAutoOff && _engine.KeyboardAutoOff;
                }
            }
            else
            {
                for (int i = 0; i < _kbdLevels.Length && i < _kbdSteps.Length; i++)
                    _kbdSteps[i].Active = _engine.KeyboardBrightness == _kbdLevels[i];
                bool showSingleAutoOff = _engine.IsKeyboardAutoOffAvailable;
                if (_btnAutoOff != null)
                {
                    _btnAutoOff.Visible = showSingleAutoOff;
                    _btnAutoOff.Enabled = showSingleAutoOff;
                    _btnAutoOff.Active = showSingleAutoOff && _engine.KeyboardAutoOff;
                }
            }

            // CoolBoost + DTS
            _btnCoolBoost.Active = _engine.CoolBoostSupported && _engine.CoolBoostEnabled;
            _cmbDts.Enabled = _engine.DtsAvailable;
            int dtsIdx = Array.FindIndex(DtsTrueHarmony.Presets, p => string.Equals(p.Key, _engine.CurrentDtsPreset, StringComparison.OrdinalIgnoreCase));
            if (dtsIdx >= 0 && dtsIdx < _cmbDts.Items.Count)
                _cmbDts.SelectedIndex = dtsIdx;

            // Battery
            _tglBat80.Enabled = _engine.BatteryLimit80Supported;
            _tglBat80.Checked = _engine.BatteryLimit80Supported && _engine.BatteryLimit80Enabled;
            _btnCalibrate.Enabled = _engine.CalibrationSupported;
            _btnCalibrate.Active = _engine.CalibrationSupported && _engine.Telemetry.CalibrationRunning;
            _btnCalibrate.Text = _engine.Telemetry.CalibrationRunning
                ? Loc.Get("NH_BatteryStopCal")
                : Loc.Get("NH_BatteryCalibrate");

            // Quick Strip + Startup
            _btnOsd.Active = _engine.OverlayEnabled;
            _btnWinLock.Active = _engine.WinKeyLocked;
            if (_engine.IsPreviewMode)
            {
                _chkStartup.Checked = true;
            }
            else
            {
                if (_cachedStartupChecked.HasValue)
                    _chkStartup.Checked = _cachedStartupChecked.Value;
                if (!refreshStartup && !_cachedStartupChecked.HasValue)
                    RefreshStartupCheckedAsync();
            }

            UpdateTelemetryLabels(_engine.Telemetry);
        }
        finally
        {
            _suppressUiEvents = false;
        }
    }

    private void UpdateTelemetryLabels(NTelemetrySnapshot t)
    {
        var cpuStr = t.CpuTempC > 0 ? $"CPU: {t.CpuTempC}°C" : "CPU: --";
        if (t.CpuWatts is > 0.1) cpuStr += $" · {t.CpuWatts.Value:0}W";
        if (t.CpuRpm > 0) cpuStr += $" · {t.CpuRpm} RPM";
        _hdrPerf.RightText = cpuStr;

        if (_engine.HasNvidiaGpu || _engine.GpuMuxSupported)
        {
            string gpuStr;
            if (t.GpuSleepingD3)
            {
                gpuStr = t.GpuTempC > 0
                    ? $"GPU: {t.GpuTempC}°C · {Loc.Get("NH_GpuD3Sleep")}"
                    : $"GPU: {Loc.Get("NH_GpuD3Sleep")}";
            }
            else
            {
                gpuStr = t.GpuTempC > 0 ? $"GPU: {t.GpuTempC}°C" : "GPU: --";
                if (t.GpuWatts is > 0.5) gpuStr += $" · {t.GpuWatts.Value:0}W";
                if (t.GpuRpm > 0) gpuStr += $" · {t.GpuRpm} RPM";
            }
            _hdrGpu.RightText = gpuStr;
        }

        string batState = t.IsAcPower
            ? (t.IsCharging ? Loc.Get("NH_BatteryCharging") : Loc.Get("NH_BatteryPlugged"))
            : Loc.Get("NH_BatteryDischarging");
        string rateStr = t.BatteryRateW is > 0.2 ? $" ({t.BatteryRateW.Value.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)}W)" : "";
        string healthStr = _engine.BatteryHealth is { Percent: > 0 } bh
            ? (Loc.IsRussian ? $" · Зд. {bh.Percent}%" : $" · Health {bh.Percent}%")
            : "";
        _hdrBattery.RightText = $"{t.BatteryPct}% · {batState}{rateStr}{healthStr}";

        string pawnText = t.PawnState switch
        {
            PawnIoDriverState.Running => Loc.Get("NH_StatusPawnOk"),
            PawnIoDriverState.PausedForAntiCheat => Loc.Get("NH_StatusPawnPaused"),
            _ => Loc.Get("NH_StatusPawnOff")
        };
        string profText = !string.IsNullOrWhiteSpace(t.ActiveAppProfileName)
            ? string.Format(Loc.Get("NH_StatusProfileApp"), t.ActiveAppProfileName)
            : Loc.Get("NH_StatusProfileDefault");
        _lblStatus.Text = $"● {pawnText}  |  {profText}";
        _lblStatus.ForeColor = t.PawnState == PawnIoDriverState.PausedForAntiCheat
            ? NTheme.Current.Warning
            : NTheme.Current.TextSecondary;
    }

    private void OnPickRgbColorClick(object? sender, EventArgs e)
    {
        HoldOpenBriefly(30000);
        using var dlg = new ColorDialog
        {
            Color = _engine.CurrentRgbColor,
            FullOpen = true
        };
        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            var effect = _engine.CurrentRgbEffect;
            var color = dlg.Color;
            int brightness = Math.Max(_engine.RgbBrightness, 50);
            RunEngineAction(() => _engine.SetRgbKeyboard(effect, color, brightness, preservePerZone: false));
        }
    }

    private void OnPickRgbZoneColorClick(int zoneIndex)
    {
        if (zoneIndex < 0 || zoneIndex >= _engine.CurrentRgbZoneColors.Length) return;
        HoldOpenBriefly(30000);
        using var dlg = new ColorDialog
        {
            Color = _engine.CurrentRgbZoneColors[zoneIndex],
            FullOpen = true
        };
        if (dlg.ShowDialog(this) == DialogResult.OK)
        {
            var color = dlg.Color;
            int brightness = Math.Max(_engine.RgbBrightness, 50);
            RunEngineAction(() => _engine.SetRgbZoneColor(zoneIndex, color, brightness));
        }
    }

    internal void RefreshAsyncStateOnPopupShown()
    {
        if (IsDisposed)
            return;

        if (_engine.IsPreviewMode)
        {
            _engine.RefreshHardwareUiStateOnPopupOpen();
            return;
        }

        _ = RefreshAcerServicesStatusAsync();
        _engine.RefreshHardwareUiStateOnPopupOpen();
        RefreshStartupCheckedAsync();
    }

    private void OnWinLockButtonClicked()
    {
        HoldOpenBriefly(1200);
        bool target = !_engine.WinKeyLocked;
        RunEngineAction(
            () => _engine.SetWinKeyLock(target),
            onCompletedOnUi: RefreshWinLockButton);
    }

    private void RefreshWinLockButton()
    {
        if (IsDisposed) return;
        _btnWinLock.Active = _engine.WinKeyLocked;
    }

    private void RunEngineAction(Action action, Action? onCompletedOnUi = null)
    {
        if (_engine.IsPreviewMode)
        {
            action();
            if (onCompletedOnUi != null && !IsDisposed)
                onCompletedOnUi();
            LastEngineActionTaskForTest = Task.CompletedTask;
            return;
        }
        LastEngineActionTaskForTest = Task.Run(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                Logger.Warn("UI: background engine action failed.", ex);
            }
            finally
            {
                if (onCompletedOnUi != null && IsHandleCreated && !IsDisposed)
                {
                    try
                    {
                        BeginInvoke(new Action(() =>
                        {
                            if (!IsDisposed)
                                onCompletedOnUi();
                        }));
                    }
                    catch (ObjectDisposedException) { }
                    catch (InvalidOperationException) { }
                }
            }
        });
    }

    private async void RefreshStartupCheckedAsync()
    {
        try
        {
            if (_startupCheckInFlight || IsDisposed) return;
            _startupCheckInFlight = true;
            try
            {
                bool isEnabled = await Task.Run(StartupManager.CheckStartupTask);
                if (IsDisposed) return;
                _cachedStartupChecked = isEnabled;
                if (!_chkStartup.Enabled) return;

                bool prevSuppress = _suppressUiEvents;
                _suppressUiEvents = true;
                try { _chkStartup.Checked = isEnabled; }
                finally { _suppressUiEvents = prevSuppress; }
            }
            finally
            {
                _startupCheckInFlight = false;
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("UI: RefreshStartupCheckedAsync failed.", ex);
        }
    }

    private async void OnStartupCheckedChanged(object? sender, EventArgs e)
    {
        try
        {
            if (_suppressUiEvents || _engine.IsPreviewMode) return;
            bool target = _chkStartup.Checked;
            _chkStartup.Enabled = false;
            try
            {
                var exe = Environment.ProcessPath ?? Application.ExecutablePath;
                bool ok = await Task.Run(() => StartupManager.ToggleStartupTask(target, exe));
                if (IsDisposed) return;

                if (ok)
                {
                    _cachedStartupChecked = target;
                }
                else
                {
                    bool prevSuppress = _suppressUiEvents;
                    _suppressUiEvents = true;
                    try { _chkStartup.Checked = !target; }
                    finally { _suppressUiEvents = prevSuppress; }
                    _cachedStartupChecked = !target;
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("UI: OnStartupCheckedChanged failed.", ex);
                if (!IsDisposed)
                {
                    bool prevSuppress = _suppressUiEvents;
                    _suppressUiEvents = true;
                    try { _chkStartup.Checked = !target; }
                    finally { _suppressUiEvents = prevSuppress; }
                    _cachedStartupChecked = !target;
                }
            }
            finally
            {
                if (!IsDisposed)
                    _chkStartup.Enabled = true;
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("UI: OnStartupCheckedChanged failed.", ex);
        }
    }

    private async void OnGpuHybridClick()
    {
        try
        {
            if (_engine.CurrentMuxMode == GpuMuxMode.Hybrid) return;
            var res = await _engine.SetGpuMuxAsync(GpuMuxMode.Hybrid);
            if (IsDisposed) return;
            if (res.Ok)
                MessageBox.Show(Loc.Get("NH_MuxRebootPrompt"), AppIdentity.ProductName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            else
                MessageBox.Show(res.Message, AppIdentity.ProductName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch (Exception ex)
        {
            Logger.Warn("UI: OnGpuHybridClick failed.", ex);
        }
    }

    private async void OnGpuDiscreteClick()
    {
        try
        {
            if (_engine.CurrentMuxMode == GpuMuxMode.Discrete) return;
            var res = await _engine.SetGpuMuxAsync(GpuMuxMode.Discrete);
            if (IsDisposed) return;
            if (res.Ok)
                MessageBox.Show(Loc.Get("NH_MuxRebootPrompt"), AppIdentity.ProductName, MessageBoxButtons.OK, MessageBoxIcon.Information);
            else
                MessageBox.Show(res.Message, AppIdentity.ProductName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
        catch (Exception ex)
        {
            Logger.Warn("UI: OnGpuDiscreteClick failed.", ex);
        }
    }

    private async void OnCalibrateClick(object? sender, EventArgs e)
    {
        try
        {
            HoldOpenBriefly(2000);
            var (ok, msg) = await _engine.ToggleBatteryCalibrationAsync();
            if (IsDisposed) return;
            if (!ok && !string.IsNullOrWhiteSpace(msg))
                MessageBox.Show(msg, AppIdentity.ProductName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            if (_engine.IsPreviewMode)
                RefreshFromEngine();
        }
        catch (Exception ex)
        {
            Logger.Warn("UI: OnCalibrateClick failed.", ex);
        }
    }

    private void OnEngineTelemetryUpdated(NTelemetrySnapshot snapshot)
    {
        if (IsDisposed || !_isVisible) return;
        try
        {
            BeginInvoke(new Action(() =>
            {
                if (IsDisposed || !Visible) return;
                UpdateTelemetryLabels(snapshot);
            }));
        }
        catch { }
    }

    private void OnEngineStateChanged()
    {
        if (IsDisposed || !IsHandleCreated) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action(OnEngineStateChanged)); }
            catch (ObjectDisposedException) { }
            catch (InvalidOperationException) { }
            return;
        }
        if (IsDisposed) return;
        _btnWinLock.Active = _engine.WinKeyLocked;
        if (!Visible) return;
        HoldOpenBriefly(800);
        RefreshFromEngine();
    }

    private void OpenAcerServicesTab()
    {
        HoldOpenBriefly(1500);
        if (_openExtraAtTab != null)
            _openExtraAtTab(3);
        else
            _openExtra();
    }

    private void ApplyAcerServiceList(IReadOnlyList<AcerServiceManager.AcerServiceInfo> services)
    {
        var running = services.Where(s => s.NeedsStop).ToList();
        _acerRunningCount = running.Count;
        _acerRunningNames = running.Count > 0
            ? string.Join(", ", running.Select(s => s.Name))
            : "";
    }

    private void UpdateAcerBannerText(bool showAcerBanner)
    {
        if (!showAcerBanner) return;
        string arg = string.IsNullOrEmpty(_acerRunningNames) ? _acerRunningCount.ToString() : _acerRunningNames;
        string text = string.Format(Loc.Get("NH_AcerBannerText"), arg);
        if (!string.Equals(_lblAcerBanner.Text, text, StringComparison.Ordinal))
            _lblAcerBanner.Text = text;
    }

    internal Task RefreshAcerServicesStatusAsync()
    {
        if (IsDisposed || Disposing || (_engine.IsPreviewMode && AcerServicesStateReaderOverride == null))
            return Task.CompletedTask;

        if (InvokeRequired)
        {
            if (!IsHandleCreated)
                return Task.CompletedTask;

            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (IsDisposed || Disposing)
                    {
                        tcs.TrySetResult();
                        return;
                    }

                    var inner = RefreshAcerServicesStatusAsync();
                    inner.ContinueWith(
                        t =>
                        {
                            if (t.IsFaulted)
                                tcs.TrySetException(t.Exception!.InnerExceptions);
                            else if (t.IsCanceled)
                                tcs.TrySetCanceled();
                            else
                                tcs.TrySetResult();
                        },
                        CancellationToken.None,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default);
                }));
            }
            catch (ObjectDisposedException)
            {
                tcs.TrySetResult();
            }
            catch (InvalidOperationException)
            {
                tcs.TrySetResult();
            }

            return tcs.Task;
        }

        if (_acerCheckInFlight)
        {
            _acerCheckPending = true;
            return _acerCheckTask ?? Task.CompletedTask;
        }

        _acerCheckInFlight = true;
        var task = RunAcerServicesCheckLoopAsync();
        if (_acerCheckInFlight)
            _acerCheckTask = task;
        return task;
    }

    private async Task RunAcerServicesCheckLoopAsync()
    {
        try
        {
            if (IsDisposed || Disposing)
                return;

            var ct = _disposeCts.Token;
            do
            {
                _acerCheckPending = false;
                if (ct.IsCancellationRequested || IsDisposed || Disposing || !IsHandleCreated)
                    break;

                var reader = AcerServicesStateReaderOverride ?? AcerServiceManager.GetState;
                var state = await Task.Run(reader, ct);
                if (ct.IsCancellationRequested || IsDisposed || Disposing || !IsHandleCreated)
                    break;

                ApplyAcerServiceList(state.Services);
                RebuildDynamicSections();
                if (Visible && Location.X > -10000 && Location.Y > -10000)
                    PositionNearTray();
            }
            while (_acerCheckPending && !ct.IsCancellationRequested && !IsDisposed && !Disposing && IsHandleCreated);
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            Logger.Warn("UI: RefreshAcerServicesStatusAsync failed.", ex);
        }
        finally
        {
            _acerCheckInFlight = false;
            _acerCheckPending = false;
            _acerCheckTask = null;
        }
    }

    private void OnAcerServicesChanged()
    {
        if (IsDisposed || (_engine.IsPreviewMode && AcerServicesStateReaderOverride == null) || !IsHandleCreated)
            return;
        _ = RefreshAcerServicesStatusAsync();
    }

    private void OnAppearanceOrLangChanged()
    {
        if (IsDisposed) return;
        try
        {
            BeginInvoke(new Action(() =>
            {
                if (IsDisposed) return;
                ApplyLocalization();
                ApplyTheme();
            }));
        }
        catch { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            CancelFadeInAndResetOpacity();
            _fadeTimer.Tick -= OnFadeTimerTick;
            _fadeTimer.Dispose();

            try { _disposeCts.Cancel(); } catch { }
            _disposeCts.Dispose();

            _engine.TelemetryUpdated -= OnEngineTelemetryUpdated;
            _engine.StateChanged -= OnEngineStateChanged;
            AppEvents.AppearanceChanged -= OnAppearanceOrLangChanged;
            AppEvents.LanguageChanged -= OnAppearanceOrLangChanged;
            AppEvents.AcerServicesChanged -= OnAcerServicesChanged;
            _toolTip.Dispose();

            NTileButton?[] dynamicTiles =
            {
                _btnEco, _btnQuiet, _btnBalanced, _btnPerf, _btnTurbo, _btnFansPower,
                _btnGpuHybrid, _btnGpuDiscrete, _btnGpuOptimus, _btnWhisper,
                _btnScreenAuto, _btnScreenLow, _btnScreenHigh, _btnOverdrive
            };
            foreach (var tile in dynamicTiles)
            {
                if (tile is { Parent: null, IsDisposed: false })
                    tile.Dispose();
            }
        }
        base.Dispose(disposing);
    }
}
