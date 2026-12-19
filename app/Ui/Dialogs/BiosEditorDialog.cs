using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Windows.Forms;
using NHelper.Diagnostics;
using NHelper.Localization;
using NHelper.Managers;
using NHelper.Ui.Controls;

namespace NHelper.Ui.Dialogs;

/// <summary>
/// Clean-room dark/light BIOS WMI viewer and editor using AcerBiosManager.
/// Clearly marks BiosRisk.Dangerous entries and supports optional supervisor password.
/// </summary>
public sealed class BiosEditorDialog : NForm
{
    private readonly List<BiosSetting> _settings = new();
    private ListBox _list = null!;
    private Label _lblSelected = null!;
    private Label _lblRisk = null!;
    private NComboBox _cmbValue = null!;
    private TextBox _txtPassword = null!;
    private NTileButton _btnApply = null!;
    private NTileButton _btnClose = null!;
    private Label _lblStatus = null!;

    public BiosEditorDialog(BiosReadSnapshot snapshot)
    {
        Text = Loc.Get("NH_BiosSettings");
        StartPosition = FormStartPosition.CenterParent;
        ShowInTaskbar = false;

        _settings.AddRange(snapshot.Settings);
        BuildLayout(snapshot.StatusMessage);
        ApplyTheme();
    }

    private void BuildLayout(string initialStatus)
    {
        int w = S(540);
        int h = S(440);
        int pad = S(14);
        int cw = w - pad * 2;
        ClientSize = new Size(w, h);

        int y = pad;
        _list = new ListBox
        {
            Location = new Point(pad, y),
            Size = new Size(cw, S(210)),
            Font = TrackFont(new Font("Segoe UI", 8.8f)),
            IntegralHeight = false
        };
        foreach (var s in _settings)
        {
            string tag = s.Risk == BiosRisk.Dangerous ? " [!]" : "";
            _list.Items.Add($"{s.Name}{tag}  =  {s.Current}");
        }
        _list.SelectedIndexChanged += OnSelectionChanged;
        Controls.Add(_list);
        y += S(220);

        _lblSelected = new Label
        {
            Location = new Point(pad, y),
            Size = new Size(cw - S(110), S(20)),
            Font = TrackFont(new Font("Segoe UI", 9f, FontStyle.Bold)),
            BackColor = Color.Transparent
        };
        _lblRisk = new Label
        {
            Location = new Point(pad + cw - S(106), y),
            Size = new Size(S(106), S(20)),
            Font = TrackFont(new Font("Segoe UI", 8.2f, FontStyle.Bold)),
            TextAlign = ContentAlignment.MiddleRight,
            BackColor = Color.Transparent
        };
        Controls.Add(_lblSelected);
        Controls.Add(_lblRisk);
        y += S(26);

        _cmbValue = new NComboBox
        {
            Location = new Point(pad, y),
            Size = new Size(cw, S(28)),
            Enabled = false
        };
        Controls.Add(_cmbValue);
        y += S(38);

        var lblPwd = new Label
        {
            Location = new Point(pad, y + S(4)),
            Size = new Size(S(175), S(20)),
            Text = Loc.IsRussian ? "Пароль BIOS (если задан):" : "BIOS Password (optional):",
            Font = TrackFont(new Font("Segoe UI", 8.5f)),
            BackColor = Color.Transparent
        };
        _txtPassword = new TextBox
        {
            Location = new Point(pad + S(180), y),
            Size = new Size(cw - S(180), S(26)),
            UseSystemPasswordChar = true
        };
        Controls.Add(lblPwd);
        Controls.Add(_txtPassword);
        y += S(38);

        _lblStatus = new Label
        {
            Location = new Point(pad, y),
            Size = new Size(cw, S(36)),
            Text = initialStatus,
            Font = TrackFont(new Font("Segoe UI", 8.4f)),
            BackColor = Color.Transparent
        };
        Controls.Add(_lblStatus);
        y += S(42);

        _btnApply = new NTileButton
        {
            Location = new Point(pad, y),
            Size = new Size(S(160), S(32)),
            Text = Loc.Get("NH_Apply"),
            TileLayout = NTileLayout.TextOnly,
            AccentFilled = true,
            ActiveColor = Color.Empty,
            CornerRadius = 7,
            Enabled = false
        };
        _btnApply.Click += OnApplyClick;

        _btnClose = new NTileButton
        {
            Location = new Point(pad + cw - S(104), y),
            Size = new Size(S(104), S(32)),
            Text = Loc.IsRussian ? "Закрыть" : "Close",
            TileLayout = NTileLayout.TextOnly,
            Secondary = true,
            CornerRadius = 7
        };
        _btnClose.Click += (_, _) => Close();

        Controls.Add(_btnApply);
        Controls.Add(_btnClose);

        if (_list.Items.Count > 0) _list.SelectedIndex = 0;
    }

