using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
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
using NHelper.Ui.Dialogs;

namespace NHelper.Ui;

/// <summary>
/// Clean 5-tab secondary settings window ("Extra") housing all power-user features:
/// 1. Profiles & Scenes · 2. Hotkeys · 3. OSD Overlay · 4. System & Services · 5. Look & Backup.
/// </summary>
public sealed class ExtraForm : NForm
{
    private readonly NHelperEngine _engine;
    private readonly Action _testOsdCallback;
    private bool _suppressUi;
    private readonly object _usbChargingGate = new();
    private (bool Enabled, int Floor)? _pendingUsbCharging;
    private bool _usbChargingInFlight;
    private long _usbChargingVersion;
    internal Func<bool, int, bool>? UsbChargingWriterOverride { get; set; }
    internal Func<Task<AcerServiceManager.AcerServiceOperationResult>>? AcerDisableServicesOverride { get; set; }
    internal Func<Task<AcerServiceManager.AcerServiceOperationResult>>? AcerRestoreServicesOverride { get; set; }
    internal Func<bool>? BootLogoSupportReaderOverride { get; set; }
    internal bool IsBootLogoButtonEnabledForTest => _btnBootLogo.Enabled;
    private int _bootLogoProbeState;
    private int _bootLogoSupportState;
    private bool _micPinInFlight;
    private int _activeTabIndex;
    private int _acerStateLoadVersion;
    private IReadOnlyList<AcerServiceManager.AcerServiceInfo>? _lastAcerServices;
    private readonly ToolTip _toolTip = new();
    private Font? _labelRegularFont;
    private Font? _labelBoldFont;
    private Font? _listFont;
    private Font? _acListFont;

    private NTabStrip _tabs = null!;
    private readonly Panel[] _pages = new Panel[5];

    // Tab 0: Profiles & Scenes
    private NSectionHeader _hdrAppProfiles = null!;
    private NToggle _tglAppProfiles = null!;
    private ListBox _lstRules = null!;
    private TextBox _txtRuleExe = null!;
    private NTileButton _btnBrowseExe = null!;
    private NTileButton _btnPickRunning = null!;
    private ContextMenuStrip? _runningAppsMenu;
    private NComboBox _cmbRuleProfile = null!;
    private NComboBox _cmbRuleHz = null!;
    private NComboBox _cmbRuleSmu = null!;
    private CheckBox _chkRuleOverdrive = null!;
    private CheckBox _chkRuleWinLock = null!;
    private NTileButton _btnAddRule = null!;
    private NTileButton _btnDelRule = null!;
    private NSectionHeader _hdrScenes = null!;
    private ListBox _lstScenes = null!;
    private NTileButton _btnApplyScene = null!;
    private NTileButton _btnEditScene = null!;
    private NTileButton _btnAddScene = null!;
    private NTileButton _btnDelScene = null!;
    private Label _lblAutoAcScene = null!;
    private NComboBox _cmbAutoAcScene = null!;
    private Label _lblAutoDcScene = null!;
    private NComboBox _cmbAutoDcScene = null!;
    private List<AppProfileRule> _rules = new();
    private List<Scene> _scenes = new();
    private int[] _ruleHzOptions = { 0, 60, 165 };

    // Tab 1: Hotkeys
    private Label _lblNitroKey = null!;
    private NComboBox _cmbNitroKey = null!;
    private NSectionHeader _hdrHotkeys = null!;
    private readonly (string RegKey, Label Label, NTileButton CaptureBtn, NTileButton ClearBtn, NTileButton ResetBtn)[] _hotkeyRows =
        new (string, Label, NTileButton, NTileButton, NTileButton)[6];
    private Label _lblHotkeyHint = null!;
    private int _capturingRow = -1;

    // Tab 2: Overlay & OSD
    private Label _lblOverlayEnable = null!;
    private NToggle _tglOverlay = null!;
    private Label _lblOverlayStyle = null!;
    private NComboBox _cmbOverlayStyle = null!;
    private Label _lblOverlayColorMode = null!;
    private NComboBox _cmbOverlayColorMode = null!;
    private Label _lblOverlayCorner = null!;
    private NComboBox _cmbCorner = null!;
    private Label _lblOverlayOpacity = null!;
    private NSlider _sldOverlayOpacity = null!;
    private Label _lblOverlayOpacityVal = null!;
    private Label _lblOverlayScale = null!;
    private NSlider _sldOverlayScale = null!;
    private Label _lblOverlayScaleVal = null!;
    private Label _lblOverlayMetrics = null!;
    private CheckBox _chkOverlayCpu = null!;
    private CheckBox _chkOverlayGpu = null!;
    private CheckBox _chkOverlayIgpu = null!;
    private CheckBox _chkOverlayFans = null!;
    private CheckBox _chkOverlayPowerClock = null!;
    private CheckBox _chkOverlayShowGraph = null!;
    private CheckBox _chkOverlayShowLoadBars = null!;
    private Label _lblOsdToasts = null!;
    private NToggle _tglOsdToasts = null!;
    private Label _lblFnOsd = null!;
    private NToggle _tglFnOsd = null!;
    private NTileButton _btnTestOsd = null!;
    private Label _lblOverlayNote = null!;

    // Tab 3: System & Services
    private NSectionHeader _hdrAcerServices = null!;
    private Label _lblAcerStatus = null!;
    private NTileButton _btnAcerStop = null!;
    private NTileButton _btnAcerStart = null!;
    private Label _lblAcList = null!;
    private TextBox _txtAcList = null!;
    private NTileButton _btnSaveAcList = null!;
    private Label _lblUsbCharge = null!;
    private NToggle _tglUsbCharge = null!;
    private NComboBox _cmbUsbFloor = null!;
    private Label _lblKeepAwake = null!;
    private NToggle _tglKeepAwake = null!;
    private Label _lblMicPin = null!;
    private NToggle _tglMicPin = null!;
    private NComboBox _cmbMicLevel = null!;
    private Label _lblBatteryHealth = null!;
    private Label _lblSystemSummary = null!;
    private NTileButton _btnBios = null!;
    private NTileButton _btnBootLogo = null!;
    private NTileButton _btnLogs = null!;
    private NTileButton _btnDiag = null!;

    // Tab 4: Look & Backup
    private Label _lblTheme = null!;
    private NComboBox _cmbTheme = null!;
    private Label _lblAccent = null!;
    private NComboBox _cmbAccent = null!;
    private Label _lblLang = null!;
    private NComboBox _cmbLang = null!;
    private Label _lblTrayStyle = null!;
    private NComboBox _cmbTrayStyle = null!;
    private Label _lblAutoHide = null!;
    private NToggle _tglAutoHide = null!;
    private Label _lblPopupFadeIn = null!;
    private NToggle _tglPopupFadeIn = null!;
    private NSectionHeader _hdrBackup = null!;
    private NTileButton _btnExportJson = null!;
    private NTileButton _btnImportJson = null!;
    private Label _lblBackupStatus = null!;
    private NSectionHeader _hdrUpdates = null!;
    private Label _lblUpdatesInfo = null!;
    private NTileButton _btnCheckUpdates = null!;
    private NTileButton _btnOpenGitHub = null!;
    private NTileButton _btnOpenSponsors = null!;

    private static readonly string[] OverlayCornerKeys =
    {
        "TopLeft",
        "TopRight",
        "BottomLeft",
        "BottomRight"
    };

    private static readonly string[] HotkeyKeys =
    {
        "Hotkey_Dashboard",
        "Hotkey_Overlay",
        "Hotkey_MuteMic",
        "Hotkey_WinLock",
        "Hotkey_CycleMode",
        "Hotkey_NvidiaApp"
    };

    public ExtraForm(NHelperEngine engine, Action testOsdCallback)
    {
        _engine = engine;
        _testOsdCallback = testOsdCallback;
        ShowInTaskbar = false;
        Text = FormatWindowTitle();

        BuildLayout();
        ApplyLocalization();
        ApplyTheme();
        LoadAllData();

        AppEvents.AppearanceChanged += OnAppearanceOrLangChanged;
        AppEvents.LanguageChanged += OnAppearanceOrLangChanged;
    }

    public void SelectTab(int index) => _tabs.SelectedIndex = Math.Clamp(index, 0, _pages.Length - 1);

    public void PositionNear(Form anchor)
    {
        var wa = Screen.FromControl(anchor).WorkingArea;
        int x = anchor.Left - Width - S(8);
        if (x < wa.Left + S(8)) x = wa.Left + (wa.Width - Width) / 2;
        int y = Math.Clamp(anchor.Bottom - Height, wa.Top + S(8), Math.Max(wa.Top + S(8), wa.Bottom - Height - S(8)));
        var target = new Point(x, y);
        if (Location != target)
            Location = target;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (_capturingRow >= 0 && _capturingRow < _hotkeyRows.Length)
        {
            e.SuppressKeyPress = true;
            e.Handled = true;

            if (e.KeyCode == Keys.Escape && e.Modifiers == Keys.None)
            {
                _capturingRow = -1;
                RefreshHotkeyLabels();
                return;
            }

            if ((e.KeyCode == Keys.Back || e.KeyCode == Keys.Delete) && e.Modifiers == Keys.None)
            {
                HotkeyDefaults.ClearBinding(_hotkeyRows[_capturingRow].RegKey);
                _capturingRow = -1;
                AppEvents.RaiseHotkeysChanged();
                RefreshHotkeyLabels();
                return;
            }

            if (HotkeyBinding.IsModifierKey(e.KeyCode)) return;

            uint mods = HotkeyBinding.ModifiersFromKeys(e.Modifiers);
            uint vk = (uint)e.KeyCode;
            var encoded = HotkeyBinding.Create(mods, vk);
            SettingsManager.Save(_hotkeyRows[_capturingRow].RegKey, encoded);
            ClearDuplicateHotkeys(_hotkeyRows[_capturingRow].RegKey, encoded);
            _capturingRow = -1;
            AppEvents.RaiseHotkeysChanged();
            RefreshHotkeyLabels();
            return;
        }

        base.OnKeyDown(e);
        if (e.KeyCode == Keys.Escape)
        {
            Close();
            e.Handled = true;
        }
    }

    private void BuildLayout()
    {
        int w = S(640);
        int h = S(596);
        int pad = S(14);
        int cw = w - pad * 2;
        ClientSize = new Size(w, h);

        _tabs = new NTabStrip { Location = new Point(pad, pad), Size = new Size(cw, S(34)) };
        _tabs.SelectedIndexChanged += (_, _) => ShowTab(_tabs.SelectedIndex);
        Controls.Add(_tabs);

        var pageRect = new Rectangle(pad, pad + S(44), cw, h - pad * 2 - S(44));
        for (int i = 0; i < _pages.Length; i++)
        {
            _pages[i] = new NBufferedPanel { Bounds = pageRect, BackColor = Color.Transparent, Visible = i == 0 };
            Controls.Add(_pages[i]);
        }

        BuildTabProfiles(cw);
        BuildTabHotkeys(cw);
        BuildTabOverlay(cw);
        BuildTabSystem(cw);
        BuildTabLookBackup(cw);
    }

    private void ShowTab(int index)
    {
        index = Math.Clamp(index, 0, _pages.Length - 1);
        if (_activeTabIndex == index) return;
        _activeTabIndex = index;
        if (_capturingRow >= 0)
        {
            _capturingRow = -1;
            RefreshHotkeyLabels();
        }
        SuspendLayout();
        try
        {
            for (int i = 0; i < _pages.Length; i++)
                _pages[i].Visible = i == index;
        }
        finally
        {
            ResumeLayout(true);
        }
    }

