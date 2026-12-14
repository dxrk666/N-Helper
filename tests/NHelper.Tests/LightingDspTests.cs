using System;
using NHelper.Managers;
using NHelper.Managers.Lighting;
using Xunit;

namespace NHelper.Tests;

public class LightingDspTests
{
    private const int SampleRate = 48000;

    [Fact]
    public void ScreenColorCapture_ReadZones_SplitsFourVerticalColumnsAndPreservesBgraOrder()
    {
        const int columns = ScreenColorCapture.Columns;
        const int rows = ScreenColorCapture.Rows;
        const int zoneWidth = columns / 4;

        // Top and bottom halves have distinct asymmetric BGR values so stride bugs,
        // row skips, zone-boundary off-by-ones, or BGRA/RGB swaps all alter the averages.
        var topHalf = new KeyboardColor[]
        {
            new(200, 20, 10),
            new(10, 180, 60),
            new(10, 70, 220),
            new(160, 110, 30)
        };
        var bottomHalf = new KeyboardColor[]
        {
            new(240, 60, 30),
            new(50, 240, 100),
            new(30, 110, 250),
            new(200, 150, 70)
        };
        var expected = new KeyboardColor[]
        {
            new(220, 40, 20),
            new(30, 210, 80),
            new(20, 90, 235),
            new(180, 130, 50)
        };

        var bgra = new byte[columns * rows * 4];
        for (var y = 0; y < rows; y++)
        {
            var palette = y < rows / 2 ? topHalf : bottomHalf;
            for (var x = 0; x < columns; x++)
            {
                var color = palette[x / zoneWidth];
                var offset = (y * columns + x) * 4;
                bgra[offset] = color.B;
                bgra[offset + 1] = color.G;
                bgra[offset + 2] = color.R;
                bgra[offset + 3] = 0xAA;
            }
        }

        var zones = new KeyboardColor[4];
        ScreenColorCapture.ReadZones(bgra, zones, saturation: 1f);

        for (var zone = 0; zone < 4; zone++)
            Assert.Equal(expected[zone], zones[zone]);
    }

    [Fact]
    public void ScreenColorCapture_ReadZones_ShortBufferOrShortZones_LeavesSentinelsUntouched()
    {
        var fullBuffer = new byte[ScreenColorCapture.Columns * ScreenColorCapture.Rows * 4];
        Array.Fill(fullBuffer, (byte)200);

        var shortZones = new[]
        {
            new KeyboardColor(11, 22, 33),
            new KeyboardColor(44, 55, 66),
            new KeyboardColor(77, 88, 99)
        };
        ScreenColorCapture.ReadZones(fullBuffer, shortZones, saturation: 1f);
        Assert.Equal(new KeyboardColor(11, 22, 33), shortZones[0]);
        Assert.Equal(new KeyboardColor(44, 55, 66), shortZones[1]);
        Assert.Equal(new KeyboardColor(77, 88, 99), shortZones[2]);

        var sentinel = new KeyboardColor(12, 34, 56);
        var zones = new[] { sentinel, sentinel, sentinel, sentinel };

        var onePixelShortBuffer = new byte[ScreenColorCapture.Columns * ScreenColorCapture.Rows * 4 - 4];
        ScreenColorCapture.ReadZones(onePixelShortBuffer, zones, saturation: 1f);
        Assert.All(zones, z => Assert.Equal(sentinel, z));

        ScreenColorCapture.ReadZones(Array.Empty<byte>(), zones, saturation: 1f);
        Assert.All(zones, z => Assert.Equal(sentinel, z));
    }

    [Fact]
    public void ScreenColorCapture_Average_ComputesExactMeanAndHandlesEmptyBuffer()
    {
        // 4 pixels in BGRA order -> mean R=160, G=100, B=80
        byte[] bgra =
        {
            20, 40, 100, 255,
            60, 80, 140, 128,
            100, 120, 180, 64,
            140, 160, 220, 0
        };

        Assert.Equal(new KeyboardColor(160, 100, 80), ScreenColorCapture.Average(bgra, saturation: 1f));

        var expectedLuma = (byte)(0.299f * 160 + 0.587f * 100 + 0.114f * 80);
        Assert.Equal(
            new KeyboardColor(expectedLuma, expectedLuma, expectedLuma),
            ScreenColorCapture.Average(bgra, saturation: 0f));

        Assert.Equal(KeyboardColor.White, ScreenColorCapture.Average(Array.Empty<byte>(), saturation: 1f));
        Assert.Equal(KeyboardColor.White, ScreenColorCapture.Average(new byte[] { 10, 20, 30 }, saturation: 0f));
    }

