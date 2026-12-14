using System;
using System.Linq;
using System.Threading;
using NHelper.Diagnostics;
using NHelper.Engine;
using NHelper.Helpers;
using NHelper.Managers.Lighting;

namespace NHelper.Managers;

/// <summary>
/// A software lighting-sync worker with two sources: the primary screen (four column averages into
/// four static zones) and the default audio output (peak level into brightness, one colour).
/// Both write continuously, so the worker runs in the tray process and only while
/// <c>KbSyncEnabled</c> is on. Stopping restores whichever preset was last applied.
/// </summary>
internal static class LightingSync
{
    public const string SourceScreen = "Screen";
    public const string SourceSound = "Sound";
    public const string SoundModePeak = "Peak";
    public const string SoundModeSpectrum = "Spectrum";
    public const string SoundModeBeat = "Beat";
    public const string SoundModeVibe = "Vibe";
    public const string TargetBoth = "Both";
    public const string TargetKeyboard = "Keyboard";

    private const int ZoneCount = AcerKeyboard.ZoneCount;
    private const int ScreenRateMs = 125;
    private const int SoundRateMs = 40;
    private const int PulseRateMs = 40;
    private const int BrightnessSoundRateMs = 20;
    private const int LogoEveryFrames = 4;
    private const int SoundFloorPercent = 0;

    private static readonly object LifecycleGate = new();
    private static readonly object Gate = new();
    private static readonly object SettingsCacheGate = new();
    private static Thread? _thread;
    private static CancellationTokenSource? _sessionCts;
    private static long _pauseUntilTicks;
    private static SyncSettingsSnapshot? _cachedSettings;
    private static long _settingsCachedAtTicks;
    private static string _source = SourceScreen;
    private static bool _writeWarned;
    private static bool _silenceNoted;
    private static bool _audioNoted;
    private static int _silentFrames;
    private static bool _logoAvailable = true;
    private static bool _brightnessOnly;
    private static bool _brightnessWarned;
    private static int _brightnessWrites;
    private static int _brightnessFloorMs;
    private static string _diagnostic = "";
    private static int _brightnessFailures;
    private static bool _brightnessUnavailable;
    private static int _lastBrightness = -1;
    private static DateTime _lastBrightnessWrite = DateTime.MinValue;
    private static DateTime _failedAt = DateTime.MinValue;

    // Last frame, for the diagnostics bundle: which output was captured and what came out of it.
    private static string _lastEndpoint = "";
    private static readonly int[] LastBands = new int[ZoneCount];
    private static int _lastPeak;
    private static float _lastRms;
    private static bool _lastFrameWritten;

    private sealed record SyncSettingsSnapshot(
        int SoundSensitivity,
        string SoundMode,
        string BrightSyncMode,
        bool Debug,
        string Target,
        bool ScreenPulse,
        int SyncRate,
        int Saturation,
        int Floor);

    static LightingSync()
    {
        AppEvents.SettingsImported += InvalidateSettingsCache;
    }

    internal static void InvalidateSettingsCache()
    {
        lock (SettingsCacheGate)
        {
            Volatile.Write(ref _cachedSettings, null);
            Interlocked.Exchange(ref _settingsCachedAtTicks, 0);
        }
    }

    private static SyncSettingsSnapshot GetCachedSettings()
    {
        var now = Environment.TickCount64;
        var cached = Volatile.Read(ref _cachedSettings);
        var cachedAt = Interlocked.Read(ref _settingsCachedAtTicks);
        if (cached is not null && cachedAt > 0 && now - cachedAt < 1000)
            return cached;

        lock (SettingsCacheGate)
        {
            now = Environment.TickCount64;
            if (_cachedSettings is not null && _settingsCachedAtTicks > 0 && now - _settingsCachedAtTicks < 1000)
                return _cachedSettings;

            var rawRate = SettingsManager.Get("KbSyncRate", -1);
            var snapshot = new SyncSettingsSnapshot(
                SoundSensitivity: Math.Clamp(SettingsManager.Get("KbSoundSensitivity", 4), 1, 10),
                SoundMode: SettingsManager.Get("KbSoundMode", SoundModeSpectrum),
                BrightSyncMode: SettingsManager.Get("KbBrightSyncMode", SoundModeVibe),
                Debug: SettingsManager.Get("KbSyncDebug", 0) == 1,
                Target: SettingsManager.Get("KbSyncTarget", TargetBoth),
                ScreenPulse: SettingsManager.Get("KbScreenPulse", 0) == 1,
                SyncRate: Math.Clamp(
                    rawRate >= 0 ? rawRate : SettingsManager.Get("KbScreenSyncRate", ScreenRateMs),
                    80, 500),
                Saturation: Math.Clamp(SettingsManager.Get("KbSyncSaturation", 100), 0, 200),
                Floor: Math.Clamp(SettingsManager.Get("KbSyncFloor", 0), 0, 10));

            var tick = Environment.TickCount64;
            if (tick <= 0) tick = 1;
            Interlocked.Exchange(ref _settingsCachedAtTicks, tick);
            Volatile.Write(ref _cachedSettings, snapshot);
            return snapshot;
        }
    }