    private void BuildTabProfiles(int w)
    {
        var p = _pages[0];
        int y = 0;

        _hdrAppProfiles = new NSectionHeader { Location = new Point(0, y), Size = new Size(w - S(50), S(22)), IconKind = NIconKind.AppProfiles };
        _tglAppProfiles = new NToggle { Location = new Point(w - S(42), y), Size = new Size(S(40), S(22)) };
        _tglAppProfiles.CheckedChanged += (_, _) =>
        {
            if (_suppressUi) return;
            AppProfileStore.SetEnabled(_tglAppProfiles.Checked);
            AppEvents.RaiseAppProfilesChanged();
        };
        p.Controls.Add(_hdrAppProfiles);
        p.Controls.Add(_tglAppProfiles);
        y += S(28);

        _lstRules = new ListBox
        {
            Location = new Point(0, y),
            Size = new Size(w, S(96)),
            Font = _listFont ??= TrackFont(new Font("Segoe UI", 8.8f)),
            IntegralHeight = false
        };
        p.Controls.Add(_lstRules);
        y += S(102);

        // Row 1: Pick game easily via Browse .exe or Running Apps menu
        _btnBrowseExe = new NTileButton
        {
            Location = new Point(0, y),
            Size = new Size(S(142), S(28)),
            TileLayout = NTileLayout.TextOnly,
            Secondary = true,
            ActiveColor = Color.Empty,
            CornerRadius = 6
        };
        _btnBrowseExe.Click += OnBrowseGameExeClick;

        _btnPickRunning = new NTileButton
        {
            Location = new Point(S(148), y),
            Size = new Size(S(168), S(28)),
            TileLayout = NTileLayout.TextOnly,
            Secondary = true,
            ActiveColor = Color.Empty,
            CornerRadius = 6
        };
        _btnPickRunning.Click += OnPickRunningAppClick;

        _txtRuleExe = new TextBox
        {
            Location = new Point(S(322), y + S(2)),
            Size = new Size(w - S(322), S(25)),
            PlaceholderText = "cs2.exe"
        };

        p.Controls.Add(_btnBrowseExe);
        p.Controls.Add(_btnPickRunning);
        p.Controls.Add(_txtRuleExe);
        y += S(34);

        // Row 2: Mode + Hz + SMU + Overdrive + WinLock + Add / Delete
        _cmbRuleProfile = new NComboBox { Location = new Point(0, y), Size = new Size(S(102), S(28)) };
        _cmbRuleHz = new NComboBox { Location = new Point(S(106), y), Size = new Size(S(80), S(28)) };
        var hzList = new List<int> { 0 };
        hzList.AddRange(_engine.SupportedRefreshRates.Where(r => r > 0).Distinct().OrderBy(r => r));
        _ruleHzOptions = hzList.ToArray();
        _cmbRuleHz.Items.Add(Loc.Get("NH_RuleAutoHz"));
        foreach (var r in _ruleHzOptions.Skip(1))
            _cmbRuleHz.Items.Add($"{r} Hz");
        _cmbRuleHz.SelectedIndex = 0;

        _cmbRuleSmu = new NComboBox { Location = new Point(S(190), y), Size = new Size(S(96), S(28)), Enabled = _engine.IsAmdCpu };
        _cmbRuleSmu.SelectedIndex = 0;

        _chkRuleOverdrive = new CheckBox
        {
            Location = new Point(S(292), y + S(4)),
            Size = new Size(S(46), S(20)),
            Text = "OD",
            Enabled = _engine.LcdOverdriveSupported
        };
        _chkRuleWinLock = new CheckBox { Location = new Point(S(340), y + S(4)), Size = new Size(S(78), S(20)), Text = "WinLock" };

        _btnAddRule = new NTileButton
        {
            Location = new Point(w - S(186), y),
            Size = new Size(S(96), S(28)),
            TileLayout = NTileLayout.TextOnly,
            AccentFilled = true,
            ActiveColor = Color.Empty,
            CornerRadius = 6
        };
        _btnAddRule.Click += OnAddRuleClick;

        _btnDelRule = new NTileButton
        {
            Location = new Point(w - S(84), y),
            Size = new Size(S(84), S(28)),
            TileLayout = NTileLayout.TextOnly,
            Secondary = true,
            CornerRadius = 6
        };
        _btnDelRule.Click += OnDeleteRuleClick;

        p.Controls.Add(_cmbRuleProfile);
        p.Controls.Add(_cmbRuleHz);
        p.Controls.Add(_cmbRuleSmu);
        p.Controls.Add(_chkRuleOverdrive);
        p.Controls.Add(_chkRuleWinLock);
        p.Controls.Add(_btnAddRule);
        p.Controls.Add(_btnDelRule);
        y += S(38);

        // Scenes
        _hdrScenes = new NSectionHeader { Location = new Point(0, y), Size = new Size(w, S(22)), IconKind = NIconKind.Spark };
        p.Controls.Add(_hdrScenes);
        y += S(26);

        _lstScenes = new ListBox
        {
            Location = new Point(0, y),
            Size = new Size(w, S(116)),
            Font = _listFont ??= TrackFont(new Font("Segoe UI", 8.8f)),
            IntegralHeight = false
        };
        p.Controls.Add(_lstScenes);
        y += S(124);

        _btnApplyScene = new NTileButton
        {
            Location = new Point(0, y),
            Size = new Size(S(112), S(30)),
            TileLayout = NTileLayout.TextOnly,
            AccentFilled = true,
            ActiveColor = Color.Empty,
            CornerRadius = 7
        };
        _btnApplyScene.Click += async (_, _) =>
        {
            try
            {
                if (_lstScenes.SelectedIndex < 0 || _lstScenes.SelectedIndex >= _scenes.Count) return;
                await _engine.ApplySceneAsync(_scenes[_lstScenes.SelectedIndex]);
            }
            catch (Exception ex)
            {
                Logger.Warn("UI: ApplySceneAsync failed.", ex);
            }
        };

        _btnEditScene = new NTileButton
        {
            Location = new Point(S(118), y),
            Size = new Size(S(116), S(30)),
            TileLayout = NTileLayout.TextOnly,
            Secondary = true,
            CornerRadius = 7
        };
        _btnEditScene.Click += OnEditSceneClick;

        _btnAddScene = new NTileButton
        {
            Location = new Point(S(240), y),
            Size = new Size(S(172), S(30)),
            TileLayout = NTileLayout.TextOnly,
            Secondary = true,
            CornerRadius = 7
        };
        _btnAddScene.Click += OnSaveCurrentAsSceneClick;

        _btnDelScene = new NTileButton
        {
            Location = new Point(w - S(88), y),
            Size = new Size(S(88), S(30)),
            TileLayout = NTileLayout.TextOnly,
            Secondary = true,
            CornerRadius = 7
        };
        _btnDelScene.Click += OnDeleteSceneClick;

        p.Controls.Add(_btnApplyScene);
        p.Controls.Add(_btnEditScene);
        p.Controls.Add(_btnAddScene);
        p.Controls.Add(_btnDelScene);
        y += S(40);

        // Auto-switch scene on AC / Battery
        int halfScene = (w - S(12)) / 2;
        _lblAutoAcScene = MakeLabel(0, y, halfScene, S(18));
        _lblAutoDcScene = MakeLabel(halfScene + S(12), y, w - halfScene - S(12), S(18));
        y += S(20);

        _cmbAutoAcScene = new NComboBox { Location = new Point(0, y), Size = new Size(halfScene, S(28)) };
        _cmbAutoAcScene.SelectedIndexChanged += (_, _) => SaveAutoSwitchScene(online: true, _cmbAutoAcScene.SelectedIndex);
        _cmbAutoDcScene = new NComboBox { Location = new Point(halfScene + S(12), y), Size = new Size(w - halfScene - S(12), S(28)) };
        _cmbAutoDcScene.SelectedIndexChanged += (_, _) => SaveAutoSwitchScene(online: false, _cmbAutoDcScene.SelectedIndex);

        p.Controls.Add(_lblAutoAcScene);
        p.Controls.Add(_lblAutoDcScene);
        p.Controls.Add(_cmbAutoAcScene);
        p.Controls.Add(_cmbAutoDcScene);
    }

    private void BuildTabHotkeys(int w)
    {
        var p = _pages[1];
        int y = 0;

        _lblNitroKey = MakeLabel(0, y + S(5), S(200), S(20), bold: true);
        _cmbNitroKey = new NComboBox { Location = new Point(S(210), y), Size = new Size(w - S(210), S(28)) };
        _cmbNitroKey.SelectedIndexChanged += (_, _) =>
        {
            if (_suppressUi) return;
            string[] actions = { "open", "cycle", "off" };
            if (_cmbNitroKey.SelectedIndex >= 0 && _cmbNitroKey.SelectedIndex < actions.Length)
            {
                SettingsManager.Save(NHelperEngine.NitroKeyActionKey, actions[_cmbNitroKey.SelectedIndex]);
                _engine.RefreshNitroKeyInterception();
            }
        };
        p.Controls.Add(_lblNitroKey);
        p.Controls.Add(_cmbNitroKey);
        y += S(44);

        _hdrHotkeys = new NSectionHeader { Location = new Point(0, y), Size = new Size(w, S(22)), IconKind = NIconKind.Keyboard };
        p.Controls.Add(_hdrHotkeys);
        y += S(32);

        int labelW = S(204);
        int capX = S(210);
        int btnGap = S(6);
        int clearW = S(84);
        int resetW = S(84);
        int resetX = w - resetW;
        int clearX = resetX - btnGap - clearW;
        int capW = clearX - btnGap - capX;

        for (int i = 0; i < HotkeyKeys.Length; i++)
        {
            int rowIdx = i;
            var lbl = MakeLabel(0, y + S(6), labelW, S(20));
            var btnCap = new NTileButton
            {
                Location = new Point(capX, y),
                Size = new Size(capW, S(32)),
                TileLayout = NTileLayout.TextOnly,
                CornerRadius = 6,
                ActiveColor = Color.Empty
            };
            btnCap.Click += (_, _) =>
            {
                _capturingRow = rowIdx;
                RefreshHotkeyLabels();
                Focus();
            };

            var btnClr = new NTileButton
            {
                Location = new Point(clearX, y),
                Size = new Size(clearW, S(32)),
                TileLayout = NTileLayout.TextOnly,
                Secondary = true,
                CornerRadius = 6
            };
            btnClr.Click += (_, _) =>
            {
                _capturingRow = -1;
                HotkeyDefaults.ClearBinding(HotkeyKeys[rowIdx]);
                AppEvents.RaiseHotkeysChanged();
                RefreshHotkeyLabels();
            };

            var btnReset = new NTileButton
            {
                Location = new Point(resetX, y),
                Size = new Size(resetW, S(32)),
                TileLayout = NTileLayout.TextOnly,
                Secondary = true,
                CornerRadius = 6
            };
            btnReset.Click += (_, _) =>
            {
                _capturingRow = -1;
                var restored = HotkeyDefaults.ResetToDefault(HotkeyKeys[rowIdx]);
                ClearDuplicateHotkeys(HotkeyKeys[rowIdx], restored);
                AppEvents.RaiseHotkeysChanged();
                RefreshHotkeyLabels();
            };

            _hotkeyRows[i] = (HotkeyKeys[i], lbl, btnCap, btnClr, btnReset);
            p.Controls.Add(lbl);
            p.Controls.Add(btnCap);
            p.Controls.Add(btnClr);
            p.Controls.Add(btnReset);
            y += S(42);
        }

        _lblHotkeyHint = MakeLabel(0, y + S(4), w, S(36));
        p.Controls.Add(_lblHotkeyHint);
    }

