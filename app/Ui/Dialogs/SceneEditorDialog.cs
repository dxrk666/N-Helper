using System;
using System.Drawing;
using System.Windows.Forms;
using NHelper.Enums;
using NHelper.Localization;
using NHelper.Managers;
using NHelper.Ui.Controls;

namespace NHelper.Ui.Dialogs;

/// <summary>
/// Clean-room modal editor for creating or modifying a Scene (Name, Mode, Fans, CPU Boost, GPU OC/Temp/Cap, DTS).
/// </summary>
public sealed class SceneEditorDialog : NForm
{
    public Scene ResultScene { get; private set; }

    private TextBox _txtName = null!;
    private CheckBox _chkProfile = null!;
    private NComboBox _cmbProfile = null!;
    private CheckBox _chkFan = null!;
    private NComboBox _cmbFan = null!;
    private CheckBox _chkCpu = null!;
    private NComboBox _cmbBoost = null!;
    private CheckBox _chkGpu = null!;
    private NumericUpDown _numCore = null!;
    private NumericUpDown _numMem = null!;
    private NumericUpDown _numTemp = null!;
    private NumericUpDown _numCap = null!;
    private CheckBox _chkAudio = null!;
    private NComboBox _cmbAudio = null!;

    private static readonly PowerProfile[] ModeValues =
    {
        PowerProfile.Eco, PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance, PowerProfile.Turbo
    };
    private static readonly AppFanMode[] FanValues =
    {
        AppFanMode.Auto, AppFanMode.Max, AppFanMode.Custom
    };
    private static readonly int[] BoostValues = { 0, 1, 2, 4 };

    private readonly string _gpuLabel;
    private readonly ToolTip _toolTip = new();

    public SceneEditorDialog(Scene? existing = null, string? gpuName = null)
    {
        _gpuLabel = string.IsNullOrWhiteSpace(gpuName) ? "NVIDIA GPU" : gpuName;
        ResultScene = existing is not null ? CloneScene(existing) : new Scene
        {
            Name = Loc.IsRussian ? "Новая сцена" : "New Scene",
            SetProfile = true,
            Profile = PowerProfile.Performance,
            SetFan = true,
            Fan = AppFanMode.Auto
        };

        Text = existing is not null
            ? Loc.Get("Loc_SceneEditingSaved")
            : Loc.Get("Loc_SceneEditingNew");
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;

        BuildLayout();
        ApplyTheme();
    }

    private static Scene CloneScene(Scene s) => new()
    {
        Id = s.Id,
        Name = s.Name,
        Description = s.Description,
        SetProfile = s.SetProfile,
        Profile = s.Profile,
        SetFan = s.SetFan,
        Fan = s.Fan,
        SetCoolBoost = s.SetCoolBoost,
        CoolBoostOn = s.CoolBoostOn,
        SetCpu = s.SetCpu,
        CpuBoost = s.CpuBoost,
        CpuBoostName = s.CpuBoostName,
        CpuPl1 = s.CpuPl1,
        CpuPl2 = s.CpuPl2,
        SetGpu = s.SetGpu,
        GpuCore = s.GpuCore,
        GpuMemory = s.GpuMemory,
        GpuThermal = s.GpuThermal,
        GpuClock = s.GpuClock,
        SetAudio = s.SetAudio,
        Audio = s.Audio
    };

