using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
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
/// Left-docked companion window to MainPopupForm.
/// Left column: CPU (AMD Ryzen SMU or Intel PL1/PL2 Power Cap + EPP + Boost),
/// GPU (dynamic NVIDIA OC/Temp/Clock/Whisper), PawnIO + Safety.
/// Right column: Always-visible interactive CPU &amp; GPU fan curve editors with live sensor indicators.
/// </summary>
public sealed class FansPowerForm : NForm
{
    private readonly NHelperEngine _engine;
    private readonly CpuPowerActions _powerActions;
    private readonly ToolTip _toolTip = new();
    private bool _suppressUi;
    private volatile bool _isVisible;
    private int _activeLeftTab;
    private int _intelCapLoadVersion;
    private int _winPowerLoadVersion;
    private bool? _lastWinPowerAc;
    private IReadOnlyList<CpuPowerManager.BoostModeOption>? _lastBoostOptions;
    private bool _intelCapWritable;
    private bool _applyingCpu;
    private bool _eppDirty;
    private bool _boostDirty;
    private bool _winOverlayWarnVisible;
    private bool? _overlayWarningCaptureOverride;
    private PowerProfile? _lastIntelLoadedProfile;
    private Font? _labelRegularFont;
    private Font? _labelBoldFont;
    private Font? _cpuTelemetryFont;
    private PowerProfile _editingProfile;
    private int _cpuAfterBoostY;
    private int _rightColX;
    private int _rightColW;
    private int _fanRowY;

    internal sealed record IntOptionItem(int Value, string Label, bool IsDynamic = false)
    {
        public override string ToString() => Label;
    }

    internal sealed record CpuPowerActions(
        Func<CpuPowerManager.EppSnapshot> GetEppSnapshot,
        Func<CpuPowerManager.BoostModeSnapshot> GetBoostModeSnapshot,
        Func<int, Task<CpuPowerManager.EppApplyResult>> ApplyEppAsync,
        Func<int, Task<CpuPowerManager.BoostApplyResult>> ApplyBoostModeAsync,
        Func<PowerProfile, bool, AmdSmuLimits, string, Task<AmdSmuApplyResult>> ApplyAmdSmuAsync,
        Func<PowerProfile, int, int, Task<CpuPowerCap.Result>> ApplyIntelCapAsync,
        bool SkipPreviewPowerShortCircuit = false,
        Func<bool, int, Task<CpuPowerManager.EppApplyResult>>? ApplyEppForSourceAsync = null,
        Func<bool, int, Task<CpuPowerManager.BoostApplyResult>>? ApplyBoostModeForSourceAsync = null,
        Func<bool, bool>? IsBestPerformanceAcOverlayActive = null);

    private static IReadOnlyList<IntOptionItem> BuildStandardEppOptions() => new IntOptionItem[]
    {
        new(0, FormatEppOptionLabel(0)),
        new(33, FormatEppOptionLabel(33)),
        new(50, FormatEppOptionLabel(50)),
        new(80, FormatEppOptionLabel(80))
    };

    private static IReadOnlyList<IntOptionItem> BuildStandardBoostOptions() => new IntOptionItem[]
    {
        new(0, FormatBoostOptionLabel(0)),
        new(1, FormatBoostOptionLabel(1)),
        new(2, FormatBoostOptionLabel(2)),
        new(4, FormatBoostOptionLabel(4))
    };

    // Left Column
    private NTabStrip _leftTabs = null!;
    private Panel _pnlCpu = null!;
    private Panel _pnlGpu = null!;
    private Panel _pnlPawn = null!;

    // CPU Tab — Shared
    private Label _lblCpuExtTelemetry = null!;
    private Label? _lblCpuContext;
    private Label _lblEppTitle = null!;
    private NComboBox _cmbEpp = null!;
    private Label _lblBoostTitle = null!;
    private NComboBox _cmbBoost = null!;
    private Label _lblWinOverlayWarn = null!;
    private NTileButton _btnApplyCpu = null!;
    private NTileButton? _btnResetCpu;
    private Label _lblCpuFeedback = null!;

    // CPU Tab — AMD SMU
    private Label? _lblSmuPresets;
    private readonly NTileButton?[] _smuPresetBtns = new NTileButton?[5];
    private readonly string[] _smuPresetKeys = { "Cool", "Quiet", "Balanced", "Performance", "Max" };
    private Label? _lblStapmTitle, _lblStapmVal;
    private NSlider? _sldStapm;
    private Label? _lblSlowTitle, _lblSlowVal;
    private NSlider? _sldSlow;
    private Label? _lblFastTitle, _lblFastVal;
    private NSlider? _sldFast;
    private Label? _lblCpuTempTitle, _lblCpuTempVal;
    private NSlider? _sldCpuTemp;
    private CheckBox? _chkSmuAuto;

    // CPU Tab — Intel PL1/PL2 Power Cap
    private Label? _lblIntelHeader;
    private Label? _lblPl1Title, _lblPl1Val;
    private NSlider? _sldPl1;
    private Label? _lblPl2Title, _lblPl2Val;
    private NSlider? _sldPl2;
    private Label? _lblIntelHint;

    // CPU Tab — Generic Fallback
    private Label? _lblCpuStockNotice;

    // GPU Tab Controls
    private Label _lblGpuLiveCard = null!;
    private Label? _lblNoGpuNotice;
    private Label? _lblCoreOcTitle, _lblCoreOcVal;
    private NSlider? _sldCoreOc;
    private Label? _lblMemOcTitle, _lblMemOcVal;
    private NSlider? _sldMemOc;
    private Label? _lblGpuTempTitle, _lblGpuTempVal;
    private NSlider? _sldGpuTemp;
    private Label? _lblGpuCapTitle, _lblGpuCapVal;
    private NSlider? _sldGpuCap;
    private Label? _lblGpuWhisper;
    private NToggle? _tglGpuWhisper;
    private NTileButton? _btnApplyGpu;
    private NTileButton? _btnResetGpu;
    private Label? _lblGpuFeedback;

    // PawnIO Tab Controls
    private NSectionHeader _hdrPawnDriver = null!;
    private Label _lblPawnStatus = null!;
    private NTileButton _btnPawnStart = null!;
    private NTileButton _btnPawnStop = null!;
    private NTileButton _btnPawnDownload = null!;
    private Label _lblAutoAc = null!;
    private NToggle _tglAutoAc = null!;
    private Label _lblAntiThrottle = null!;
    private NToggle _tglAntiThrottle = null!;
    private Label _lblAtTempTitle = null!, _lblAtTempVal = null!;
    private NSlider _sldAtTemp = null!;
    private Label _lblFanRamp = null!;
    private NComboBox _cmbFanRamp = null!;

    // Right Column (Fan Curves)
    private Panel _vertDivider = null!;
    private NSectionHeader _hdrCurves = null!;
    private NComboBox _cmbCurveProfile = null!;
    private NTileButton _btnFanAuto = null!;
    private NTileButton _btnFanMax = null!;
    private NTileButton _btnFanCustom = null!;
    private NTileButton _btnCoolBoost = null!;
    private Label _lblFansLockedHint = null!;
    private NFanCurveCanvas _cpuCanvas = null!;
    private NFanCurveCanvas _gpuCanvas = null!;
    private NTileButton _btnResetCurves = null!;
    private NTileButton _btnApplyCurves = null!;

    private PowerProfile[] _profileItems =
    {
        PowerProfile.Balanced,
        PowerProfile.Performance,
        PowerProfile.Turbo
    };

    public FansPowerForm(NHelperEngine engine)
        : this(engine, null)
    {
    }

    internal FansPowerForm(NHelperEngine engine, CpuPowerActions? powerActions)
    {
        _engine = engine;
        _powerActions = powerActions ?? CreateDefaultPowerActions(engine);
        _editingProfile = engine.CurrentProfile;
        ShowInTaskbar = false;
        Text = FormatWindowTitle();

        // Build supported profile list from host laptop capabilities (excluding fan-locked modes)
        var allModes = new List<PowerProfile>();
        foreach (var m in _engine.GetAllowedModes(true).Concat(_engine.GetAllowedModes(false)))
        {
            if (!allModes.Contains(m)) allModes.Add(m);
        }
        var editableModes = allModes.Where(m => !AcerWmiManager.FansLockedForMode(m)).ToArray();
        _profileItems = editableModes.Length > 0 ? editableModes : new[] { PowerProfile.Balanced };
        if (!_profileItems.Contains(_editingProfile))
            _editingProfile = _profileItems[0];

        BuildLayout();
        ApplyLocalization();
        ApplyTheme();
        LoadStateFromEngine();

        _engine.TelemetryUpdated += OnTelemetryUpdated;
        _engine.StateChanged += OnStateChanged;
        AppEvents.AppearanceChanged += OnAppearanceOrLangChanged;
        AppEvents.LanguageChanged += OnAppearanceOrLangChanged;
    }

    public void SelectTab(int index) => _leftTabs.SelectedIndex = Math.Clamp(index, 0, 2);

