using System.Drawing;
using NHelper.Engine;
using NHelper.Enums;
using NHelper.Helpers;
using NHelper.Managers;
using NHelper.Ui;
using Xunit;

namespace NHelper.Tests;

public class UniversalReleaseTests
{
    [Fact]
    public void AppIdentityAndVersion_AreUniversalWithoutAnv16Suffix()
    {
        Assert.Equal("N-Helper", AppIdentity.ProductName);
        Assert.Equal("dxrk666", AppIdentity.GitHubOwner);
        Assert.Equal("N-Helper", AppIdentity.GitHubRepo);
        Assert.DoesNotContain("anv16", AppVersion.Display, System.StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("anv16", UpdateManager.CurrentVersion, System.StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("anv16", AppIdentity.EditionTag, System.StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("1.0.0", "1.0.1", -1)]
    [InlineData("1.0.0", "1.1.0", -1)]
    [InlineData("1.0.0", "2.0.0", -1)]
    [InlineData("v1.0.0", "1.0.0", 0)]
    [InlineData("1.0.0+abc123", "v1.0.0", 0)]
    [InlineData("1.0.0-rc1", "1.0.0", -1)]
    [InlineData("1.0.0", "1.0.0-beta.2", 1)]
    [InlineData("1.2.3", "1.2.2", 1)]
    public void UpdateManager_CompareSemVer_OrdersVersionsAccurately(string left, string right, int expectedSign)
    {
        int cmp = UpdateManager.CompareSemVer(left, right);
        Assert.Equal(expectedSign, System.Math.Sign(cmp));
    }

    [Fact]
    public void UpdateManager_TryParseReleaseJson_ExtractsTagAndValidatesUrl()
    {
        const string payload = """
            {
              "tag_name": "v1.2.0",
              "html_url": "https://github.com/dxrk666/N-Helper/releases/tag/v1.2.0"
            }
            """;

        Assert.True(UpdateManager.TryParseReleaseJson(payload, out var tag, out var url));
        Assert.Equal("v1.2.0", tag);
        Assert.Equal("https://github.com/dxrk666/N-Helper/releases/tag/v1.2.0", url);
        Assert.True(UpdateManager.IsSafeGitHubReleaseUrl(url));
        Assert.False(UpdateManager.IsSafeGitHubReleaseUrl("http://github.com/dxrk666/N-Helper"));
        Assert.False(UpdateManager.IsSafeGitHubReleaseUrl("https://evil.example.com/N-Helper"));
        Assert.False(UpdateManager.IsSafeGitHubReleaseUrl("javascript:alert(1)"));
    }

    [Theory]
    [InlineData("AMD Ryzen 7 8845HS w/ Radeon 780M Graphics", "Ryzen 7 8845HS")]
    [InlineData("13th Gen Intel(R) Core(TM) i7-13700H", "Core i7-13700H")]
    [InlineData("Intel(R) Core(TM) Ultra 7 155H", "Core Ultra 7 155H")]
    [InlineData("AMD Ryzen AI 9 HX 370 w/ Radeon 890M", "Ryzen AI 9 HX 370")]
    [InlineData("Intel(R) Core(TM) i5-12500H CPU @ 2.50GHz", "Core i5-12500H")]
    [InlineData("", "CPU")]
    public void SystemInfoManager_ShortenCpuName_NormalizesVendorStrings(string raw, string expected)
    {
        Assert.Equal(expected, SystemInfoManager.ShortenCpuName(raw));
    }

    [Theory]
    [InlineData("NVIDIA GeForce RTX 4050 Laptop GPU", "RTX 4050")]
    [InlineData("NVIDIA GeForce GTX 1650", "GTX 1650")]
    [InlineData("AMD Radeon(TM) 780M Graphics", "Radeon 780M")]
    [InlineData("Intel(R) Iris(R) Xe Graphics", "Iris Xe")]
    [InlineData("Intel(R) UHD Graphics", "Intel UHD")]
    [InlineData(null, "GPU")]
    public void SystemInfoManager_ShortenGpuName_NormalizesVendorStrings(string? raw, string expected)
    {
        Assert.Equal(expected, SystemInfoManager.ShortenGpuName(raw));
    }

    [Theory]
    [InlineData("NitroOrange", AccentPreset.NitroOrange)]
    [InlineData("red", AccentPreset.NitroRed)]
    [InlineData("NitroRed", AccentPreset.NitroRed)]
    [InlineData("PredatorBlue", AccentPreset.PredatorBlue)]
    [InlineData("blue", AccentPreset.PredatorBlue)]
    [InlineData("Emerald", AccentPreset.Emerald)]
    [InlineData("unknown", AccentPreset.NitroOrange)]
    public void NTheme_ParseAccentPreset_MapsAllAliases(string raw, AccentPreset expected)
    {
        Assert.Equal(expected, NTheme.ParseAccentPreset(raw));
    }

    [Fact]
    public void NTheme_AllAccentPresets_ProduceDistinctDarkAndLightPalettes()
    {
        var darkAccents = new System.Collections.Generic.HashSet<Color>();
        foreach (AccentPreset preset in System.Enum.GetValues<AccentPreset>())
        {
            var dark = NTheme.GetPalette(isDark: true, preset);
            var light = NTheme.GetPalette(isDark: false, preset);
            Assert.True(dark.IsDark);
            Assert.False(light.IsDark);
            Assert.NotEqual(dark.Surface, dark.Accent);
            Assert.NotEqual(light.Surface, light.Accent);
            Assert.True(darkAccents.Add(dark.Accent), $"Duplicate dark accent for {preset}");
        }
    }

    [Fact]
    public void NTheme_AccentCaptureOverride_IsIsolatedInMemory()
    {
        var original = NTheme.Accent;
        try
        {
            NTheme.SetAccentCaptureOverride(AccentPreset.PredatorBlue);
            Assert.Equal(AccentPreset.PredatorBlue, NTheme.Accent);
            Assert.Equal(NTheme.PredatorBlueAccent, NTheme.BrandAccent);
        }
        finally
        {
            NTheme.SetAccentCaptureOverride(null);
        }
        Assert.Equal(original, NTheme.Accent);
    }

    [Fact]
    public void CpuPowerCap_ShouldWrite_ProtectsAgainstFirmwareDips()
    {
        var cap = new CpuPowerCap.Limits(30, 60);
        var dippedAsk = new CpuPowerCap.Limits(25, 45);
        var dippedDesired = new CpuPowerCap.Limits(25, 45);

        // Do not overwrite a user's 30/60W cap just because firmware temporarily dipped to 25/45W
        Assert.False(CpuPowerCap.ShouldWrite(cap, dippedAsk, dippedDesired, modeChanged: false));

        // Explicit mode change always writes
        Assert.True(CpuPowerCap.ShouldWrite(cap, dippedAsk, dippedDesired, modeChanged: true));

        // Raising the cap always writes
        Assert.True(CpuPowerCap.ShouldWrite(cap, dippedAsk, new CpuPowerCap.Limits(35, 65), modeChanged: false));

        // If firmware reset the register to its own live ask, re-apply cap
        Assert.True(CpuPowerCap.ShouldWrite(dippedAsk, dippedAsk, new CpuPowerCap.Limits(20, 40), modeChanged: false));
    }

    [Fact]
    public void PreviewProfiles_RepresentDistinctUniversalHardwareFamilies()
    {
        using var amd = new NHelperEngine(previewMode: true, PreviewHardwareProfile.AmdNitroOrange);
        Assert.True(amd.IsAmdCpu);
        Assert.False(amd.IsIntelCpu);
        Assert.True(amd.HasNvidiaGpu);
        Assert.False(amd.IsRgbKeyboard);

        using var intelRgb = new NHelperEngine(previewMode: true, PreviewHardwareProfile.IntelNitroRgbRed);
        Assert.True(intelRgb.IsIntelCpu);
        Assert.True(intelRgb.IsRgbKeyboard);
        Assert.True(intelRgb.CoolBoostSupported);
        Assert.Contains(144, intelRgb.SupportedRefreshRates);

        using var predator = new NHelperEngine(previewMode: true, PreviewHardwareProfile.PredatorBlue);
        Assert.True(predator.IsPredator);
        Assert.True(predator.IsAdvancedOptimus);
        Assert.False(predator.GpuMuxSupported);
        Assert.Contains(240, predator.SupportedRefreshRates);

        using var igpu = new NHelperEngine(previewMode: true, PreviewHardwareProfile.IgpuOnly);
        Assert.False(igpu.HasNvidiaGpu);
        Assert.False(igpu.GpuMuxSupported);
        Assert.False(igpu.DtsAvailable);
        Assert.Equal(new[] { 0, 50, 100 }, igpu.KeyboardBrightnessSteps);
    }
}