    private void OnSelectionChanged(object? sender, EventArgs e)
    {
        int idx = _list.SelectedIndex;
        if (idx < 0 || idx >= _settings.Count)
        {
            _cmbValue.Enabled = false;
            _btnApply.Enabled = false;
            return;
        }

        var s = _settings[idx];
        _lblSelected.Text = s.Name;
        _lblRisk.Text = s.Risk == BiosRisk.Dangerous
            ? (Loc.IsRussian ? "ОПАСНО" : "DANGEROUS")
            : (Loc.IsRussian ? "Безопасно" : "Safe");
        _lblRisk.ForeColor = s.Risk == BiosRisk.Dangerous ? NTheme.Current.Danger : NTheme.Current.Success;

        _cmbValue.Items.Clear();
        bool editable = s.Kind == BiosSettingKind.Choice && s.Options.Count > 0;
        if (editable)
        {
            foreach (var opt in s.Options) _cmbValue.Items.Add(opt);
            int curIdx = s.Options.ToList().FindIndex(o => string.Equals(o, s.Current, StringComparison.OrdinalIgnoreCase));
            _cmbValue.SelectedIndex = curIdx >= 0 ? curIdx : 0;
        }

        _cmbValue.Enabled = editable;
        _btnApply.Enabled = editable;
    }

    private async void OnApplyClick(object? sender, EventArgs e)
    {
        try
        {
            int idx = _list.SelectedIndex;
            if (idx < 0 || idx >= _settings.Count || _cmbValue.SelectedItem is not string val) return;

            var s = _settings[idx];
            if (s.Risk == BiosRisk.Dangerous)
            {
                var confirm = MessageBox.Show(
                    this,
                    AcerBiosManager.FormatDangerousSettingWarning(s.Name, val),
                    AcerBiosManager.GetDangerousSettingWarningTitle(),
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning,
                    MessageBoxDefaultButton.Button2);
                if (confirm != DialogResult.Yes) return;
            }

            _btnApply.Enabled = false;
            try
            {
                var outcome = await AcerBiosManager.SetSettingAsync(s.Name, val, _txtPassword.Text);
                if (IsDisposed) return;
                _lblStatus.Text = outcome.Message;
                _lblStatus.ForeColor = outcome.Succeeded ? NTheme.Current.Success : NTheme.Current.Warning;
                if (outcome.Succeeded)
                {
                    _settings[idx] = s with { Current = val };
                    string tag = s.Risk == BiosRisk.Dangerous ? " [!]" : "";
                    _list.Items[idx] = $"{s.Name}{tag}  =  {val}";
                }
            }
            finally
            {
                if (!IsDisposed)
                    _btnApply.Enabled = true;
            }
        }
        catch (Exception ex)
        {
            Logger.Warn("UI: BiosEditorDialog OnApplyClick failed.", ex);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing && _txtPassword is { IsDisposed: false })
            _txtPassword.Text = string.Empty;

        base.Dispose(disposing);
    }
}
