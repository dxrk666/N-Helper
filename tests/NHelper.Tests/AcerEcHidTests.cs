using System;
using NHelper.Enums;
using NHelper.Managers;
using Xunit;

namespace NHelper.Tests;

public class AcerEcHidTests
{
    [Fact]
    public void BuildRequest_And_Decode_RespectsFeatureLengthAndVersionOffset()
    {
        // 1. Standard 65-byte mode-set packet format: ReportId 0xA0, header 0xA000 LE, CommandMode 0x0001 LE, FunctionSet 1, payload value
        var modeReq = AcerEcHid.BuildRequest(AcerEcHid.CommandMode, AcerEcHid.FunctionSet, new byte[] { 0x02 });
        Assert.Equal(AcerEcHid.MinimumReportLength, modeReq.Length);
        Assert.Equal(AcerEcHid.ReportId, modeReq[0]);
        Assert.Equal(0x00, modeReq[1]);
        Assert.Equal(0xA0, modeReq[2]);
        Assert.Equal(0x01, modeReq[3]);
        Assert.Equal(0x00, modeReq[4]);
        Assert.Equal(AcerEcHid.FunctionSet, modeReq[5]);
        Assert.Equal(0x02, modeReq[6]);

        // 2. Buffer length enforces Math.Max(featureLength, 65)
        var smallFeatureReq = AcerEcHid.BuildRequest(AcerEcHid.CommandMode, AcerEcHid.FunctionGet, Array.Empty<byte>(), reportLength: 32);
        Assert.Equal(65, smallFeatureReq.Length);

        var largePayload = new byte[70];
        largePayload[0] = 0x11;
        largePayload[69] = 0x7F;
        var largeFeatureReq = AcerEcHid.BuildRequest(AcerEcHid.CommandMode, AcerEcHid.FunctionSet, largePayload, reportLength: 96);
        Assert.Equal(96, largeFeatureReq.Length);
        Assert.Equal(0x11, largeFeatureReq[6]);
        Assert.Equal(0x7F, largeFeatureReq[75]); // offset 6 + 69 fits cleanly in 96-byte report

        // 3. Decode validates ReportId & minimum length, extracts Status/Command/Data across both 65B and 96B replies
        Assert.Null(AcerEcHid.Decode(new byte[5]));
        var wrongId = new byte[65];
        wrongId[0] = 0x01;
        Assert.Null(AcerEcHid.Decode(wrongId));

        var reply96 = new byte[96];
        reply96[0] = AcerEcHid.ReportId;
        reply96[1] = 0x00; // StatusDone 0xE000 LE
        reply96[2] = 0xE0;
        reply96[3] = 0x00; // CommandStatus 0x0000 LE
        reply96[4] = 0x00;
        reply96[5] = AcerEcHid.StatusAdapter; // data[4] = echoed type 3
        reply96[6] = 0x00;
        reply96[7] = 0x05; // data[6..7] = 0x0105 LE
        reply96[8] = 0x01;

        var decoded = AcerEcHid.Decode(reply96);
        Assert.NotNull(decoded);
        Assert.Equal(AcerEcHid.StatusDone, decoded!.Value.Status);
        Assert.Equal(AcerEcHid.CommandStatus, decoded.Value.Command);
        Assert.Equal(95, decoded.Value.Data.Length);

        // 4. DecodeStatusReply version offset: >= 0.6 verifies type echo at data[4] and reads data[6..7]; < 0.6 reads data[4..5]
        Assert.Equal((ushort)0x0105, AcerEcHid.DecodeStatusReply(decoded.Value.Data, AcerEcHid.StatusAdapter, "0.6"));
        Assert.Equal((ushort)0x0105, AcerEcHid.DecodeStatusReply(decoded.Value.Data, AcerEcHid.StatusAdapter, "1.0"));
        Assert.Null(AcerEcHid.DecodeStatusReply(decoded.Value.Data, AcerEcHid.StatusBatteryBoost, "0.6")); // type echo mismatch

        var pre06Reply = new byte[65];
        pre06Reply[0] = AcerEcHid.ReportId;
        pre06Reply[1] = 0x00;
        pre06Reply[2] = 0xE0;
        pre06Reply[3] = 0x00;
        pre06Reply[4] = 0x00;
        pre06Reply[5] = 0x34; // data[4..5] = 0x1234 LE (no type echo on pre-0.6)
        pre06Reply[6] = 0x12;

        var decodedPre06 = AcerEcHid.Decode(pre06Reply);
        Assert.NotNull(decodedPre06);
        Assert.Equal((ushort)0x1234, AcerEcHid.DecodeStatusReply(decodedPre06!.Value.Data, AcerEcHid.StatusBatteryBoost, "0.5"));
        Assert.Equal((ushort)0x1234, AcerEcHid.DecodeStatusReply(decodedPre06.Value.Data, AcerEcHid.StatusBatteryBoost, null));

        // 5. ModesFor(1..5) <-> ValueFor / ModeFromValue round-trip & boundary handling
        Assert.Equal(new[] { PowerProfile.Balanced }, AcerEcHid.ModesFor(1));
        Assert.Equal(new[] { PowerProfile.Balanced }, AcerEcHid.ModesFor(2));
        Assert.Equal(
            new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance },
            AcerEcHid.ModesFor(3));
        Assert.Equal(
            new[] { PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance, PowerProfile.Turbo },
            AcerEcHid.ModesFor(4));
        Assert.Equal(
            new[] { PowerProfile.Eco, PowerProfile.Quiet, PowerProfile.Balanced, PowerProfile.Performance, PowerProfile.Turbo },
            AcerEcHid.ModesFor(5));
        Assert.Empty(AcerEcHid.ModesFor(0));
        Assert.Empty(AcerEcHid.ModesFor(6));
        Assert.Empty(AcerEcHid.ModesFor(null));

        for (ushort cap = 1; cap <= 5; cap++)
        {
            var modes = AcerEcHid.ModesFor(cap);
            for (int i = 0; i < modes.Count; i++)
            {
                var expectedValue = (byte)(modes.Count - 1 - i);
                var actualValue = AcerEcHid.ValueFor(modes, modes[i]);
                Assert.Equal(expectedValue, actualValue);
                Assert.Equal(modes[i], AcerEcHid.ModeFromValue(modes, actualValue!.Value));
            }

            Assert.Null(AcerEcHid.ModeFromValue(modes, (byte)modes.Count));
        }

        // Eco is absent in 4-mode firmware -> ValueFor returns null
        Assert.Null(AcerEcHid.ValueFor(AcerEcHid.ModesFor(4), PowerProfile.Eco));
    }
}