    private void BuildTabOverlay(int w)
    {
        var p = _pages[2];
        int y = S(4);

        _lblOverlayEnable = MakeLabel(0, y + S(2), w - S(56), S(22), bold: true);
        _tglOverlay = new NToggle { Location = new Point(w - S(44), y), Size = new Size(S(40), S(22)) };
        _tglOverlay.CheckedChanged += (_, _) =>
        {
            if (!_suppressUi) _engine.SetOverlayEnabled(_tglOverlay.Checked);
        };
        p.Controls.Add(_lblOverlayEnable);
        p.Controls.Add(_tglOverlay);
        y += S(30);

        _lblOverlayStyle = MakeLabel(0, y + S(5), S(210), S(20));
        _cmbOverlayStyle = new NComboBox { Location = new Point(S(220), y), Size = new Size(w - S(220), S(28)) };
        _cmbOverlayStyle.SelectedIndexChanged += (_, _) =>
        {
            if (_suppressUi) return;
            var style = (OverlayStyle)_cmbOverlayStyle.SelectedIndex;
            if (!Enum.IsDefined(style)) return;
            SettingsManager.Save(TelemetryOverlayForm.StyleSettingKey, (int)style);
            SyncOverlayStyleControls();
            _engine.RefreshOverlay();
        };
        p.Controls.Add(_lblOverlayStyle);
        p.Controls.Add(_cmbOverlayStyle);
        y += S(33);

        _lblOverlayColorMode = MakeLabel(0, y + S(5), S(210), S(20));
        _cmbOverlayColorMode = new NComboBox { Location = new Point(S(220), y), Size = new Size(w - S(220), S(28)) };
        _cmbOverlayColorMode.SelectedIndexChanged += (_, _) =>
        {
            if (_suppressUi) return;
            var colorMode = (OverlayColorMode)_cmbOverlayColorMode.SelectedIndex;
            if (!Enum.IsDefined(colorMode)) return;
            SettingsManager.Save(TelemetryOverlayForm.ColorModeSettingKey, (int)colorMode);
            _engine.RefreshOverlay();
        };
        p.Controls.Add(_lblOverlayColorMode);
        p.Controls.Add(_cmbOverlayColorMode);
        y += S(33);

        _lblOverlayCorner = MakeLabel(0, y + S(5), S(210), S(20));
        _cmbCorner = new NComboBox { Location = new Point(S(220), y), Size = new Size(w - S(220), S(28)) };
        _cmbCorner.SelectedIndexChanged += (_, _) =>
        {
            if (_suppressUi) return;
            int idx = _cmbCorner.SelectedIndex;
            if (idx < 0 || idx >= OverlayCornerKeys.Length) return;
            SettingsManager.Save(TelemetryOverlayForm.CornerSettingKey, OverlayCornerKeys[idx]);
            _engine.RefreshOverlay();
        };
        p.Controls.Add(_lblOverlayCorner);
        p.Controls.Add(_cmbCorner);
        y += S(34);

        int sliderX = S(220);
        int valW = S(52);
        int sliderW = w - sliderX - valW - S(6);

        _lblOverlayOpacity = MakeLabel(0, y + S(3), S(210), S(20));
        _sldOverlayOpacity = new NSlider
        {
            Location = new Point(sliderX, y),
            Size = new Size(sliderW, S(24)),
            Minimum = TelemetryOverlayForm.MinOpacityPercent,
            Maximum = TelemetryOverlayForm.MaxOpacityPercent,
            Step = 5,
            Value = TelemetryOverlayForm.DefaultOpacityPercent
        };
        _lblOverlayOpacityVal = new Label
        {
            Location = new Point(w - valW, y + S(2)),
            Size = new Size(valW, S(20)),
            Font = GetLabelFont(bold: true),
            TextAlign = ContentAlignment.MiddleRight,
            BackColor = Color.Transparent,
            Text = $"{TelemetryOverlayForm.DefaultOpacityPercent}%"
        };
        _sldOverlayOpacity.ValueChanged += (_, _) => _lblOverlayOpacityVal.Text = $"{_sldOverlayOpacity.Value}%";
        _sldOverlayOpacity.ValueCommitted += (_, _) =>
        {
            if (_suppressUi) return;
            SettingsManager.Save(TelemetryOverlayForm.OpacitySettingKey, _sldOverlayOpacity.Value);
            _engine.RefreshOverlay();
        };
        p.Controls.Add(_lblOverlayOpacity);
        p.Controls.Add(_sldOverlayOpacity);
        p.Controls.Add(_lblOverlayOpacityVal);
        y += S(29);

        _lblOverlayScale = MakeLabel(0, y + S(3), S(210), S(20));
        _sldOverlayScale = new NSlider
        {
            Location = new Point(sliderX, y),
            Size = new Size(sliderW, S(24)),
            Minimum = TelemetryOverlayForm.MinScalePercent,
            Maximum = TelemetryOverlayForm.MaxScalePercent,
            Step = 5,
            Value = TelemetryOverlayForm.DefaultScalePercent
        };
        _lblOverlayScaleVal = new Label
        {
            Location = new Point(w - valW, y + S(2)),
            Size = new Size(valW, S(20)),
            Font = GetLabelFont(bold: true),
            TextAlign = ContentAlignment.MiddleRight,
            BackColor = Color.Transparent,
            Text = $"{TelemetryOverlayForm.DefaultScalePercent}%"
        };
        _sldOverlayScale.ValueChanged += (_, _) => _lblOverlayScaleVal.Text = $"{_sldOverlayScale.Value}%";
        _sldOverlayScale.ValueCommitted += (_, _) =>
        {
            if (_suppressUi) return;
            SettingsManager.Save(TelemetryOverlayForm.ScaleSettingKey, _sldOverlayScale.Value);
            _engine.RefreshOverlay();
        };
        p.Controls.Add(_lblOverlayScale);
        p.Controls.Add(_sldOverlayScale);
        p.Controls.Add(_lblOverlayScaleVal);
        y += S(32);

        _lblOverlayMetrics = MakeLabel(0, y, w, S(20), bold: true);
        p.Controls.Add(_lblOverlayMetrics);
        y += S(23);

        int colGap = S(16);
        int colW = (w - colGap) / 2;
        int col2X = colW + colGap;
        int col2W = w - col2X;
        var cbFont = GetLabelFont(bold: false);

        CheckBox MakeOverlayMetricCheckBox(int x, int cy, int cw, string settingKey)
        {
            var cb = new CheckBox
            {
                Location = new Point(x, cy),
                Size = new Size(cw, S(22)),
                Font = cbFont,
                AutoEllipsis = false,
                UseMnemonic = false,
                Checked = true
            };
            cb.CheckedChanged += (_, _) => OnOverlayMetricCheckboxChanged(cb, settingKey);
            return cb;
        }

        CheckBox MakeOverlayOptionCheckBox(int x, int cy, int cw, string settingKey)
        {
            var cb = new CheckBox
            {
                Location = new Point(x, cy),
                Size = new Size(cw, S(22)),
                Font = cbFont,
                AutoEllipsis = false,
                UseMnemonic = false,
                Checked = true
            };
            cb.CheckedChanged += (_, _) =>
            {
                if (_suppressUi) return;
                SettingsManager.Save(settingKey, cb.Checked ? 1 : 0);
                _engine.RefreshOverlay();
            };
            return cb;
        }

        _chkOverlayCpu = MakeOverlayMetricCheckBox(0, y, colW, TelemetryOverlayForm.ShowCpuSettingKey);
        _chkOverlayGpu = MakeOverlayMetricCheckBox(col2X, y, col2W, TelemetryOverlayForm.ShowGpuSettingKey);
        p.Controls.Add(_chkOverlayCpu);
        p.Controls.Add(_chkOverlayGpu);
        y += S(25);

        _chkOverlayIgpu = MakeOverlayMetricCheckBox(0, y, colW, TelemetryOverlayForm.ShowIgpuSettingKey);
        _chkOverlayFans = MakeOverlayMetricCheckBox(col2X, y, col2W, TelemetryOverlayForm.ShowFansSettingKey);
        p.Controls.Add(_chkOverlayIgpu);
        p.Controls.Add(_chkOverlayFans);
        y += S(25);

        _chkOverlayPowerClock = MakeOverlayMetricCheckBox(0, y, w, TelemetryOverlayForm.ShowPowerClockSettingKey);
        p.Controls.Add(_chkOverlayPowerClock);
        y += S(25);

        _chkOverlayShowGraph = MakeOverlayOptionCheckBox(0, y, colW, TelemetryOverlayForm.ShowGraphSettingKey);
        _chkOverlayShowLoadBars = MakeOverlayOptionCheckBox(col2X, y, col2W, TelemetryOverlayForm.ShowLoadBarsSettingKey);
        p.Controls.Add(_chkOverlayShowGraph);
        p.Controls.Add(_chkOverlayShowLoadBars);
        y += S(31);

        _lblOsdToasts = MakeLabel(0, y + S(2), w - S(56), S(22), bold: true);
        _tglOsdToasts = new NToggle { Location = new Point(w - S(44), y), Size = new Size(S(40), S(22)) };
        _tglOsdToasts.CheckedChanged += (_, _) =>
        {
            if (_suppressUi) return;
            _engine.SetOsdToastsEnabled(_tglOsdToasts.Checked);
            _tglFnOsd.Enabled = _tglOsdToasts.Checked;
        };
        p.Controls.Add(_lblOsdToasts);
        p.Controls.Add(_tglOsdToasts);
        y += S(30);

        _lblFnOsd = MakeLabel(0, y + S(2), w - S(56), S(22));
        _tglFnOsd = new NToggle { Location = new Point(w - S(44), y), Size = new Size(S(40), S(22)) };
        _tglFnOsd.CheckedChanged += (_, _) =>
        {
            if (_suppressUi) return;
            _engine.SetFnOsdEnabled(_tglFnOsd.Checked);
        };
        p.Controls.Add(_lblFnOsd);
        p.Controls.Add(_tglFnOsd);
        y += S(34);

        _btnTestOsd = new NTileButton
        {
            Location = new Point(0, y),
            Size = new Size(S(176), S(32)),
            IconKind = NIconKind.Overlay,
            TileLayout = NTileLayout.IconLeft,
            Secondary = true,
            CornerRadius = 7
        };
        _btnTestOsd.Click += (_, _) => _testOsdCallback();
        p.Controls.Add(_btnTestOsd);
        y += S(40);

        _lblOverlayNote = MakeLabel(0, y, w, S(54));
        p.Controls.Add(_lblOverlayNote);
    }

    private void SyncOverlayStyleControls()
    {
        bool isCard = _cmbOverlayStyle.SelectedIndex == (int)OverlayStyle.Card;
        _chkOverlayShowGraph.Visible = isCard;
        _chkOverlayShowLoadBars.Visible = isCard;
    }

    private void OnOverlayMetricCheckboxChanged(CheckBox cb, string key)
    {
        if (_suppressUi) return;

        bool anyChecked =
            _chkOverlayCpu.Checked ||
            _chkOverlayGpu.Checked ||
            _chkOverlayIgpu.Checked ||
            _chkOverlayFans.Checked ||
            _chkOverlayPowerClock.Checked;

        if (!anyChecked)
        {
            _suppressUi = true;
            try
            {
                cb.Checked = true;
            }
            finally
            {
                _suppressUi = false;
            }
            return;
        }

        SettingsManager.Save(key, cb.Checked ? 1 : 0);
        _engine.RefreshOverlay();
    }

