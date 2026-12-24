using System.Threading.Tasks;
using NHelper.Diagnostics;
using NHelper.Localization;

namespace NHelper.Managers;

/// <summary>GPU (MUX) mode. The values are the firmware encoding: 1 hybrid, 2 discrete, 3 automatic.</summary>
public enum GpuMuxMode : byte
{
    Hybrid = 1,
    Discrete = 2,
    Automatic = 3,
}

/// <summary>Support mask (misc 0x09) and stored mode (misc 0x02) as the firmware reports them.</summary>
public readonly record struct GpuMuxState(byte Mask, byte Mode)
{
    /// <summary>
    /// A real switch: the firmware lists hybrid and discrete, and the stored mode is one of the three.
    /// The ANV15-51 ZYQ answers 7 for the mask but 0xFF for the mode and refuses every write, so both
    /// registers have to be believable.
    /// </summary>
    public bool Supported => (Mask & 3) == 3 && Mode is 1 or 2 or 3;

    /// <summary>
    /// Whether WMI <c>GetGamingMiscSetting(0x09)</c> advertises bit 2 (<c>0x04</c>, Automatic / NVIDIA DDS).
    /// Official Acer services suppress the reboot-based BIOS MUX whenever this bit is set.
    /// </summary>
    public bool HasAutomaticDds => (Mask & 0x04) != 0;

    public bool Automatic => Supported && HasAutomaticDds;

    public GpuMuxMode Current => (GpuMuxMode)Mode;
}

public readonly record struct GpuMuxResult(bool Ok, string Message, GpuMuxMode? Stored);

/// <summary>
/// The Acer BIOS GPU MUX. A stored setting for the next boot, not a live display switch: the same
/// contract as OpenSense and Nitro-Hub, confirmed by PreySense-Nitro. It is never written on startup,
/// never re-applied on a power-mode change and never stored per profile.
/// </summary>
internal static class GpuMux
{
    public static string Name(GpuMuxMode mode) => mode switch
    {
        GpuMuxMode.Hybrid => Loc.IsRussian ? "Гибридный" : "Hybrid",
        GpuMuxMode.Discrete => Loc.IsRussian ? "Дискретная (RTX)" : "Discrete",
        GpuMuxMode.Automatic => Loc.IsRussian ? "Авто" : "Automatic",
        _ => Loc.IsRussian ? "Неизвестно" : "Unknown",
    };

    public static string Describe(GpuMuxMode mode) => mode switch
    {
        GpuMuxMode.Hybrid => Loc.IsRussian
            ? "Встроенная графика управляет экраном, NVIDIA RTX включается по нагрузке. Максимальная автономность."
            : "The integrated GPU drives the built-in display; the NVIDIA GPU renders on demand. Best battery life.",
        GpuMuxMode.Discrete => Loc.IsRussian
            ? "Только видеокарта NVIDIA RTX подключена к экрану напрямую. Максимальный FPS и минимальная задержка; заряд расходуется быстрее."
            : "Only the NVIDIA GPU drives the built-in display. Best performance; battery life drops.",
        GpuMuxMode.Automatic => Loc.IsRussian
            ? "Прошивка сама выбирает активный видеоадаптер для встроенного дисплея."
            : "The firmware chooses the GPU that drives the built-in display.",
        _ => string.Empty,
    };

    public static async Task<GpuMuxState?> ReadAsync()
    {
        var raw = await AcerWmiManager.ReadGpuMuxAsync().ConfigureAwait(false);
        if (raw is not { } value) return null;

        var state = new GpuMuxState(value.Mask, value.Mode);
        Logger.Info($"GPU MUX: support 0x{value.Mask:X2}, stored mode {(byte)value.Mode} ({state.Current}).");
        return state;
    }

    public static async Task<GpuMuxResult> ApplyAsync(GpuMuxMode mode)
    {
        var current = await ReadAsync().ConfigureAwait(false);
        if (current is not { } state)
            return new(false, Loc.IsRussian ? "Прошивка не ответила на запрос регистров MUX." : "The firmware did not answer the GPU mode registers.", null);

        if (!state.Supported)
            return new(false, Loc.IsRussian ? "Эта прошивка не поддерживает переключатель GPU MUX." : "This firmware does not list a GPU mode switch.", null);

        if (mode == GpuMuxMode.Automatic && !state.Automatic)
            return new(false, Loc.IsRussian ? "Прошивка не поддерживает автоматический выбор MUX." : "This firmware does not offer automatic selection.", null);

        if (state.Current == mode)
            return new(true, Loc.IsRussian ? $"Режим «{Name(mode)}» уже сохранён." : $"{Name(mode)} is already stored.", null);

        var (ok, status, stored) = await AcerWmiManager.SetGpuMuxAsync((byte)mode).ConfigureAwait(false);
        if (!ok)
            return new(false, status == 0xFF
                ? (Loc.IsRussian ? "Команда переключения GPU MUX не дошла до прошивки." : "The GPU mode write did not reach the firmware.")
                : (Loc.IsRussian ? $"Прошивка отклонила режим GPU (код {status})." : $"The firmware refused the GPU mode (status {status})."), null);

        if (stored != (byte)mode)
            return new(false, Loc.IsRussian ? $"Прошивка сохранила режим {stored} вместо {(byte)mode}." : $"The firmware stored mode {stored} instead of {(byte)mode}.", null);

        Logger.Info($"GPU MUX: stored {mode}; it applies at the next restart.");
        return new(true, Loc.IsRussian ? $"Сохранён режим «{Name(mode)}». Перезагрузите ноутбук." : $"{Name(mode)} stored. Restart to apply.", mode);
    }
}