    [Fact]
    public void ScreenColorCapture_Saturate_HandlesZeroOneTwoAndClampsOutOfRangeChannels()
    {
        var sample = new KeyboardColor(200, 100, 50);
        var expectedLuma = (byte)(0.299f * sample.R + 0.587f * sample.G + 0.114f * sample.B);

        var desaturated = ScreenColorCapture.Saturate(sample, 0f);
        Assert.Equal(new KeyboardColor(expectedLuma, expectedLuma, expectedLuma), desaturated);

        Assert.Equal(sample, ScreenColorCapture.Saturate(sample, 1f));

        var mid = new KeyboardColor(150, 120, 100);
        var boostedMid = ScreenColorCapture.Saturate(mid, 2f);
        Assert.Equal(new KeyboardColor(173, 113, 73), boostedMid);
        Assert.True(boostedMid.R > mid.R);
        Assert.True(boostedMid.G < mid.G);
        Assert.True(boostedMid.B < mid.B);
        Assert.True(boostedMid.R - boostedMid.B > mid.R - mid.B);

        // Upper clamp to 255 (R: 296.45 -> 255) and lower clamp to 0 (B: -3.55 -> 0)
        var clampHighAndLow = ScreenColorCapture.Saturate(new KeyboardColor(250, 200, 100), 2f);
        Assert.Equal(new KeyboardColor(255, 196, 0), clampHighAndLow);

        // Green upper clamp (347.97 -> 255) with R and B clamped to 0
        var clampGreenAndFloors = ScreenColorCapture.Saturate(new KeyboardColor(10, 250, 20), 2f);
        Assert.Equal(new KeyboardColor(0, 255, 0), clampGreenAndFloors);
    }

    [Fact]
    public void SpectrumAnalyzer_Silence_ProducesZeroLevelsAndZeroBass()
    {
        var analyzer = new SpectrumAnalyzer();
        var silence = new float[SpectrumAnalyzer.Size];
        var levels = new[] { 99, 99, 99, 99 };

        analyzer.Analyze(silence, SampleRate, sensitivity: 4, ceiling: 100, levels);

        Assert.Equal(0f, analyzer.Bass);
        Assert.Equal(new[] { 0, 0, 0, 0 }, levels);
    }

    [Fact]
    public void SpectrumAnalyzer_Rms_ComputesExpectedValuesForEmptySilenceConstantAndSine()
    {
        Assert.Equal(0f, SpectrumAnalyzer.Rms(Array.Empty<float>()));
        Assert.Equal(0f, SpectrumAnalyzer.Rms(new float[256]));

        var constant = new float[128];
        Array.Fill(constant, 0.5f);
        Assert.Equal(0.5f, SpectrumAnalyzer.Rms(constant), precision: 5);

        var sine = new float[SpectrumAnalyzer.Size];
        for (var i = 0; i < sine.Length; i++)
            sine[i] = MathF.Sin(2f * MathF.PI * 16f * i / sine.Length);

        Assert.Equal(1f / MathF.Sqrt(2f), SpectrumAnalyzer.Rms(sine), precision: 4);
    }

    [Fact]
    public void SpectrumAnalyzer_Pure100HzSine_MaximizesBassBand()
    {
        var analyzer = new SpectrumAnalyzer();
        var samples = GenerateSine(SpectrumAnalyzer.Size, 100f, SampleRate);
        var levels = new int[4];

        analyzer.Analyze(samples, SampleRate, sensitivity: 4, ceiling: 100, levels);

        Assert.True(analyzer.Bass > 0f);
        Assert.True(levels[0] > 0);
        Assert.True(levels[0] > levels[1]);
        Assert.True(levels[0] > levels[2]);
        Assert.True(levels[0] > levels[3]);
    }

