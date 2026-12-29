using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;
using Microsoft.Win32;
using NHelper.Diagnostics;
using NHelper.Engine;
using NHelper.Enums;
using NHelper.Helpers;
using NHelper.Localization;
using NHelper.Managers;

namespace NHelper.Ui;

/// <summary>
/// Single-process WinForms application host managing the system tray icon,
/// MainPopupForm, left-docked FansPowerForm, ExtraForm, OsdForm, and TelemetryOverlayForm.
/// </summary>
public sealed class TrayApplicationContext : ApplicationContext
{
    internal const int DeactivateToggleGuardMs = 250;

    internal enum PopupToggleAction
    {
        Show,
        Hide,
        SuppressRecentDeactivate
    }

    internal static PopupToggleAction ResolvePopupToggleAction(
        bool popupVisible,
        DateTime lastDeactivatedHideUtc,
        DateTime nowUtc,
        int deactivateGuardMs = DeactivateToggleGuardMs)
    {
        if (popupVisible)
            return PopupToggleAction.Hide;

        if (lastDeactivatedHideUtc != DateTime.MinValue)
        {
            var elapsed = nowUtc - lastDeactivatedHideUtc;
            if (elapsed >= TimeSpan.Zero && elapsed < TimeSpan.FromMilliseconds(deactivateGuardMs))
                return PopupToggleAction.SuppressRecentDeactivate;
        }

        return PopupToggleAction.Show;
    }
    private readonly NHelperEngine _engine;
    private readonly NotifyIcon _trayIcon;
    private readonly ContextMenuStrip _trayMenu;
    private readonly OsdForm _osd;
    private TelemetryOverlayForm? _overlay;

    private MainPopupForm? _mainPopup;
    private FansPowerForm? _fansForm;
    private ExtraForm? _extraForm;

    private Icon? _currentTrayIcon;
    private PowerProfile? _lastIconProfile;
    private TrayIconStyle? _lastIconStyle;
    private AccentPreset? _lastIconAccent;
    private int _lastIconTemp = -1;
    private TrayMenuSignature? _lastMenuSignature;

    private EventWaitHandle? _showEvent;
    private RegisteredWaitHandle? _showWaitReg;
    private readonly Control _uiMarshal;
    private readonly Font _menuBoldFont = new("Segoe UI", 9f, FontStyle.Bold);
    private volatile bool _exiting;
    private bool _cleanedUp;

    public TrayApplicationContext(NHelperEngine engine)
        : this(engine, Program.ShouldStartMinimized(Environment.GetCommandLineArgs()))
    {
    }

    public TrayApplicationContext(NHelperEngine engine, bool startMinimized)
    {
        _engine = engine;

        // Hidden control guarantees BeginInvoke marshaling on the WinForms UI thread even before any Form opens.
        _uiMarshal = new Control();
        _uiMarshal.CreateControl();
        _ = _uiMarshal.Handle;

        _osd = new OsdForm();
        _trayMenu = BuildTrayMenu();
        var initialTip = _engine.IsSimulationMode && !string.IsNullOrWhiteSpace(_engine.SimulationTag)
            ? $"{AppIdentity.ProductName} {_engine.SimulationTag}"
            : AppIdentity.ProductName;
        if (initialTip.Length > 63) initialTip = initialTip[..63];

        _trayIcon = new NotifyIcon
        {
            Visible = true,
            Text = initialTip,
            ContextMenuStrip = _trayMenu
        };
        _trayIcon.MouseUp += OnTrayMouseUp;

        _engine.TelemetryUpdated += OnTelemetryUpdated;
        _engine.StateChanged += OnStateChanged;
        _engine.ModeOsdRequested += OnModeOsdRequested;
        _engine.RichStatusOsdRequested += OnRichStatusOsdRequested;
        _engine.ToggleMainPopupRequested += OnToggleMainPopupRequested;
        _engine.ToggleOverlayRequested += OnToggleOverlayRequested;
        _engine.RefreshOverlayRequested += OnRefreshOverlayRequested;
        _engine.KeepAwakeRequested += OnKeepAwakeRequested;

        AppEvents.AppearanceChanged += OnAppearanceChanged;
        AppEvents.LanguageChanged += OnLanguageChanged;
        SystemEvents.SessionEnded += OnSessionEnded;

        _engine.Start();
        RefreshTrayIcon(force: true);

        if (_engine.OverlayEnabled)
            SetOverlayVisible(true);

        SetupSingleInstanceShowListener();

        // If started interactively without --minimized/--tray, show the sleek popup near tray on launch
        if (!startMinimized)
            ShowMainPopup();
    }