    private void BuildLayout()
    {
        int w = S(440);
        int h = S(390);
        int pad = S(14);
        int cw = w - pad * 2;
        int col2 = S(156);
        ClientSize = new Size(w, h);

        int y = pad;

        var lblName = new Label { Location = new Point(pad, y + S(4)), Size = new Size(S(145), S(20)), Text = Loc.IsRussian ? "Название сцены:" : "Scene name:", BackColor = Color.Transparent };
        _txtName = new TextBox { Location = new Point(pad + col2, y), Size = new Size(cw - col2, S(26)), Text = ResultScene.Name };
        Controls.Add(lblName);
        Controls.Add(_txtName);
        y += S(38);

        // Power Profile
        _chkProfile = new CheckBox { Location = new Point(pad, y + S(4)), Size = new Size(S(150), S(22)), Text = Loc.Get("NH_PerfSection"), Checked = ResultScene.SetProfile };
        _cmbProfile = new NComboBox { Location = new Point(pad + col2, y), Size = new Size(cw - col2, S(28)) };
        _cmbProfile.Items.AddRange(new object[]
        {
            Loc.Get("NH_ModeEco"), Loc.Get("NH_ModeQuiet"), Loc.Get("NH_ModeBalanced"), Loc.Get("NH_ModePerformance"), Loc.Get("NH_ModeTurbo")
        });
        _cmbProfile.SelectedIndex = Math.Max(0, Array.IndexOf(ModeValues, ResultScene.Profile));
        Controls.Add(_chkProfile);
        Controls.Add(_cmbProfile);
        y += S(38);

        // Fan Mode
        _chkFan = new CheckBox { Location = new Point(pad, y + S(4)), Size = new Size(S(150), S(22)), Text = Loc.Get("NH_FanCurvesTitle"), Checked = ResultScene.SetFan };
        _cmbFan = new NComboBox { Location = new Point(pad + col2, y), Size = new Size(cw - col2, S(28)) };
        _cmbFan.Items.AddRange(new object[] { Loc.Get("NH_FanAuto"), Loc.Get("NH_FanMax"), Loc.Get("NH_FanCustom") });
        _cmbFan.SelectedIndex = Math.Max(0, Array.IndexOf(FanValues, ResultScene.Fan));
        Controls.Add(_chkFan);
        Controls.Add(_cmbFan);
        y += S(38);

        // CPU Boost
        _chkCpu = new CheckBox { Location = new Point(pad, y + S(4)), Size = new Size(S(150), S(22)), Text = Loc.Get("NH_CpuBoost"), Checked = ResultScene.SetCpu };
        _cmbBoost = new NComboBox { Location = new Point(pad + col2, y), Size = new Size(cw - col2, S(28)) };
        foreach (var v in BoostValues)
            _cmbBoost.Items.Add(FansPowerForm.FormatBoostOptionLabel(v));
        int bi = Array.IndexOf(BoostValues, ResultScene.CpuBoost);
        _cmbBoost.SelectedIndex = bi >= 0 ? bi : 3;
        Controls.Add(_chkCpu);
        Controls.Add(_cmbBoost);
        y += S(40);

        // GPU OC / Temp / Cap
        _chkGpu = new CheckBox { Location = new Point(pad, y + S(2)), Size = new Size(cw, S(22)), Text = Loc.IsRussian ? $"Параметры {_gpuLabel} (Core / Mem / Temp °C / Cap MHz)" : $"{_gpuLabel} Tuning (Core / Mem / Temp °C / Cap MHz)", Checked = ResultScene.SetGpu };
        Controls.Add(_chkGpu);
        y += S(28);

        int nw = (cw - S(18)) / 4;
        _numCore = MakeNum(pad, y, nw, -250, 250, ResultScene.GpuCore);
        _numMem = MakeNum(pad + nw + S(6), y, nw, -500, 1000, ResultScene.GpuMemory);
        _numTemp = MakeNum(pad + (nw + S(6)) * 2, y, nw, 0, 87, ResultScene.GpuThermal);
        _numCap = MakeNum(pad + (nw + S(6)) * 3, y, nw, 0, 2550, ResultScene.GpuClock);
        _toolTip.SetToolTip(_numCore, Loc.Get("NH_GpuCoreOc"));
        _toolTip.SetToolTip(_numMem, Loc.Get("NH_GpuMemOc"));
        _toolTip.SetToolTip(_numTemp, Loc.Get("NH_GpuTempTarget"));
        _toolTip.SetToolTip(_numCap, Loc.Get("NH_GpuClockCap"));
        Controls.Add(_numCore);
        Controls.Add(_numMem);
        Controls.Add(_numTemp);
        Controls.Add(_numCap);
        y += S(40);

        // DTS Audio
        _chkAudio = new CheckBox { Location = new Point(pad, y + S(4)), Size = new Size(S(150), S(22)), Text = Loc.Get("NH_AudioDtsLabel"), Checked = ResultScene.SetAudio };
        _cmbAudio = new NComboBox { Location = new Point(pad + col2, y), Size = new Size(cw - col2, S(28)) };
        foreach (var preset in DtsTrueHarmony.Presets)
            _cmbAudio.Items.Add(DtsTrueHarmony.LocalizedLabelFor(preset.Key));
        int ai = Array.FindIndex(DtsTrueHarmony.Presets, p => string.Equals(p.Key, ResultScene.Audio, StringComparison.OrdinalIgnoreCase));
        _cmbAudio.SelectedIndex = ai >= 0 ? ai : 0;
        Controls.Add(_chkAudio);
        Controls.Add(_cmbAudio);
        y += S(50);

        // Buttons
        var btnSave = new NTileButton
        {
            Location = new Point(pad, y),
            Size = new Size(S(150), S(32)),
            Text = Loc.IsRussian ? "Сохранить" : "Save",
            TileLayout = NTileLayout.TextOnly,
            AccentFilled = true,
            ActiveColor = Color.Empty,
            CornerRadius = 7
        };
        btnSave.Click += OnSaveClick;

        var btnCancel = new NTileButton
        {
            Location = new Point(pad + cw - S(110), y),
            Size = new Size(S(110), S(32)),
            Text = Loc.IsRussian ? "Отмена" : "Cancel",
            TileLayout = NTileLayout.TextOnly,
            Secondary = true,
            CornerRadius = 7
        };
        btnCancel.Click += (_, _) => { DialogResult = DialogResult.Cancel; Close(); };

        Controls.Add(btnSave);
        Controls.Add(btnCancel);
    }

