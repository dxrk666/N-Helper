using System;
using NHelper.Managers;

namespace NHelper.Managers.Lighting;

/// <summary>
/// 2048-point FFT on the loopback samples, grouped into bass, low-mid, high-mid and treble.
/// Each band is dB-mapped, smoothed with a fast release, and written to its own zone.
/// </summary>
internal sealed class SpectrumAnalyzer
{
    public const int Size = 2048;

    /// <summary>The raw bass band level (0-1), before smoothing or sensitivity, for beat onsets.</summary>
    public float Bass { get; private set; }

    private readonly double[] _real = new double[Size];
    private readonly double[] _imaginary = new double[Size];
    private readonly double[] _window = new double[Size];
    private readonly float[] _bands = new float[AcerKeyboard.DefaultZoneCount];

    private static readonly (double Low, double High, double Gain)[] Bands =
    {
        (20, 200, 0.9),
        (200, 800, 1.0),
        (800, 3000, 1.1),
        (3000, 10000, 1.3)
    };

    public SpectrumAnalyzer()
    {
        for (var i = 0; i < Size; i++)
            _window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (Size - 1));
    }

    /// <param name="samples">The latest mono loopback samples, at least <see cref="Size"/> of them.</param>
    public void Analyze(float[] samples, int sampleRate, int sensitivity, int ceiling, int[] levels)
    {
        if (sampleRate <= 0 || levels.Length < Bands.Length || samples.Length < Size) return;

        for (var i = 0; i < Size; i++)
        {
            _real[i] = samples[i] * _window[i];
            _imaginary[i] = 0;
        }

        Fft(_real, _imaginary);

        var scale = Size / 4.0; // a full-scale sine through the Hann window
        for (var band = 0; band < Bands.Length; band++)
        {
            var low = Math.Max(1, (int)(Bands[band].Low * Size / sampleRate));
            var high = Math.Min(Size / 2 - 1, (int)(Bands[band].High * Size / sampleRate));
            if (high < low) high = low;

            double sum = 0;
            var count = 0;
            for (var bin = low; bin <= high; bin++)
            {
                var magnitude = Math.Sqrt(_real[bin] * _real[bin] + _imaginary[bin] * _imaginary[bin]);
                sum += magnitude * magnitude;
                count++;
            }

            var rms = Math.Sqrt(sum / Math.Max(1, count)) / scale;
            var db = 20 * Math.Log10(Math.Max(rms, 1e-7));
            var raw = Math.Clamp((db + 55) / 55, 0, 1) * Bands[band].Gain;
            if (band == 0) Bass = (float)Math.Clamp(raw, 0, 1);

            var level = raw * (sensitivity / 4.0);
            _bands[band] = (float)Math.Max(Math.Min(level, 1), _bands[band] * 0.72);
            levels[band] = (int)Math.Round(_bands[band] * ceiling);
        }
    }

    internal static float Rms(float[] samples)
    {
        if (samples is null || samples.Length == 0) return 0f;
        var sum = 0f;
        foreach (var sample in samples) sum += sample * sample;
        return MathF.Sqrt(sum / samples.Length);
    }

    private static void Fft(double[] real, double[] imaginary)
    {
        var n = real.Length;
        for (int i = 1, j = 0; i < n; i++)
        {
            var bit = n >> 1;
            for (; (j & bit) != 0; bit >>= 1) j ^= bit;
            j ^= bit;

            if (i >= j) continue;
            (real[i], real[j]) = (real[j], real[i]);
            (imaginary[i], imaginary[j]) = (imaginary[j], imaginary[i]);
        }

        for (var length = 2; length <= n; length <<= 1)
        {
            var angle = -2 * Math.PI / length;
            var stepReal = Math.Cos(angle);
            var stepImaginary = Math.Sin(angle);

            for (var start = 0; start < n; start += length)
            {
                double weightReal = 1, weightImaginary = 0;
                for (var offset = 0; offset < length / 2; offset++)
                {
                    var even = start + offset;
                    var odd = even + length / 2;
                    var oddReal = real[odd] * weightReal - imaginary[odd] * weightImaginary;
                    var oddImaginary = real[odd] * weightImaginary + imaginary[odd] * weightReal;

                    real[odd] = real[even] - oddReal;
                    imaginary[odd] = imaginary[even] - oddImaginary;
                    real[even] += oddReal;
                    imaginary[even] += oddImaginary;

                    var nextReal = weightReal * stepReal - weightImaginary * stepImaginary;
                    weightImaginary = weightReal * stepImaginary + weightImaginary * stepReal;
                    weightReal = nextReal;
                }
            }
        }
    }
}
