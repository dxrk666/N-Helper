using System.Linq;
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
}
