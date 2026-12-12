using NHelper.Managers;
using Xunit;

namespace NHelper.Tests;

public class AcerBiosParserTests
{
    [Fact]
    public void ParseSetting_ParsesChoiceAndSafeRiskCorrectly()
    {
        var s = AcerBiosManager.ParseSetting("AMD-SVM,Enabled [Enabled;Disabled]");
        Assert.NotNull(s);
        Assert.Equal("AMD-SVM", s!.Name);
        Assert.Equal(BiosSettingKind.Choice, s.Kind);
        Assert.Equal("Enabled", s.Current);
        Assert.Equal(new[] { "Enabled", "Disabled" }, s.Options);
        Assert.Equal(BiosRisk.Normal, s.Risk);
    }

    [Fact]
    public void ParseSetting_UnknownSettingDefaultsToDangerousRisk()
    {
        var s = AcerBiosManager.ParseSetting("SATA Mode,AHCI [AHCI;RST Premium]");
        Assert.NotNull(s);
        Assert.Equal(BiosRisk.Dangerous, s!.Risk);
    }

    [Fact]
    public void ParseSetting_RecognizesPasswordEntryWithoutOptions()
    {
        var s = AcerBiosManager.ParseSetting("Set Supervisor Password,Not Set");
        Assert.NotNull(s);
        Assert.Equal(BiosSettingKind.Password, s!.Kind);
        Assert.Equal(BiosRisk.Normal, s.Risk);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("MalformedLineWithoutComma")]
    [InlineData("EmptyOptions,Enabled []")]
    public void ParseSetting_RejectsMalformedEntries(string raw)
    {
        Assert.Null(AcerBiosManager.ParseSetting(raw));
    }

    [Theory]
    [InlineData("0x00 Success", BiosChangeResult.Done)]
    [InlineData("0x08 Restart Required", BiosChangeResult.RestartNeeded)]
    [InlineData("0x01 Unsupported", BiosChangeResult.Unsupported)]
    [InlineData("0x02 Invalid Password", BiosChangeResult.WrongPassword)]
    [InlineData("0x03 Invalid Parameter", BiosChangeResult.Rejected)]
    [InlineData("0x07 Too Many Attempts", BiosChangeResult.TooManyAttempts)]
    [InlineData("0xFF Unknown", BiosChangeResult.Failed)]
    [InlineData(null, BiosChangeResult.Failed)]
    public void ParseResultCode_MapsAcerHexCodesAccurately(string? raw, BiosChangeResult expected)
    {
        Assert.Equal(expected, AcerBiosManager.ParseResultCode(raw));
    }

    [Fact]
    public void IsPlainAscii_ValidatesBiosPayloadConstraints()
    {
        Assert.True(AcerBiosManager.IsPlainAscii("Enabled"));
        Assert.True(AcerBiosManager.IsPlainAscii("", allowEmpty: true));
        Assert.False(AcerBiosManager.IsPlainAscii("", allowEmpty: false));
        Assert.False(AcerBiosManager.IsPlainAscii("Кириллица"));
        Assert.False(AcerBiosManager.IsPlainAscii("Bad\nLine"));
        Assert.False(AcerBiosManager.IsPlainAscii(new string('A', AcerBiosManager.MaxPlainTextLength + 1)));
    }
}
