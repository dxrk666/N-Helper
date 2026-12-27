using System;
using System.Collections.Generic;
using NHelper.Managers;
using Xunit;

namespace NHelper.Tests;

public class AcerSmbiosTests
{
    private static byte[] BuildStructure(byte type, byte[] bodyAfterHeader, string[]? strings = null)
    {
        byte formattedLength = (byte)(4 + bodyAfterHeader.Length);
        var bytes = new List<byte> { type, formattedLength, 0x00, 0x00 };
        bytes.AddRange(bodyAfterHeader);

        if (strings is { Length: > 0 })
        {
            foreach (var s in strings)
            {
                foreach (var c in s)
                    bytes.Add((byte)c);
                bytes.Add(0x00);
            }
            bytes.Add(0x00);
        }
        else
        {
            bytes.Add(0x00);
            bytes.Add(0x00);
        }

        return bytes.ToArray();
    }

    private static byte[] Concat(params byte[][] chunks)
    {
        var total = new List<byte>();
        foreach (var c in chunks)
            total.AddRange(c);
        // End-of-table Type 0x7F
        total.AddRange(new byte[] { 0x7F, 0x04, 0x00, 0x00, 0x00, 0x00 });
        return total.ToArray();
    }

    [Fact]
    public void Parse_Type0xAB_WithEntry0x13_SetsLegacyRgbKeyboardTrue_AndPreserves0xAAAnd0xAC()
    {
        // Type 0xAA: 10-byte padding after 4-byte SMBIOS header -> 4-byte hotkey records at offset 14
        var aaBody = new byte[]
        {
            0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
            0x83, 0x02, 0x02, 0x00, // Touchpad hotkey 0x83
            0x84, 0x01, 0x08, 0x00  // Backlight hotkey 0x84
        };

        // Type 0xAB (171): 5-byte entries starting at offset 4; second entry has entry[0] == 0x13
        var abBody = new byte[]
        {
            0x01, 0x00, 0x00, 0x00, 0x00,
            0x13, 0x01, 0x00, 0x00, 0x00,
            0x20, 0x00, 0x00, 0x00, 0x00
        };

        // Type 0xAC (172): major=2, minor=0x53 (2.83), KeyboardType=4, KeyboardColor=2, OperatingModes=0
        var acBody = new byte[]
        {
            0x02, 0x53,
            (byte)AcerGamingRecord.KeyboardType, 0x04, 0x00,
            (byte)AcerGamingRecord.KeyboardColor, 0x02, 0x00,
            (byte)AcerGamingRecord.OperatingModes, 0x00, 0x00
        };

        var raw = Concat(
            BuildStructure(0xAA, aaBody),
            BuildStructure(0xAB, abBody, new[] { "AcerOEM" }),
            BuildStructure(0xAC, acBody));

        var parsed = AcerSmbios.Parse(raw);

        Assert.True(parsed.LegacyRgbKeyboard);
        Assert.Equal((byte)2, parsed.GamingVersionMajor);
        Assert.Equal((byte)0x53, parsed.GamingVersionMinor);
        Assert.Equal(2.83, parsed.GamingVersion!.Value, precision: 2);
        Assert.True(parsed.IsLegacyGamingVersion);
        Assert.False(parsed.IsGamingVersionAtLeast(2, 0x56));
        Assert.False(parsed.OperatingModesListed);
        Assert.Equal((ushort)4, parsed.KeyboardType);
        Assert.Equal((ushort)2, parsed.KeyboardColor);
        Assert.Equal((byte)0x84, parsed.BacklightHotkey);
        Assert.Equal((byte)0x83, parsed.TouchpadHotkey);
    }

    [Fact]
    public void Parse_Type0xAB_WithoutEntry0x13_OrAbsent_LeavesLegacyRgbKeyboardFalse()
    {
        // Entry with 0x13 only in non-zero byte offset (must NOT trigger; only entry[0] == 0x13 matches)
        var abWithout13 = new byte[]
        {
            0x01, 0x13, 0x13, 0x13, 0x13,
            0x14, 0x13, 0x00, 0x00, 0x00
        };

        var acModern = new byte[]
        {
            0x02, 0x56, // 2.86
            (byte)AcerGamingRecord.KeyboardColor, 0x01, 0x00,
            (byte)AcerGamingRecord.OperatingModes, 0x01, 0x00
        };

        var parsedWithOtherEntries = AcerSmbios.Parse(Concat(
            BuildStructure(0xAB, abWithout13),
            BuildStructure(0xAC, acModern)));

        Assert.False(parsedWithOtherEntries.LegacyRgbKeyboard);
        Assert.True(parsedWithOtherEntries.IsGamingVersionAtLeast(2, 0x56));
        Assert.False(parsedWithOtherEntries.IsLegacyGamingVersion);
        Assert.True(parsedWithOtherEntries.OperatingModesListed);
        Assert.Equal((ushort)1, parsedWithOtherEntries.KeyboardColor);

        // No 0xAB table at all
        var parsedNoAb = AcerSmbios.Parse(Concat(BuildStructure(0xAC, acModern)));
        Assert.False(parsedNoAb.LegacyRgbKeyboard);

        // Truncated 0xAB (< 5 bytes after 4-byte header)
        var parsedTruncated = AcerSmbios.Parse(Concat(BuildStructure(0xAB, new byte[] { 0x13, 0x00, 0x00 })));
        Assert.False(parsedTruncated.LegacyRgbKeyboard);
    }
}