    private static NumericUpDown MakeNum(int x, int y, int w, int min, int max, int val) => new()
    {
        Location = new Point(x, y),
        Size = new Size(w, 26),
        Minimum = min,
        Maximum = max,
        Value = Math.Clamp(val, min, max),
        BackColor = NTheme.Current.InputBg,
        ForeColor = NTheme.Current.TextPrimary,
        BorderStyle = BorderStyle.FixedSingle
    };

    private void OnSaveClick(object? sender, EventArgs e)
    {
        var name = _txtName.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            MessageBox.Show(Loc.Get("Loc_SceneNeedName"), AppIdentity.ProductName, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }

        ResultScene.Name = name;
        ResultScene.SetProfile = _chkProfile.Checked;
        ResultScene.Profile = ModeValues[Math.Clamp(_cmbProfile.SelectedIndex, 0, ModeValues.Length - 1)];
        ResultScene.SetFan = _chkFan.Checked;
        ResultScene.Fan = FanValues[Math.Clamp(_cmbFan.SelectedIndex, 0, FanValues.Length - 1)];
        ResultScene.SetCpu = _chkCpu.Checked;
        ResultScene.CpuBoost = BoostValues[Math.Clamp(_cmbBoost.SelectedIndex, 0, BoostValues.Length - 1)];
        ResultScene.CpuBoostName = _cmbBoost.SelectedItem?.ToString() ?? "";
        ResultScene.SetGpu = _chkGpu.Checked;
        ResultScene.GpuCore = (int)_numCore.Value;
        ResultScene.GpuMemory = (int)_numMem.Value;
        ResultScene.GpuThermal = (int)_numTemp.Value;
        ResultScene.GpuClock = (int)_numCap.Value;
        ResultScene.SetAudio = _chkAudio.Checked;
        int ai = Math.Clamp(_cmbAudio.SelectedIndex, 0, DtsTrueHarmony.Presets.Length - 1);
        ResultScene.Audio = DtsTrueHarmony.Presets[ai].Key;

        DialogResult = DialogResult.OK;
        Close();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            _toolTip.Dispose();
        base.Dispose(disposing);
    }
}