    public static bool IsRunning
    {
        get
        {
            lock (Gate) return _sessionCts is { IsCancellationRequested: false };
        }
    }

    public static string Normalize(string? source) =>
        string.Equals(source, SourceSound, StringComparison.OrdinalIgnoreCase) ? SourceSound : SourceScreen;

    public static string NormalizeTarget(string? target) =>
        string.Equals(target, TargetKeyboard, StringComparison.OrdinalIgnoreCase) ? TargetKeyboard : TargetBoth;

    public static void Start(string? source)
    {
        var normalized = Normalize(source);
        lock (LifecycleGate)
        {
            Thread? previousThread = null;

            lock (Gate)
            {
                if (_sessionCts is { IsCancellationRequested: false })
                {
                    if (string.Equals(_source, normalized, StringComparison.Ordinal)) return;

                    // Switching source: cancel the old session without restoring the preset, then
                    // start the new one straight away. The worker thread owns disposing its CTS.
                    var previousCts = _sessionCts;
                    _sessionCts = null;
                    previousThread = _thread;
                    _thread = null;
                    try { previousCts.Cancel(); } catch { }
                }
            }

            if (previousThread is not null)
            {
                try { previousThread.Join(1200); } catch { }
            }

            lock (Gate)
            {
                if (_sessionCts is { IsCancellationRequested: false } &&
                    string.Equals(_source, normalized, StringComparison.Ordinal))
                {
                    return;
                }

                // A failed start leaves the light unowned and the tray retries every half second. Give
                // a device that would not open a cooldown instead of reopening it 120 times a minute.
                if (DateTime.UtcNow - _failedAt < TimeSpan.FromSeconds(10)) return;

                var hasLighting = KeyboardLighting.IsAvailable();

                // The dashboard probes the steps and saves them; the tray reads that list rather than
                // writing levels the firmware refuses.
                AcerWmiManager.LoadKeyboardBrightnessLevels();

                var path = AcerWmiManager.GetKeyboardBacklightPath();
                var hasBrightness = !hasLighting
                    && path != AcerWmiManager.KeyboardBacklightPath.None
                    && !(path == AcerWmiManager.KeyboardBacklightPath.Wmi
                         && AcerWmiManager.KeyboardBrightnessStepsReduced);

                // A model with no lighting controller can still pulse its backlight with sound. There
                // are no colours to follow, so screen sync is not offered on that path.
                if (!hasLighting && (!hasBrightness || normalized != SourceSound))
                {
                    _failedAt = DateTime.UtcNow;
                    return;
                }

                _source = normalized;
                _brightnessOnly = !hasLighting;
                _diagnostic = SettingsManager.Get("KbSyncDiagnostic", "").Trim().ToLowerInvariant();
                _writeWarned = false;
                _brightnessWarned = false;
                _silenceNoted = false;
                _audioNoted = false;
                _silentFrames = 0;
                _brightnessWrites = 0;
                _brightnessFloorMs = 0;
                _brightnessFailures = 0;
                _brightnessUnavailable = false;
                _logoAvailable = true;
                _lastBrightness = -1;
                _lastBrightnessWrite = DateTime.MinValue;

                var sessionCts = new CancellationTokenSource();
                var worker = new Thread(() => Loop(sessionCts, normalized))
                {
                    IsBackground = true,
                    Name = $"N-Helper {normalized.ToLowerInvariant()} sync"
                };
                _sessionCts = sessionCts;
                _thread = worker;
                try
                {
                    worker.Start();
                }
                catch
                {
                    _sessionCts = null;
                    _thread = null;
                    sessionCts.Dispose();
                    throw;
                }
                Logger.Info($"Lighting sync: started ({normalized}).");
                if (_diagnostic is "capture" or "writes")
                    Logger.Info($"Lighting sync: diagnostic '{_diagnostic}' - {(_diagnostic == "capture" ? "audio in, no backlight writes" : "backlight writes, no audio")}.");
            }
        }
    }

    public static void Stop(bool restorePreset = true)
    {
        lock (LifecycleGate)
        {
            Thread? thread;
            lock (Gate)
            {
                if (_sessionCts is null) return;
                var cts = _sessionCts;
                _sessionCts = null;
                thread = _thread;
                _thread = null;
                try { cts.Cancel(); } catch { }
            }

            try { thread?.Join(1500); } catch { }

            if (restorePreset) RestoreSavedPreset();
            Logger.Info(restorePreset
                ? "Lighting sync: stopped."
                : "Lighting sync: suspended for Area.");
        }
    }

    /// <summary>
    /// Re-applies the saved preset immediately, for a hotkey outside the dashboard. Skipped while a
    /// sync session owns the LEDs, since the worker is writing them every frame anyway.
    /// </summary>
    public static void ReapplySavedPreset(bool forceNudge = false)
    {
        lock (LifecycleGate)
        {
            if (IsRunning) return;
            var syncVal = SettingsManager.Get("KbSyncEnabled", -1);
            var syncOn = syncVal >= 0 ? syncVal == 1 : SettingsManager.Get("KbScreenSync", 0) == 1;
            if (syncOn) return;
            RestoreSavedPreset(forceNudge);
        }
    }