    public void PositionLeftOf(Form anchor)
    {
        var wa = Screen.FromControl(anchor).WorkingArea;
        int gap = S(8);
        int x = anchor.Left - Width - gap;
        if (x < wa.Left + S(8)) x = wa.Left + S(8);
        int y = Math.Clamp(anchor.Bottom - Height, wa.Top + S(8), Math.Max(wa.Top + S(8), wa.Bottom - Height - S(8)));
        var target = new Point(x, y);
        if (Location != target)
            Location = target;
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        _isVisible = Visible;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape)
        {
            Close();
            e.Handled = true;
        }
    }

    private void BuildLayout()
    {
        int w = S(780);
        int h = S(670);
        int pad = S(14);
        int leftW = S(316);
        int divX = pad + leftW + S(12);
        int rightX = divX + S(13);
        int rightW = w - rightX - pad;

        ClientSize = new Size(w, h);

        // --- Left Tab Strip ---
        _leftTabs = new NTabStrip
        {
            Location = new Point(pad, pad),
            Size = new Size(leftW, S(32))
        };
        _leftTabs.SelectedIndexChanged += (_, _) => SwitchLeftTab(_leftTabs.SelectedIndex);
        Controls.Add(_leftTabs);

        var leftBounds = new Rectangle(pad, pad + S(42), leftW, h - pad * 2 - S(42));
        _pnlCpu = new NBufferedPanel { Bounds = leftBounds, BackColor = Color.Transparent };
        _pnlGpu = new NBufferedPanel { Bounds = leftBounds, BackColor = Color.Transparent, Visible = false };
        _pnlPawn = new NBufferedPanel { Bounds = leftBounds, BackColor = Color.Transparent, Visible = false };
        Controls.Add(_pnlCpu);
        Controls.Add(_pnlGpu);
        Controls.Add(_pnlPawn);

        BuildCpuTab(leftW);
        BuildGpuTab(leftW);
        BuildPawnTab(leftW);

        // --- Vertical Divider ---
        _vertDivider = new NBufferedPanel { Location = new Point(divX, pad), Size = new Size(1, h - pad * 2) };
        Controls.Add(_vertDivider);

        // --- Right Column: Fan Curves ---
        _rightColX = rightX;
        _rightColW = rightW;
        int ry = pad;
        _hdrCurves = new NSectionHeader
        {
            Location = new Point(rightX, ry + S(3)),
            Size = new Size(rightW - S(124), S(24)),
            IconKind = NIconKind.Fans
        };
        _cmbCurveProfile = new NComboBox
        {
            Location = new Point(rightX + rightW - S(118), ry),
            Size = new Size(S(118), S(28))
        };
        _cmbCurveProfile.SelectedIndexChanged += (_, _) =>
        {
            if (_suppressUi || _cmbCurveProfile.SelectedIndex < 0 || _cmbCurveProfile.SelectedIndex >= _profileItems.Length) return;
            _editingProfile = _profileItems[_cmbCurveProfile.SelectedIndex];
            LoadCurvesFor(_editingProfile);
        };
        Controls.Add(_hdrCurves);
        Controls.Add(_cmbCurveProfile);
        ry += S(36);
        _fanRowY = ry;

        int gap = S(4);
        _btnFanAuto = new NTileButton
        {
            TileLayout = NTileLayout.TextOnly,
            ActiveColor = NTheme.InfoBlue,
            CornerRadius = 7
        };
        _btnFanAuto.Click += (_, _) => _ = _engine.SetFanModeAsync(AppFanMode.Auto);

        _btnFanMax = new NTileButton
        {
            TileLayout = NTileLayout.TextOnly,
            ActiveColor = NTheme.HotRed,
            CornerRadius = 7
        };
        _btnFanMax.Click += (_, _) => _ = _engine.SetFanModeAsync(AppFanMode.Max);

        _btnFanCustom = new NTileButton
        {
            TileLayout = NTileLayout.TextOnly,
            ActiveColor = Color.Empty,
            CornerRadius = 7
        };
        _btnFanCustom.Click += (_, _) => _ = _engine.SetFanModeAsync(AppFanMode.Custom);

        _btnCoolBoost = new NTileButton
        {
            TileLayout = NTileLayout.TextOnly,
            ActiveColor = NTheme.InfoBlue,
            CornerRadius = 7,
            Visible = _engine.CoolBoostSupported
        };
        _btnCoolBoost.Click += (_, _) => _ = _engine.SetCoolBoostAsync(!_engine.CoolBoostEnabled);

        if (_engine.CoolBoostSupported)
        {
            int w4 = (rightW - gap * 3) / 4;
            _btnFanAuto.Bounds = new Rectangle(rightX, ry, w4, S(32));
            _btnFanMax.Bounds = new Rectangle(rightX + w4 + gap, ry, w4, S(32));
            _btnFanCustom.Bounds = new Rectangle(rightX + (w4 + gap) * 2, ry, w4, S(32));
            int cbX = rightX + (w4 + gap) * 3;
            _btnCoolBoost.Bounds = new Rectangle(cbX, ry, rightX + rightW - cbX, S(32));
        }
        else
        {
            int btnW = (rightW - S(8)) / 3;
            _btnFanAuto.Bounds = new Rectangle(rightX, ry, btnW, S(32));
            _btnFanMax.Bounds = new Rectangle(rightX + btnW + gap, ry, btnW, S(32));
            _btnFanCustom.Bounds = new Rectangle(rightX + (btnW + gap) * 2, ry, rightW - (btnW + gap) * 2, S(32));
        }

        Controls.Add(_btnFanAuto);
        Controls.Add(_btnFanMax);
        Controls.Add(_btnFanCustom);
        Controls.Add(_btnCoolBoost);

        _lblFansLockedHint = MakeLabel(rightX, ry + S(36), rightW, S(20));
        _lblFansLockedHint.AutoEllipsis = true;
        _lblFansLockedHint.TextAlign = ContentAlignment.MiddleLeft;
        _lblFansLockedHint.Visible = false;
        Controls.Add(_lblFansLockedHint);

        ry += S(42);

        int canvasH = S(254);
        _cpuCanvas = new NFanCurveCanvas
        {
            Location = new Point(rightX, ry),
            Size = new Size(rightW, canvasH),
            LineColor = NTheme.InfoBlue
        };
        Controls.Add(_cpuCanvas);
        ry += canvasH + S(10);

        _gpuCanvas = new NFanCurveCanvas
        {
            Location = new Point(rightX, ry),
            Size = new Size(rightW, canvasH),
            LineColor = Color.Empty
        };
        Controls.Add(_gpuCanvas);
        ry += canvasH + S(12);

        _btnResetCurves = new NTileButton
        {
            Location = new Point(rightX, ry),
            Size = new Size(S(110), S(32)),
            TileLayout = NTileLayout.TextOnly,
            Secondary = true,
            CornerRadius = 7
        };
        _btnResetCurves.Click += (_, _) =>
        {
            _cpuCanvas.SetPoints(FanCurveHelper.GetDefaultCpuCurve(_editingProfile));
            _gpuCanvas.SetPoints(FanCurveHelper.GetDefaultGpuCurve(_editingProfile));
        };

        _btnApplyCurves = new NTileButton
        {
            Location = new Point(rightX + rightW - S(170), ry),
            Size = new Size(S(170), S(32)),
            TileLayout = NTileLayout.TextOnly,
            AccentFilled = true,
            ActiveColor = Color.Empty,
            CornerRadius = 7
        };
        _btnApplyCurves.Click += async (_, _) =>
        {
            try
            {
                await _engine.SaveAndApplyCurvesAsync(_editingProfile, _cpuCanvas.Points, _gpuCanvas.Points, activateCustom: true);
            }
            catch (Exception ex)
            {
                Logger.Warn("UI: SaveAndApplyCurvesAsync failed.", ex);
            }
        };

        Controls.Add(_btnResetCurves);
        Controls.Add(_btnApplyCurves);
    }

    private void BuildCpuTab(int w)
    {
        int y = 0;
        _lblCpuExtTelemetry = new Label
        {
            Location = new Point(0, y),
            Size = new Size(w, S(28)),
            Font = _cpuTelemetryFont ??= TrackFont(new Font("Segoe UI", 7.9f, FontStyle.Bold, GraphicsUnit.Point)),
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(S(8), 0, S(6), 0),
            Tag = "card"
        };
        _pnlCpu.Controls.Add(_lblCpuExtTelemetry);
        y += S(34);

        if (_engine.IsAmdCpu)
        {
            _lblSmuPresets = MakeLabel(0, y, w, S(18), bold: true);
            _pnlCpu.Controls.Add(_lblSmuPresets);
            y += S(22);

            int gap = S(3);
            int totalGap = gap * 4;
            int basePw = (w - totalGap) / 5;
            int rem = w - totalGap - basePw * 5;
            int btnX = 0;
            for (int i = 0; i < 5; i++)
            {
                int pw = basePw + (i < rem ? 1 : 0);
                string key = _smuPresetKeys[i];
                var btn = new NTileButton
                {
                    Location = new Point(btnX, y),
                    Size = new Size(pw, S(36)),
                    TileLayout = NTileLayout.TextOnly,
                    CornerRadius = 6,
                    Secondary = true,
                    ActiveColor = Color.Empty
                };
                btnX += pw + gap;
                btn.Click += (_, _) => ApplySmuPresetToSliders(key);
                _smuPresetBtns[i] = btn;
                _pnlCpu.Controls.Add(btn);
            }
            y += S(44);

            (_lblStapmTitle, _lblStapmVal, _sldStapm) = AddSliderRow(_pnlCpu, w, ref y, 15, 54, 1, v => $"{v} W");
            (_lblSlowTitle, _lblSlowVal, _sldSlow) = AddSliderRow(_pnlCpu, w, ref y, 15, 54, 1, v => $"{v} W");
            (_lblFastTitle, _lblFastVal, _sldFast) = AddSliderRow(_pnlCpu, w, ref y, 15, 65, 1, v => $"{v} W");
            (_lblCpuTempTitle, _lblCpuTempVal, _sldCpuTemp) = AddSliderRow(_pnlCpu, w, ref y, 70, 95, 1, v => $"{v} °C");
            y += S(4);
        }
        else if (_engine.IsIntelCpu)
        {
            _lblCpuContext = MakeLabel(0, y, w, S(18), bold: true);
            _pnlCpu.Controls.Add(_lblCpuContext);
            y += S(22);

            _lblIntelHeader = MakeLabel(0, y, w, S(20), bold: true);
            _pnlCpu.Controls.Add(_lblIntelHeader);
            y += S(26);

            (_lblPl1Title, _lblPl1Val, _sldPl1) = AddSliderRow(_pnlCpu, w, ref y, CpuPowerCap.FloorWatts, 115, 1, v => $"{v} W");
            (_lblPl2Title, _lblPl2Val, _sldPl2) = AddSliderRow(_pnlCpu, w, ref y, CpuPowerCap.FloorWatts, 160, 1, v => $"{v} W");
            _sldPl1.ValueChanged += (_, _) =>
            {
                if (_sldPl2 != null && _sldPl2.Value < _sldPl1.Value)
                    _sldPl2.Value = _sldPl1.Value;
            };
            _sldPl2.ValueChanged += (_, _) =>
            {
                if (_sldPl1 != null && _sldPl1.Value > _sldPl2.Value)
                    _sldPl1.Value = _sldPl2.Value;
            };

            _lblIntelHint = MakeLabel(0, y, w, S(44));
            _pnlCpu.Controls.Add(_lblIntelHint);
            y += S(52);
        }
        else
        {
            _lblCpuContext = MakeLabel(0, y, w, S(18), bold: true);
            _pnlCpu.Controls.Add(_lblCpuContext);
            y += S(22);

            _lblCpuStockNotice = MakeLabel(0, y, w, S(56));
            _pnlCpu.Controls.Add(_lblCpuStockNotice);
            y += S(64);
        }

        // Shared Windows Power Controls (EPP + CPU Boost)
        _lblEppTitle = MakeLabel(0, y, w, S(18));
        _pnlCpu.Controls.Add(_lblEppTitle);
        y += S(20);

        _cmbEpp = new NComboBox { Location = new Point(0, y), Size = new Size(w, S(28)) };
        _cmbEpp.SelectedIndexChanged += (_, _) => { if (!_suppressUi) _eppDirty = true; };
        _pnlCpu.Controls.Add(_cmbEpp);
        y += S(34);

        _lblBoostTitle = MakeLabel(0, y, w, S(18));
        _pnlCpu.Controls.Add(_lblBoostTitle);
        y += S(20);

        _cmbBoost = new NComboBox { Location = new Point(0, y), Size = new Size(w, S(28)) };
        _cmbBoost.SelectedIndexChanged += (_, _) => { if (!_suppressUi) _boostDirty = true; };
        _pnlCpu.Controls.Add(_cmbBoost);
        _cpuAfterBoostY = _cmbBoost.Bottom;
        y += S(36);

        _lblWinOverlayWarn = MakeLabel(0, _cpuAfterBoostY + S(4), w, S(36));
        _lblWinOverlayWarn.Tag = "overlay-warn";
        _lblWinOverlayWarn.AutoEllipsis = true;
        _lblWinOverlayWarn.UseMnemonic = false;
        _lblWinOverlayWarn.Visible = false;
        _pnlCpu.Controls.Add(_lblWinOverlayWarn);

        if (_engine.IsAmdCpu)
        {
            _chkSmuAuto = new CheckBox { Location = new Point(0, y), Size = new Size(w, S(22)) };
            _chkSmuAuto.CheckedChanged += (_, _) =>
            {
                if (_suppressUi) return;
                AmdRyzenSmuManager.IsManaged = _chkSmuAuto.Checked;
            };
            _pnlCpu.Controls.Add(_chkSmuAuto);
            y += S(26);
        }

        if (_engine.IsAmdCpu || _engine.IsIntelCpu)
        {
            _btnResetCpu = new NTileButton
            {
                Location = new Point(0, y),
                Size = new Size(S(96), S(32)),
                TileLayout = NTileLayout.TextOnly,
                Secondary = true,
                CornerRadius = 7
            };
            _btnResetCpu.Click += OnResetCpuClick;
            _pnlCpu.Controls.Add(_btnResetCpu);

            _btnApplyCpu = new NTileButton
            {
                Location = new Point(S(104), y),
                Size = new Size(w - S(104), S(32)),
                TileLayout = NTileLayout.TextOnly,
                AccentFilled = true,
                ActiveColor = Color.Empty,
                CornerRadius = 7
            };
        }
        else
        {
            _btnApplyCpu = new NTileButton
            {
                Location = new Point(0, y),
                Size = new Size(w, S(32)),
                TileLayout = NTileLayout.TextOnly,
                AccentFilled = true,
                ActiveColor = Color.Empty,
                CornerRadius = 7
            };
        }

        _btnApplyCpu.Click += OnApplyCpuClick;
        _pnlCpu.Controls.Add(_btnApplyCpu);
        y += S(36);

        _lblCpuFeedback = MakeLabel(0, y, w, S(68));
        _lblCpuFeedback.AutoEllipsis = true;
        _lblCpuFeedback.UseMnemonic = false;
        _pnlCpu.Controls.Add(_lblCpuFeedback);

        LayoutCpuBottomSection();
    }

    private void BuildGpuTab(int w)
    {
        int y = 0;
        _lblGpuLiveCard = new Label
        {
            Location = new Point(0, y),
            Size = new Size(w, S(38)),
            Font = GetLabelFont(bold: true),
            TextAlign = ContentAlignment.MiddleLeft,
            Padding = new Padding(S(8), 0, S(8), 0),
            Tag = "card"
        };
        _pnlGpu.Controls.Add(_lblGpuLiveCard);
        y += S(48);

        if (!_engine.HasNvidiaGpu)
        {
            _lblNoGpuNotice = MakeLabel(0, y, w, S(76));
            _pnlGpu.Controls.Add(_lblNoGpuNotice);
            return;
        }

        (_lblCoreOcTitle, _lblCoreOcVal, _sldCoreOc) = AddSliderRow(_pnlGpu, w, ref y, -250, 250, 5, v => v > 0 ? $"+{v} MHz" : $"{v} MHz");
        (_lblMemOcTitle, _lblMemOcVal, _sldMemOc) = AddSliderRow(_pnlGpu, w, ref y, -500, 1000, 25, v => v > 0 ? $"+{v} MHz" : $"{v} MHz");
        (_lblGpuTempTitle, _lblGpuTempVal, _sldGpuTemp) = AddSliderRow(_pnlGpu, w, ref y, 70, 87, 1, v => $"{v} °C");
        (_lblGpuCapTitle, _lblGpuCapVal, _sldGpuCap) = AddSliderRow(_pnlGpu, w, ref y, 0, 2550, 50, v => v < 1000 ? Loc.Get("NH_GpuNoCap") : $"{v} MHz");

        y += S(10);
        _lblGpuWhisper = MakeLabel(0, y + S(3), w - S(50), S(20));
        _tglGpuWhisper = new NToggle { Location = new Point(w - S(42), y), Size = new Size(S(40), S(22)) };
        _tglGpuWhisper.CheckedChanged += (_, _) =>
        {
            if (_suppressUi) return;
            bool target = _tglGpuWhisper.Checked;
            if (_engine.IsPreviewMode)
            {
                _engine.SetWhisperMode(target);
            }
            else
            {
                _ = Task.Run(() =>
                {
                    try { _engine.SetWhisperMode(target); }
                    catch (Exception ex) { Logger.Warn("UI: SetWhisperMode failed.", ex); }
                });
            }
        };
        _pnlGpu.Controls.Add(_lblGpuWhisper);
        _pnlGpu.Controls.Add(_tglGpuWhisper);
        y += S(40);

        _btnResetGpu = new NTileButton
        {
            Location = new Point(0, y),
            Size = new Size(S(96), S(32)),
            TileLayout = NTileLayout.TextOnly,
            Secondary = true,
            CornerRadius = 7
        };
        _btnResetGpu.Click += OnResetGpuClick;

        _btnApplyGpu = new NTileButton
        {
            Location = new Point(S(104), y),
            Size = new Size(w - S(104), S(32)),
            TileLayout = NTileLayout.TextOnly,
            AccentFilled = true,
            ActiveColor = Color.Empty,
            CornerRadius = 7
        };
        _btnApplyGpu.Click += OnApplyGpuClick;

        _pnlGpu.Controls.Add(_btnResetGpu);
        _pnlGpu.Controls.Add(_btnApplyGpu);
        y += S(38);

        _lblGpuFeedback = MakeLabel(0, y, w, S(72));
        _lblGpuFeedback.AutoEllipsis = true;
        _lblGpuFeedback.UseMnemonic = false;
        _pnlGpu.Controls.Add(_lblGpuFeedback);
    }

    private void BuildPawnTab(int w)
    {
        int y = 0;
        _hdrPawnDriver = new NSectionHeader { Location = new Point(0, y), Size = new Size(w, S(22)), IconKind = NIconKind.Shield };
        _pnlPawn.Controls.Add(_hdrPawnDriver);
        y += S(28);

        _lblPawnStatus = MakeLabel(0, y, w, S(34), bold: true);
        _pnlPawn.Controls.Add(_lblPawnStatus);
        y += S(38);

        int halfW = (w - S(8)) / 2;
        _btnPawnStart = new NTileButton
        {
            Location = new Point(0, y),
            Size = new Size(halfW, S(34)),
            TileLayout = NTileLayout.TextOnly,
            ActiveColor = NTheme.EcoColor,
            CornerRadius = 7
        };
        _btnPawnStart.Click += async (_, _) =>
        {
            try
            {
                if (_engine.IsPreviewMode) return;
                _btnPawnStart.Enabled = false;
                try
                {
                    var res = await PawnIoServiceController.ResumeDriverAsync();
                    if (IsDisposed) return;
                    _lblPawnStatus.Text = res.Detail;
                    _btnPawnDownload.Visible = res.State == PawnIoDriverState.NotInstalled;
                    if (_engine.IsIntelCpu)
                    {
                        _lastIntelLoadedProfile = _engine.CurrentProfile;
                        LoadIntelCapState(_engine.CurrentProfile);
                    }
                }
                finally
                {
                    if (!IsDisposed) _btnPawnStart.Enabled = true;
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("UI: PawnStart failed.", ex);
            }
        };

        _btnPawnStop = new NTileButton
        {
            Location = new Point(halfW + S(8), y),
            Size = new Size(w - halfW - S(8), S(34)),
            TileLayout = NTileLayout.TextOnly,
            ActiveColor = NTheme.Current.Warning,
            CornerRadius = 7
        };
        _btnPawnStop.Click += async (_, _) =>
        {
            try
            {
                if (_engine.IsPreviewMode) return;
                _btnPawnStop.Enabled = false;
                try
                {
                    var res = await PawnIoServiceController.PauseForAntiCheatAsync();
                    if (IsDisposed) return;
                    _lblPawnStatus.Text = res.Detail;
                    _btnPawnDownload.Visible = res.State == PawnIoDriverState.NotInstalled;
                    if (_engine.IsIntelCpu)
                    {
                        _lastIntelLoadedProfile = _engine.CurrentProfile;
                        LoadIntelCapState(_engine.CurrentProfile);
                    }
                }
                finally
                {
                    if (!IsDisposed) _btnPawnStop.Enabled = true;
                }
            }
            catch (Exception ex)
            {
                Logger.Warn("UI: PawnStop failed.", ex);
            }
        };

        _pnlPawn.Controls.Add(_btnPawnStart);
        _pnlPawn.Controls.Add(_btnPawnStop);
        y += S(40);

        _btnPawnDownload = new NTileButton
        {
            Location = new Point(0, y),
            Size = new Size(w, S(30)),
            TileLayout = NTileLayout.TextOnly,
            Secondary = true,
            ActiveColor = NTheme.InfoBlue,
            CornerRadius = 7,
            Visible = false
        };
        _btnPawnDownload.Click += (_, _) => UpdateManager.OpenUrlInBrowser(AppIdentity.PawnIoUrl);
        _pnlPawn.Controls.Add(_btnPawnDownload);
        y += S(38);

        _lblAutoAc = MakeLabel(0, y + S(2), w - S(50), S(34));
        _tglAutoAc = new NToggle { Location = new Point(w - S(42), y + S(4)), Size = new Size(S(40), S(22)) };
        _tglAutoAc.CheckedChanged += (_, _) =>
        {
            if (!_suppressUi)
            {
                AutoAntiCheatManager.IsEnabled = _tglAutoAc.Checked;
                AppEvents.RaiseAutoAntiCheatChanged();
            }
        };
        _pnlPawn.Controls.Add(_lblAutoAc);
        _pnlPawn.Controls.Add(_tglAutoAc);
        y += S(44);

        _lblAntiThrottle = MakeLabel(0, y + S(2), w - S(50), S(34));
        _tglAntiThrottle = new NToggle { Location = new Point(w - S(42), y + S(4)), Size = new Size(S(40), S(22)) };
        _tglAntiThrottle.CheckedChanged += (_, _) =>
        {
            if (!_suppressUi) _engine.SetAntiThrottle(_tglAntiThrottle.Checked, _sldAtTemp.Value);
        };
        _pnlPawn.Controls.Add(_lblAntiThrottle);
        _pnlPawn.Controls.Add(_tglAntiThrottle);
        y += S(44);

        (_lblAtTempTitle, _lblAtTempVal, _sldAtTemp) = AddSliderRow(_pnlPawn, w, ref y, 75, 100, 1, v => $"{v} °C");
        _sldAtTemp.ValueCommitted += (_, _) =>
        {
            if (!_suppressUi) _engine.SetAntiThrottle(_tglAntiThrottle.Checked, _sldAtTemp.Value);
        };
        y += S(10);

        _lblFanRamp = MakeLabel(0, y, w, S(20));
        _pnlPawn.Controls.Add(_lblFanRamp);
        y += S(22);

        _cmbFanRamp = new NComboBox { Location = new Point(0, y), Size = new Size(w, S(28)) };
        _cmbFanRamp.SelectedIndexChanged += (_, _) =>
        {
            if (_suppressUi) return;
            string[] presets = { "Off", "Gentle", "Balanced", "Fast" };
            if (_cmbFanRamp.SelectedIndex >= 0 && _cmbFanRamp.SelectedIndex < presets.Length)
                _engine.SetFanRampPreset(presets[_cmbFanRamp.SelectedIndex]);
        };
        _pnlPawn.Controls.Add(_cmbFanRamp);
    }

    private (Label Title, Label Value, NSlider Slider) AddSliderRow(
        Panel parent, int w, ref int y, int min, int max, int step, Func<int, string> format)
    {
        var lblTitle = MakeLabel(0, y, w - S(78), S(18));
        var lblVal = new Label
        {
            Location = new Point(w - S(76), y),
            Size = new Size(S(76), S(18)),
            Font = GetLabelFont(bold: true),
            TextAlign = ContentAlignment.MiddleRight,
            BackColor = Color.Transparent
        };
        y += S(19);
        var sld = new NSlider
        {
            Location = new Point(0, y),
            Size = new Size(w, S(24)),
            Minimum = min,
            Maximum = max,
            Step = step
        };
        sld.ValueChanged += (_, _) => lblVal.Text = format(sld.Value);
        y += S(30);

        parent.Controls.Add(lblTitle);
        parent.Controls.Add(lblVal);
        parent.Controls.Add(sld);
        return (lblTitle, lblVal, sld);
    }

    private Font GetLabelFont(bool bold) => bold
        ? (_labelBoldFont ??= TrackFont(new Font("Segoe UI", 8.5f, FontStyle.Bold, GraphicsUnit.Point)))
        : (_labelRegularFont ??= TrackFont(new Font("Segoe UI", 8.5f, FontStyle.Regular, GraphicsUnit.Point)));

    private Label MakeLabel(int x, int y, int w, int h, bool bold = false) => new()
    {
        Location = new Point(x, y),
        Size = new Size(w, h),
        Font = GetLabelFont(bold),
        BackColor = Color.Transparent
    };

    private bool UsePreviewWindowsPowerDefaults =>
        _engine.IsPreviewMode && !_powerActions.SkipPreviewPowerShortCircuit;

    private static CpuPowerActions CreateDefaultPowerActions(NHelperEngine engine) => new(
        GetEppSnapshot: CpuPowerManager.GetEppSnapshot,
        GetBoostModeSnapshot: CpuPowerManager.GetBoostModeSnapshot,
        ApplyEppAsync: CpuPowerManager.ApplyEppAsync,
        ApplyBoostModeAsync: CpuPowerManager.ApplyBoostModeAsync,
        ApplyAmdSmuAsync: (profile, onBattery, limits, trigger) =>
        {
            AmdRyzenSmuManager.SaveFor(profile, onBattery, limits);
            AmdRyzenSmuManager.IsManaged = true;
            return AmdRyzenSmuManager.ApplyAsync(profile, onBattery, limits, trigger);
        },
        ApplyIntelCapAsync: engine.ApplyIntelPowerCapAsync,
        ApplyEppForSourceAsync: CpuPowerManager.ApplyEppAsync,
        ApplyBoostModeForSourceAsync: CpuPowerManager.ApplyBoostModeAsync,
        IsBestPerformanceAcOverlayActive: isAc => CpuPowerManager.IsBestPerformanceAcOverlayActive(isAc));

    internal static string FormatEppOptionLabel(int percent) => percent switch
    {
        0 => Loc.Get("NH_EppMaxPerf"),
        33 => Loc.Get("NH_EppPerf"),
        50 => Loc.Get("NH_EppBalanced"),
        80 => Loc.Get("NH_EppPowerSaver"),
        100 => Loc.Get("NH_EppMaxSaving"),
        _ => string.Format(Loc.Get("NH_EppCurrentWindows"), percent)
    };

    internal static string FormatBoostOptionLabel(int value, IReadOnlyList<CpuPowerManager.BoostModeOption>? osOptions = null)
    {
        var name = value switch
        {
            0 => Loc.Get("NH_BoostDisabled"),
            1 => Loc.Get("NH_BoostEnabled"),
            2 => Loc.Get("NH_BoostAggressive"),
            3 => Loc.Get("NH_BoostEffEnabled"),
            4 => Loc.Get("NH_BoostEffAggressive"),
            5 => Loc.Get("NH_BoostAggGuaranteed"),
            6 => Loc.Get("NH_BoostEffAggGuaranteed"),
            _ => osOptions?.FirstOrDefault(o => o.Value == value)?.Name ?? string.Format(Loc.Get("NH_BoostModeFallback"), value)
        };
        return $"{name} ({value})";
    }

    internal void SyncEppSelection(int? eppPercent)
    {
        bool prevSuppress = _suppressUi;
        _suppressUi = true;
        try
        {
            var items = new List<IntOptionItem>(BuildStandardEppOptions());
            int selectedIndex = -1;

            if (eppPercent.HasValue)
            {
                int clamped = Math.Clamp(eppPercent.Value, 0, 100);
                selectedIndex = items.FindIndex(o => o.Value == clamped);
                if (selectedIndex < 0)
                {
                    var dynamicItem = new IntOptionItem(clamped, FormatEppOptionLabel(clamped), IsDynamic: true);
                    int insertAt = items.FindIndex(o => o.Value > clamped);
                    if (insertAt < 0)
                    {
                        items.Add(dynamicItem);
                        selectedIndex = items.Count - 1;
                    }
                    else
                    {
                        items.Insert(insertAt, dynamicItem);
                        selectedIndex = insertAt;
                    }
                }
            }

            _cmbEpp.Items.Clear();
            foreach (var item in items)
                _cmbEpp.Items.Add(item);
            _cmbEpp.SelectedIndex = selectedIndex;
            _eppDirty = false;
        }
        finally
        {
            _suppressUi = prevSuppress;
        }
    }

    internal void SyncBoostSelection(int? boostMode, IReadOnlyList<CpuPowerManager.BoostModeOption>? osOptions = null)
    {
        bool prevSuppress = _suppressUi;
        _suppressUi = true;
        try
        {
            var items = new List<IntOptionItem>(BuildStandardBoostOptions());
            int selectedIndex = -1;

            if (boostMode.HasValue && boostMode.Value >= 0)
            {
                int val = boostMode.Value;
                selectedIndex = items.FindIndex(o => o.Value == val);
                if (selectedIndex < 0)
                {
                    var dynamicItem = new IntOptionItem(val, FormatBoostOptionLabel(val, osOptions), IsDynamic: true);
                    int insertAt = items.FindIndex(o => o.Value > val);
                    if (insertAt < 0)
                    {
                        items.Add(dynamicItem);
                        selectedIndex = items.Count - 1;
                    }
                    else
                    {
                        items.Insert(insertAt, dynamicItem);
                        selectedIndex = insertAt;
                    }
                }
            }

            _cmbBoost.Items.Clear();
            foreach (var item in items)
                _cmbBoost.Items.Add(item);
            _cmbBoost.SelectedIndex = selectedIndex;
            _boostDirty = false;
        }
        finally
        {
            _suppressUi = prevSuppress;
        }
    }

    internal bool IsWindowsOverlayWarningVisibleForTest => _winOverlayWarnVisible;
    internal string WindowsOverlayWarningTextForTest => _lblWinOverlayWarn?.Text ?? "";

    internal void SetOverlayWarningForCapture(bool? visible)
    {
        _overlayWarningCaptureOverride = visible;
        UpdateWindowsOverlayWarning(_engine.IsAcPower);
    }

    private bool CheckBestPerformanceAcOverlay(bool isAcPower)
    {
        if (_overlayWarningCaptureOverride.HasValue)
            return _overlayWarningCaptureOverride.Value;
        if (UsePreviewWindowsPowerDefaults)
            return false;

        try
        {
            var checker = _powerActions.IsBestPerformanceAcOverlayActive
                          ?? (static ac => CpuPowerManager.IsBestPerformanceAcOverlayActive(ac));
            return checker(isAcPower);
        }
        catch (Exception ex)
        {
            Logger.Warn("UI: failed to check Windows Best Performance AC overlay state.", ex);
            return false;
        }
    }

    internal void UpdateWindowsOverlayWarning(bool isAcPower) =>
        ApplyOverlayWarningVisibility(CheckBestPerformanceAcOverlay(isAcPower));

    private void ApplyOverlayWarningVisibility(bool show)
    {
        if (_lblWinOverlayWarn == null || IsDisposed)
            return;

        string text = Loc.Get("NH_WinOverlayBestPerfWarn");
        _lblWinOverlayWarn.Text = text;
        _lblWinOverlayWarn.ForeColor = NTheme.WarningOnSurface(NTheme.Current);
        _toolTip.SetToolTip(_lblWinOverlayWarn, text);

        _winOverlayWarnVisible = show;
        _lblWinOverlayWarn.Visible = show;

        LayoutCpuBottomSection();
    }

    private void LayoutCpuBottomSection()
    {
        if (_pnlCpu == null || _btnApplyCpu == null || _lblCpuFeedback == null)
            return;

        int y = _cpuAfterBoostY;
        if (_lblWinOverlayWarn != null && _winOverlayWarnVisible)
        {
            int warnTop = y + S(4);
            int reservedBelow = (_chkSmuAuto != null ? S(26) : 0) + S(36) + S(68) + S(4);
            int maxWarnH = Math.Max(S(36), _pnlCpu.Height - warnTop - reservedBelow);
            int measuredH = S(36);
            if (!string.IsNullOrEmpty(_lblWinOverlayWarn.Text))
            {
                var measured = TextRenderer.MeasureText(
                    _lblWinOverlayWarn.Text,
                    _lblWinOverlayWarn.Font,
                    new Size(Math.Max(1, _pnlCpu.Width), int.MaxValue),
                    TextFormatFlags.WordBreak | TextFormatFlags.TextBoxControl);
                measuredH = measured.Height + S(6);
            }

            int warnH = Math.Clamp(measuredH, S(30), maxWarnH);
            _lblWinOverlayWarn.Location = new Point(0, warnTop);
            _lblWinOverlayWarn.Size = new Size(_pnlCpu.Width, warnH);
            y = warnTop + warnH + S(4);
        }
        else
        {
            y += S(8);
        }

        if (_chkSmuAuto != null)
        {
            _chkSmuAuto.Location = new Point(0, y);
            y += S(26);
        }

        if (_btnResetCpu != null)
            _btnResetCpu.Location = new Point(0, y);
        _btnApplyCpu.Location = new Point(_btnResetCpu != null ? S(104) : 0, y);
        y += S(36);

        int feedbackH = Math.Max(S(68), _pnlCpu.Height - y - S(2));
        _lblCpuFeedback.Location = new Point(0, y);
        _lblCpuFeedback.Size = new Size(_pnlCpu.Width, feedbackH);
    }

    internal void ApplyWindowsPowerSnapshots(
        CpuPowerManager.EppSnapshot eppSnap,
        CpuPowerManager.BoostModeSnapshot boostSnap,
        bool isAcPower)
    {
        _lastBoostOptions = boostSnap.Options;
        int? eppValue = isAcPower ? eppSnap.AcPercent : eppSnap.DcPercent;
        int? boostValue = isAcPower ? boostSnap.AcValue : boostSnap.DcValue;
        SyncEppSelection(eppValue);
        SyncBoostSelection(boostValue, boostSnap.Options);
    }

    internal int? GetSelectedEppPercent() =>
        _cmbEpp.SelectedItem is IntOptionItem item ? item.Value : null;

    internal int? GetSelectedBoostMode() =>
        _cmbBoost.SelectedItem is IntOptionItem item ? item.Value : null;

    internal Task RefreshWindowsPowerStateAsync() => LoadWindowsPowerState();

    private Task LoadWindowsPowerState()
    {
        if (UsePreviewWindowsPowerDefaults)
            return Task.CompletedTask;

        int version = ++_winPowerLoadVersion;
        bool isAcPower = _engine.IsAcPower;
        _lastWinPowerAc = isAcPower;
        return LoadWindowsPowerStateAsync(isAcPower, version);
    }

    private async Task LoadWindowsPowerStateAsync(bool isAcPower, int version)
    {
        try
        {
            var (eppSnap, boostSnap, overlayActive) = await Task.Run(() =>
                (_powerActions.GetEppSnapshot(), _powerActions.GetBoostModeSnapshot(), CheckBestPerformanceAcOverlay(isAcPower)));

            if (IsDisposed || version != _winPowerLoadVersion) return;

            void Apply()
            {
                if (IsDisposed || version != _winPowerLoadVersion) return;
                ApplyWindowsPowerSnapshots(eppSnap, boostSnap, isAcPower);
                ApplyOverlayWarningVisibility(overlayActive);
            }

            if (InvokeRequired)
            {
                try { BeginInvoke(new Action(Apply)); } catch { }
            }
            else
            {
                Apply();
            }
        }
        catch (Exception ex)
        {
            if (version == _winPowerLoadVersion)
                _lastWinPowerAc = null;
            Logger.Warn("UI: LoadWindowsPowerStateAsync failed.", ex);
        }
    }

    private void SwitchLeftTab(int idx)
    {
        idx = Math.Clamp(idx, 0, 2);
        if (_activeLeftTab == idx) return;
        _activeLeftTab = idx;
        SuspendLayout();
        try
        {
            _pnlCpu.Visible = idx == 0;
            _pnlGpu.Visible = idx == 1;
            _pnlPawn.Visible = idx == 2;
        }
        finally
        {
            ResumeLayout(true);
        }

        if (idx == 0 && !UsePreviewWindowsPowerDefaults)
            _ = LoadWindowsPowerState();
    }

    private void ApplySmuPresetToSliders(string key)
    {
        if (AmdRyzenSmuManager.TryGetPreset(key, out var limits))
            SetSmuSliders(limits);
    }

    private void SetSmuSliders(AmdSmuLimits l)
    {
        if (_sldStapm == null || _sldSlow == null || _sldFast == null || _sldCpuTemp == null) return;
        _sldStapm.Value = Math.Clamp(l.StapmWatts, 15, 54);
        _sldSlow.Value = Math.Clamp(l.SlowPptWatts, 15, 54);
        _sldFast.Value = Math.Clamp(l.FastPptWatts, 15, 65);
        _sldCpuTemp.Value = Math.Clamp(l.TempLimitC, 70, 95);
        _lblStapmVal!.Text = $"{_sldStapm.Value} W";
        _lblSlowVal!.Text = $"{_sldSlow.Value} W";
        _lblFastVal!.Text = $"{_sldFast.Value} W";
        _lblCpuTempVal!.Text = $"{_sldCpuTemp.Value} °C";
    }

    private void SetStatusFeedback(Label? label, string text, Color foreColor)
    {
        if (label == null || IsDisposed) return;
        label.Text = text;
        label.ForeColor = foreColor;
        _toolTip.SetToolTip(label, text);
    }

    private async void OnResetCpuClick(object? sender, EventArgs e)
    {
        try
        {
            if (_engine.IsAmdCpu)
            {
                var def = AmdRyzenSmuManager.GetDefaultLimits(_engine.CurrentProfile, !_engine.IsAcPower);
                SetSmuSliders(def);
                AmdRyzenSmuManager.ClearSavedFor(_engine.CurrentProfile, !_engine.IsAcPower);
                SetStatusFeedback(_lblCpuFeedback, Loc.Get("NH_CpuResetDone"), NTheme.Current.TextSecondary);
                return;
            }

            if (_engine.IsIntelCpu && _btnResetCpu != null)
            {
                _btnResetCpu.Enabled = false;
                _btnApplyCpu.Enabled = false;
                try
                {
                    var res = await _engine.ResetIntelPowerCapAsync(_engine.CurrentProfile);
                    if (IsDisposed) return;
                    SetStatusFeedback(_lblCpuFeedback, res.Message, res.Ok ? NTheme.Current.Success : NTheme.Current.Warning);
                    _lastIntelLoadedProfile = _engine.CurrentProfile;
                    LoadIntelCapState(_engine.CurrentProfile);
                }
                finally
                {
                    if (!IsDisposed)
                    {
                        _btnResetCpu.Enabled = _intelCapWritable;
                        _btnApplyCpu.Enabled = true;
                    }
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("UI: OnResetCpuClick failed.", ex);
        }
    }

    private async void OnApplyCpuClick(object? sender, EventArgs e)
    {
        try
        {
            await ApplyCpuSettingsAsync();
        }
        catch (Exception ex)
        {
            Logger.Warn("UI: OnApplyCpuClick failed.", ex);
        }
    }

    internal async Task ApplyCpuSettingsAsync()
    {
        if (_applyingCpu || IsDisposed) return;

        int? selectedEpp = GetSelectedEppPercent();
        int? selectedBoost = GetSelectedBoostMode();
        bool applyEpp = _eppDirty && selectedEpp.HasValue;
        bool applyBoost = _boostDirty && selectedBoost.HasValue;

        if (UsePreviewWindowsPowerDefaults)
        {
            var previewParts = new List<string>();
            if (_engine.IsAmdCpu && _sldStapm != null && _sldSlow != null && _sldFast != null && _sldCpuTemp != null)
            {
                var limits = new AmdSmuLimits(_sldStapm.Value, _sldSlow.Value, _sldFast.Value, _sldCpuTemp.Value);
                if (_chkSmuAuto != null)
                {
                    bool prevSuppress = _suppressUi;
                    _suppressUi = true;
                    try { _chkSmuAuto.Checked = true; }
                    finally { _suppressUi = prevSuppress; }
                }
                previewParts.Add($"SMU {limits.StapmWatts}/{limits.SlowPptWatts}/{limits.FastPptWatts}W · {limits.TempLimitC}°C");
            }
            else if (_engine.IsIntelCpu && _intelCapWritable && _sldPl1 != null && _sldPl2 != null)
            {
                var intelRes = await _powerActions.ApplyIntelCapAsync(_engine.CurrentProfile, _sldPl1.Value, _sldPl2.Value);
                if (IsDisposed) return;
                previewParts.Add(intelRes.Message);
            }

            if (applyEpp)
            {
                previewParts.Add($"EPP {selectedEpp!.Value}%");
                _eppDirty = false;
            }
            if (applyBoost)
            {
                previewParts.Add(Loc.Format("NH_CpuBoostStatus", FormatBoostOptionLabel(selectedBoost!.Value)));
                _boostDirty = false;
            }

            SetStatusFeedback(
                _lblCpuFeedback,
                previewParts.Count > 0 ? $"Preview: {string.Join(" · ", previewParts)}" : Loc.Get("NH_CpuNoSelection"),
                NTheme.Current.Success);
            return;
        }

        _applyingCpu = true;
        _btnApplyCpu.Enabled = false;
        try
        {
            var feedbackParts = new List<string>();
            bool allOk = true;
            bool smuPartial = false;
            bool applyIsAc = _engine.IsAcPower;

            if (_engine.IsAmdCpu && _sldStapm != null && _sldSlow != null && _sldFast != null && _sldCpuTemp != null)
            {
                var limits = new AmdSmuLimits(_sldStapm.Value, _sldSlow.Value, _sldFast.Value, _sldCpuTemp.Value);
                if (_chkSmuAuto != null)
                {
                    bool prevSuppress = _suppressUi;
                    _suppressUi = true;
                    try { _chkSmuAuto.Checked = true; }
                    finally { _suppressUi = prevSuppress; }
                }

                try
                {
                    var smuRes = await _powerActions.ApplyAmdSmuAsync(_engine.CurrentProfile, !applyIsAc, limits, "ui");
                    if (!smuRes.Ok) allOk = false;
                    if (smuRes.PartialSuccess) smuPartial = true;
                    feedbackParts.Add(!smuRes.Ok || smuRes.PartialSuccess
                        ? $"{Loc.Get("NH_SmuStatusPrefix")}: {smuRes.Message}"
                        : Loc.Get("NH_SmuStatusOk"));
                }
                catch (Exception ex)
                {
                    allOk = false;
                    Logger.Warn("UI: AMD SMU apply failed during OnApplyCpuClick.", ex);
                    feedbackParts.Add($"{Loc.Get("NH_SmuStatusPrefix")}: {ex.Message}");
                }
            }
            else if (_engine.IsIntelCpu && _intelCapWritable && _sldPl1 != null && _sldPl2 != null)
            {
                try
                {
                    var intelRes = await _powerActions.ApplyIntelCapAsync(_engine.CurrentProfile, _sldPl1.Value, _sldPl2.Value);
                    if (!intelRes.Ok) allOk = false;
                    feedbackParts.Add(intelRes.Ok ? Loc.Get("NH_IntelCapStatusOk") : $"PL1/PL2: {intelRes.Message}");
                }
                catch (Exception ex)
                {
                    allOk = false;
                    Logger.Warn("UI: Intel PL1/PL2 apply failed during OnApplyCpuClick.", ex);
                    feedbackParts.Add($"PL1/PL2: {ex.Message}");
                }
            }

            if (applyEpp)
            {
                try
                {
                    var eppRes = await (_powerActions.ApplyEppForSourceAsync != null
                        ? _powerActions.ApplyEppForSourceAsync(applyIsAc, selectedEpp!.Value)
                        : _powerActions.ApplyEppAsync(selectedEpp!.Value));
                    if (eppRes.Success)
                        _eppDirty = false;
                    else
                        allOk = false;
                    feedbackParts.Add(eppRes.Success ? $"EPP {eppRes.Value}%" : $"EPP: {eppRes.Message}");
                }
                catch (Exception ex)
                {
                    allOk = false;
                    Logger.Warn("UI: EPP apply failed during OnApplyCpuClick.", ex);
                    feedbackParts.Add($"EPP: {ex.Message}");
                }
            }

            if (applyBoost)
            {
                try
                {
                    var boostRes = await (_powerActions.ApplyBoostModeForSourceAsync != null
                        ? _powerActions.ApplyBoostModeForSourceAsync(applyIsAc, selectedBoost!.Value)
                        : _powerActions.ApplyBoostModeAsync(selectedBoost!.Value));
                    if (boostRes.Success)
                        _boostDirty = false;
                    else
                        allOk = false;
                    feedbackParts.Add(boostRes.Success
                        ? Loc.Format("NH_CpuBoostStatus", FormatBoostOptionLabel(boostRes.Value))
                        : $"Boost: {boostRes.Message}");
                }
                catch (Exception ex)
                {
                    allOk = false;
                    Logger.Warn("UI: Boost apply failed during OnApplyCpuClick.", ex);
                    feedbackParts.Add($"Boost: {ex.Message}");
                }
            }

            // Immediately re-read actual PERFEPP and PERFBOOSTMODE from active Windows power scheme
            // before re-enabling _btnApplyCpu so dropdowns always match real OS state.
            int refreshVersion = ++_winPowerLoadVersion;
            bool isAcPower = _engine.IsAcPower;
            var (eppSnap, boostSnap, overlayActive) = await Task.Run(() =>
                (_powerActions.GetEppSnapshot(), _powerActions.GetBoostModeSnapshot(), CheckBestPerformanceAcOverlay(isAcPower)));

            if (IsDisposed) return;

            void ApplyFeedbackAndSnapshots()
            {
                if (IsDisposed) return;
                if (refreshVersion == _winPowerLoadVersion)
                {
                    _lastWinPowerAc = isAcPower;
                    ApplyWindowsPowerSnapshots(eppSnap, boostSnap, isAcPower);
                    ApplyOverlayWarningVisibility(overlayActive);
                }

                var palette = NTheme.Current;
                var feedbackColor = !allOk
                    ? palette.Warning
                    : smuPartial
                        ? NTheme.EnsureContrast(palette.Accent, palette.Surface, 4.5)
                        : palette.Success;
                var feedbackText = feedbackParts.Count > 0
                    ? string.Join(" · ", feedbackParts)
                    : Loc.Get("NH_CpuNoSelection");
                SetStatusFeedback(_lblCpuFeedback, feedbackText, feedbackColor);
            }

            if (InvokeRequired)
            {
                try { Invoke(new Action(ApplyFeedbackAndSnapshots)); } catch { }
            }
            else
            {
                ApplyFeedbackAndSnapshots();
            }
        }
        finally
        {
            _applyingCpu = false;
            if (!IsDisposed)
            {
                if (InvokeRequired)
                {
                    try { BeginInvoke(new Action(() => { if (!IsDisposed) _btnApplyCpu.Enabled = true; })); } catch { }
                }
                else
                {
                    _btnApplyCpu.Enabled = true;
                }
            }
        }
    }

    internal readonly record struct GpuActionOutcome(bool AllOk, string Message);

    internal static bool ComputeDesiredClockManagementEnabled(
        int core,
        int mem,
        bool wasClockManagementEnabled,
        bool hasAnySavedOffsets) =>
        (core != 0 || mem != 0) || (wasClockManagementEnabled && hasAnySavedOffsets);

    internal static GpuActionOutcome ExecuteGpuApply(
        int core,
        int mem,
        int savedTemp,
        int cap,
        bool hadOwnedOffsets,
        bool hadPrevThermal,
        bool hadPrevCap,
        bool wantClockMgmtEnabled,
        Action<bool> saveClockManagement,
        Func<int, int, (bool Ok, string? Error)> trySetClocks,
        Func<(bool Ok, string Message)> tryClearAppliedOffsets,
        Func<int?, GpuThermalTarget.Result> applyThermal,
        Func<int?, int, GpuClockLimit.Result> applyCap)
    {
        if (wantClockMgmtEnabled)
            saveClockManagement(true);

        var okParts = new List<string>();
        var errParts = new List<string>();
        bool hasFailure = false;
        bool clearOk = true;

        if (core != 0 || mem != 0)
        {
            var (ok, err) = trySetClocks(core, mem);
            if (ok)
            {
                okParts.Add(Loc.Format(
                    "NH_GpuOffsetsApplied",
                    NvidiaGpuManager.FormatOffset(core),
                    NvidiaGpuManager.FormatOffset(mem)));
            }
            else
            {
                hasFailure = true;
                if (!string.IsNullOrWhiteSpace(err))
                    errParts.Add(err);
            }
        }
        else if (hadOwnedOffsets)
        {
            var clearRes = tryClearAppliedOffsets();
            clearOk = clearRes.Ok;
            if (clearRes.Ok)
            {
                if (!string.IsNullOrWhiteSpace(clearRes.Message))
                    okParts.Add(clearRes.Message);
            }
            else
            {
                hasFailure = true;
                if (!string.IsNullOrWhiteSpace(clearRes.Message))
                    errParts.Add(clearRes.Message);
            }
        }

        // Only disable ManageGpuClocks AFTER TryClearAppliedOffsets succeeds (or when nothing was owned).
        if (!wantClockMgmtEnabled && (!hadOwnedOffsets || clearOk))
            saveClockManagement(false);

        if (savedTemp > 0)
        {
            var tRes = applyThermal(savedTemp);
            RecordResult(tRes.Ok, tRes.Message, okParts, errParts, ref hasFailure);
        }
        else if (hadPrevThermal)
        {
            var tRes = applyThermal(null);
            RecordResult(tRes.Ok, tRes.Message, okParts, errParts, ref hasFailure);
        }

        if (cap > 0)
        {
            var cRes = applyCap(cap, core);
            RecordResult(cRes.Ok, cRes.Message, okParts, errParts, ref hasFailure);
        }
        else if (hadPrevCap)
        {
            var cRes = applyCap(null, core);
            RecordResult(cRes.Ok, cRes.Message, okParts, errParts, ref hasFailure);
        }

        if (!hasFailure && errParts.Count == 0)
        {
            return new GpuActionOutcome(
                true,
                okParts.Count > 0 ? string.Join(" ", okParts) : Loc.Get("NH_GpuStockSaved"));
        }

        return new GpuActionOutcome(false, string.Join(" ", okParts.Concat(errParts)));
    }

    internal static GpuActionOutcome ExecuteGpuReset(
        bool hadOwnedOffsets,
        bool hadPrevThermal,
        bool hadPrevCap,
        bool keepClockMgmtEnabled,
        Action<bool> saveClockManagement,
        Func<(bool Ok, string Message)> tryClearAppliedOffsets,
        Func<int?, GpuThermalTarget.Result> applyThermal,
        Func<int?, int, GpuClockLimit.Result> applyCap)
    {
        var okParts = new List<string>();
        var errParts = new List<string>();
        bool hasFailure = false;
        bool clearOk = true;

        if (hadOwnedOffsets)
        {
            var clearRes = tryClearAppliedOffsets();
            clearOk = clearRes.Ok;
            RecordResult(clearRes.Ok, clearRes.Message, okParts, errParts, ref hasFailure);
        }

        // Only disable ManageGpuClocks AFTER TryClearAppliedOffsets succeeds (or when nothing was owned).
        if (!keepClockMgmtEnabled && (!hadOwnedOffsets || clearOk))
            saveClockManagement(false);

        if (hadPrevThermal)
        {
            var tRes = applyThermal(null);
            RecordResult(tRes.Ok, tRes.Message, okParts, errParts, ref hasFailure);
        }

        if (hadPrevCap)
        {
            var cRes = applyCap(null, 0);
            RecordResult(cRes.Ok, cRes.Message, okParts, errParts, ref hasFailure);
        }

        if (!hasFailure && errParts.Count == 0)
        {
            return new GpuActionOutcome(
                true,
                okParts.Count > 0 ? string.Join(" ", okParts) : Loc.Get("NH_GpuResetOk"));
        }

        return new GpuActionOutcome(false, string.Join(" ", okParts.Concat(errParts)));
    }

    private static void RecordResult(
        bool ok,
        string? message,
        List<string> okParts,
        List<string> errParts,
        ref bool hasFailure)
    {
        if (ok)
        {
            if (!string.IsNullOrWhiteSpace(message))
                okParts.Add(message);
            return;
        }

        hasFailure = true;
        if (!string.IsNullOrWhiteSpace(message))
            errParts.Add(message);
    }

    private async void OnApplyGpuClick(object? sender, EventArgs e)
    {
        try
        {
            if (_sldCoreOc == null || _sldMemOc == null || _sldGpuTemp == null || _sldGpuCap == null) return;
            int core = _sldCoreOc.Value;
            int mem = _sldMemOc.Value;
            int temp = _sldGpuTemp.Value;
            int savedTemp = temp >= 87 ? 0 : temp;
            int cap = _sldGpuCap.Value < 1000 ? 0 : _sldGpuCap.Value;
            var profile = _engine.CurrentProfile;

            bool hadOwnedOffsets = _engine.GpuManager?.HasOwnedOffsets() ?? false;
            bool hadPrevThermal = GpuThermalTarget.SavedFor(profile) > 0 || GpuThermalTarget.HasOwnedTarget;
            bool hadPrevCap = GpuClockLimit.SavedFor(profile) > 0 || GpuClockLimit.HasOwnedCap;
            bool wasClockMgmtEnabled = NvidiaGpuManager.IsClockManagementEnabled();

            NvidiaGpuManager.SaveCoreOffset(profile, core);
            NvidiaGpuManager.SaveMemoryOffset(profile, mem);
            GpuThermalTarget.SaveFor(profile, savedTemp);
            GpuClockLimit.SaveFor(profile, cap);

            bool wantClockMgmtEnabled = ComputeDesiredClockManagementEnabled(
                core,
                mem,
                wasClockMgmtEnabled,
                NvidiaGpuManager.HasAnySavedOffsets());

            if (_engine.IsPreviewMode)
            {
                SettingsManager.Save(NvidiaGpuManager.ManageGpuClocksKey, wantClockMgmtEnabled ? 1 : 0);
                SetStatusFeedback(
                    _lblGpuFeedback,
                    $"{_engine.GpuName} Preview: Core {core:+#;-#;0} / Mem {mem:+#;-#;0} · {temp}°C",
                    NTheme.Current.Success);
                return;
            }

            if (_btnApplyGpu != null) _btnApplyGpu.Enabled = false;
            if (_btnResetGpu != null) _btnResetGpu.Enabled = false;
            try
            {
                var gpuManager = _engine.GpuManager;
                var outcome = await Task.Run(() => ExecuteGpuApply(
                    core,
                    mem,
                    savedTemp,
                    cap,
                    hadOwnedOffsets,
                    hadPrevThermal,
                    hadPrevCap,
                    wantClockMgmtEnabled,
                    enabled => SettingsManager.Save(NvidiaGpuManager.ManageGpuClocksKey, enabled ? 1 : 0),
                    (c, m) =>
                    {
                        if (gpuManager == null)
                            return (false, Loc.Get("NH_GpuNotDetected"));
                        bool ok = gpuManager.TrySetClocks(c, m, out var err, "ui");
                        return (ok, err);
                    },
                    () =>
                    {
                        if (gpuManager == null)
                            return (false, Loc.Get("NH_GpuNotDetected"));
                        bool ok = gpuManager.TryClearAppliedOffsets(out var msg);
                        return (ok, msg);
                    },
                    t => GpuThermalTarget.Apply(t),
                    (c, coreMhz) => GpuClockLimit.Apply(c, coreMhz)));
                if (IsDisposed) return;

                SetStatusFeedback(
                    _lblGpuFeedback,
                    outcome.Message,
                    outcome.AllOk ? NTheme.Current.Success : NTheme.Current.Warning);
            }
            finally
            {
                if (!IsDisposed)
                {
                    if (_btnApplyGpu != null) _btnApplyGpu.Enabled = true;
                    if (_btnResetGpu != null) _btnResetGpu.Enabled = true;
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("UI: OnApplyGpuClick failed.", ex);
        }
    }

    private async void OnResetGpuClick(object? sender, EventArgs e)
    {
        try
        {
            if (_sldCoreOc == null || _sldMemOc == null || _sldGpuTemp == null || _sldGpuCap == null) return;
            var profile = _engine.CurrentProfile;

            bool hadOwnedOffsets = _engine.GpuManager?.HasOwnedOffsets() ?? false;
            bool hadPrevThermal = GpuThermalTarget.SavedFor(profile) > 0 || GpuThermalTarget.HasOwnedTarget;
            bool hadPrevCap = GpuClockLimit.SavedFor(profile) > 0 || GpuClockLimit.HasOwnedCap;
            bool wasClockMgmtEnabled = NvidiaGpuManager.IsClockManagementEnabled();

            _sldCoreOc.Value = 0;
            _sldMemOc.Value = 0;
            _sldGpuTemp.Value = 87;
            _sldGpuCap.Value = 0;
            UpdateGpuSliderLabels();

            NvidiaGpuManager.SaveCoreOffset(profile, 0);
            NvidiaGpuManager.SaveMemoryOffset(profile, 0);
            GpuThermalTarget.SaveFor(profile, 0);
            GpuClockLimit.SaveFor(profile, 0);

            bool keepClockMgmtEnabled = ComputeDesiredClockManagementEnabled(
                0,
                0,
                wasClockMgmtEnabled,
                NvidiaGpuManager.HasAnySavedOffsets());

            if (_engine.IsPreviewMode)
            {
                if (!keepClockMgmtEnabled)
                    SettingsManager.Save(NvidiaGpuManager.ManageGpuClocksKey, 0);
                SetStatusFeedback(_lblGpuFeedback, Loc.Get("NH_GpuResetOk"), NTheme.Current.Success);
                return;
            }

            if (_btnApplyGpu != null) _btnApplyGpu.Enabled = false;
            if (_btnResetGpu != null) _btnResetGpu.Enabled = false;
            try
            {
                var gpuManager = _engine.GpuManager;
                var outcome = await Task.Run(() => ExecuteGpuReset(
                    hadOwnedOffsets,
                    hadPrevThermal,
                    hadPrevCap,
                    keepClockMgmtEnabled,
                    enabled => SettingsManager.Save(NvidiaGpuManager.ManageGpuClocksKey, enabled ? 1 : 0),
                    () =>
                    {
                        if (gpuManager == null)
                            return (false, Loc.Get("NH_GpuNotDetected"));
                        bool ok = gpuManager.TryClearAppliedOffsets(out var msg);
                        return (ok, msg);
                    },
                    t => GpuThermalTarget.Apply(t),
                    (c, coreMhz) => GpuClockLimit.Apply(c, coreMhz)));
                if (IsDisposed) return;

                SetStatusFeedback(
                    _lblGpuFeedback,
                    outcome.Message,
                    outcome.AllOk ? NTheme.Current.Success : NTheme.Current.Warning);
            }
            finally
            {
                if (!IsDisposed)
                {
                    if (_btnApplyGpu != null) _btnApplyGpu.Enabled = true;
                    if (_btnResetGpu != null) _btnResetGpu.Enabled = true;
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("UI: OnResetGpuClick failed.", ex);
        }
    }

    private void UpdateGpuSliderLabels()
    {
        if (_sldCoreOc == null || _sldMemOc == null || _sldGpuTemp == null || _sldGpuCap == null) return;
        _lblCoreOcVal!.Text = _sldCoreOc.Value > 0 ? $"+{_sldCoreOc.Value} MHz" : $"{_sldCoreOc.Value} MHz";
        _lblMemOcVal!.Text = _sldMemOc.Value > 0 ? $"+{_sldMemOc.Value} MHz" : $"{_sldMemOc.Value} MHz";
        _lblGpuTempVal!.Text = $"{_sldGpuTemp.Value} °C";
        _lblGpuCapVal!.Text = _sldGpuCap.Value < 1000 ? Loc.Get("NH_GpuNoCap") : $"{_sldGpuCap.Value} MHz";
    }

    private static string LocalizedModeName(PowerProfile profile) => profile switch
    {
        PowerProfile.Eco => Loc.Get("NH_ModeEco"),
        PowerProfile.Quiet => Loc.Get("NH_ModeQuiet"),
        PowerProfile.Balanced => Loc.Get("NH_ModeBalanced"),
        PowerProfile.Performance => Loc.Get("NH_ModePerformance"),
        PowerProfile.Turbo => Loc.Get("NH_ModeTurbo"),
        _ => profile.ToString()
    };

    private void UpdateCpuContextHeader()
    {
        var text = string.Format(
            Loc.Get("NH_CpuContextHeader"),
            LocalizedModeName(_engine.CurrentProfile),
            _engine.IsAcPower ? Loc.Get("NH_PowerSourceAc") : Loc.Get("NH_PowerSourceDc"));

        if (_lblSmuPresets != null)
            _lblSmuPresets.Text = text;
        if (_lblCpuContext != null)
            _lblCpuContext.Text = text;
    }

    private void UpdateRightFanLayout(bool fansLocked)
    {
        int cpuY = fansLocked ? _fanRowY + S(60) : _fanRowY + S(42);
        int canvasH = fansLocked ? S(240) : S(254);
        int gpuY = cpuY + canvasH + S(10);
        int btnY = gpuY + canvasH + S(12);

        var cpuBounds = new Rectangle(_rightColX, cpuY, _rightColW, canvasH);
        var gpuBounds = new Rectangle(_rightColX, gpuY, _rightColW, canvasH);
        if (_cpuCanvas.Bounds != cpuBounds) _cpuCanvas.Bounds = cpuBounds;
        if (_gpuCanvas.Bounds != gpuBounds) _gpuCanvas.Bounds = gpuBounds;
        if (_btnResetCurves.Top != btnY) _btnResetCurves.Top = btnY;
        if (_btnApplyCurves.Top != btnY) _btnApplyCurves.Top = btnY;
    }

    private string FormatWindowTitle()
    {
        var baseTitle = Loc.Get("NH_FansWindowTitle");
        return _engine.IsSimulationMode && !string.IsNullOrWhiteSpace(_engine.SimulationTag)
            ? $"{baseTitle} {_engine.SimulationTag}"
            : baseTitle;
    }

    public void ApplyLocalization()
    {
        Text = FormatWindowTitle();
        _leftTabs.SetTabs(Loc.Get("NH_TabCpu"), Loc.Get("NH_TabGpu"), Loc.Get("NH_TabPawn"));
        UpdateCpuContextHeader();

        if (_lblSmuPresets != null)
        {
            string[] presetLocKeys =
            {
                "NH_PresetCool",
                "NH_PresetQuiet",
                "NH_PresetBalanced",
                "NH_PresetPerf",
                "NH_PresetMax"
            };
            for (int i = 0; i < _smuPresetBtns.Length; i++)
            {
                var btn = _smuPresetBtns[i];
                if (btn == null) continue;
                string label = Loc.Get(presetLocKeys[i]);
                btn.Text = label;
                if (AmdRyzenSmuManager.TryGetPreset(_smuPresetKeys[i], out var lim))
                {
                    btn.SubText = Loc.IsRussian ? $"{lim.StapmWatts} Вт" : $"{lim.StapmWatts}W";
                    _toolTip.SetToolTip(
                        btn,
                        string.Format(
                            Loc.Get("NH_SmuPresetTooltip"),
                            label,
                            lim.StapmWatts,
                            lim.SlowPptWatts,
                            lim.FastPptWatts,
                            lim.TempLimitC));
                }
            }
            _lblStapmTitle!.Text = Loc.Get("NH_SmuStapm");
            _lblSlowTitle!.Text = Loc.Get("NH_SmuSlow");
            _lblFastTitle!.Text = Loc.Get("NH_SmuFast");
            _lblCpuTempTitle!.Text = Loc.Get("NH_SmuTemp");
            if (_chkSmuAuto != null)
            {
                _chkSmuAuto.Text = Loc.Get("NH_AutoApply");
                _toolTip.SetToolTip(_chkSmuAuto, Loc.Get("NH_TipSmuAuto"));
            }
        }

        if (_lblIntelHeader != null)
        {
            _lblIntelHeader.Text = Loc.Get("NH_IntelCapHeader");
            _lblPl1Title!.Text = Loc.Get("NH_IntelPl1");
            _lblPl2Title!.Text = Loc.Get("NH_IntelPl2");
        }

        if (_lblCpuStockNotice != null)
            _lblCpuStockNotice.Text = Loc.Get("NH_CpuStockNotice");

        _lblEppTitle.Text = Loc.Get("NH_WinPowerMode");
        _lblBoostTitle.Text = Loc.Get("NH_CpuBoost");
        if (_lblWinOverlayWarn != null)
        {
            string warnText = Loc.Get("NH_WinOverlayBestPerfWarn");
            _lblWinOverlayWarn.Text = warnText;
            _toolTip.SetToolTip(_lblWinOverlayWarn, warnText);
        }
        SyncEppSelection(GetSelectedEppPercent());
        SyncBoostSelection(GetSelectedBoostMode(), _lastBoostOptions);
        LayoutCpuBottomSection();
        _btnApplyCpu.Text = Loc.Get("NH_Apply");
        if (_btnResetCpu != null) _btnResetCpu.Text = Loc.Get("NH_Reset");

        if (_lblNoGpuNotice != null)
        {
            _lblNoGpuNotice.Text = Loc.Get("NH_GpuNotDetected");
        }
        else
        {
            _lblCoreOcTitle!.Text = Loc.Get("NH_GpuCoreOc");
            _lblMemOcTitle!.Text = Loc.Get("NH_GpuMemOc");
            _lblGpuTempTitle!.Text = Loc.Get("NH_GpuTempTarget");
            _lblGpuCapTitle!.Text = Loc.Get("NH_GpuClockCap");
            _lblGpuWhisper!.Text = Loc.Get("NH_GpuWhisper");
            _btnApplyGpu!.Text = Loc.Get("NH_Apply");
            _btnResetGpu!.Text = Loc.Get("NH_Reset");
        }

        _hdrPawnDriver.Title = Loc.Get("NH_PawnDriverSection");
        _btnPawnStart.Text = Loc.Get("NH_PawnStart");
        _btnPawnStop.Text = Loc.Get("NH_PawnStop");
        _btnPawnDownload.Text = Loc.Get("NH_PawnDownload");
        _lblAutoAc.Text = Loc.Get("NH_AutoAntiCheat");
        _lblAntiThrottle.Text = Loc.Get("NH_AntiThrottle");
        _lblAtTempTitle.Text = Loc.Get("NH_AntiThrottleThresh");
        _lblFanRamp.Text = Loc.Get("NH_FanRampLabel");

        bool prevSuppress = _suppressUi;
        _suppressUi = true;
        try
        {
            int prevRamp = Math.Max(0, _cmbFanRamp.SelectedIndex);
            _cmbFanRamp.Items.Clear();
            _cmbFanRamp.Items.AddRange(new object[]
            {
                Loc.Get("Loc_RampOff"),
                Loc.Get("Loc_RampGentle"),
                Loc.Get("Loc_RampBalanced"),
                Loc.Get("Loc_RampFast")
            });
            _cmbFanRamp.SelectedIndex = Math.Min(prevRamp, _cmbFanRamp.Items.Count - 1);

            int prevProf = Array.IndexOf(_profileItems, _editingProfile);
            _cmbCurveProfile.Items.Clear();
            foreach (var prof in _profileItems)
                _cmbCurveProfile.Items.Add(LocalizedModeName(prof));
            _cmbCurveProfile.SelectedIndex = Math.Max(0, prevProf);
        }
        finally
        {
            _suppressUi = prevSuppress;
        }

        _hdrCurves.Title = Loc.Get("NH_FanCurvesTitle");
        _btnFanAuto.Text = Loc.Get("NH_FanAuto");
        _btnFanMax.Text = Loc.Get("NH_FanMax");
        _btnFanCustom.Text = Loc.Get("NH_FanCustom");
        _btnCoolBoost.Text = Loc.Get("NH_CoolBoost");
        _lblFansLockedHint.Text = Loc.Get("Loc_QuietFansLockedHint");
        _cpuCanvas.Title = Loc.Get("NH_CpuFanGraph");
        _gpuCanvas.Title = Loc.Get("NH_GpuFanGraph");
        _btnResetCurves.Text = Loc.Get("NH_ResetCurves");
        _btnApplyCurves.Text = Loc.Get("NH_ApplyCurves");

        _toolTip.SetToolTip(_cmbEpp, Loc.Get("NH_TipEpp"));
        _toolTip.SetToolTip(_cmbBoost, Loc.Get("Loc_BoostModeTip"));
        _toolTip.SetToolTip(_tglAutoAc, Loc.Get("NH_TipAutoAc"));
        _toolTip.SetToolTip(_tglAntiThrottle, Loc.Get("NH_TipAntiThrottle"));
        _toolTip.SetToolTip(_cmbFanRamp, Loc.Get("Loc_RampTooltip"));
        _toolTip.SetToolTip(_cmbCurveProfile, Loc.Get("NH_TipCurveProfile"));
        _toolTip.SetToolTip(_btnFanAuto, Loc.Get("NH_TipFanAuto"));
        _toolTip.SetToolTip(_btnFanMax, Loc.Get("NH_TipFanMax"));
        _toolTip.SetToolTip(_btnFanCustom, Loc.Get("NH_TipFanCustom"));
        _toolTip.SetToolTip(_btnCoolBoost, Loc.Get("Loc_CoolBoostTip"));
        _toolTip.SetToolTip(_cpuCanvas, Loc.Get("Loc_FanCurveTip"));
        _toolTip.SetToolTip(_gpuCanvas, Loc.Get("Loc_FanCurveTip"));

        UpdateGpuSliderLabels();
    }

    public override void ApplyTheme()
    {
        base.ApplyTheme();
        var p = NTheme.Current;
        if (_pnlCpu != null) _pnlCpu.BackColor = p.Surface;
        if (_pnlGpu != null) _pnlGpu.BackColor = p.Surface;
        if (_pnlPawn != null) _pnlPawn.BackColor = p.Surface;
        if (_vertDivider != null) _vertDivider.BackColor = p.Divider;
        if (_lblFansLockedHint != null) _lblFansLockedHint.ForeColor = NTheme.WarningOnSurface(p);
        if (_lblWinOverlayWarn != null) _lblWinOverlayWarn.ForeColor = NTheme.WarningOnSurface(p);
        if (_lblCpuExtTelemetry != null)
        {
            _lblCpuExtTelemetry.BackColor = p.Card;
            _lblCpuExtTelemetry.ForeColor = p.TextPrimary;
        }
        if (_lblGpuLiveCard != null)
        {
            _lblGpuLiveCard.BackColor = p.Card;
            _lblGpuLiveCard.ForeColor = p.TextPrimary;
        }
        SetSecondaryColors(_pnlCpu, p);
        SetSecondaryColors(_pnlGpu, p);
        SetSecondaryColors(_pnlPawn, p);
    }

    private static void SetSecondaryColors(Control? parent, NPalette p)
    {
        if (parent == null) return;
        foreach (Control c in parent.Controls)
        {
            if (c is Label lbl && lbl.Tag is not ("card" or "overlay-warn"))
                lbl.ForeColor = lbl.Font.Bold ? p.TextPrimary : p.TextSecondary;
        }
    }

    public void LoadStateFromEngine() => LoadStateFromEngine(forceReload: true);

    private void LoadStateFromEngine(bool forceReload)
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action(() => LoadStateFromEngine(forceReload))); } catch { }
            return;
        }

        bool shouldRefreshWinPower = false;
        _suppressUi = true;
        try
        {
            var profile = _engine.CurrentProfile;
            UpdateCpuContextHeader();
            if (!_profileItems.Contains(_editingProfile))
                _editingProfile = _profileItems[0];
            int profIdx = Array.IndexOf(_profileItems, _editingProfile);
            if (profIdx >= 0 && _cmbCurveProfile.SelectedIndex != profIdx)
                _cmbCurveProfile.SelectedIndex = profIdx;

            if (_engine.IsAmdCpu)
            {
                var smu = AmdRyzenSmuManager.LoadFor(profile, !_engine.IsAcPower);
                SetSmuSliders(smu);
                if (_chkSmuAuto != null)
                    _chkSmuAuto.Checked = AmdRyzenSmuManager.IsManaged;
            }
            else if (_engine.IsIntelCpu && _sldPl1 != null && _sldPl2 != null)
            {
                if (forceReload || _lastIntelLoadedProfile != profile)
                {
                    _lastIntelLoadedProfile = profile;
                    LoadIntelCapState(profile);
                }
            }

            if (UsePreviewWindowsPowerDefaults)
            {
                if (_cmbEpp.SelectedIndex < 0) SyncEppSelection(50);
                if (_cmbBoost.SelectedIndex < 0) SyncBoostSelection(4);
                _lastWinPowerAc = _engine.IsAcPower;
                UpdateWindowsOverlayWarning(_engine.IsAcPower);
            }
            else if (forceReload || _lastWinPowerAc != _engine.IsAcPower)
            {
                shouldRefreshWinPower = true;
            }

            if (_engine.HasNvidiaGpu && _sldCoreOc != null && _sldMemOc != null && _sldGpuTemp != null && _sldGpuCap != null)
            {
                _sldCoreOc.Value = Math.Clamp(NvidiaGpuManager.SavedCoreOffset(profile), -250, 250);
                _sldMemOc.Value = Math.Clamp(NvidiaGpuManager.SavedMemoryOffset(profile), -500, 1000);
                var savedT = GpuThermalTarget.SavedFor(profile);
                _sldGpuTemp.Value = Math.Clamp(savedT > 0 ? savedT : 87, 70, 87);
                var savedCap = GpuClockLimit.SavedFor(profile);
                _sldGpuCap.Value = savedCap >= 1000 ? Math.Clamp(savedCap, 1000, 2550) : 0;
                UpdateGpuSliderLabels();
                if (_tglGpuWhisper != null) _tglGpuWhisper.Checked = _engine.WhisperModeEnabled;
            }

            _tglAutoAc.Checked = AutoAntiCheatManager.IsEnabled;
            _tglAntiThrottle.Checked = _engine.AntiThrottleEnabled;
            _sldAtTemp.Value = Math.Clamp(_engine.AntiThrottleThresholdC, _sldAtTemp.Minimum, _sldAtTemp.Maximum);
            _lblAtTempVal.Text = $"{_sldAtTemp.Value} °C";

            var ramp = SettingsManager.Get(NHelperEngine.FanRampPresetKey, "Balanced");
            _cmbFanRamp.SelectedIndex = ramp switch { "Off" => 0, "Gentle" => 1, "Fast" => 3, _ => 2 };

            _btnCoolBoost.Visible = _engine.CoolBoostSupported;
            _btnCoolBoost.Active = _engine.CoolBoostSupported && _engine.CoolBoostEnabled;

            bool fansLocked = _engine.IsFanModeLocked;
            _lblFansLockedHint.Visible = fansLocked;
            _lblFansLockedHint.ForeColor = NTheme.WarningOnSurface(NTheme.Current);
            UpdateRightFanLayout(fansLocked);

            if (fansLocked)
            {
                _btnFanAuto.Active = true;
                _btnFanMax.Active = false;
                _btnFanCustom.Active = false;
                _btnFanMax.Enabled = false;
                _btnFanCustom.Enabled = false;
                _cpuCanvas.Interactive = false;
                _gpuCanvas.Interactive = false;
            }
            else
            {
                _btnFanMax.Enabled = true;
                _btnFanCustom.Enabled = true;
                _btnFanAuto.Active = _engine.CurrentFanMode == AppFanMode.Auto;
                _btnFanMax.Active = _engine.CurrentFanMode == AppFanMode.Max;
                _btnFanCustom.Active = _engine.CurrentFanMode == AppFanMode.Custom;

                bool editable = _engine.CurrentFanMode == AppFanMode.Custom || _engine.IsPreviewMode;
                _cpuCanvas.Interactive = editable;
                _gpuCanvas.Interactive = editable;
            }

            LoadCurvesFor(_editingProfile);
            UpdateTelemetry(_engine.Telemetry);
        }
        finally
        {
            _suppressUi = false;
        }

        if (shouldRefreshWinPower)
            _ = LoadWindowsPowerState();
    }

    private void LoadIntelCapState(PowerProfile profile)
    {
        if (_sldPl1 == null || _sldPl2 == null || _lblIntelHint == null) return;

        int version = ++_intelCapLoadVersion;

        if (_engine.IsPreviewMode)
        {
            int maxPl1 = _engine.Telemetry.IntelAskPl1W ?? 65;
            int maxPl2 = _engine.Telemetry.IntelAskPl2W ?? 115;
            int curPl1 = _engine.Telemetry.IntelPl1W ?? 45;
            int curPl2 = _engine.Telemetry.IntelPl2W ?? 80;
            string modeName = LocalizedModeName(profile);
            string hint = Loc.IsRussian
                ? $"Потолок прошивки для {modeName}: PL1 {maxPl1}W / PL2 {maxPl2}W (безопасное снижение)."
                : $"Firmware ceiling for {modeName}: PL1 {maxPl1}W / PL2 {maxPl2}W (lower-only safe cap).";
            ApplyIntelCapUi(maxPl1, maxPl2, curPl1, curPl2, writable: true, hint);
            return;
        }

        _ = LoadIntelCapStateHardwareAsync(profile, version);
    }

    private async Task LoadIntelCapStateHardwareAsync(PowerProfile profile, int version)
    {
        try
        {
            var result = await Task.Run(() =>
            {
                int maxPl1 = 65;
                int maxPl2 = 115;
                int curPl1 = 45;
                int curPl2 = 80;
                bool writable = true;
                string hint;

                if (!PawnIo.Answers)
                {
                    writable = false;
                    hint = Loc.Get("NH_IntelNoPawnHint");
                }
                else if (!CpuPowerCap.IsWritable())
                {
                    writable = false;
                    hint = Loc.Get("NH_IntelMsrLocked");
                }
                else
                {
                    var ceilings = CpuPowerCap.Ceilings(profile);
                    if (ceilings is { Pl1: >= CpuPowerCap.FloorWatts, Pl2: >= CpuPowerCap.FloorWatts } c)
                    {
                        maxPl1 = c.Pl1;
                        maxPl2 = c.Pl2;
                    }
                    var saved = CpuPowerCap.SavedFor(profile);
                    var applied = CpuPowerCap.Applied();
                    curPl1 = saved.Pl1 > 0 ? saved.Pl1 : applied?.Pl1 ?? maxPl1;
                    curPl2 = saved.Pl2 > 0 ? saved.Pl2 : applied?.Pl2 ?? maxPl2;
                    hint = Loc.IsRussian
                        ? $"Потолок прошивки: PL1 {maxPl1}W / PL2 {maxPl2}W. Лимиты ограничены сверху запросом EC."
                        : $"Firmware ceiling: PL1 {maxPl1}W / PL2 {maxPl2}W. Caps never exceed firmware limits.";
                }

                return (maxPl1, maxPl2, curPl1, curPl2, writable, hint);
            });

            if (IsDisposed || version != _intelCapLoadVersion) return;
            ApplyIntelCapUi(result.maxPl1, result.maxPl2, result.curPl1, result.curPl2, result.writable, result.hint);
        }
        catch (Exception ex)
        {
            if (version == _intelCapLoadVersion)
                _lastIntelLoadedProfile = null;
            Logger.Warn("UI: LoadIntelCapStateHardwareAsync failed.", ex);
        }
    }

    internal void ApplyIntelCapUi(int maxPl1, int maxPl2, int curPl1, int curPl2, bool writable, string hint)
    {
        if (_sldPl1 == null || _sldPl2 == null || _lblIntelHint == null) return;

        bool prevSuppress = _suppressUi;
        _suppressUi = true;
        try
        {
            _intelCapWritable = writable;
            _lblIntelHint.Text = hint;
            _sldPl1.Maximum = Math.Max(CpuPowerCap.FloorWatts + 5, maxPl1);
            _sldPl2.Maximum = Math.Max(CpuPowerCap.FloorWatts + 5, maxPl2);
            _sldPl1.Value = Math.Clamp(curPl1, _sldPl1.Minimum, _sldPl1.Maximum);
            _sldPl2.Value = Math.Clamp(curPl2, _sldPl2.Minimum, _sldPl2.Maximum);
            _lblPl1Val!.Text = $"{_sldPl1.Value} W";
            _lblPl2Val!.Text = $"{_sldPl2.Value} W";

            _sldPl1.Enabled = writable;
            _sldPl2.Enabled = writable;
            _btnApplyCpu.Enabled = !_applyingCpu;
            if (_btnResetCpu != null) _btnResetCpu.Enabled = writable;
        }
        finally
        {
            _suppressUi = prevSuppress;
        }
    }

    private void LoadCurvesFor(PowerProfile profile)
    {
        _cpuCanvas.SetPoints(_engine.GetCpuCurve(profile));
        _gpuCanvas.SetPoints(_engine.GetGpuCurve(profile));
    }

    private void UpdateTelemetry(NTelemetrySnapshot t)
    {
        _cpuCanvas.UpdateLiveSensor(t.CpuTempC > 0 ? t.CpuTempC : null, t.CpuRpm > 0 ? t.CpuRpm : null);
        _gpuCanvas.UpdateLiveSensor(t.GpuTempC > 0 ? t.GpuTempC : null, t.GpuRpm > 0 ? t.GpuRpm : null);

        if (_engine.IsAmdCpu)
        {
            var vc = t.CpuVcoreV is > 0.2 ? $"{t.CpuVcoreV.Value.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}V" : "--";
            var pm = t.PmStapmW is > 0 ? $"PM {t.PmStapmW.Value:0}/{t.PmSlowW ?? 0:0}/{t.PmFastW ?? 0:0}W" : "PM --";
            var igpu = t.IgpuLoadPct.HasValue
                ? $"{_engine.IgpuName} {t.IgpuLoadPct.Value}%{(t.IgpuVramUsedMb is > 0 ? $" ({t.IgpuVramUsedMb}MB)" : "")}"
                : $"{_engine.IgpuName} --";
            _lblCpuExtTelemetry.Text = $"Vcore {vc} · {pm} · {igpu}";
        }
        else if (_engine.IsIntelCpu)
        {
            var msr = t.IntelPl1W is > 0 ? $"MSR {t.IntelPl1W}/{t.IntelPl2W ?? 0}W" : "MSR --";
            var ask = t.IntelAskPl1W is > 0 ? $"Ask {t.IntelAskPl1W}/{t.IntelAskPl2W ?? 0}W" : "Ask --";
            _lblCpuExtTelemetry.Text = $"{_engine.CpuName} · {msr} · {ask}";
        }
        else
        {
            var clk = t.CpuClockMhz is > 0 ? $"{t.CpuClockMhz} MHz" : "--";
            _lblCpuExtTelemetry.Text = $"{_engine.CpuName} · {clk}";
        }

        if (!_engine.HasNvidiaGpu)
        {
            _lblGpuLiveCard.Text = $"{_engine.IgpuName} · {Loc.Get("NH_GpuIntegrated")}";
        }
        else
        {
            _lblGpuLiveCard.Text = t.GpuSleepingD3
                ? $"{_engine.GpuName} · {Loc.Get("NH_GpuD3Sleep")} · {t.GpuTempC}°C"
                : $"{_engine.GpuName} · {t.GpuTempC}°C · {t.GpuClockMhz ?? 0} MHz · {t.GpuWatts?.ToString("0") ?? "--"}W";
        }

        string backend = _engine.IsAmdCpu ? "SMU + MSR" : _engine.IsIntelCpu ? "MSR + MCHBAR" : Loc.Get("NH_PawnBackendDriver");
        _lblPawnStatus.Text = t.PawnState switch
        {
            PawnIoDriverState.Running => $"● {Loc.Get("NH_StatusPawnOk")} ({_engine.CpuName} · {backend})",
            PawnIoDriverState.PausedForAntiCheat => $"● {Loc.Get("NH_StatusPawnPaused")}",
            _ => $"● {Loc.Get("NH_StatusPawnOff")}"
        };
        _btnPawnDownload.Visible = t.PawnState == PawnIoDriverState.NotInstalled;
    }

    private void OnTelemetryUpdated(NTelemetrySnapshot t)
    {
        if (IsDisposed || !_isVisible) return;
        try
        {
            BeginInvoke(new Action(() =>
            {
                if (IsDisposed || !Visible) return;
                UpdateTelemetry(t);
            }));
        }
        catch { }
    }

    private void OnStateChanged()
    {
        if (IsDisposed) return;
        if (InvokeRequired)
        {
            if (!_isVisible) return;
            try
            {
                BeginInvoke(new Action(() =>
                {
                    if (IsDisposed || !Visible) return;
                    LoadStateFromEngine(forceReload: false);
                }));
            }
            catch { }
            return;
        }

        if (!Visible) return;
        LoadStateFromEngine(forceReload: false);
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
                LoadStateFromEngine();
            }));
        }
        catch { }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _engine.TelemetryUpdated -= OnTelemetryUpdated;
            _engine.StateChanged -= OnStateChanged;
            AppEvents.AppearanceChanged -= OnAppearanceOrLangChanged;
            AppEvents.LanguageChanged -= OnAppearanceOrLangChanged;
            _toolTip.Dispose();
        }
        base.Dispose(disposing);
    }
}