    private void BuildTabSystem(int w)
    {
        var p = _pages[3];
        int y = 0;

        _hdrAcerServices = new NSectionHeader { Location = new Point(0, y), Size = new Size(w, S(22)), IconKind = NIconKind.Settings };
        p.Controls.Add(_hdrAcerServices);
        y += S(28);

        _lblAcerStatus = MakeLabel(0, y, w, S(24));
        p.Controls.Add(_lblAcerStatus);
        y += S(28);

        int half = (w - S(10)) / 2;
        _btnAcerStop = new NTileButton
        {
            Location = new Point(0, y),
            Size = new Size(half, S(34)),
            TileLayout = NTileLayout.TextOnly,
            Secondary = true,
            ActiveColor = Color.Empty,
            Enabled = false,
            CornerRadius = 7
        };
        _btnAcerStop.Click += async (_, _) =>
        {
            try
            {
                if (_engine.IsPreviewMode && AcerDisableServicesOverride == null) return;
                await HandleAcerServicesActionAsync(AcerDisableServicesOverride ?? AcerServiceManager.DisableAllAsync, "AcerStop");
            }
            catch (Exception ex)
            {
                Logger.Warn("UI: AcerStop click failed.", ex);
            }
        };

        _btnAcerStart = new NTileButton
        {
            Location = new Point(half + S(10), y),
            Size = new Size(w - half - S(10), S(34)),
            TileLayout = NTileLayout.TextOnly,
            Secondary = true,
            ActiveColor = Color.Empty,
            Enabled = false,
            CornerRadius = 7
        };
        _btnAcerStart.Click += async (_, _) =>
        {
            try
            {
                if (_engine.IsPreviewMode && AcerRestoreServicesOverride == null) return;
                await HandleAcerServicesActionAsync(AcerRestoreServicesOverride ?? AcerServiceManager.RestoreAllAsync, "AcerStart");
            }
            catch (Exception ex)
            {
                Logger.Warn("UI: AcerStart click failed.", ex);
            }
        };

        p.Controls.Add(_btnAcerStop);
        p.Controls.Add(_btnAcerStart);
        y += S(50);

        _lblAcList = MakeLabel(0, y, w, S(20), bold: true);
        p.Controls.Add(_lblAcList);
        y += S(24);

        _txtAcList = new TextBox
        {
            Location = new Point(0, y),
            Size = new Size(w - S(154), S(48)),
            Multiline = true,
            ScrollBars = ScrollBars.Vertical,
            Font = _acListFont ??= TrackFont(new Font("Segoe UI", 8.4f))
        };
        _btnSaveAcList = new NTileButton
        {
            Location = new Point(w - S(146), y + S(9)),
            Size = new Size(S(146), S(30)),
            TileLayout = NTileLayout.TextOnly,
            Secondary = true,
            CornerRadius = 6
        };
        _btnSaveAcList.Click += (_, _) =>
        {
            AutoAntiCheatManager.ProcessList = _txtAcList.Text.Trim();
            AppEvents.RaiseAutoAntiCheatChanged();
        };
        p.Controls.Add(_txtAcList);
        p.Controls.Add(_btnSaveAcList);
        y += S(60);

        // Power-off USB Charging + Floor
        _lblUsbCharge = MakeLabel(0, y + S(4), S(330), S(20), bold: true);
        _cmbUsbFloor = new NComboBox { Location = new Point(w - S(136), y), Size = new Size(S(84), S(26)) };
        _cmbUsbFloor.Items.AddRange(new object[] { "10%", "20%", "30%" });
        _cmbUsbFloor.SelectedIndexChanged += (_, _) =>
        {
            if (_suppressUi) return;
            int[] floors = { 10, 20, 30 };
            bool enabled = _tglUsbCharge.Checked;
            int floor = floors[Math.Clamp(_cmbUsbFloor.SelectedIndex, 0, 2)];
            ApplyUsbChargingFromUi(enabled, floor);
        };
        _tglUsbCharge = new NToggle { Location = new Point(w - S(42), y + S(2)), Size = new Size(S(40), S(22)) };
        _tglUsbCharge.CheckedChanged += (_, _) =>
        {
            if (_suppressUi) return;
            int[] floors = { 10, 20, 30 };
            bool enabled = _tglUsbCharge.Checked;
            int floor = floors[Math.Clamp(_cmbUsbFloor.SelectedIndex, 0, 2)];
            ApplyUsbChargingFromUi(enabled, floor);
        };
        p.Controls.Add(_lblUsbCharge);
        p.Controls.Add(_cmbUsbFloor);
        p.Controls.Add(_tglUsbCharge);
        y += S(34);

        // Keep Awake
        _lblKeepAwake = MakeLabel(0, y + S(3), w - S(52), S(20), bold: true);
        _tglKeepAwake = new NToggle { Location = new Point(w - S(42), y + S(1)), Size = new Size(S(40), S(22)) };
        _tglKeepAwake.CheckedChanged += (_, _) =>
        {
            if (!_suppressUi) _engine.SetKeepAwake(_tglKeepAwake.Checked);
        };
        p.Controls.Add(_lblKeepAwake);
        p.Controls.Add(_tglKeepAwake);
        y += S(34);

        // Mic Level Pin (MicrophoneWatcher)
        _lblMicPin = MakeLabel(0, y + S(4), S(330), S(20), bold: true);
        _cmbMicLevel = new NComboBox { Location = new Point(w - S(136), y), Size = new Size(S(84), S(26)) };
        _cmbMicLevel.Items.AddRange(new object[] { "75%", "85%", "95%", "100%" });
        _cmbMicLevel.SelectedIndex = 3;
        _cmbMicLevel.SelectedIndexChanged += (_, _) => ApplyMicPinFromUi();
        _tglMicPin = new NToggle { Location = new Point(w - S(42), y + S(2)), Size = new Size(S(40), S(22)) };
        _tglMicPin.CheckedChanged += (_, _) => ApplyMicPinFromUi();
        p.Controls.Add(_lblMicPin);
        p.Controls.Add(_cmbMicLevel);
        p.Controls.Add(_tglMicPin);
        y += S(36);

        // Battery Health + System Summary
        _lblBatteryHealth = MakeLabel(0, y, w, S(20));
        p.Controls.Add(_lblBatteryHealth);
        y += S(22);

        _lblSystemSummary = MakeLabel(0, y, w, S(22));
        p.Controls.Add(_lblSystemSummary);
        y += S(30);

        int quarter = (w - S(24)) / 4;
        _btnBios = new NTileButton
        {
            Location = new Point(0, y),
            Size = new Size(quarter, S(34)),
            TileLayout = NTileLayout.TextOnly,
            Secondary = true,
            CornerRadius = 7
        };
        _btnBios.Click += OnOpenBiosClick;

        _btnBootLogo = new NTileButton
        {
            Location = new Point(quarter + S(8), y),
            Size = new Size(quarter, S(34)),
            TileLayout = NTileLayout.TextOnly,
            Secondary = true,
            Enabled = false,
            CornerRadius = 7
        };
        _btnBootLogo.Click += OnBootLogoClick;

        _btnLogs = new NTileButton
        {
            Location = new Point((quarter + S(8)) * 2, y),
            Size = new Size(quarter, S(34)),
            TileLayout = NTileLayout.TextOnly,
            Secondary = true,
            CornerRadius = 7
        };
        _btnLogs.Click += (_, _) =>
        {
            try
            {
                var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), AppIdentity.DataFolderName, "logs");
                Directory.CreateDirectory(dir);
                Process.Start(new ProcessStartInfo("explorer.exe", dir) { UseShellExecute = true });
            }
            catch { }
        };

        _btnDiag = new NTileButton
        {
            Location = new Point((quarter + S(8)) * 3, y),
            Size = new Size(w - (quarter + S(8)) * 3, S(34)),
            TileLayout = NTileLayout.TextOnly,
            Secondary = true,
            CornerRadius = 7
        };
        _btnDiag.Click += OnExportDiagClick;

        p.Controls.Add(_btnBios);
        p.Controls.Add(_btnBootLogo);
        p.Controls.Add(_btnLogs);
        p.Controls.Add(_btnDiag);
    }

    private void BuildTabLookBackup(int w)
    {
        var p = _pages[4];
        int y = S(4);

        _lblTheme = MakeLabel(0, y + S(5), S(230), S(20));
        _cmbTheme = new NComboBox { Location = new Point(S(240), y), Size = new Size(w - S(240), S(28)) };
        _cmbTheme.SelectedIndexChanged += (_, _) =>
        {
            if (_suppressUi) return;
            NTheme.SetPreference((ThemePreference)Math.Clamp(_cmbTheme.SelectedIndex, 0, 2));
        };
        p.Controls.Add(_lblTheme);
        p.Controls.Add(_cmbTheme);
        y += S(36);

        _lblAccent = MakeLabel(0, y + S(5), S(230), S(20));
        _cmbAccent = new NComboBox { Location = new Point(S(240), y), Size = new Size(w - S(240), S(28)) };
        _cmbAccent.SelectedIndexChanged += (_, _) =>
        {
            if (_suppressUi) return;
            NTheme.SetAccent((AccentPreset)Math.Clamp(_cmbAccent.SelectedIndex, 0, 3));
        };
        p.Controls.Add(_lblAccent);
        p.Controls.Add(_cmbAccent);
        y += S(36);

        _lblLang = MakeLabel(0, y + S(5), S(230), S(20));
        _cmbLang = new NComboBox { Location = new Point(S(240), y), Size = new Size(w - S(240), S(28)) };
        _cmbLang.Items.AddRange(new object[] { "Русский (RU)", "English (EN)" });
        _cmbLang.SelectedIndexChanged += (_, _) =>
        {
            if (_suppressUi) return;
            Loc.SetLanguage(_cmbLang.SelectedIndex == 1 ? Loc.English : Loc.Russian);
        };
        p.Controls.Add(_lblLang);
        p.Controls.Add(_cmbLang);
        y += S(36);

        _lblTrayStyle = MakeLabel(0, y + S(5), S(230), S(20));
        _cmbTrayStyle = new NComboBox { Location = new Point(S(240), y), Size = new Size(w - S(240), S(28)) };
        _cmbTrayStyle.SelectedIndexChanged += (_, _) =>
        {
            if (_suppressUi) return;
            NTheme.SetTrayStyle((TrayIconStyle)Math.Clamp(_cmbTrayStyle.SelectedIndex, 0, 2));
        };
        p.Controls.Add(_lblTrayStyle);
        p.Controls.Add(_cmbTrayStyle);
        y += S(38);

        _lblAutoHide = MakeLabel(0, y + S(2), w - S(56), S(22));
        _tglAutoHide = new NToggle { Location = new Point(w - S(44), y), Size = new Size(S(40), S(22)) };
        _tglAutoHide.CheckedChanged += (_, _) =>
        {
            if (!_suppressUi) SettingsManager.Save(NTheme.AutoHidePopupKey, _tglAutoHide.Checked ? 1 : 0);
        };
        p.Controls.Add(_lblAutoHide);
        p.Controls.Add(_tglAutoHide);
        y += S(38);

        _lblPopupFadeIn = MakeLabel(0, y + S(2), w - S(56), S(22));
        _tglPopupFadeIn = new NToggle { Location = new Point(w - S(44), y), Size = new Size(S(40), S(22)) };
        _tglPopupFadeIn.CheckedChanged += (_, _) =>
        {
            if (!_suppressUi) SettingsManager.Save(NTheme.PopupFadeInKey, _tglPopupFadeIn.Checked ? 1 : 0);
        };
        p.Controls.Add(_lblPopupFadeIn);
        p.Controls.Add(_tglPopupFadeIn);
        y += S(38);

        _hdrBackup = new NSectionHeader { Location = new Point(0, y), Size = new Size(w, S(22)), IconKind = NIconKind.Backup };
        p.Controls.Add(_hdrBackup);
        y += S(28);

        int half = (w - S(10)) / 2;
        _btnExportJson = new NTileButton
        {
            Location = new Point(0, y),
            Size = new Size(half, S(34)),
            IconKind = NIconKind.Backup,
            TileLayout = NTileLayout.IconLeft,
            AccentFilled = true,
            ActiveColor = Color.Empty,
            CornerRadius = 7
        };
        _btnExportJson.Click += OnExportJsonClick;

        _btnImportJson = new NTileButton
        {
            Location = new Point(half + S(10), y),
            Size = new Size(w - half - S(10), S(34)),
            TileLayout = NTileLayout.TextOnly,
            Secondary = true,
            CornerRadius = 7
        };
        _btnImportJson.Click += OnImportJsonClick;

        p.Controls.Add(_btnExportJson);
        p.Controls.Add(_btnImportJson);
        y += S(40);

        _lblBackupStatus = MakeLabel(0, y, w, S(24));
        p.Controls.Add(_lblBackupStatus);
        y += S(34);

        // Updates & Project section (strictly manual opt-in)
        _hdrUpdates = new NSectionHeader { Location = new Point(0, y), Size = new Size(w, S(22)), IconKind = NIconKind.Refresh };
        p.Controls.Add(_hdrUpdates);
        y += S(28);

        _lblUpdatesInfo = MakeLabel(0, y, w, S(22));
        p.Controls.Add(_lblUpdatesInfo);
        y += S(26);

        _btnCheckUpdates = new NTileButton
        {
            Location = new Point(0, y),
            Size = new Size(half, S(34)),
            IconKind = NIconKind.Refresh,
            TileLayout = NTileLayout.IconLeft,
            Secondary = true,
            ActiveColor = Color.Empty,
            CornerRadius = 7
        };
        _btnCheckUpdates.Click += async (_, _) =>
        {
            try
            {
                _btnCheckUpdates.Enabled = false;
                try { await UpdateManager.CheckForUpdatesInteractiveAsync(this); }
                finally { if (!IsDisposed) _btnCheckUpdates.Enabled = true; }
            }
            catch (Exception ex)
            {
                Logger.Warn("UI: CheckForUpdatesInteractiveAsync failed.", ex);
            }
        };

        int linkStart = half + S(10);
        int linkAreaW = w - linkStart;
        int linkGap = S(8);
        int linkW = (linkAreaW - linkGap) / 2;

        _btnOpenGitHub = new NTileButton
        {
            Location = new Point(linkStart, y),
            Size = new Size(linkW, S(34)),
            TileLayout = NTileLayout.TextOnly,
            Secondary = true,
            CornerRadius = 7
        };
        _btnOpenGitHub.Click += (_, _) => UpdateManager.OpenUrlInBrowser(AppIdentity.GitHubRepoUrl);

        _btnOpenSponsors = new NTileButton
        {
            Location = new Point(linkStart + linkW + linkGap, y),
            Size = new Size(linkAreaW - linkW - linkGap, S(34)),
            TileLayout = NTileLayout.TextOnly,
            Secondary = true,
            CornerRadius = 7
        };
        _btnOpenSponsors.Click += (_, _) => UpdateManager.OpenUrlInBrowser(AppIdentity.SponsorsUrl);

        p.Controls.Add(_btnCheckUpdates);
        p.Controls.Add(_btnOpenGitHub);
        p.Controls.Add(_btnOpenSponsors);
    }

    private Font GetLabelFont(bool bold) => bold
        ? (_labelBoldFont ??= TrackFont(new Font("Segoe UI", 8.6f, FontStyle.Bold, GraphicsUnit.Point)))
        : (_labelRegularFont ??= TrackFont(new Font("Segoe UI", 8.6f, FontStyle.Regular, GraphicsUnit.Point)));

    private Label MakeLabel(int x, int y, int w, int h, bool bold = false) => new()
    {
        Location = new Point(x, y),
        Size = new Size(w, h),
        Font = GetLabelFont(bold),
        BackColor = Color.Transparent
    };

    private string FormatWindowTitle()
    {
        var baseTitle = Loc.Get("NH_ExtraWindowTitle");
        return _engine.IsSimulationMode && !string.IsNullOrWhiteSpace(_engine.SimulationTag)
            ? $"{baseTitle} {_engine.SimulationTag}"
            : baseTitle;
    }

    public void ApplyLocalization()
    {
        Text = FormatWindowTitle();
        _tabs.SetTabs(
            Loc.Get("NH_ExtraTabProfiles"),
            Loc.Get("NH_ExtraTabKeys"),
            Loc.Get("NH_ExtraTabOverlay"),
            Loc.Get("NH_ExtraTabSystem"),
            Loc.Get("NH_ExtraTabLook"));

        _hdrAppProfiles.Title = Loc.Get("NH_AppProfilesHeader");
        _btnBrowseExe.Text = Loc.IsRussian ? "Выбрать .exe..." : "Browse .exe...";
        _btnPickRunning.Text = Loc.IsRussian ? "Из запущенных ▾" : "Running Apps ▾";
        _btnAddRule.Text = Loc.Get("NH_AddRule");
        _btnDelRule.Text = Loc.Get("NH_DeleteRule");
        _hdrScenes.Title = Loc.Get("NH_ScenesHeader");
        _btnApplyScene.Text = Loc.Get("NH_ApplyScene");
        _btnEditScene.Text = Loc.IsRussian ? "Изменить..." : "Edit...";
        _btnAddScene.Text = Loc.IsRussian ? "+ Новая сцена..." : "+ New Scene...";
        _btnDelScene.Text = Loc.Get("NH_DeleteRule");
        _lblAutoAcScene.Text = Loc.IsRussian ? "Авто-сцена от сети (AC):" : "Auto scene on AC:";
        _lblAutoDcScene.Text = Loc.IsRussian ? "Авто-сцена от батареи (DC):" : "Auto scene on Battery:";

        bool prevSuppress = _suppressUi;
        _suppressUi = true;
        try
        {
            int prevRuleP = Math.Max(0, _cmbRuleProfile.SelectedIndex);
            _cmbRuleProfile.Items.Clear();
            _cmbRuleProfile.Items.AddRange(new object[]
            {
                Loc.Get("NH_ModeQuiet"),
                Loc.Get("NH_ModeBalanced"),
                Loc.Get("NH_ModePerformance"),
                Loc.Get("NH_ModeTurbo")
            });
            _cmbRuleProfile.SelectedIndex = Math.Min(prevRuleP, _cmbRuleProfile.Items.Count - 1);

            int prevRuleHz = Math.Max(0, _cmbRuleHz.SelectedIndex);
            _cmbRuleHz.Items.Clear();
            _cmbRuleHz.Items.Add(Loc.Get("NH_RuleAutoHz"));
            foreach (var r in _ruleHzOptions.Skip(1))
                _cmbRuleHz.Items.Add($"{r} Hz");
            _cmbRuleHz.SelectedIndex = Math.Min(prevRuleHz, _cmbRuleHz.Items.Count - 1);

            int prevRuleSmu = Math.Max(0, _cmbRuleSmu.SelectedIndex);
            _cmbRuleSmu.Items.Clear();
            _cmbRuleSmu.Items.AddRange(new object[]
            {
                Loc.Get("NH_RuleSmuNone"),
                "SMU: " + Loc.Get("NH_PresetCool"),
                "SMU: " + Loc.Get("NH_PresetQuiet"),
                "SMU: " + Loc.Get("NH_PresetBalanced"),
                "SMU: " + Loc.Get("NH_PresetPerf"),
                "SMU: " + Loc.Get("NH_PresetMax")
            });
            _cmbRuleSmu.SelectedIndex = Math.Min(prevRuleSmu, _cmbRuleSmu.Items.Count - 1);

            _lblNitroKey.Text = Loc.Get("NH_NitroKeyLabel");
            int prevNk = Math.Max(0, _cmbNitroKey.SelectedIndex);
            _cmbNitroKey.Items.Clear();
            _cmbNitroKey.Items.AddRange(new object[]
            {
                Loc.Get("NH_NitroKeyOpen"),
                Loc.Get("NH_NitroKeyCycle"),
                Loc.Get("NH_NitroKeyOff")
            });
            _cmbNitroKey.SelectedIndex = Math.Min(prevNk, _cmbNitroKey.Items.Count - 1);

            _hdrHotkeys.Title = Loc.Get("NH_HotkeysHeader");
            string[] hkNames = Loc.IsRussian
                ? new[] { "Открыть / скрыть N-Helper", "Оверлей телеметрии (OSD)", "Вкл/выкл микрофон", "Блокировка клавиши Win", "Цикл режимов питания", "Открыть NVIDIA App" }
                : new[] { "Toggle N-Helper Window", "Telemetry Overlay (OSD)", "Global Mic Mute", "Toggle WinKey Lock", "Cycle Performance Mode", "Open NVIDIA App" };
            for (int i = 0; i < _hotkeyRows.Length; i++)
            {
                _hotkeyRows[i].Label.Text = hkNames[i];
                _hotkeyRows[i].ClearBtn.Text = Loc.Get("NH_HotkeyClear");
                _hotkeyRows[i].ResetBtn.Text = Loc.Get("NH_HotkeyReset");
            }
            _lblHotkeyHint.Text = Loc.Get("NH_HotkeyHint");

            _lblOverlayEnable.Text = Loc.Get("NH_OverlayEnable");
            _lblOverlayStyle.Text = Loc.Get("NH_OverlayStyle");
            int prevStyle = Math.Max(0, _cmbOverlayStyle.SelectedIndex);
            _cmbOverlayStyle.Items.Clear();
            _cmbOverlayStyle.Items.AddRange(new object[]
            {
                Loc.Get("NH_OverlayStyleCompact"),
                Loc.Get("NH_OverlayStyleCard")
            });
            _cmbOverlayStyle.SelectedIndex = Math.Min(prevStyle, _cmbOverlayStyle.Items.Count - 1);

            _lblOverlayColorMode.Text = Loc.Get("NH_OverlayColorMode");
            int prevColorMode = Math.Max(0, _cmbOverlayColorMode.SelectedIndex);
            _cmbOverlayColorMode.Items.Clear();
            _cmbOverlayColorMode.Items.AddRange(new object[]
            {
                Loc.Get("NH_OverlayColorTheme"),
                Loc.Get("NH_OverlayColorThermal"),
                Loc.Get("NH_OverlayColorMono")
            });
            _cmbOverlayColorMode.SelectedIndex = Math.Min(prevColorMode, _cmbOverlayColorMode.Items.Count - 1);

            _lblOverlayCorner.Text = Loc.Get("NH_OverlayCorner");
            int prevCorner = Math.Max(0, _cmbCorner.SelectedIndex);
            _cmbCorner.Items.Clear();
            _cmbCorner.Items.AddRange(new object[]
            {
                Loc.Get("Loc_CornerTopLeft"),
                Loc.Get("Loc_CornerTopRight"),
                Loc.Get("Loc_CornerBottomLeft"),
                Loc.Get("Loc_CornerBottomRight")
            });
            _cmbCorner.SelectedIndex = Math.Min(prevCorner, _cmbCorner.Items.Count - 1);
            _lblOverlayOpacity.Text = Loc.Get("NH_OverlayOpacity");
            _lblOverlayScale.Text = Loc.Get("NH_OverlayScale");
            _lblOverlayMetrics.Text = Loc.Get("NH_OverlayMetrics");
            _chkOverlayCpu.Text = Loc.Get("NH_OverlayMetricCpu");
            _chkOverlayGpu.Text = Loc.Get("NH_OverlayMetricGpu");
            _chkOverlayIgpu.Text = Loc.Get("NH_OverlayMetricIgpu");
            _chkOverlayFans.Text = Loc.Get("NH_OverlayMetricFans");
            _chkOverlayPowerClock.Text = Loc.Get("NH_OverlayMetricPowerClock");
            _chkOverlayShowGraph.Text = Loc.Get("NH_OverlayShowGraph");
            _chkOverlayShowLoadBars.Text = Loc.Get("NH_OverlayShowLoadBars");
            _lblOsdToasts.Text = Loc.Get("NH_OsdToasts");
            _lblFnOsd.Text = Loc.Get("NH_FnOsd");
            _btnTestOsd.Text = Loc.IsRussian ? "Показать тест OSD" : "Preview OSD Toast";
            _lblOverlayNote.Text = Loc.IsRussian
                ? "Оверлей работает поверх Borderless / DX12 / FSO игр через UpdateLayeredWindow без внедрения DLL (100% безопасно для античитов) и не будит дискретную видеокарту (dGPU) из сна D3."
                : "Overlay renders over Borderless / DX12 / FSO games via UpdateLayeredWindow with zero DLL injection (anti-cheat safe) and strictly respects discrete GPU (dGPU) D3 sleep.";

            _hdrAcerServices.Title = Loc.Get("NH_AcerServicesHeader");
            _btnAcerStop.Text = Loc.Get("NH_AcerStopServices");
            _btnAcerStart.Text = Loc.Get("NH_AcerStartServices");
            _lblAcList.Text = Loc.Get("NH_AntiCheatListLabel");
            _btnSaveAcList.Text = Loc.Get("NH_SaveList");
            _lblUsbCharge.Text = Loc.IsRussian ? "USB-зарядка при выключенном ноуте (порог)" : "Power-off USB Charging (battery floor)";
            _lblKeepAwake.Text = Loc.IsRussian ? "Keep Awake (не давать ноуту и экрану спать)" : "Keep Awake (prevent sleep & screen off)";
            _lblMicPin.Text = Loc.IsRussian ? "Фиксация уровня микрофона (Mic Pin)" : "Pin Microphone Input Level (Mic Pin)";
            _btnBios.Text = Loc.IsRussian ? "BIOS (WMI)..." : "BIOS (WMI)...";
            _btnBootLogo.Text = Loc.Get("NH_BootLogoBtn");
            _btnLogs.Text = Loc.IsRussian ? "Логи" : "Logs";
            _btnDiag.Text = Loc.IsRussian ? "Диагностика" : "Diagnostics";

            _lblTheme.Text = Loc.Get("NH_ThemeLabel");
            int prevTh = (int)NTheme.Preference;
            _cmbTheme.Items.Clear();
            _cmbTheme.Items.AddRange(new object[] { Loc.Get("NH_ThemeDark"), Loc.Get("NH_ThemeLight"), Loc.Get("NH_ThemeSystem") });
            _cmbTheme.SelectedIndex = Math.Clamp(prevTh, 0, 2);

            _lblAccent.Text = Loc.Get("NH_AccentLabel");
            int prevAcc = (int)NTheme.Accent;
            _cmbAccent.Items.Clear();
            _cmbAccent.Items.AddRange(new object[]
            {
                Loc.Get("NH_AccentOrange"),
                Loc.Get("NH_AccentRed"),
                Loc.Get("NH_AccentPredator"),
                Loc.Get("NH_AccentEmerald")
            });
            _cmbAccent.SelectedIndex = Math.Clamp(prevAcc, 0, 3);

            _lblLang.Text = Loc.Get("NH_LanguageLabel");
            _cmbLang.SelectedIndex = Loc.IsRussian ? 0 : 1;

            _lblTrayStyle.Text = Loc.Get("NH_TrayStyleLabel");
            int prevTr = (int)NTheme.TrayStyle;
            _cmbTrayStyle.Items.Clear();
            _cmbTrayStyle.Items.AddRange(new object[] { Loc.Get("NH_TrayLogo"), Loc.Get("NH_TrayTemp"), Loc.Get("NH_TrayLetter") });
            _cmbTrayStyle.SelectedIndex = Math.Clamp(prevTr, 0, 2);

            _lblAutoHide.Text = Loc.Get("NH_AutoHideLabel");
            _lblPopupFadeIn.Text = Loc.Get("NH_PopupFadeInLabel");
            _hdrBackup.Title = Loc.Get("NH_BackupHeader");
            _btnExportJson.Text = Loc.Get("NH_ExportJson");
            _btnImportJson.Text = Loc.Get("NH_ImportJson");
            _hdrUpdates.Title = Loc.Get("NH_UpdatesHeader");
            _lblUpdatesInfo.Text = $"{AppIdentity.ProductName} v{AppVersion.Display} · {AppIdentity.GitHubOwner}/{AppIdentity.GitHubRepo} (MIT)";
            _btnCheckUpdates.Text = Loc.Get("NH_CheckUpdates");
            _btnOpenGitHub.Text = Loc.Get("NH_OpenGitHub");
            _btnOpenSponsors.Text = Loc.Get("NH_OpenSponsors");
        }
        finally
        {
            _suppressUi = prevSuppress;
        }

        RefreshHotkeyLabels();
        if (_lastAcerServices != null)
            ApplyAcerServicesStatusUi(_lastAcerServices);
        RefreshRulesList();
        RefreshScenesList();
        RefreshAutoSceneCombos();

        _toolTip.SetToolTip(_tglAppProfiles, Loc.Get("Loc_AppProfilesDesc"));
        _toolTip.SetToolTip(_chkRuleOverdrive, Loc.Get("NH_TipRuleOd"));
        _toolTip.SetToolTip(_chkRuleWinLock, Loc.Get("NH_TipRuleWinLock"));
        _toolTip.SetToolTip(_cmbNitroKey, Loc.Get("Loc_NitroToggleDesc"));
        _toolTip.SetToolTip(_tglOverlay, Loc.Get("NH_TipOsd"));
        _toolTip.SetToolTip(_tglOsdToasts, Loc.Get("Loc_OverlayTrayDesc"));
        _toolTip.SetToolTip(_tglFnOsd, Loc.Get("NH_FnOsd"));
        _toolTip.SetToolTip(_btnAcerStop, Loc.Get("NH_TipAcerStop"));
        _toolTip.SetToolTip(_btnAcerStart, Loc.Get("NH_TipAcerStart"));
        _toolTip.SetToolTip(_tglUsbCharge, Loc.Get("NH_TipUsbCharge"));
        _toolTip.SetToolTip(_tglKeepAwake, Loc.Get("NH_TipKeepAwake"));
        _toolTip.SetToolTip(_tglMicPin, Loc.Get("NH_TipMicPin"));
        _toolTip.SetToolTip(_btnBios, Loc.Get("NH_TipBios"));
        UpdateBootLogoTooltip();
        _toolTip.SetToolTip(_btnDiag, Loc.Get("NH_TipDiag"));
        _toolTip.SetToolTip(_tglAutoHide, Loc.Get("NH_PinTooltip"));
        _toolTip.SetToolTip(_lblPopupFadeIn, Loc.Get("NH_PopupFadeInTip"));
        _toolTip.SetToolTip(_tglPopupFadeIn, Loc.Get("NH_PopupFadeInTip"));
        _toolTip.SetToolTip(_btnExportJson, Loc.Get("Loc_SettingsBackupDesc"));
        _toolTip.SetToolTip(_btnImportJson, Loc.Get("Loc_SettingsBackupDesc"));
        _toolTip.SetToolTip(_btnCheckUpdates, Loc.Get("NH_VersionCheckTooltip"));
    }

    public override void ApplyTheme()
    {
        base.ApplyTheme();
        var p = NTheme.Current;
        foreach (var page in _pages)
        {
            if (page == null) continue;
            page.BackColor = p.Surface;
            foreach (Control c in page.Controls)
            {
                if (c is Label lbl)
                {
                    lbl.ForeColor = Equals(lbl.Tag, "status-warning")
                        ? NTheme.WarningOnSurface(p)
                        : (lbl.Font.Bold ? p.TextPrimary : p.TextSecondary);
                }
            }
        }

        ApplyAcerServiceButtonStyles();
    }

    public void LoadAllData()
    {
        _suppressUi = true;
        try
        {
            // Profiles & Scenes
            _tglAppProfiles.Checked = AppProfileStore.Enabled;
            _chkRuleOverdrive.Enabled = _engine.LcdOverdriveSupported;
            if (!_engine.LcdOverdriveSupported)
                _chkRuleOverdrive.Checked = false;
            _rules = _engine.IsPreviewMode
                ? new List<AppProfileRule>
                {
                    new() { Executable = "cs2.exe", DisplayName = "CS2", Profile = PowerProfile.Performance, RefreshHz = 165, WinKeyLock = true },
                    new() { Executable = "Cyberpunk2077.exe", DisplayName = "Cyberpunk 2077", Profile = PowerProfile.Turbo, RefreshHz = 165, WinKeyLock = true }
                }
                : AppProfileStore.Load();
            RefreshRulesList();

            _scenes = _engine.IsPreviewMode ? SceneStore.Defaults() : SceneStore.Load();
            RefreshScenesList();
            RefreshAutoSceneCombos();

            // Nitro key
            var nk = SettingsManager.Get(NHelperEngine.NitroKeyActionKey, "open").ToLowerInvariant();
            _cmbNitroKey.SelectedIndex = nk switch { "cycle" => 1, "off" => 2, _ => 0 };
            RefreshHotkeyLabels();

            // Overlay
            _tglOverlay.Checked = _engine.OverlayEnabled;
            var corner = SettingsManager.Get(TelemetryOverlayForm.CornerSettingKey, "TopLeft");
            int ci = Array.FindIndex(OverlayCornerKeys, k => string.Equals(k, corner, StringComparison.OrdinalIgnoreCase));
            _cmbCorner.SelectedIndex = ci >= 0 ? ci : 0;
            var ov = TelemetryOverlayForm.OverlaySettings.Load();
            _cmbOverlayStyle.SelectedIndex = (int)ov.Style;
            _cmbOverlayColorMode.SelectedIndex = (int)ov.ColorMode;
            _sldOverlayOpacity.Value = ov.OpacityPercent;
            _lblOverlayOpacityVal.Text = $"{ov.OpacityPercent}%";
            _sldOverlayScale.Value = ov.ScalePercent;
            _lblOverlayScaleVal.Text = $"{ov.ScalePercent}%";
            _chkOverlayCpu.Checked = ov.ShowCpu;
            _chkOverlayGpu.Checked = ov.ShowGpu;
            _chkOverlayIgpu.Checked = ov.ShowIgpu;
            _chkOverlayFans.Checked = ov.ShowFans;
            _chkOverlayPowerClock.Checked = ov.ShowPowerClock;
            _chkOverlayShowGraph.Checked = ov.ShowGraph;
            _chkOverlayShowLoadBars.Checked = ov.ShowLoadBars;
            SyncOverlayStyleControls();
            _tglOsdToasts.Checked = _engine.OsdToastsEnabled;
            _tglFnOsd.Checked = _engine.FnOsdEnabled;
            _tglFnOsd.Enabled = _tglOsdToasts.Checked;

            // System
            _txtAcList.Text = AutoAntiCheatManager.ProcessList;
            SyncUsbChargingControlsFromEngine();
            _tglKeepAwake.Checked = _engine.KeepAwakeEnabled;

            var pins = _engine.IsPreviewMode ? new List<MicrophoneManager.Pin>() : MicrophoneManager.Pins;
            _tglMicPin.Checked = pins.Count > 0;
            if (pins.Count > 0)
            {
                int pct = (int)Math.Round(pins[0].Level * 100);
                _cmbMicLevel.SelectedIndex = pct <= 80 ? 0 : pct <= 90 ? 1 : pct <= 97 ? 2 : 3;
            }

            if (_engine.BatteryHealth is { } bh)
            {
                string cycles = bh.CycleCount.HasValue
                    ? (Loc.IsRussian ? $" · циклов: {bh.CycleCount}" : $" · cycles: {bh.CycleCount}")
                    : "";
                _lblBatteryHealth.Text = Loc.IsRussian
                    ? $"Здоровье батареи: {bh.Percent}% ({bh.FullChargeCapacityMwh} / {bh.DesignCapacityMwh} mWh{cycles})"
                    : $"Battery health: {bh.Percent}% ({bh.FullChargeCapacityMwh} / {bh.DesignCapacityMwh} mWh{cycles})";
            }
            else
            {
                _lblBatteryHealth.Text = Loc.IsRussian ? "Здоровье батареи: н/д" : "Battery health: n/a";
            }

            _lblSystemSummary.Text = $"{_engine.ModelName} · {_engine.CpuName} · {_engine.GpuName} · v{AppVersion.Display}";
            if (_engine.IsPreviewMode)
            {
                ApplyAcerServicesStatusUi(_engine.PreviewAcerServices);
            }
            else
            {
                int version = ++_acerStateLoadVersion;
                _ = RefreshAcerServiceStatusAsync(version);
            }
            EnsureBootLogoSupportProbed();
            _btnDiag.Enabled = !_engine.IsSimulationMode;

            // Look & Backup
            _cmbTheme.SelectedIndex = (int)NTheme.Preference;
            _cmbAccent.SelectedIndex = (int)NTheme.Accent;
            _cmbLang.SelectedIndex = Loc.IsRussian ? 0 : 1;
            _cmbTrayStyle.SelectedIndex = (int)NTheme.TrayStyle;
            _tglAutoHide.Checked = SettingsManager.Get(NTheme.AutoHidePopupKey, 1) == 1;
            _tglPopupFadeIn.Checked = SettingsManager.Get(NTheme.PopupFadeInKey, 0) == 1;

            _lblBackupStatus.Text = Loc.IsRussian
                ? "Настройки хранятся в HKCU\\Software\\NHelper."
                : "Settings are stored in HKCU\\Software\\NHelper.";
        }
        finally
        {
            _suppressUi = false;
        }
    }

    private void RefreshRulesList()
    {
        _lstRules.BeginUpdate();
        try
        {
            _lstRules.Items.Clear();
            foreach (var r in _rules)
            {
                var hz = r.RefreshHz > 0 ? $" · {r.RefreshHz}Hz" : "";
                var smu = !string.IsNullOrWhiteSpace(r.AmdSmuPreset)
                    ? $" · SMU:{FormatSmuPresetName(r.AmdSmuPreset)}"
                    : "";
                var od = r.LcdOverdrive == true ? " · OD" : "";
                var wl = r.WinKeyLock ? " · WinLock" : "";
                _lstRules.Items.Add($"{r.Executable}  →  {FormatProfileName(r.Profile)}{hz}{smu}{od}{wl}");
            }
        }
        finally
        {
            _lstRules.EndUpdate();
        }
    }

    private static string FormatProfileName(PowerProfile profile) => profile switch
    {
        PowerProfile.Eco => Loc.Get("NH_ModeEco"),
        PowerProfile.Quiet => Loc.Get("NH_ModeQuiet"),
        PowerProfile.Balanced => Loc.Get("NH_ModeBalanced"),
        PowerProfile.Performance => Loc.Get("NH_ModePerformance"),
        PowerProfile.Turbo => Loc.Get("NH_ModeTurbo"),
        _ => profile.ToString()
    };

    private static string FormatSmuPresetName(string? presetKey) => (presetKey ?? "").Trim().ToLowerInvariant() switch
    {
        "cool" => Loc.Get("NH_PresetCool"),
        "quiet" => Loc.Get("NH_PresetQuiet"),
        "balanced" => Loc.Get("NH_PresetBalanced"),
        "performance" or "perf" => Loc.Get("NH_PresetPerf"),
        "max" => Loc.Get("NH_PresetMax"),
        _ => presetKey ?? ""
    };

    private void RefreshScenesList()
    {
        _lstScenes.BeginUpdate();
        try
        {
            _lstScenes.Items.Clear();
            foreach (var s in _scenes)
                _lstScenes.Items.Add($"{s.Name}  —  {s.Summary}");
        }
        finally
        {
            _lstScenes.EndUpdate();
        }
    }

    private static void ClearDuplicateHotkeys(string targetRegKey, string encodedBinding)
    {
        if (!HotkeyBinding.TryParse(encodedBinding, out var targetMods, out var targetVk))
            return;

        foreach (var key in HotkeyKeys)
        {
            if (string.Equals(key, targetRegKey, StringComparison.OrdinalIgnoreCase))
                continue;

            var existing = SettingsManager.Get(key, "");
            if (HotkeyBinding.TryParse(existing, out var existingMods, out var existingVk) &&
                existingMods == targetMods &&
                existingVk == targetVk)
            {
                HotkeyDefaults.ClearBinding(key);
            }
        }
    }

    private void RefreshHotkeyLabels()
    {
        var noneLabel = Loc.Get("NH_HotkeyNone");
        for (int i = 0; i < _hotkeyRows.Length; i++)
        {
            var row = _hotkeyRows[i];
            if (i == _capturingRow)
            {
                row.CaptureBtn.Text = Loc.Get("NH_HotkeyPressPrompt");
                row.CaptureBtn.Active = true;
            }
            else
            {
                var raw = SettingsManager.Get(row.RegKey, "");
                row.CaptureBtn.Text = HotkeyBinding.Format(raw, noneLabel);
                row.CaptureBtn.Active = false;
            }
        }
    }

    private void OnBrowseGameExeClick(object? sender, EventArgs e)
    {
        using var ofd = new OpenFileDialog
        {
            Title = Loc.IsRussian ? "Выберите игру или программу (.exe)" : "Select game or application (.exe)",
            Filter = Loc.IsRussian ? "Программы (*.exe)|*.exe|Все файлы (*.*)|*.*" : "Applications (*.exe)|*.exe|All files (*.*)|*.*",
            DereferenceLinks = true
        };
        if (ofd.ShowDialog(this) != DialogResult.OK) return;
        _txtRuleExe.Text = Path.GetFileName(ofd.FileName);
    }

    private void OnPickRunningAppClick(object? sender, EventArgs e)
    {
        _runningAppsMenu?.Dispose();
        _runningAppsMenu = new ContextMenuStrip
        {
            ShowImageMargin = false,
            Font = Font,
            BackColor = NTheme.Current.Card,
            ForeColor = NTheme.Current.TextPrimary
        };

        var items = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var proc in Process.GetProcesses())
            {
                try
                {
                    if (proc.Id == Environment.ProcessId) continue;
                    if (proc.MainWindowHandle == IntPtr.Zero && string.IsNullOrWhiteSpace(proc.MainWindowTitle))
                        continue;

                    string exe = $"{proc.ProcessName}.exe";
                    string title = string.IsNullOrWhiteSpace(proc.MainWindowTitle)
                        ? exe
                        : $"{exe}  —  {TrimTitle(proc.MainWindowTitle, 38)}";
                    if (!items.ContainsKey(exe))
                        items[exe] = title;
                }
                catch { }
                finally { proc.Dispose(); }
            }
        }
        catch { }

        if (items.Count == 0)
        {
            var empty = new ToolStripMenuItem(Loc.IsRussian ? "Нет запущенных оконных приложений" : "No running apps found")
            {
                Enabled = false
            };
            _runningAppsMenu.Items.Add(empty);
        }
        else
        {
            foreach (var kv in items)
            {
                string exeName = kv.Key;
                var mi = new ToolStripMenuItem(kv.Value)
                {
                    BackColor = NTheme.Current.Card,
                    ForeColor = NTheme.Current.TextPrimary
                };
                mi.Click += (_, _) => _txtRuleExe.Text = exeName;
                _runningAppsMenu.Items.Add(mi);
            }
        }

        _runningAppsMenu.Show(_btnPickRunning, new Point(0, _btnPickRunning.Height + 2));
    }

    private static string TrimTitle(string title, int maxLen) =>
        title.Length <= maxLen ? title : title[..(maxLen - 1)] + "…";

    private void OnAddRuleClick(object? sender, EventArgs e)
    {
        var exe = _txtRuleExe.Text.Trim();
        if (string.IsNullOrWhiteSpace(exe)) return;
        if (!exe.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) exe += ".exe";

        PowerProfile[] map = { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance, PowerProfile.Turbo };
        var prof = map[Math.Clamp(_cmbRuleProfile.SelectedIndex, 0, map.Length - 1)];
        int hz = _cmbRuleHz.SelectedIndex >= 0 && _cmbRuleHz.SelectedIndex < _ruleHzOptions.Length
            ? _ruleHzOptions[_cmbRuleHz.SelectedIndex]
            : 0;
        string[] smuMap = { "", "Cool", "Quiet", "Balanced", "Performance", "Max" };
        var smuKey = _engine.IsAmdCpu ? smuMap[Math.Clamp(_cmbRuleSmu.SelectedIndex, 0, smuMap.Length - 1)] : "";

        var existing = _rules.FirstOrDefault(r => string.Equals(r.Executable, exe, StringComparison.OrdinalIgnoreCase));
        bool? lcdOverdrive = _engine.LcdOverdriveSupported
            ? (_chkRuleOverdrive.Checked ? true : null)
            : existing?.LcdOverdrive;

        _rules.RemoveAll(r => string.Equals(r.Executable, exe, StringComparison.OrdinalIgnoreCase));
        _rules.Add(new AppProfileRule
        {
            Executable = exe,
            DisplayName = Path.GetFileNameWithoutExtension(exe),
            Profile = prof,
            RefreshHz = hz,
            AmdSmuPreset = smuKey,
            LcdOverdrive = lcdOverdrive,
            WinKeyLock = _chkRuleWinLock.Checked,
            Enabled = true
        });
        AppProfileStore.Save(_rules);
        AppEvents.RaiseAppProfilesChanged();
        _txtRuleExe.Clear();
        RefreshRulesList();
    }

    private void OnDeleteRuleClick(object? sender, EventArgs e)
    {
        if (_lstRules.SelectedIndex < 0 || _lstRules.SelectedIndex >= _rules.Count) return;
        _rules.RemoveAt(_lstRules.SelectedIndex);
        AppProfileStore.Save(_rules);
        AppEvents.RaiseAppProfilesChanged();
        RefreshRulesList();
    }

    private void RefreshAutoSceneCombos()
    {
        bool prev = _suppressUi;
        _suppressUi = true;
        try
        {
            string noneLabel = Loc.IsRussian ? "— Не менять —" : "— None —";
            _cmbAutoAcScene.Items.Clear();
            _cmbAutoDcScene.Items.Clear();
            _cmbAutoAcScene.Items.Add(noneLabel);
            _cmbAutoDcScene.Items.Add(noneLabel);
            foreach (var s in _scenes)
            {
                _cmbAutoAcScene.Items.Add(s.Name);
                _cmbAutoDcScene.Items.Add(s.Name);
            }

            var acId = SceneStore.AutoSwitchId(online: true);
            var dcId = SceneStore.AutoSwitchId(online: false);
            int acIdx = _scenes.FindIndex(s => string.Equals(s.Id, acId, StringComparison.OrdinalIgnoreCase));
            int dcIdx = _scenes.FindIndex(s => string.Equals(s.Id, dcId, StringComparison.OrdinalIgnoreCase));
            _cmbAutoAcScene.SelectedIndex = acIdx >= 0 ? acIdx + 1 : 0;
            _cmbAutoDcScene.SelectedIndex = dcIdx >= 0 ? dcIdx + 1 : 0;
        }
        finally
        {
            _suppressUi = prev;
        }
    }

    private void SaveAutoSwitchScene(bool online, int comboIndex)
    {
        if (_suppressUi) return;
        string id = comboIndex > 0 && comboIndex - 1 < _scenes.Count ? _scenes[comboIndex - 1].Id : "";
        SettingsManager.Save(online ? SceneStore.AutoSwitchAcKey : SceneStore.AutoSwitchDcKey, id);
    }

    private void OnEditSceneClick(object? sender, EventArgs e)
    {
        if (_lstScenes.SelectedIndex < 0 || _lstScenes.SelectedIndex >= _scenes.Count) return;
        using var dlg = new SceneEditorDialog(_scenes[_lstScenes.SelectedIndex], _engine.HasNvidiaGpu ? _engine.GpuName : null);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        _scenes[_lstScenes.SelectedIndex] = dlg.ResultScene;
        SceneStore.Save(_scenes);
        RefreshScenesList();
        RefreshAutoSceneCombos();
    }

    private void OnSaveCurrentAsSceneClick(object? sender, EventArgs e)
    {
        var draft = new Scene
        {
            Name = $"{_engine.CurrentProfile} ({DateTime.Now:HH:mm})",
            SetProfile = true,
            Profile = _engine.CurrentProfile,
            SetFan = true,
            Fan = _engine.CurrentFanMode,
            SetAudio = _engine.DtsAvailable,
            Audio = _engine.CurrentDtsPreset
        };
        using var dlg = new SceneEditorDialog(draft, _engine.HasNvidiaGpu ? _engine.GpuName : null);
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        _scenes.Add(dlg.ResultScene);
        SceneStore.Save(_scenes);
        RefreshScenesList();
        RefreshAutoSceneCombos();
    }

    private void OnDeleteSceneClick(object? sender, EventArgs e)
    {
        if (_lstScenes.SelectedIndex < 0 || _lstScenes.SelectedIndex >= _scenes.Count) return;
        _scenes.RemoveAt(_lstScenes.SelectedIndex);
        SceneStore.Save(_scenes);
        RefreshScenesList();
        RefreshAutoSceneCombos();
    }

    private async void ApplyMicPinFromUi()
    {
        try
        {
            if (_suppressUi || _engine.IsPreviewMode || _micPinInFlight || IsDisposed) return;

            bool enabled = _tglMicPin.Checked;
            double[] levels = { 0.75, 0.85, 0.95, 1.00 };
            double lvl = levels[Math.Clamp(_cmbMicLevel.SelectedIndex, 0, levels.Length - 1)];

            _micPinInFlight = true;
            _tglMicPin.Enabled = false;
            _cmbMicLevel.Enabled = false;
            try
            {
                await Task.Run(() =>
                {
                    if (!enabled)
                    {
                        foreach (var pin in MicrophoneManager.Pins)
                            MicrophoneManager.RemovePin(pin.Id);
                        _engine.RefreshMicWatcher();
                        return;
                    }

                    var devices = MicrophoneManager.Enumerate();
                    foreach (var d in devices)
                    {
                        MicrophoneManager.SavePin(d.Id, lvl);
                        MicrophoneManager.SetLevel(d.Id, lvl);
                    }
                    _engine.RefreshMicWatcher();
                });
            }
            finally
            {
                _micPinInFlight = false;
                if (!IsDisposed)
                {
                    _tglMicPin.Enabled = true;
                    _cmbMicLevel.Enabled = true;
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("UI: ApplyMicPinFromUi failed.", ex);
        }
    }

    internal async Task HandleAcerServicesActionAsync(
        Func<Task<AcerServiceManager.AcerServiceOperationResult>> action,
        string actionName)
    {
        if (IsDisposed) return;
        _btnAcerStop.Enabled = false;
        _btnAcerStart.Enabled = false;
        try
        {
            var res = await action();
            if (IsDisposed) return;
            _lblAcerStatus.Text = res.Message;
            _lblAcerStatus.Tag = null;
            _lblAcerStatus.ForeColor = NTheme.Current.TextSecondary;
            if (res.Success || res.Changed > 0)
                AppEvents.RaiseAcerServicesChanged();
            if (res.Success)
                await RefreshAcerServiceStatusAsync(++_acerStateLoadVersion);
        }
        catch (Exception ex)
        {
            Logger.Warn($"UI: {actionName} failed.", ex);
        }
        finally
        {
            if (!IsDisposed)
                ApplyAcerServiceButtonStyles();
        }
    }

    private static void SetAcerServiceButtonStyle(NTileButton button, bool primary)
    {
        button.Enabled = primary;
        button.AccentFilled = primary;
        button.Secondary = !primary;
        button.Active = false;
        button.ActiveColor = Color.Empty;
        button.Invalidate();
    }

    private void ApplyAcerServiceButtonStyles()
    {
        if (_btnAcerStop == null || _btnAcerStart == null) return;

        var services = _lastAcerServices;
        if (services == null || services.Count == 0)
        {
            SetAcerServiceButtonStyle(_btnAcerStop, primary: false);
            SetAcerServiceButtonStyle(_btnAcerStart, primary: false);
            return;
        }

        bool anyRunning = services.Any(s => s.NeedsStop);
        SetAcerServiceButtonStyle(_btnAcerStop, primary: anyRunning);
        SetAcerServiceButtonStyle(_btnAcerStart, primary: !anyRunning);
    }

    internal void ApplyAcerServicesStatusUi(IReadOnlyList<AcerServiceManager.AcerServiceInfo> services)
    {
        _lastAcerServices = services;
        var running = services.Where(s => s.NeedsStop).ToList();
        if (running.Count > 0)
        {
            var names = string.Join(", ", running.Select(s => s.Name));
            _lblAcerStatus.Text = string.Format(Loc.Get("NH_AcerStatusRunningNames"), running.Count, names);
            _lblAcerStatus.Tag = "status-warning";
            _lblAcerStatus.ForeColor = NTheme.WarningOnSurface(NTheme.Current);
        }
        else
        {
            _lblAcerStatus.Text = string.Format(Loc.Get("NH_AcerStatusNoneRunning"), services.Count);
            _lblAcerStatus.Tag = null;
            _lblAcerStatus.ForeColor = NTheme.Current.TextSecondary;
        }

        ApplyAcerServiceButtonStyles();
    }

    private async Task RefreshAcerServiceStatusAsync(int version)
    {
        if (_engine.IsPreviewMode)
        {
            ApplyAcerServicesStatusUi(_engine.PreviewAcerServices);
            return;
        }

        try
        {
            var st = await Task.Run(AcerServiceManager.GetState);
            if (IsDisposed || version != _acerStateLoadVersion) return;

            ApplyAcerServicesStatusUi(st.Services);
        }
        catch (Exception ex)
        {
            Logger.Warn("UI: RefreshAcerServiceStatusAsync failed.", ex);
        }
    }

    private static int UsbFloorToIndex(int floor) => floor <= 15 ? 0 : floor >= 25 ? 2 : 1;

    internal void SyncUsbChargingControlsFromEngine()
    {
        if (IsDisposed) return;
        bool prevSuppress = _suppressUi;
        _suppressUi = true;
        try
        {
            bool canEdit = _engine.UsbChargingSupported;
            _tglUsbCharge.Enabled = canEdit;
            _cmbUsbFloor.Enabled = canEdit;
            _tglUsbCharge.Checked = _engine.UsbChargingEnabled;
            _cmbUsbFloor.SelectedIndex = UsbFloorToIndex(_engine.UsbChargingFloor);
        }
        finally
        {
            _suppressUi = prevSuppress;
        }
    }

    internal Task<(bool LastOk, long AppliedVersion)>? EnqueueUsbChargingWrite(bool enabled, int floor)
    {
        if (IsDisposed) return null;

        lock (_usbChargingGate)
        {
            _pendingUsbCharging = (enabled, floor);
            _usbChargingVersion++;
            if (_usbChargingInFlight)
                return null;

            _usbChargingInFlight = true;
            try
            {
                return Task.Run(DrainUsbChargingQueue);
            }
            catch
            {
                _usbChargingInFlight = false;
                throw;
            }
        }
    }

    private (bool LastOk, long AppliedVersion) DrainUsbChargingQueue()
    {
        bool lastOk = true;
        long appliedVersion = 0;
        bool clearedInFlight = false;
        try
        {
            while (true)
            {
                (bool Enabled, int Floor) request;
                long version;
                lock (_usbChargingGate)
                {
                    if (_pendingUsbCharging is not { } next)
                    {
                        _usbChargingInFlight = false;
                        clearedInFlight = true;
                        return (lastOk, appliedVersion);
                    }

                    request = next;
                    version = _usbChargingVersion;
                    _pendingUsbCharging = null;
                }

                appliedVersion = version;
                try
                {
                    var writer = UsbChargingWriterOverride ?? _engine.SetUsbCharging;
                    lastOk = writer(request.Enabled, request.Floor);
                }
                catch (Exception ex)
                {
                    Logger.Warn("UI: SetUsbCharging failed.", ex);
                    lastOk = false;
                }
            }
        }
        finally
        {
            if (!clearedInFlight)
            {
                lock (_usbChargingGate)
                {
                    _usbChargingInFlight = false;
                }
            }
        }
    }

    internal async Task ApplyUsbChargingCoreAsync(bool enabled, int floor)
    {
        if (_engine.IsPreviewMode && UsbChargingWriterOverride == null)
        {
            _engine.SetUsbCharging(enabled, floor);
            SyncUsbChargingControlsFromEngine();
            return;
        }

        if (IsDisposed) return;

        var drainTask = EnqueueUsbChargingWrite(enabled, floor);
        if (drainTask == null) return;

        var (lastOk, appliedVersion) = await drainTask;
        if (IsDisposed) return;

        bool shouldRollback;
        lock (_usbChargingGate)
        {
            shouldRollback = !lastOk
                && !_pendingUsbCharging.HasValue
                && !_usbChargingInFlight
                && appliedVersion == _usbChargingVersion;
        }

        if (shouldRollback)
            SyncUsbChargingControlsFromEngine();
    }

    private async void ApplyUsbChargingFromUi(bool enabled, int floor)
    {
        try
        {
            await ApplyUsbChargingCoreAsync(enabled, floor);
        }
        catch (Exception ex)
        {
            Logger.Warn("UI: ApplyUsbChargingFromUi failed.", ex);
        }
    }

    private async void OnOpenBiosClick(object? sender, EventArgs e)
    {
        try
        {
            if (_engine.IsPreviewMode) return;
            _btnBios.Enabled = false;
            try
            {
                var snap = await AcerBiosManager.ReadSettingsAsync();
                if (IsDisposed) return;
                if (snap.Settings.Count == 0)
                {
                    MessageBox.Show(snap.StatusMessage ?? "BIOS WMI settings unavailable.", Loc.Get("NH_BiosSettings"), MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return;
                }
                using var dlg = new BiosEditorDialog(snap);
                dlg.ShowDialog(this);
            }
            finally
            {
                if (!IsDisposed) _btnBios.Enabled = true;
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("UI: OnOpenBiosClick failed.", ex);
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        if (Volatile.Read(ref _bootLogoSupportState) != 0 && !IsDisposed && !Disposing)
            ApplyBootLogoSupportUi();
    }

    private void EnsureBootLogoSupportProbed()
    {
        if (IsDisposed || Disposing)
            return;

        if (_engine.IsPreviewMode && BootLogoSupportReaderOverride == null)
        {
            Interlocked.Exchange(ref _bootLogoSupportState, 1);
            Interlocked.Exchange(ref _bootLogoProbeState, 2);
            ApplyBootLogoSupportUi();
            return;
        }

        if (Interlocked.CompareExchange(ref _bootLogoProbeState, 1, 0) != 0)
        {
            if (Volatile.Read(ref _bootLogoSupportState) != 0)
                ApplyBootLogoSupportUi();
            return;
        }

        _ = RefreshBootLogoSupportCoreAsync();
    }

    internal Task RefreshBootLogoSupportAsync()
    {
        if (IsDisposed || Disposing)
            return Task.CompletedTask;

        Interlocked.Exchange(ref _bootLogoProbeState, 1);
        return RefreshBootLogoSupportCoreAsync();
    }

    internal async Task WaitForBootLogoProbeForTestAsync()
    {
        if (IsDisposed || Disposing)
            return;

        await RefreshBootLogoSupportAsync().ConfigureAwait(true);

        if (IsDisposed || Disposing)
            return;

        if (InvokeRequired)
        {
            if (!IsHandleCreated)
                return;

            var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            try
            {
                BeginInvoke(new Action(() =>
                {
                    try
                    {
                        if (!IsDisposed && !Disposing)
                            ApplyBootLogoSupportUi();
                    }
                    finally
                    {
                        tcs.TrySetResult();
                    }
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

            await tcs.Task.ConfigureAwait(false);
        }
        else
        {
            ApplyBootLogoSupportUi();
        }
    }

    private Task RefreshBootLogoSupportCoreAsync()
    {
        var reader = BootLogoSupportReaderOverride ?? (() => BootLogo.IsSupported);
        return Task.Run(() =>
        {
            bool supported;
            try
            {
                supported = reader();
            }
            catch (Exception ex)
            {
                Logger.Warn("UI: BootLogo support probe failed.", ex);
                supported = false;
            }

            Interlocked.Exchange(ref _bootLogoSupportState, supported ? 1 : 2);
            Interlocked.Exchange(ref _bootLogoProbeState, 2);

            if (IsDisposed || Disposing)
                return;

            if (IsHandleCreated)
            {
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        if (!IsDisposed && !Disposing)
                            ApplyBootLogoSupportUi();
                    }));
                }
                catch (ObjectDisposedException) { }
                catch (InvalidOperationException) { }
            }
        });
    }

    private void ApplyBootLogoSupportUi()
    {
        if (IsDisposed || Disposing || _btnBootLogo == null)
            return;

        _btnBootLogo.Enabled = Volatile.Read(ref _bootLogoSupportState) == 1;
        UpdateBootLogoTooltip();
    }

    private void UpdateBootLogoTooltip()
    {
        if (IsDisposed || Disposing || _btnBootLogo == null)
            return;

        var key = Volatile.Read(ref _bootLogoSupportState) == 2
            ? "NH_TipBootLogoUnsupported"
            : "NH_TipBootLogo";
        _toolTip.SetToolTip(_btnBootLogo, Loc.Get(key));
    }

    private async void OnBootLogoClick(object? sender, EventArgs e)
    {
        try
        {
            if (_engine.IsPreviewMode || Volatile.Read(ref _bootLogoSupportState) != 1) return;
            _btnBootLogo.Enabled = false;
            try
            {
                var current = await Task.Run(BootLogo.Read);
                if (IsDisposed) return;

                var prompt = current.HasValue
                    ? (Loc.IsRussian
                        ? $"Текущий кастомный логотип: {current.Value.Name}\n\nДа — выбрать новую картинку (JPG/PNG/GIF)\nНет — вернуть стандартный логотип Acer\nОтмена — закрыть"
                        : $"Active custom logo: {current.Value.Name}\n\nYes — choose new picture (JPG/PNG/GIF)\nNo — restore Acer default logo\nCancel — close")
                    : (Loc.IsRussian
                        ? "Установлен стандартный логотип Acer.\n\nДа — выбрать картинку загрузки (JPG/PNG/GIF)\nНет — восстановить настройки по умолчанию"
                        : "Default Acer boot logo is active.\n\nYes — choose custom boot image (JPG/PNG/GIF)\nNo — restore defaults");

                var title = Loc.Get("NH_BootLogoTitle");
                var res = MessageBox.Show(this, prompt, title, MessageBoxButtons.YesNoCancel, MessageBoxIcon.Question, MessageBoxDefaultButton.Button3);
                if (res == DialogResult.Cancel || IsDisposed) return;

                if (res == DialogResult.No)
                {
                    var restoreResult = await Task.Run(() =>
                    {
                        bool ok = BootLogo.Restore(out var err, userInitiated: true);
                        return (ok, err);
                    });
                    if (IsDisposed) return;

                    MessageBox.Show(
                        restoreResult.ok ? (Loc.IsRussian ? "Стандартный логотип Acer восстановлен." : "Acer default boot logo restored.") : restoreResult.err,
                        title, MessageBoxButtons.OK, restoreResult.ok ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
                    return;
                }

                using var ofd = new OpenFileDialog
                {
                    Title = Loc.IsRussian ? "Выберите картинку для Boot Logo" : "Select Boot Logo image",
                    Filter = "Images (*.jpg;*.jpeg;*.png;*.bmp;*.gif)|*.jpg;*.jpeg;*.png;*.bmp;*.gif"
                };
                if (ofd.ShowDialog(this) != DialogResult.OK || IsDisposed) return;

                string selectedFile = ofd.FileName;
                var applyResult = await Task.Run(() =>
                {
                    bool applied = BootLogo.Apply(selectedFile, out var applyErr, userInitiated: true);
                    return (applied, applyErr);
                });
                if (IsDisposed) return;

                MessageBox.Show(
                    applyResult.applied ? (Loc.IsRussian ? "Новый Boot Logo записан в EFI-раздел! Применится при следующей перезагрузке." : "Boot Logo written to EFI partition! It will appear on next reboot.") : applyResult.applyErr,
                    title,
                    MessageBoxButtons.OK,
                    applyResult.applied ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
            }
            finally
            {
                if (!IsDisposed && !Disposing)
                    _btnBootLogo.Enabled = Volatile.Read(ref _bootLogoSupportState) == 1;
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("UI: OnBootLogoClick failed.", ex);
        }
    }

    private async void OnExportDiagClick(object? sender, EventArgs e)
    {
        try
        {
            if (_engine.IsPreviewMode || _engine.IsSimulationMode) return;
            _btnDiag.Enabled = false;
            try
            {
                var res = await DiagnosticsCollector.ExportAsync(
                    ct => _engine.GpuManager != null
                        ? _engine.GpuManager.GetDiagnosticsSnapshotAsync(ct)
                        : Task.FromResult(new Dictionary<string, object?>()),
                    progress: null,
                    CancellationToken.None);
                if (IsDisposed) return;
                MessageBox.Show(
                    Loc.IsRussian
                        ? $"Диагностика сохранена:\n{res.ZipPath}\nОшибок сбора: {res.ErrorCount}"
                        : $"Diagnostics saved:\n{res.ZipPath}\nCollection errors: {res.ErrorCount}",
                    AppIdentity.ProductName,
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
            finally
            {
                if (!IsDisposed) _btnDiag.Enabled = !_engine.IsSimulationMode;
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("UI: OnExportDiagClick failed.", ex);
        }
    }

    private void OnExportJsonClick(object? sender, EventArgs e)
    {
        if (_engine.IsPreviewMode) return;
        using var sfd = new SaveFileDialog
        {
            Filter = "JSON (*.json)|*.json",
            FileName = $"NHelper-Backup-{DateTime.Now:yyyyMMdd}.json"
        };
        if (sfd.ShowDialog(this) != DialogResult.OK) return;

        var res = SettingsBackupManager.ExportToFile(sfd.FileName);
        _lblBackupStatus.Text = res.Message;
    }

    private void OnImportJsonClick(object? sender, EventArgs e)
    {
        if (_engine.IsPreviewMode) return;
        using var ofd = new OpenFileDialog { Filter = "JSON (*.json)|*.json" };
        if (ofd.ShowDialog(this) != DialogResult.OK) return;

        var res = SettingsBackupManager.ImportFromFile(ofd.FileName);
        _lblBackupStatus.Text = res.Message;
        LoadAllData();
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
            AppEvents.AppearanceChanged -= OnAppearanceOrLangChanged;
            AppEvents.LanguageChanged -= OnAppearanceOrLangChanged;
            _runningAppsMenu?.Dispose();
            _toolTip.Dispose();
        }
        base.Dispose(disposing);
    }
}
