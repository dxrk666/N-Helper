using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using NHelper.Localization;
using Xunit;

namespace NHelper.Tests;

public class LocalizationParityTests
{
    [Fact]
    public void RussianAndEnglishDictionaries_HaveExactKeyParityAndNonEmptyValues()
    {
        var ru = Loc.LoadMap(Loc.Russian);
        var en = Loc.LoadMap(Loc.English);

        Assert.NotEmpty(ru);
        Assert.NotEmpty(en);

        var missingInEn = ru.Keys.Except(en.Keys).OrderBy(k => k).ToList();
        var missingInRu = en.Keys.Except(ru.Keys).OrderBy(k => k).ToList();

        Assert.Empty(missingInEn);
        Assert.Empty(missingInRu);

        foreach (var kv in ru)
            Assert.False(string.IsNullOrWhiteSpace(kv.Value), $"Empty RU string for key '{kv.Key}'");

        foreach (var kv in en)
            Assert.False(string.IsNullOrWhiteSpace(kv.Value), $"Empty EN string for key '{kv.Key}'");
    }

    [Theory]
    [InlineData("NHelper.assets.pawnio.IntelMSR.bin")]
    [InlineData("NHelper.assets.pawnio.IntelMCHBAR.bin")]
    [InlineData("NHelper.assets.pawnio.AMDFamily17.bin")]
    [InlineData("NHelper.assets.pawnio.RyzenSMU.bin")]
    [InlineData("NHelper.Localization.Strings.ru.xml")]
    [InlineData("NHelper.Localization.Strings.en.xml")]
    public void RequiredEmbeddedResources_AreBundledInMainAssembly(string logicalName)
    {
        var names = typeof(Loc).Assembly.GetManifestResourceNames();
        Assert.Contains(logicalName, names);
    }

    [Theory]
    [InlineData("ru", "ru")]
    [InlineData("RU", "ru")]
    [InlineData("en", "en")]
    [InlineData("EN", "en")]
    [InlineData("fr", "en")] // universal release defaults unknown locales to English
    [InlineData(null, "en")]
    public void Normalize_ResolvesSupportedLanguageOrDefaultsToEnglish(string? input, string expected)
    {
        Assert.Equal(expected, Loc.Normalize(input));
    }

    [Theory]
    [InlineData("ru-RU", "ru")]
    [InlineData("ru-KZ", "ru")]
    [InlineData("ru-BY", "ru")]
    [InlineData("en-US", "en")]
    [InlineData("de-DE", "en")]
    [InlineData("ja-JP", "en")]
    public void DetectDefaultLanguage_MatchesOsCulture(string cultureName, string expected)
    {
        var culture = new System.Globalization.CultureInfo(cultureName);
        Assert.Equal(expected, Loc.DetectDefaultLanguage(culture));
    }

    [Fact]
    public void CaptureOverride_SwitchesLanguageWithoutMutatingRegistry()
    {
        var original = Loc.CurrentLanguage;
        try
        {
            Loc.SetCaptureOverride(Loc.English);
            Assert.Equal(Loc.English, Loc.CurrentLanguage);
            Assert.False(Loc.IsRussian);

            Loc.SetCaptureOverride(Loc.Russian);
            Assert.Equal(Loc.Russian, Loc.CurrentLanguage);
            Assert.True(Loc.IsRussian);
        }
        finally
        {
            Loc.SetCaptureOverride(null);
        }
        Assert.Equal(original, Loc.CurrentLanguage);
    }

    [Theory]
    [InlineData("NHelper.assets.pawnio.AMDFamily17.bin", "DAE74615761B78BDF064DFB3E136252DDCC6FC727D88F14738D0E5800D427A91")]
    [InlineData("NHelper.assets.pawnio.IntelMCHBAR.bin", "3F82B832D99B4AAC37D2A20FDB7C9BAA2A3BC0488612C9019C9484EB0E8A6EAE")]
    [InlineData("NHelper.assets.pawnio.IntelMSR.bin", "30A5A302283DE1E080DFEE99E686ECA91D7E53E911095CB91A320FB961F1CE12")]
    [InlineData("NHelper.assets.pawnio.RyzenSMU.bin", "301D9CA397108E09F31BFBD5AC4C9BB4F352A5DE68532C32DB3BA7DDCDE93450")]
    public void EmbeddedPawnIoModules_MatchPinnedSha256Hashes(string resourceName, string expectedSha256)
    {
        using var stream = typeof(NHelper.AppIdentity).Assembly.GetManifestResourceStream(resourceName);
        Assert.NotNull(stream);

        string actualSha256 = Convert.ToHexString(SHA256.HashData(stream));
        Assert.Equal(expectedSha256, actualSha256);

        string? repoRoot = FindRepoRoot(AppContext.BaseDirectory);
        if (repoRoot is not null)
        {
            string copyingPath = Path.Combine(repoRoot, "assets", "pawnio", "COPYING");
            Assert.True(File.Exists(copyingPath), $"Expected LGPL-2.1 license file at '{copyingPath}'.");
            Assert.Contains("GNU LESSER GENERAL PUBLIC LICENSE", File.ReadAllText(copyingPath));
        }
    }

    private static string? FindRepoRoot(string startDirectory)
    {
        for (DirectoryInfo? dir = new(startDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "NHelper.sln")))
                return dir.FullName;
        }
        return null;
    }
}