    [Fact]
    public void SpectrumAnalyzer_Pure5000HzSine_MaximizesTopBand()
    {
        var analyzer = new SpectrumAnalyzer();
        var samples = GenerateSine(SpectrumAnalyzer.Size, 5000f, SampleRate);
        var levels = new int[4];

        analyzer.Analyze(samples, SampleRate, sensitivity: 4, ceiling: 100, levels);

        Assert.True(levels[3] > 0);
        Assert.True(levels[3] > levels[0]);
        Assert.True(levels[3] > levels[1]);
        Assert.True(levels[3] > levels[2]);
    }

    [Fact]
    public void SpectrumAnalyzer_Guards_DoNotThrowAndLeaveSentinelsUntouched()
    {
        var analyzer = new SpectrumAnalyzer();
        var validSamples = GenerateSine(SpectrumAnalyzer.Size, 440f, SampleRate);
        var sentinel4 = new[] { 11, 22, 33, 44 };

        var levels = (int[])sentinel4.Clone();
        analyzer.Analyze(validSamples, sampleRate: 0, sensitivity: 4, ceiling: 100, levels);
        Assert.Equal(sentinel4, levels);
        Assert.Equal(0f, analyzer.Bass);

        analyzer.Analyze(validSamples, sampleRate: -48000, sensitivity: 4, ceiling: 100, levels);
        Assert.Equal(sentinel4, levels);
        Assert.Equal(0f, analyzer.Bass);

        analyzer.Analyze(new float[SpectrumAnalyzer.Size - 1], SampleRate, sensitivity: 4, ceiling: 100, levels);
        Assert.Equal(sentinel4, levels);
        Assert.Equal(0f, analyzer.Bass);

        analyzer.Analyze(Array.Empty<float>(), SampleRate, sensitivity: 4, ceiling: 100, levels);
        Assert.Equal(sentinel4, levels);
        Assert.Equal(0f, analyzer.Bass);

        var shortLevels = new[] { 77, 88, 99 };
        analyzer.Analyze(validSamples, SampleRate, sensitivity: 4, ceiling: 100, shortLevels);
        Assert.Equal(new[] { 77, 88, 99 }, shortLevels);
        Assert.Equal(0f, analyzer.Bass);
    }