    internal bool HasMainPopup => _mainPopup is { IsDisposed: false };
    internal bool IsMainPopupVisible => _mainPopup is { IsDisposed: false, Visible: true };
    internal MainPopupForm? MainPopupForTest => _mainPopup;
    internal Func<IntPtr, bool>? IsWindowVisibleOverrideForTest { get; set; }
    internal Action<IntPtr, int>? ShowWindowOverrideForTest { get; set; }
    internal void ToggleMainPopupForTest(string source = "nitro-key") => ToggleMainPopup(source);

    private bool CheckWindowVisible(IntPtr hWnd) =>
        IsWindowVisibleOverrideForTest != null
            ? IsWindowVisibleOverrideForTest(hWnd)
            : IsWindowVisible(hWnd);

    private void InvokeShowWindow(IntPtr hWnd, int nCmdShow)
    {
        if (ShowWindowOverrideForTest != null)
            ShowWindowOverrideForTest(hWnd, nCmdShow);
        else
            ShowWindow(hWnd, nCmdShow);
    }

    private void SetupSingleInstanceShowListener()
    {
        if (_engine.IsSimulationMode)
            return;

        try
        {
            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, AppIdentity.ShowWindowEvent);
            _showWaitReg = ThreadPool.RegisterWaitForSingleObject(
                _showEvent,
                (_, _) => RunOnUi(ShowMainPopup),
                null,
                Timeout.Infinite,
                executeOnlyOnce: false);
        }
        catch (Exception ex)
        {
            Logger.Warn("Tray: could not create single-instance wakeup event.", ex);
        }
    }

    private void OnTrayMouseUp(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        // If clicking the tray icon just deactivated & auto-hid the popup <250ms ago, keep it hidden.
        if (_mainPopup is { IsDisposed: false, Visible: false } &&
            DateTime.UtcNow - _mainPopup.LastHiddenUtc < TimeSpan.FromMilliseconds(250))
        {
            return;
        }
        ToggleMainPopup("tray");
    }

    private void ToggleMainPopup(string source = "tray")
    {
        if (_exiting) return;
        bool hasPopup = _mainPopup != null;
        bool? disposed = _mainPopup?.IsDisposed;
        bool? formVisible = _mainPopup is { IsDisposed: false } p1 ? p1.Visible : null;
        bool? hasHandle = _mainPopup is { IsDisposed: false } p2 ? p2.IsHandleCreated : null;
        IntPtr hWnd = _mainPopup is { IsDisposed: false, IsHandleCreated: true } p3 ? p3.Handle : IntPtr.Zero;
        bool isWindowVisible = hWnd != IntPtr.Zero && CheckWindowVisible(hWnd);
        bool popupVisible = _mainPopup is { IsDisposed: false } && (hWnd != IntPtr.Zero ? isWindowVisible : formVisible == true);
        DateTime nowUtc = DateTime.UtcNow;
        var lastDeactivatedHideUtc = _mainPopup is { IsDisposed: false }
            ? _mainPopup.LastDeactivatedHideUtc
            : DateTime.MinValue;
        string msSinceDeactivate = lastDeactivatedHideUtc == DateTime.MinValue
            ? "none"
            : ((long)(nowUtc - lastDeactivatedHideUtc).TotalMilliseconds).ToString(CultureInfo.InvariantCulture);
        string stateDiag =
            $"hasPopup={hasPopup}, disposed={(disposed?.ToString() ?? "null")}, visible={(formVisible?.ToString() ?? "null")}, hwnd={(hasHandle?.ToString() ?? "null")}, isWindowVisible={isWindowVisible}, msSinceDeactivate={msSinceDeactivate}";
        bool isNitroKey = string.Equals(source, "nitro-key", StringComparison.OrdinalIgnoreCase);

        switch (ResolvePopupToggleAction(popupVisible, lastDeactivatedHideUtc, nowUtc))
        {
            case PopupToggleAction.Hide:
                Logger.Info(isNitroKey
                    ? $"Nitro key: toggling popup -> hide [{stateDiag}]"
                    : $"Popup ({source}): toggling -> hide [{stateDiag}]");
                _mainPopup!.CancelFadeInAndResetOpacity();
                _mainPopup.Hide();
                if (hWnd != IntPtr.Zero && (formVisible != true || CheckWindowVisible(hWnd)))
                    InvokeShowWindow(hWnd, SwHide);
                return;

            case PopupToggleAction.SuppressRecentDeactivate:
                Logger.Info(isNitroKey
                    ? $"Nitro key: toggling popup -> hide (suppressed reopen after recent deactivate) [{stateDiag}]"
                    : $"Popup ({source}): toggling -> hide (suppressed reopen after recent deactivate) [{stateDiag}]");
                return;

            default:
                Logger.Info(isNitroKey
                    ? $"Nitro key: toggling popup -> show [{stateDiag}]"
                    : $"Popup ({source}): toggling -> show [{stateDiag}]");
                if (_mainPopup is { IsDisposed: false, Visible: true } && hWnd != IntPtr.Zero && !isWindowVisible)
                    _mainPopup.Hide();
                ShowMainPopup();
                return;
        }
    }

    private void ShowMainPopup()
    {
        if (_exiting) return;
        if (_mainPopup == null || _mainPopup.IsDisposed)
        {
            _mainPopup = new MainPopupForm(
                _engine,
                openFansPower: ToggleFansPowerForm,
                openExtra: OpenExtraForm,
                requestQuit: QuitApplication,
                hasOwnedChildFocused: HasSecondaryWindowActive,
                onHidden: ScheduleMemoryTrimIfIdle,
                openExtraAtTab: tab => OpenExtraForm(tab));
        }

        _mainPopup.RefreshFromEngine(refreshStartup: false);
        _mainPopup.PositionNearTray();
        _mainPopup.HoldOpenBriefly(400);
        _mainPopup.PrepareForFadeInIfEnabled();

        WindowActivationHelper.BringToForeground(_mainPopup);
        _mainPopup.RefreshAsyncStateOnPopupShown();
    }

    private bool HasSecondaryWindowActive()
    {
        bool fansActive = _fansForm is { IsDisposed: false, Visible: true } && (_fansForm.ContainsFocus || Form.ActiveForm == _fansForm);
        bool extraActive = _extraForm is { IsDisposed: false, Visible: true } && (_extraForm.ContainsFocus || Form.ActiveForm == _extraForm);
        return fansActive || extraActive;
    }

    private void ToggleFansPowerForm()
    {
        if (_fansForm is { IsDisposed: false, Visible: true })
        {
            _fansForm.Close();
            return;
        }

        if (_fansForm == null || _fansForm.IsDisposed)
        {
            _fansForm = new FansPowerForm(_engine);
            _fansForm.FormClosed += (_, _) =>
            {
                _fansForm = null;
                ScheduleMemoryTrimIfIdle();
            };
        }

        _fansForm.LoadStateFromEngine();
        if (_mainPopup is { IsDisposed: false, Visible: true })
            _fansForm.PositionLeftOf(_mainPopup);
        else
            _fansForm.StartPosition = FormStartPosition.CenterScreen;

        WindowActivationHelper.BringToForeground(_fansForm);
    }

    private void OpenExtraForm() => OpenExtraForm(null);

    private void OpenExtraForm(int? initialTab)
    {
        if (_extraForm == null || _extraForm.IsDisposed)
        {
            _extraForm = new ExtraForm(_engine, () => _osd.ShowMode(_engine.CurrentProfile, AppIdentity.ProductName));
            _extraForm.FormClosed += (_, _) =>
            {
                _extraForm = null;
                ScheduleMemoryTrimIfIdle();
            };
        }

        _extraForm.LoadAllData();
        if (initialTab.HasValue)
            _extraForm.SelectTab(initialTab.Value);
        if (_mainPopup is { IsDisposed: false, Visible: true })
            _extraForm.PositionNear(_mainPopup);
        else
            _extraForm.StartPosition = FormStartPosition.CenterScreen;

        WindowActivationHelper.BringToForeground(_extraForm);
    }

    private void ScheduleMemoryTrimIfIdle()
    {
        if (_exiting) return;
        bool anyVisible =
            (_mainPopup is { IsDisposed: false, Visible: true }) ||
            (_fansForm is { IsDisposed: false, Visible: true }) ||
            (_extraForm is { IsDisposed: false, Visible: true });
        if (anyVisible) return;

        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                GC.Collect(GC.MaxGeneration, GCCollectionMode.Optimized, blocking: false);
                using var cur = Process.GetCurrentProcess();
                SetProcessWorkingSetSize(cur.Handle, -1, -1);
            }
            catch { }
        });
    }

    private void SetOverlayVisible(bool visible)
    {
        if (visible)
        {
            if (_overlay == null || _overlay.IsDisposed)
                _overlay = new TelemetryOverlayForm(_engine.GpuManager);
            _overlay.SetOverlayActive(true);
        }
        else
        {
            _overlay?.SetOverlayActive(false);
        }
    }

    private ContextMenuStrip BuildTrayMenu()
    {
        var menu = new ContextMenuStrip
        {
            Renderer = new NMenuRenderer(),
            ShowImageMargin = false
        };
        var allowed = _engine.GetAllowedModes(_engine.IsAcPower);
        PopulateMenu(menu, allowed);
        _lastMenuSignature = CaptureMenuSignature(allowed);
        return menu;
    }

    private static void ClearAndDisposeMenuItems(ContextMenuStrip menu)
    {
        if (menu.Items.Count == 0) return;
        var oldItems = new ToolStripItem[menu.Items.Count];
        menu.Items.CopyTo(oldItems, 0);
        menu.Items.Clear();
        foreach (var item in oldItems)
            item.Dispose();
    }

    private TrayMenuSignature CaptureMenuSignature(IReadOnlyList<PowerProfile> allowed) =>
        new(
            _engine.CurrentProfile,
            _engine.IsAcPower,
            allowed,
            _engine.OverlayEnabled,
            _engine.KeepAwakeEnabled,
            Loc.CurrentLanguage);

    private void RebuildTrayMenu(bool force = false)
    {
        var allowed = _engine.GetAllowedModes(_engine.IsAcPower);
        var signature = CaptureMenuSignature(allowed);
        if (!force && _lastMenuSignature.HasValue && _lastMenuSignature.Value == signature)
            return;

        ClearAndDisposeMenuItems(_trayMenu);
        PopulateMenu(_trayMenu, allowed);
        _lastMenuSignature = signature;
    }

    private void PopulateMenu(ContextMenuStrip menu, IReadOnlyList<PowerProfile> allowed)
    {
        var openItem = new ToolStripMenuItem(Loc.Get("NH_TrayShow")) { Font = _menuBoldFont };
        openItem.Click += (_, _) => ShowMainPopup();
        menu.Items.Add(openItem);
        menu.Items.Add(new ToolStripSeparator());

        foreach (var mode in allowed)
        {
            AddModeItem(menu, mode, LocalizeMode(mode));
        }

        menu.Items.Add(new ToolStripSeparator());

        var fansItem = new ToolStripMenuItem(Loc.Get("NH_TrayFans"));
        fansItem.Click += (_, _) => ToggleFansPowerForm();
        menu.Items.Add(fansItem);

        var extraItem = new ToolStripMenuItem(Loc.Get("NH_TrayExtra"));
        extraItem.Click += (_, _) => OpenExtraForm();
        menu.Items.Add(extraItem);

        var osdItem = new ToolStripMenuItem(Loc.Get("NH_OverlayEnable")) { Checked = _engine.OverlayEnabled };
        osdItem.Click += (_, _) => _engine.SetOverlayEnabled(!_engine.OverlayEnabled);
        menu.Items.Add(osdItem);

        var awakeItem = new ToolStripMenuItem(Loc.IsRussian ? "Keep Awake (не спать)" : "Keep Awake (prevent sleep)")
        {
            Checked = _engine.KeepAwakeEnabled
        };
        awakeItem.Click += (_, _) => _engine.SetKeepAwake(!_engine.KeepAwakeEnabled);
        menu.Items.Add(awakeItem);

        menu.Items.Add(new ToolStripSeparator());

        var quitItem = new ToolStripMenuItem(Loc.Get("NH_BtnQuit"));
        quitItem.Click += (_, _) => QuitApplication();
        menu.Items.Add(quitItem);
    }

    private void AddModeItem(ContextMenuStrip menu, PowerProfile profile, string text)
    {
        var item = new ToolStripMenuItem(text)
        {
            Checked = _engine.CurrentProfile == profile,
            Enabled = AcerWmiManager.IsModeAllowed(profile, _engine.IsAcPower)
        };
        item.Click += (_, _) => _ = _engine.SetPowerModeAsync(profile);
        menu.Items.Add(item);
    }

    private void RefreshTrayIcon(bool force = false)
    {
        var style = NTheme.TrayStyle;
        var accent = NTheme.Accent;
        var profile = _engine.CurrentProfile;
        int temp = _engine.Telemetry.CpuTempC;

        bool changed = force ||
                       style != _lastIconStyle ||
                       accent != _lastIconAccent ||
                       profile != _lastIconProfile ||
                       (style == TrayIconStyle.CpuTemp && temp != _lastIconTemp);

        if (changed)
        {
            _lastIconStyle = style;
            _lastIconAccent = accent;
            _lastIconProfile = profile;
            _lastIconTemp = temp;

            var old = _currentTrayIcon;
            _currentTrayIcon = NLogoRenderer.CreateTrayIcon(profile, style, temp > 0 ? temp : null, 32);
            _trayIcon.Icon = _currentTrayIcon;
            old?.Dispose();
        }

        var t = _engine.Telemetry;
        string modeLabel = LocalizeMode(profile);
        string titlePrefix = _engine.IsSimulationMode && !string.IsNullOrWhiteSpace(_engine.SimulationTag)
            ? _engine.SimulationTag!
            : AppIdentity.ProductName;
        string tip = t.CpuTempC > 0
            ? $"{titlePrefix} · {modeLabel}\nCPU {t.CpuTempC}°C · GPU {(t.GpuSleepingD3 ? "D3" : $"{t.GpuTempC}°C")}"
            : $"{titlePrefix} · {modeLabel}";
        tip = tip.Length > 63 ? tip[..63] : tip;
        if (!string.Equals(_trayIcon.Text, tip, StringComparison.Ordinal))
            _trayIcon.Text = tip;
    }

    private static string LocalizeMode(PowerProfile mode) => mode switch
    {
        PowerProfile.Eco => Loc.Get("NH_ModeEco"),
        PowerProfile.Quiet => Loc.Get("NH_ModeQuiet"),
        PowerProfile.Balanced => Loc.Get("NH_ModeBalanced"),
        PowerProfile.Performance => Loc.Get("NH_ModePerformance"),
        PowerProfile.Turbo => Loc.Get("NH_ModeTurbo"),
        _ => mode.ToString()
    };

    private void OnTelemetryUpdated(NTelemetrySnapshot snapshot) => RunOnUi(() => RefreshTrayIcon(force: false));
    private void OnStateChanged() => RunOnUi(() => { RebuildTrayMenu(force: false); RefreshTrayIcon(force: false); });
    private void OnModeOsdRequested(PowerProfile mode, string? sub) => RunOnUi(() => _osd.ShowMode(mode, sub));
    private void OnRichStatusOsdRequested(string title, string? sub, OsdBadgeKind badge) => RunOnUi(() => _osd.ShowStatus(title, sub, badge));
    private void OnToggleMainPopupRequested()
    {
        var source = _engine.ConsumeTogglePopupSource();
        RunOnUi(() => ToggleMainPopup(source));
    }
    private void OnToggleOverlayRequested(bool enabled) => RunOnUi(() => SetOverlayVisible(enabled));
    private void OnRefreshOverlayRequested() => RunOnUi(() => _overlay?.RefreshFromSettings());
    private void OnKeepAwakeRequested(bool disp, bool sys) => RunOnUi(() => KeepAwake.Apply(disp, sys));
    private void OnAppearanceChanged() => RunOnUi(() => { RefreshTrayIcon(force: true); RebuildTrayMenu(force: false); _overlay?.RefreshFromSettings(); });
    private void OnLanguageChanged() => RunOnUi(() => { RebuildTrayMenu(force: true); RefreshTrayIcon(force: false); });

    private void RunOnUi(Action action)
    {
        if (_exiting || _uiMarshal.IsDisposed) return;
        try
        {
            if (_uiMarshal.InvokeRequired) _uiMarshal.BeginInvoke(action);
            else action();
        }
        catch (Exception ex)
        {
            Logger.Warn("Tray: UI marshal action failed.", ex);
        }
    }

    private void OnSessionEnded(object? sender, SessionEndedEventArgs e)
    {
        _exiting = true;
        HandleSessionEndedCore(
            _engine.IsPreviewMode || _engine.IsSimulationMode,
            CrashGuard.MarkSessionEnded,
            () => KeepAwake.Apply(false, false),
            _engine.Dispose);
    }

    internal static void HandleSessionEndedCore(
        bool isPreviewMode,
        Action markSessionEnded,
        Action disableKeepAwake,
        Action disposeEngine)
    {
        if (!isPreviewMode)
            try { markSessionEnded(); } catch { }
        try { disableKeepAwake(); } catch { }
        try { disposeEngine(); } catch { }
    }

    private void UnsubscribeEvents()
    {
        _engine.TelemetryUpdated -= OnTelemetryUpdated;
        _engine.StateChanged -= OnStateChanged;
        _engine.ModeOsdRequested -= OnModeOsdRequested;
        _engine.RichStatusOsdRequested -= OnRichStatusOsdRequested;
        _engine.ToggleMainPopupRequested -= OnToggleMainPopupRequested;
        _engine.ToggleOverlayRequested -= OnToggleOverlayRequested;
        _engine.RefreshOverlayRequested -= OnRefreshOverlayRequested;
        _engine.KeepAwakeRequested -= OnKeepAwakeRequested;

        AppEvents.AppearanceChanged -= OnAppearanceChanged;
        AppEvents.LanguageChanged -= OnLanguageChanged;
        SystemEvents.SessionEnded -= OnSessionEnded;
    }

    private void CleanupResources()
    {
        if (_cleanedUp) return;
        _cleanedUp = true;
        _exiting = true;

        UnsubscribeEvents();
        try { KeepAwake.Apply(false, false); } catch { }
        try { _showWaitReg?.Unregister(null); } catch { }
        try { _showEvent?.Dispose(); } catch { }

        _trayIcon.MouseUp -= OnTrayMouseUp;
        _trayIcon.Visible = false;
        _trayIcon.Dispose();
        _currentTrayIcon?.Dispose();
        _currentTrayIcon = null;
        ClearAndDisposeMenuItems(_trayMenu);
        _trayMenu.Dispose();
        _menuBoldFont.Dispose();

        _overlay?.Dispose();
        _osd.Dispose();
        _fansForm?.Dispose();
        _extraForm?.Dispose();
        _mainPopup?.Dispose();
        _engine.Dispose();
        _uiMarshal.Dispose();
    }

    private void QuitApplication()
    {
        if (_cleanedUp) return;

        Logger.Info("Tray: exiting N-Helper cleanly.");
        CleanupResources();

        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
            CleanupResources();
        base.Dispose(disposing);
    }

    private const int SwHide = 0;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, nint dwMinimumWorkingSetSize, nint dwMaximumWorkingSetSize);

    private readonly struct TrayMenuSignature : IEquatable<TrayMenuSignature>
    {
        public PowerProfile Profile { get; }
        public bool IsAcPower { get; }
        public PowerProfile[] AllowedModes { get; }
        public bool OverlayEnabled { get; }
        public bool KeepAwakeEnabled { get; }
        public string Language { get; }

        public TrayMenuSignature(
            PowerProfile profile,
            bool isAcPower,
            IReadOnlyList<PowerProfile> allowedModes,
            bool overlayEnabled,
            bool keepAwakeEnabled,
            string language)
        {
            Profile = profile;
            IsAcPower = isAcPower;
            AllowedModes = allowedModes is PowerProfile[] arr ? (PowerProfile[])arr.Clone() : allowedModes.ToArray();
            OverlayEnabled = overlayEnabled;
            KeepAwakeEnabled = keepAwakeEnabled;
            Language = language;
        }

        public bool Equals(TrayMenuSignature other) =>
            Profile == other.Profile &&
            IsAcPower == other.IsAcPower &&
            OverlayEnabled == other.OverlayEnabled &&
            KeepAwakeEnabled == other.KeepAwakeEnabled &&
            string.Equals(Language, other.Language, StringComparison.OrdinalIgnoreCase) &&
            AllowedModes.AsSpan().SequenceEqual(other.AllowedModes);

        public override bool Equals(object? obj) => obj is TrayMenuSignature other && Equals(other);

        public override int GetHashCode()
        {
            var hc = new HashCode();
            hc.Add(Profile);
            hc.Add(IsAcPower);
            hc.Add(OverlayEnabled);
            hc.Add(KeepAwakeEnabled);
            hc.Add(Language, StringComparer.OrdinalIgnoreCase);
            foreach (var mode in AllowedModes) hc.Add(mode);
            return hc.ToHashCode();
        }

        public static bool operator ==(TrayMenuSignature left, TrayMenuSignature right) => left.Equals(right);
        public static bool operator !=(TrayMenuSignature left, TrayMenuSignature right) => !left.Equals(right);
    }

    private sealed class NMenuRenderer : ToolStripProfessionalRenderer
    {
        protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
        {
            using var b = new SolidBrush(NTheme.Current.Card);
            e.Graphics.FillRectangle(b, e.AffectedBounds);
        }

        protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
        {
            using var p = new Pen(NTheme.Current.Border);
            e.Graphics.DrawRectangle(p, 0, 0, e.AffectedBounds.Width - 1, e.AffectedBounds.Height - 1);
        }

        protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
        {
            var p = NTheme.Current;
            var fill = e.Item.Selected && e.Item.Enabled ? NTheme.Blend(p.Card, p.Accent, p.IsDark ? 0.25f : 0.14f) : p.Card;
            using var b = new SolidBrush(fill);
            e.Graphics.FillRectangle(b, new Rectangle(2, 1, e.Item.Width - 4, e.Item.Height - 2));
        }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? NTheme.Current.TextPrimary : NTheme.Current.TextMuted;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
        {
            using var pen = new Pen(NTheme.Current.Divider);
            int y = e.Item.Height / 2;
            e.Graphics.DrawLine(pen, 8, y, e.Item.Width - 8, y);
        }
    }
}