    /// <summary>
    /// Skips frames while the firmware plays an acknowledgement, so sync doesn't erase it.
    /// </summary>
    public static void Pause(int milliseconds) =>
        Pause(TimeSpan.FromMilliseconds(milliseconds));

    public static void Pause(TimeSpan duration)
    {
        var targetTicks = DateTime.UtcNow.Add(duration).Ticks;
        while (true)
        {
            var current = Interlocked.Read(ref _pauseUntilTicks);
            if (targetTicks <= current) return;
            if (Interlocked.CompareExchange(ref _pauseUntilTicks, targetTicks, current) == current) return;
        }
    }

    internal static bool IsPaused =>
        DateTime.UtcNow.Ticks < Interlocked.Read(ref _pauseUntilTicks);

    internal static void ClearPauseForTest() =>
        Interlocked.Exchange(ref _pauseUntilTicks, 0L);

    /// <summary>Whether the lid follows the sync, or the keyboard alone.</summary>
    private static bool WritesLogo() =>
        !string.Equals(GetCachedSettings().Target, TargetKeyboard,
            StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The static colours of the preset in use. Area Static gives each zone its own colour; Global,
    /// an Area animation or anything else gives one colour for all four. Read live so a colour edit
    /// while sync is on takes effect without stopping it.
    /// </summary>
    private static KeyboardColor[] BaseColors()
    {
        var colors = new KeyboardColor[ZoneCount];
        var area = string.Equals(SettingsManager.Get("KbLightingSource", "Global"), "Area",
                       StringComparison.OrdinalIgnoreCase)
                   && string.Equals(SettingsManager.Get("KbStyle", "Static"), "Static",
                       StringComparison.OrdinalIgnoreCase);

        if (area)
        {
            for (var i = 0; i < ZoneCount; i++)
                colors[i] = KeyboardColor.FromHex(SettingsManager.Get($"KbZone{i + 1}", "#B388FF"));
            return colors;
        }

        var color = KeyboardColor.FromHex(SettingsManager.Get("KbGlobal_Color", "#B388FF"));
        for (var i = 0; i < ZoneCount; i++) colors[i] = color;
        return colors;
    }

    private static KeyboardColor AverageColor(IReadOnlyList<KeyboardColor> colors)
    {
        if (colors.Count == 0) return KeyboardColor.White;

        long red = 0, green = 0, blue = 0;
        foreach (var color in colors)
        {
            red += color.R;
            green += color.G;
            blue += color.B;
        }

        return new KeyboardColor(
            (byte)(red / colors.Count), (byte)(green / colors.Count), (byte)(blue / colors.Count));
    }

    /// <summary>The brightness cap of the preset in use: Area's slider or Global's.</summary>
    private static int BaseBrightness()
    {
        var area = string.Equals(SettingsManager.Get("KbLightingSource", "Global"), "Area",
            StringComparison.OrdinalIgnoreCase);
        return Math.Clamp(
            SettingsManager.Get(area ? "KbBrightness" : "KbGlobal_Brightness", 100), 0, 100);
    }

    private static bool AreaDynamic() =>
        string.Equals(SettingsManager.Get("KbLightingSource", "Global"), "Area",
            StringComparison.OrdinalIgnoreCase) &&
        string.Equals(SettingsManager.Get("KbStyle", "Static"), "Dynamic",
            StringComparison.OrdinalIgnoreCase);

    /// <summary>The effect sound sync should run: Global's effect, or Area Dynamic's.</summary>
    private static KeyboardEffect BaseEffect()
    {
        if (AreaDynamic())
            return AcerKeyboard.ParseEffect(SettingsManager.Get("KbEffect", "Breathing"));

        var area = string.Equals(SettingsManager.Get("KbLightingSource", "Global"), "Area",
            StringComparison.OrdinalIgnoreCase);
        return area
            ? KeyboardEffect.Static
            : AcerKeyboard.ParseEffect(SettingsManager.Get("KbGlobal_Effect", "Static"));
    }

    /// <summary>The effect's speed byte; Global stores five steps, Area stores 1-9.</summary>
    private static int BaseSpeed()
    {
        if (AreaDynamic())
            return Math.Clamp(SettingsManager.Get("KbSpeed", 4),
                AcerKeyboard.MinSpeed, AcerKeyboard.MaxSpeed);

        var step = Math.Clamp(SettingsManager.Get("KbGlobal_Speed", 3), 1, 5);
        return AcerKeyboard.MinSpeed + (step - 1) * 2;
    }

    private static void Loop(CancellationTokenSource sessionCts, string source)
    {
        var ct = sessionCts.Token;
        var restoreAfterExit = false;
        try
        {
            if (source == SourceSound) SoundLoop(sessionCts, ct);
            else ScreenLoop(ct);
        }
        catch (Exception ex)
        {
            Logger.Warn($"Lighting sync: the {source} worker stopped.", ex);
            lock (Gate)
            {
                if (ReferenceEquals(_sessionCts, sessionCts))
                {
                    _sessionCts = null;
                    _thread = null;
                    _failedAt = DateTime.UtcNow;
                    restoreAfterExit = true;
                }
            }
        }
        finally
        {
            // Detach under Gate before disposing so Start/Stop can never Cancel() a disposed CTS.
            lock (Gate)
            {
                if (ReferenceEquals(_sessionCts, sessionCts))
                {
                    _sessionCts = null;
                    _thread = null;
                }
            }
            try { sessionCts.Dispose(); } catch { }
            if (restoreAfterExit) RestoreSavedPreset();
        }
    }

    private static void ScreenLoop(CancellationToken ct)
    {
        using var capture = new ScreenCapture(ScreenColorCapture.Columns, ScreenColorCapture.Rows);
        var zones = new KeyboardColor[ZoneCount];
        var logo = KeyboardColor.White;
        var frame = 0;
        var envelope = new SoundEnvelope();
        var samples = new float[SpectrumAnalyzer.Size];
        SpectrumSource? spectrum = null;
        var sourceWarned = false;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (IsPaused)
                {
                    if (ct.WaitHandle.WaitOne(50)) break;
                    continue;
                }

                if (_diagnostic == "writes")
                {
                    // Diagnostic: reproduce the write cadence with no audio client in the process,
                    // so a latency report can be attributed to the ACPI calls alone.
                    WriteBrightness(Environment.TickCount64 / 250 % 2 == 0 ? 100 : 0);
                    if (ct.WaitHandle.WaitOne(20)) break;
                    continue;
                }

                var settings = GetCachedSettings();
                var wanted = settings.ScreenPulse;
                if (wanted && spectrum == null && !sourceWarned)
                {
                    spectrum = SpectrumSource.TryCreate();
                    if (spectrum == null)
                    {
                        Logger.Warn("Screen sync: no audio output for the pulse.");
                        sourceWarned = true;
                    }
                    else
                    {
                        envelope.Configure(spectrum.SampleRate);
                        envelope.Reset();
                    }
                }
                else if (!wanted && spectrum != null)
                {
                    spectrum.Dispose();
                    spectrum = null;
                    sourceWarned = false;
                    envelope.Reset();
                }

                var pulseOn = wanted && spectrum != null;
                var rate = pulseOn ? PulseRateMs : settings.SyncRate;
                var saturation = settings.Saturation / 100f;
                var cap = BaseBrightness();

                // At 50 Hz the pulse is smooth; the screen only needs a new frame every third one.
                if (frame % (pulseOn ? 3 : 1) == 0 && capture.TryCapture(out var pixels))
                {
                    if (ct.IsCancellationRequested) break;

                    ScreenColorCapture.ReadZones(pixels, zones, saturation);
                    logo = ScreenColorCapture.Average(pixels, saturation);
                }

                var brightness = cap;
                if (pulseOn && spectrum != null)
                {
                    float bass = 0f, mid = 0f, full = 0f;
                    if (spectrum.Read(samples))
                        envelope.Analyze(samples, out bass, out mid, out full);

                    var sensitivity = settings.SoundSensitivity;
                    var floor = settings.Floor;
                    var gain = 0.5f + sensitivity * 0.1f;
                    var level = envelope.Beat(bass, mid, full, gain, PulseRateMs / 1000f);
                    brightness = (int)Math.Round((floor + level * (100 - floor)) * cap / 100.0);

                    if (settings.Debug && frame % 25 == 0)
                        Logger.Info($"Screen sync (pulse): bass={bass:0.000} full={full:0.000} " +
                                    $"level={level:0.00} brightness={brightness}");
                }

                WriteFrame(zones, Math.Clamp(brightness, 0, 100), logo,
                    frame % LogoEveryFrames == 0 && WritesLogo());

                frame++;
                if (ct.WaitHandle.WaitOne(rate)) break;
            }
        }
        finally
        {
            spectrum?.Dispose();
        }
    }

    private static void SoundLoop(CancellationTokenSource sessionCts, CancellationToken ct)
    {
        var zones = BaseColors();
        var levels = new int[ZoneCount];
        var baseline = 0f;
        var pulse = 0f;
        var frame = 0;
        var mode = "";
        var heard = SoundModePeak;
        var logoWritten = false;
        AudioMeter? meter = null;
        SpectrumSource? spectrum = null;
        var analyzer = new SpectrumAnalyzer();
        var endpointCheckedAt = DateTime.MinValue;
        var lastReopenTarget = "";
        var envelope = new SoundEnvelope();
        var samples = new float[SpectrumAnalyzer.Size];

        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (IsPaused)
                {
                    if (ct.WaitHandle.WaitOne(50)) break;
                    continue;
                }

                if (_diagnostic == "writes")
                {
                    // Diagnostic: reproduce the write cadence with no audio client in the process,
                    // so a latency report can be attributed to the ACPI calls alone.
                    WriteBrightness(Environment.TickCount64 / 250 % 2 == 0 ? 100 : 0);
                    if (ct.WaitHandle.WaitOne(20)) break;
                    continue;
                }

                var settings = GetCachedSettings();
                var soundMode = _brightnessOnly
                    ? settings.BrightSyncMode
                    : settings.SoundMode;

                var desired = soundMode switch
                {
                    var m when string.Equals(m, SoundModePeak, StringComparison.OrdinalIgnoreCase) => SoundModePeak,
                    var m when string.Equals(m, SoundModeBeat, StringComparison.OrdinalIgnoreCase) => SoundModeBeat,
                    var m when string.Equals(m, SoundModeVibe, StringComparison.OrdinalIgnoreCase) => SoundModeVibe,
                    _ => SoundModeSpectrum
                };

                // A single-colour backlight has no zones to split, so Spectrum becomes Peak.
                if (_brightnessOnly && desired == SoundModeSpectrum) desired = SoundModePeak;

                if (!string.Equals(desired, mode, StringComparison.Ordinal))
                {
                    meter?.Dispose();
                    meter = null;
                    spectrum?.Dispose();
                    spectrum = null;
                    mode = desired;
                    baseline = 0f;
                    pulse = 0f;
                    Array.Clear(levels);
                    envelope.Reset();
                    logoWritten = false;

                    spectrum = SpectrumSource.TryCreate();
                    if (spectrum == null)
                    {
                        // A virtual or Bluetooth output can be the default and still refuse loopback
                        // capture, but it keeps reporting its peak. Follow that instead of going dark.
                        meter = AudioMeter.TryCreate();
                        if (meter != null && mode != SoundModePeak)
                            Logger.Info($"Sound sync: no loopback capture; {mode} follows the peak meter.");
                    }

                    if (meter == null && spectrum == null)
                    {
                        Logger.Warn($"Sound sync: no audio source for {mode}.");
                        var wasCurrent = false;
                        lock (Gate)
                        {
                            if (ReferenceEquals(_sessionCts, sessionCts))
                            {
                                _sessionCts = null;
                                _thread = null;
                                _failedAt = DateTime.UtcNow;
                                wasCurrent = true;
                            }
                        }
                        if (wasCurrent)
                            RestoreSavedPreset();
                        return;
                    }

                    heard = spectrum != null ? mode : SoundModePeak;

                    if (spectrum != null)
                    {
                        envelope.Configure(spectrum.SampleRate);
                        _lastEndpoint = spectrum.EndpointId;
                        Logger.Info($"Sound sync: capturing {spectrum.EndpointId} " +
                                    $"(default {WasapiAudioCapture.DefaultRenderEndpointId()}).");
                    }
                }

                // A capture stays bound to the endpoint it opened, so switching the default output
                // would leave it listening to a device that now returns silence. Reopen on the new
                // default instead. Once a second: an enumerator call, not something to do per frame.
                if (DateTime.UtcNow - endpointCheckedAt >= TimeSpan.FromSeconds(1))
                {
                    endpointCheckedAt = DateTime.UtcNow;

                    var current = WasapiAudioCapture.DefaultRenderEndpointId();
                    var captured = spectrum?.EndpointId ?? meter?.EndpointId ?? "";

                    if (current.Length > 0 && captured.Length > 0 &&
                        !string.Equals(current, captured, StringComparison.OrdinalIgnoreCase) &&
                        !string.Equals(current, lastReopenTarget, StringComparison.OrdinalIgnoreCase))
                    {
                        Logger.Info($"Sound sync: the default output changed to {current}; reopening.");
                        lastReopenTarget = current;

                        spectrum?.Dispose();
                        spectrum = null;
                        meter?.Dispose();
                        meter = null;

                        mode = "";
                        Array.Clear(levels);
                        envelope.Reset();
                        logoWritten = false;
                        continue;
                    }
                }

                if (frame % 25 == 0)
                    zones = BaseColors();

                // The saved level is what the backlight returns to when sync stops; the pulse itself
                // uses the full five steps, because a 25% ceiling would be barely visible.
                var ceiling = _brightnessOnly ? 100 : BaseBrightness();
                var sensitivity = settings.SoundSensitivity;
                var gain = 0.5f + sensitivity * 0.1f;
                var rate = _brightnessOnly ? BrightnessSoundRateMs : SoundRateMs;
                var dt = rate / 1000f;

                if (settings.Debug && frame % 25 == 0)
                {
                    Logger.Info($"Sound sync ({mode}) base=" +
                                $"{string.Join(",", zones.Select(z => z.ToHex()))} cap={ceiling}");
                }

                var haveSamples = spectrum?.Read(samples) == true;

                // A capture can be invalidated without the default moving - a headset that drops and
                // is immediately replaced by the same virtual device is the reported case. The client
                // then returns an error instead of silence; rebuild it rather than pulse nothing.
                if (spectrum is { ReadFailed: true })
                {
                    Logger.Info("Sound sync: the capture was invalidated; reopening.");

                    spectrum.Dispose();
                    spectrum = null;
                    meter?.Dispose();
                    meter = null;

                    mode = "";
                    lastReopenTarget = "";
                    Array.Clear(levels);
                    envelope.Reset();
                    logoWritten = false;
                    continue;
                }

                if (heard == SoundModePeak)
                {
                    int brightness;

                    if (spectrum != null)
                    {
                        float bass = 0f, mid = 0f, full = 0f;
                        if (haveSamples) envelope.Analyze(samples, out bass, out mid, out full);
                        var level = envelope.Overall(bass, full, gain, dt);
                        brightness = (int)Math.Round(level * ceiling);

                        if (settings.Debug && frame % 25 == 0)
                            Logger.Info($"Sound sync (Overall): bass={bass:0.000} full={full:0.000} " +
                                        $"level={level:0.00} brightness={brightness}");
                    }
                    else if (meter != null)
                    {
                        // Fallback for endpoints whose mix format the spectrum reader cannot open.
                        var peak = meter.Peak();
                        var transient = Math.Max(0f, peak - baseline);
                        baseline += (peak - baseline) * (1f - MathF.Exp(-dt / 0.5f));
                        pulse = Math.Max(transient, pulse * MathF.Exp(-dt / 0.15f));
                        var presence = Math.Max(0f, peak - 0.08f) * 0.35f;
                        var level = Math.Clamp(pulse * gain + presence, 0f, 1f);
                        brightness = (int)Math.Round(level * ceiling);

                        if (settings.Debug && frame % 25 == 0)
                            Logger.Info($"Sound sync (Peak fallback): peak={peak:0.00} " +
                                        $"pulse={pulse:0.00} brightness={brightness}");
                    }
                    else
                    {
                        brightness = 0;
                    }

                    for (var i = 0; i < levels.Length; i++) levels[i] = brightness;
                }
                else if (heard == SoundModeBeat && spectrum != null)
                {
                    float bass = 0f, mid = 0f, full = 0f;
                    if (haveSamples) envelope.Analyze(samples, out bass, out mid, out full);
                    var level = envelope.Beat(bass, mid, full, gain, dt);
                    var brightness = (int)Math.Round(level * ceiling);
                    for (var i = 0; i < levels.Length; i++) levels[i] = brightness;

                    if (settings.Debug && frame % 25 == 0)
                        Logger.Info($"Sound sync (Beat): bass={bass:0.000} mid={mid:0.000} " +
                                    $"level={level:0.00} brightness={brightness}");
                }
                else if (heard == SoundModeVibe && spectrum != null)
                {
                    float bass = 0f, mid = 0f, full = 0f, high = 0f, voiceLow = 0f, voiceHigh = 0f;
                    if (haveSamples)
                        envelope.Analyze(samples, out bass, out mid, out full,
                            out high, out voiceLow, out voiceHigh);

                    var step = envelope.Vibe(bass, mid, full, high, voiceLow, voiceHigh, gain, dt);
                    var brightness = (int)Math.Round(step / 4.0 * ceiling);
                    for (var i = 0; i < levels.Length; i++) levels[i] = brightness;

                    if (settings.Debug && frame % 25 == 0)
                        Logger.Info($"Sound sync (Vibe): step={step} bass={bass:0.000} " +
                                    $"high={high:0.000} full={full:0.000} brightness={brightness}");
                }
                else if (spectrum != null)
                {
                    if (haveSamples)
                    {
                        analyzer.Analyze(samples, spectrum.SampleRate, sensitivity, ceiling, levels);
                        _lastRms = SpectrumAnalyzer.Rms(samples);
                        _lastPeak = levels.Max();
                        Array.Copy(levels, LastBands, Math.Min(levels.Length, LastBands.Length));
                    }

                    if (settings.Debug && frame % 25 == 0)
                        Logger.Info($"Sound sync (Spectrum): {string.Join(",", levels)}");
                }

                // A bundle should say whether sound sync heard anything: silence is the commonest reason it
                // looks broken, and the levels are otherwise only visible with the debug flag set.
                var loudest = levels.Max();
                if (loudest > 0)
                {
                    _silentFrames = 0;
                    if (!_audioNoted)
                    {
                        _audioNoted = true;
                        Logger.Info($"Sound sync: audio detected (peak band {loudest}%).");
                    }
                }
                else if (!_silenceNoted && ++_silentFrames > 50)
                {
                    _silenceNoted = true;
                    Logger.Info("Sound sync: no audio for 2 s, so the lighting is being held at zero. " +
                                "Check the default output device, or that something is playing.");
                }

                if (_brightnessOnly)
                {
                    if (_diagnostic == "capture")
                    {
                        // Diagnostic: the audio client runs, the backlight is untouched.
                        if (settings.Debug && frame % 25 == 0)
                            Logger.Info($"Sound sync (diagnostic capture): level={levels.Max()} (not written)");
                    }
                    else
                    {
                        WriteBrightness(levels.Max());
                    }
                }
                else
                {
                    // The lid is a separate, slower device: setting it once avoids the stutter
                    // heard when its brightness or speed is rewritten per frame.
                    if (!logoWritten && WritesLogo() && _logoAvailable)
                    {
                        _logoAvailable = AcerKeyboard.SetEffect(
                            KeyboardEffect.Static, BaseBrightness(), 0, leftwards: false,
                            AverageColor(zones), AcerKeyboard.LidDevice);
                        logoWritten = true;
                    }

                    var effect = BaseEffect();
                    if (effect == KeyboardEffect.Static)
                    {
                        WriteZones(zones, levels, AverageColor(zones), levels.Max(), false);
                    }
                    else
                    {
                        WriteEffect(effect, levels.Max(), BaseSpeed(), AverageColor(zones));
                    }
                }

                frame++;
                if (ct.WaitHandle.WaitOne(rate)) break;
            }
        }
        finally
        {
            meter?.Dispose();
            spectrum?.Dispose();
        }
    }

    private static void WriteEffect(
        KeyboardEffect effect, int brightness, int speed, KeyboardColor color)
    {
        _lastFrameWritten = KeyboardLighting.SetEffect(effect, brightness, speed, leftwards: false, color);
        if (!_lastFrameWritten &&
            !_writeWarned)
        {
            Logger.Warn("Lighting sync: the keyboard refused an effect frame.");
            _writeWarned = true;
        }
    }

    private static void WriteZones(
        IReadOnlyList<KeyboardColor> zones, IReadOnlyList<int> levels,
        KeyboardColor logo, int logoBrightness, bool writeLogo)
    {
        _lastFrameWritten = KeyboardLighting.SetZoneColors(zones, levels);
        if (!_lastFrameWritten && !_writeWarned)
        {
            Logger.Warn("Lighting sync: the keyboard refused a frame.");
            _writeWarned = true;
        }

        if (writeLogo && _logoAvailable)
        {
            _logoAvailable = AcerKeyboard.SetEffect(
                KeyboardEffect.Static, logoBrightness, 0, leftwards: false, logo, AcerKeyboard.LidDevice);
        }
    }

    private static void WriteFrame(KeyboardColor[] zones, int brightness, KeyboardColor logo, bool writeLogo)
    {
        var levels = new int[ZoneCount];
        for (var i = 0; i < levels.Length; i++) levels[i] = brightness;
        WriteZones(zones, levels, logo, brightness, writeLogo);
    }

    /// <summary>Puts the keyboard back on the preset that was in use before sync started.</summary>
    private static void RestoreSavedPreset(bool forceNudge = false)
    {
        try
        {
            if (!KeyboardLighting.IsAvailable())
            {
                // A five-step backlight has no controller to restore: the EC level is the lighting.
                // This runs without the sync worker (a mode change or startup), so the worker's own
                // _brightnessOnly flag is not set yet and cannot be used as the gate here.
                RestoreBrightness(forceNudge);
                return;
            }

            var source = SettingsManager.Get("KbLightingSource", "Global");
            if (string.Equals(source, "Area", StringComparison.OrdinalIgnoreCase))
                RestoreArea();
            else
                RestoreGlobal();
        }
        catch (Exception ex)
        {
            Logger.Warn("Lighting sync: could not restore the saved lighting.", ex);
        }
    }

    /// <summary>
    /// Snap a 0-100 level to the firmware's five steps. The path is allowed to reach 0 between
    /// hits: pr4u reported that stopping at 25% made the beat read as a level change rather than
    /// a pulse. The saved level is restored when sync stops.
    /// </summary>
    private static int SnapBrightness(int raw) =>
        AcerWmiManager.NearestKeyboardBrightness(Math.Clamp(raw, 0, 100));

    /// <summary>
    /// How often the beat may set a level. The EC HID path is a cheap feature report; the WMI path is
    /// an ACPI method call, and on at least one model (ANV15-51) sustained ACPI traffic starves the
    /// audio driver - a read-only EC probe reproduces the same crackle without writing anything, so
    /// the calls themselves are the problem, not what they carry.
    /// </summary>
    private static int BrightnessFloorMs()
    {
        if (_brightnessFloorMs > 0) return _brightnessFloorMs;

        var path = AcerWmiManager.GetKeyboardBacklightPath();
        // Only the ACPI path has evidence against it. A HID five-step keyboard keeps the original
        // 70 ms, so nothing about its effect changes.
        _brightnessFloorMs = path == AcerWmiManager.KeyboardBacklightPath.Wmi ? 500 : 70;
        Logger.Info($"Lighting sync: beat writes every {_brightnessFloorMs} ms ({path} backlight).");
        return _brightnessFloorMs;
    }

    private static void WriteBrightness(int raw)
    {
        if (_brightnessUnavailable) return;

        var level = SnapBrightness(raw);
        if (level == _lastBrightness) return;

        var now = DateTime.UtcNow;
        if ((now - _lastBrightnessWrite).TotalMilliseconds < BrightnessFloorMs()) return;

        // Verify every eighth write instead of all of them: the read-back is a third ACPI call, and
        // a refused level is still noticed within about a second.
        var verify = ++_brightnessWrites % 8 == 0;

        if (!AcerWmiManager.SetKeyboardBrightness(level, verify))
        {
            if (++_brightnessFailures >= 3)
            {
                // A model that refuses this write should stop being asked: every retry is three
                // ACPI calls a second that cannot succeed.
                _brightnessUnavailable = true;
                Logger.Warn("Sound sync: the backlight refused the level repeatedly; the beat effect is off until the next start.");
            }
            else if (!_brightnessWarned)
            {
                Logger.Warn("Sound sync: the backlight refused a level; keeping the last one.");
                _brightnessWarned = true;
            }

            return;
        }

        _brightnessFailures = 0;
        _lastBrightness = level;
        _lastBrightnessWrite = now;

        if (GetCachedSettings().Debug)
            Logger.Info($"Sound sync (brightness): level={level}");
    }

    internal static int ResolveSavedBrightnessLevel(int primaryPct, int legacyLevel) =>
        primaryPct >= 0 ? Math.Clamp(primaryPct, 0, 100) : Math.Clamp(legacyLevel, 0, 100);

    private static void RestoreBrightness(bool forceNudge = false)
    {
        var level = ResolveSavedBrightnessLevel(
            SettingsManager.Get(NHelperEngine.KeyboardBrightnessKey, -1),
            SettingsManager.Get("KbBrightLevel", 100));
        if (AcerWmiManager.SetKeyboardBrightness(level, forceNudge: forceNudge))
            Logger.Info($"Lighting sync: restored the backlight to {level}%.");
        else
            Logger.Warn("Lighting sync: could not restore the backlight level.");
    }

    private static void RestoreGlobal()
    {
        var effect = AcerKeyboard.ParseEffect(SettingsManager.Get("KbGlobal_Effect", "Static"));
        var brightness = Math.Clamp(SettingsManager.Get("KbGlobal_Brightness", 100), 0, 100);
        var color = KeyboardColor.FromHex(SettingsManager.Get("KbGlobal_Color", "#B388FF"));
        var step = Math.Clamp(SettingsManager.Get("KbGlobal_Speed", 3), 1, 5);
        var speed = AcerKeyboard.MinSpeed + (step - 1) * 2;

        if (effect == KeyboardEffect.Static)
            KeyboardLighting.SetZoneColors(Enumerable.Repeat(color, ZoneCount).ToArray(), brightness);
        else
            KeyboardLighting.SetEffect(effect, brightness, speed, leftwards: false, color);

        if (effect is KeyboardEffect.Static or KeyboardEffect.Breathing or KeyboardEffect.Neon)
            AcerKeyboard.SetEffect(effect, brightness, step, leftwards: false, color, AcerKeyboard.LidDevice);
    }

    private static void RestoreArea()
    {
        var style = SettingsManager.Get("KbStyle", "Static");
        var brightness = Math.Clamp(SettingsManager.Get("KbBrightness", 100), 0, 100);

        if (string.Equals(style, "Dynamic", StringComparison.OrdinalIgnoreCase))
        {
            var effect = AcerKeyboard.ParseEffect(SettingsManager.Get("KbEffect", "Breathing"));
            var speed = Math.Clamp(SettingsManager.Get("KbSpeed", 4), AcerKeyboard.MinSpeed, AcerKeyboard.MaxSpeed);
            var color = KeyboardColor.FromHex(
                SettingsManager.Get("KbZone1", SettingsManager.Get("KbGlobal_Color", "#B388FF")));
            KeyboardLighting.SetEffect(effect, brightness, speed, leftwards: false, color);
        }
        else
        {
            var colors = Enumerable.Range(1, ZoneCount)
                .Select(i => KeyboardColor.FromHex(SettingsManager.Get($"KbZone{i}", "#B388FF")))
                .ToArray();
            KeyboardLighting.SetZoneColors(colors, brightness);
        }

        var logoEffect = AcerKeyboard.ParseEffect(SettingsManager.Get("KbLogo_Effect", "Static"));
        if (logoEffect is KeyboardEffect.Static or KeyboardEffect.Breathing or KeyboardEffect.Neon)
        {
            AcerKeyboard.SetEffect(
                logoEffect,
                Math.Clamp(SettingsManager.Get("KbLogo_Brightness", 100), 0, 100),
                Math.Clamp(SettingsManager.Get("KbLogo_Speed", 3), 1, 5),
                leftwards: false,
                KeyboardColor.FromHex(SettingsManager.Get("KbLogo_Color", "#B388FF")),
                AcerKeyboard.LidDevice);
        }
    }

    /// <summary>What the sound sync last saw, for the diagnostics bundle.</summary>
    internal static Dictionary<string, object?> GetDiagnosticsSnapshot() => BuildSnapshot();

    private static Dictionary<string, object?> BuildSnapshot()
    {
        // One enumerator call, used for both fields, so the two cannot disagree.
        var defaultEndpoint = WasapiAudioCapture.DefaultRenderEndpointId();
        var settings = GetCachedSettings();

        return new Dictionary<string, object?>
        {
            ["running"] = IsRunning,
            ["source"] = _source,
            ["soundMode"] = settings.SoundMode,
            ["lightingSource"] = SettingsManager.Get("KbLightingSource", "Global"),
            ["style"] = SettingsManager.Get("KbStyle", "Static"),
            ["endpointCaptured"] = _lastEndpoint,
            ["defaultEndpoint"] = defaultEndpoint,
            ["captureMatchesDefault"] = _lastEndpoint.Length > 0 &&
                string.Equals(_lastEndpoint, defaultEndpoint, StringComparison.OrdinalIgnoreCase),
            ["bands"] = LastBands.ToArray(),
            ["peakBand"] = _lastPeak,
            ["rms"] = Math.Round(_lastRms, 5),
            ["lastFrameWritten"] = _lastFrameWritten,
            ["keyboard"] = AcerKeyboard.IsAvailable() ? "Enek" : KeyboardLighting.IsAvailable() ? "Wmi" : "none",
            ["effectsWritable"] = KeyboardLighting.EffectsWritable,
            ["writtenAt"] = DateTime.Now.ToString("O")
        };
    }
}