    [Fact]
    public void SoundEnvelope_SilenceAcrossMultipleFrames_KeepsAllOutputsAtZero()
    {
        var envelope = CreateConfiguredEnvelope();
        var silence = new float[2048];

        for (var frame = 0; frame < 20; frame++)
        {
            envelope.Analyze(silence, out var bass, out var mid, out var full,
                out var high, out var voiceLow, out var voiceHigh);

            Assert.Equal(0f, bass);
            Assert.Equal(0f, mid);
            Assert.Equal(0f, full);
            Assert.Equal(0f, high);
            Assert.Equal(0f, voiceLow);
            Assert.Equal(0f, voiceHigh);
            Assert.Equal(0f, envelope.Beat(bass, mid, full, gain: 1f, dt: 0.02f));
            Assert.Equal(0f, envelope.Overall(bass, full, gain: 1f, dt: 0.02f));
            Assert.Equal(0, envelope.Vibe(bass, mid, full, high, voiceLow, voiceHigh, gain: 1f, dt: 0.02f));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(128)]
    public void SoundEnvelope_ShortBuffer_ReturnsZerosWithoutNonFiniteValues(int length)
    {
        var envelope = CreateConfiguredEnvelope();
        var samples = new float[length];
        Array.Fill(samples, 0.8f);

        envelope.Analyze(samples, out var bass3, out var mid3, out var full3);
        Assert.Equal(0f, bass3);
        Assert.Equal(0f, mid3);
        Assert.Equal(0f, full3);

        envelope.Analyze(samples, out var bass, out var mid, out var full,
            out var high, out var voiceLow, out var voiceHigh);
        AssertFiniteAndZero(bass, mid, full, high, voiceLow, voiceHigh);
    }

    [Fact]
    public void SoundEnvelope_LowFrequencyImpulse_ActivatesBeatHolds80MsAndDecaysMonotonicallyToZero()
    {
        var envelope = CreateConfiguredEnvelope();
        var silence = new float[2048];
        const float dt = 0.02f;

        for (var i = 0; i < 10; i++)
        {
            envelope.Analyze(silence, out var b, out var m, out var f);
            Assert.Equal(0f, envelope.Beat(b, m, f, gain: 1f, dt));
        }

        var kick = GenerateSine(2048, 80f, SampleRate, amplitude: 0.8f);
        envelope.Analyze(kick, out var bass, out var mid, out var full);
        var peak = envelope.Beat(bass, mid, full, gain: 1f, dt);

        Assert.InRange(peak, 0.0001f, 1f);

        // 3 * 20 ms = 60 ms elapsed, strictly within the 80 ms hold window.
        for (var i = 0; i < 3; i++)
        {
            envelope.Analyze(silence, out var b, out var m, out var f);
            Assert.Equal(peak, envelope.Beat(b, m, f, gain: 1f, dt));
        }

        // Advance 30 ms to cross past the 80 ms hold window cleanly, then step by 20 ms until zero.
        envelope.Analyze(silence, out var b0, out var m0, out var f0);
        var previous = envelope.Beat(b0, m0, f0, gain: 1f, dt: 0.03f);
        Assert.True(previous < peak && previous > 0f);

        var reachedZero = false;
        for (var i = 0; i < 20; i++)
        {
            envelope.Analyze(silence, out var b, out var m, out var f);
            var current = envelope.Beat(b, m, f, gain: 1f, dt);
            Assert.True(float.IsFinite(current) && current >= 0f);

            if (previous > 0f)
                Assert.True(current < previous, $"Expected monotonic decay, but frame {i} had {current} >= {previous}.");
            else
                Assert.Equal(0f, current);

            if (current == 0f)
                reachedZero = true;

            previous = current;
        }

        Assert.True(reachedZero);
    }

    [Fact]
    public void SoundEnvelope_Overall_RisesOnLoudAudioReturnsOnSilenceAndStaysBounded()
    {
        var envelope = CreateConfiguredEnvelope();
        var silence = new float[2048];
        var moderate = GenerateSine(2048, 120f, SampleRate, amplitude: 0.25f);
        var loud = GenerateSine(2048, 90f, SampleRate, amplitude: 0.9f);
        var extreme = GenerateSine(2048, 90f, SampleRate, amplitude: 500f);
        const float dt = 0.02f;

        envelope.Analyze(silence, out var bSil, out _, out var fSil);
        Assert.Equal(0f, envelope.Overall(bSil, fSil, gain: 1f, dt));

        var peakLoud = 0f;
        for (var i = 0; i < 5; i++)
        {
            envelope.Analyze(moderate, out var bMod, out _, out var fMod);
            var modLevel = envelope.Overall(bMod, fMod, gain: 1f, dt);
            Assert.True(float.IsFinite(modLevel) && modLevel is >= 0f and <= 1f);
        }

        for (var i = 0; i < 10; i++)
        {
            envelope.Analyze(loud, out var bLoud, out _, out var fLoud);
            var level = envelope.Overall(bLoud, fLoud, gain: 1f, dt);
            Assert.True(float.IsFinite(level) && level is >= 0f and <= 1f);
            peakLoud = Math.Max(peakLoud, level);
        }

        Assert.True(peakLoud > 0f);

        var finalSilence = peakLoud;
        for (var i = 0; i < 40; i++)
        {
            envelope.Analyze(silence, out var b, out _, out var f);
            finalSilence = envelope.Overall(b, f, gain: 1f, dt);
            Assert.True(float.IsFinite(finalSilence) && finalSilence is >= 0f and <= 1f);
        }

        Assert.Equal(0f, finalSilence);

        for (var i = 0; i < 5; i++)
        {
            envelope.Analyze(extreme, out var bExt, out _, out var fExt);
            Assert.True(float.IsFinite(bExt) && float.IsFinite(fExt));
            var extremeLevel = envelope.Overall(bExt, fExt, gain: 5f, dt);
            Assert.True(float.IsFinite(extremeLevel) && extremeLevel is >= 0f and <= 1f);
        }
    }

    [Fact]
    public void SoundEnvelope_Vibe_ActivatesOnKickHighBurstAndSustainedVoiceAndDropsOnSilence()
    {
        var envelope = CreateConfiguredEnvelope();
        var silence = new float[2048];
        var kick = GenerateSine(2048, 80f, SampleRate, amplitude: 0.8f);
        var highBurst = GenerateSine(2048, 8000f, SampleRate, amplitude: 0.8f);
        var sustainedVoice = GenerateSine(2048, 600f, SampleRate, amplitude: 0.6f);
        var extreme = GenerateSine(2048, 1000f, SampleRate, amplitude: 250f);
        const float dt = 0.02f;

        void WarmupSilence(int frames)
        {
            for (var i = 0; i < frames; i++)
            {
                var vibe = StepVibe(envelope, silence, dt);
                Assert.InRange(vibe, 0, 4);
            }
        }

        // 1. Low-frequency kick
        WarmupSilence(10);
        var kickVibe = StepVibe(envelope, kick, dt);
        Assert.InRange(kickVibe, 1, 4);

        var afterKick = 0;
        for (var i = 0; i < 25; i++)
        {
            afterKick = StepVibe(envelope, silence, dt);
            Assert.InRange(afterKick, 0, 4);
        }
        Assert.Equal(0, afterKick);

        // 2. High-frequency burst
        WarmupSilence(10);
        var highVibe = StepVibe(envelope, highBurst, dt);
        Assert.InRange(highVibe, 1, 4);

        var afterHigh = 0;
        for (var i = 0; i < 25; i++)
        {
            afterHigh = StepVibe(envelope, silence, dt);
            Assert.InRange(afterHigh, 0, 4);
        }
        Assert.Equal(0, afterHigh);

        // 3. Sustained mid/voice tone (run well past beat/high hold windows)
        WarmupSilence(10);
        var sustainedVibe = 0;
        for (var i = 0; i < 25; i++)
        {
            sustainedVibe = StepVibe(envelope, sustainedVoice, dt);
            Assert.InRange(sustainedVibe, 0, 4);
        }
        Assert.InRange(sustainedVibe, 1, 4);

        var afterVoice = 0;
        for (var i = 0; i < 25; i++)
        {
            afterVoice = StepVibe(envelope, silence, dt);
            Assert.InRange(afterVoice, 0, 4);
        }
        Assert.Equal(0, afterVoice);

        // 4. Extreme amplitudes stay bounded and finite
        for (var i = 0; i < 5; i++)
        {
            var extremeVibe = StepVibe(envelope, extreme, dt, gain: 3f);
            Assert.InRange(extremeVibe, 0, 4);
        }
    }

    private static SoundEnvelope CreateConfiguredEnvelope()
    {
        var envelope = new SoundEnvelope();
        envelope.Configure(SampleRate);
        return envelope;
    }

    private static int StepVibe(SoundEnvelope envelope, float[] samples, float dt, float gain = 1f)
    {
        envelope.Analyze(samples, out var bass, out var mid, out var full,
            out var high, out var voiceLow, out var voiceHigh);
        AssertFinite(bass, mid, full, high, voiceLow, voiceHigh);
        return envelope.Vibe(bass, mid, full, high, voiceLow, voiceHigh, gain, dt);
    }

    private static void AssertFinite(params float[] values)
    {
        foreach (var value in values)
            Assert.True(float.IsFinite(value));
    }

    private static void AssertFiniteAndZero(params float[] values)
    {
        foreach (var value in values)
        {
            Assert.True(float.IsFinite(value));
            Assert.Equal(0f, value);
        }
    }

    private static float[] GenerateSine(int length, float frequencyHz, int sampleRate, float amplitude = 1f)
    {
        var samples = new float[length];
        var step = 2f * MathF.PI * frequencyHz / sampleRate;
        for (var i = 0; i < length; i++)
            samples[i] = amplitude * MathF.Sin(step * i);
        return samples;
    }
}
