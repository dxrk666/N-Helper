using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using NHelper.Diagnostics;
using Xunit;

namespace NHelper.Tests;

public class DiagnosticsPrivacyTests
{
    private static DiagnosticsRedactor.RedactionContext CreateTestContext() => new(
        UserProfile: @"C:\Users\Alice Smith",
        UserName: "Alice Smith",
        MachineName: "NITRO-WORKSTATION",
        UserDomainName: "CORP",
        DnsHostName: "nitro-workstation.corp.local");

    private sealed record SampleDevicePoco(
        string Model,
        string SerialNumber,
        string Notes,
        string BiosPassword);

    [Fact]
    public void Redact_CoversPathsDomainsHeadersNetworkAndLabeledSecrets()
    {
        var ctx = CreateTestContext();

        var input = string.Join("\n", new[]
        {
            @"Single path: C:\Users\Alice Smith\AppData\Local\NHelper\settings.json",
            @"Json path: ""C:\\Users\\Alice Smith\\AppData\\Local\\NHelper\\settings.json""",
            @"Forward path: C:/Users/Alice Smith/AppData/Local/NHelper/settings.json",
            @"Other user subfolder: D:\Users\Bob Jones\file.txt",
            @"Other user json: ""D:\\Users\\Bob Jones\\file.txt""",
            @"Other user forward: D:/Users/Bob Jones/file.txt",
            @"Other user trailing: D:\Users\BobJones",
            @"Domain user single: CORP\Alice Smith",
            @"Domain user double: CORP\\Alice Smith",
            @"Other domain single: OTHERDOM\Alice Smith",
            @"Other domain double: OTHERDOM\\Alice Smith",
            @"Dns host: nitro-workstation.corp.local",
            @"Bare host: NITRO-WORKSTATION and host_NITRO-WORKSTATION and ""NITRO-WORKSTATION""",
            @"Bare user: Alice Smith and user_Alice Smith",
            "HostName:                             NITRO-WORKSTATION",
            @"Author:                               CORP\Alice Smith",
            @"Run As User:                          CORP\Alice Smith",
            "Имя узла:                             NITRO-WORKSTATION",
            @"Автор:                                CORP\Alice Smith",
            @"Запуск от имени:                      CORP\Alice Smith",
            "Empty header: ",
            "HostName: ",
            "HostName: <redacted>",
            "IPv4: 192.168.42.99",
            "IPv6 full: 2001:0db8:85a3:0000:0000:8a2e:0370:7334",
            "IPv6 multi1: fe80::1a2b:3c4d:5e6f:7890",
            "IPv6 multi2: 2001:db8::8a2e:370:7334",
            "IPv6 loopback: ::1",
            "IPv6 zone: fe80::1%12",
            "IPv6 mapped: ::ffff:192.0.2.128",
            "MAC colon: AA:BB:CC:DD:EE:FF",
            "MAC dash: 11-22-33-44-55-66",
            "SID: S-1-5-21-1234567890-987654321-1122334455-1001",
            "Email: alice.smith@corp.example.com",
            @"Volume single: \\?\Volume{11111111-2222-3333-4444-555555555555}\",
            @"Volume json: \\\\?\\Volume{aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee}\\",
            "GPU UUID: GPU-11111111-2222-3333-4444-555555555555",
            "Text SerialNumber: SN-TEXT-98765, Model: Nitro ANV16-41",
            "Text BiosPassword=TopSecretBios!; Safe=ok",
            "Text MachineGuid=77777777-8888-9999-aaaa-bbbbbbbbbbbb",
            @"""DiskSerial"": ""DISK-SER-001""",
            @"""SupervisorPassword"": ""SupPass99!""",
            @"""ApiKey"": ""key-secret-123""",
            @"""AccessToken"": ""tok-secret-456"""
        });

        var redacted = DiagnosticsRedactor.Redact(input, ctx);

        // No raw sensitive tokens survive
        Assert.DoesNotContain("Alice Smith", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Bob Jones", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("BobJones", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("NITRO-WORKSTATION", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("nitro-workstation.corp.local", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("CORP\\", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("OTHERDOM\\", redacted, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("192.168.42.99", redacted);
        Assert.DoesNotContain("2001:0db8", redacted);
        Assert.DoesNotContain("fe80::", redacted);
        Assert.DoesNotContain("1a2b:3c4d:5e6f:7890", redacted);
        Assert.DoesNotContain("8a2e:370:7334", redacted);
        Assert.DoesNotContain("::1", redacted);
        Assert.DoesNotContain("%12", redacted);
        Assert.DoesNotContain("::ffff:", redacted);
        Assert.DoesNotContain("192.0.2.128", redacted);
        Assert.DoesNotContain("AA:BB:CC:DD:EE:FF", redacted);
        Assert.DoesNotContain("11-22-33-44-55-66", redacted);
        Assert.DoesNotContain("S-1-5-21-", redacted);
        Assert.DoesNotContain("alice.smith@corp.example.com", redacted);
        Assert.DoesNotContain("11111111-2222-3333-4444-555555555555", redacted);
        Assert.DoesNotContain("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", redacted);
        Assert.DoesNotContain("SN-TEXT-98765", redacted);
        Assert.DoesNotContain("TopSecretBios!", redacted);
        Assert.DoesNotContain("77777777-8888-9999-aaaa-bbbbbbbbbbbb", redacted);
        Assert.DoesNotContain("DISK-SER-001", redacted);
        Assert.DoesNotContain("SupPass99!", redacted);
        Assert.DoesNotContain("key-secret-123", redacted);
        Assert.DoesNotContain("tok-secret-456", redacted);

        // Expected placeholders
        Assert.Contains(@"%USERPROFILE%\AppData\Local\NHelper\settings.json", redacted);
        Assert.Contains(@"%USERPROFILE%\\AppData\\Local\\NHelper\\settings.json", redacted);
        Assert.Contains("%USERPROFILE%/AppData/Local/NHelper/settings.json", redacted);
        Assert.Contains(@"%USERPROFILE%\file.txt", redacted);
        Assert.Contains(@"%USERPROFILE%\\file.txt", redacted);
        Assert.Contains("%USERPROFILE%/file.txt", redacted);
        Assert.Contains(@"<domain>\<user>", redacted);
        Assert.Contains("host_<host>", redacted);
        Assert.Contains("user_<user>", redacted);
        Assert.Contains(@"\\?\Volume{<redacted>}\", redacted);
        Assert.Contains(@"\\\\?\\Volume{<redacted>}\", redacted);
        Assert.Contains("GPU-<redacted>", redacted);
        Assert.Contains("IPv6 mapped: <ipv6>", redacted);
        Assert.Contains("IPv6 multi1: <ipv6>", redacted);
        Assert.Contains("IPv6 multi2: <ipv6>", redacted);
        Assert.Contains("IPv6 zone: <ipv6>", redacted);
        Assert.Contains("Model: Nitro ANV16-41", redacted);
        Assert.Contains("Safe=ok", redacted);
    }

    [Fact]
    public void Redact_RespectsAlphanumericBoundariesAndPreservesSafeDiagnosticData()
    {
        var shortHexCtx = new DiagnosticsRedactor.RedactionContext(
            UserProfile: @"C:\Users\D666",
            UserName: "D666",
            MachineName: "MYPC",
            UserDomainName: "MYPC");

        var singleCharCtx = new DiagnosticsRedactor.RedactionContext(
            UserProfile: @"C:\Users\X",
            UserName: "X",
            MachineName: "A1",
            UserDomainName: "A1");

        var sample = string.Join("\n", new[]
        {
            "2026-12-14 17:36:40.123 [INFO] Duration 00:00:05",
            "Model: Nitro ANV16-41",
            "activeSchemeGuid: 381b4222-f694-41f0-9685-ff5bb260df2e",
            "ClassGuid: {4d36e968-e325-11ce-bfc1-08002be10318}",
            @"""Password on Boot"": ""Disabled""",
            "Password on Boot: Disabled",
            "user_D666 host_MYPC D666@example.com 0xD666FF",
        });

        var redacted = DiagnosticsRedactor.Redact(sample, shortHexCtx);
        Assert.Contains("2026-12-14 17:36:40.123", redacted);
        Assert.Contains("00:00:05", redacted);
        Assert.Contains("Nitro ANV16-41", redacted);
        Assert.Contains("activeSchemeGuid: 381b4222-f694-41f0-9685-ff5bb260df2e", redacted);
        Assert.Contains("ClassGuid: {4d36e968-e325-11ce-bfc1-08002be10318}", redacted);
        Assert.Contains(@"""Password on Boot"": ""Disabled""", redacted);
        Assert.Contains("Password on Boot: Disabled", redacted);
        Assert.Contains("user_<user>", redacted);
        Assert.Contains("host_<host>", redacted);
        Assert.Contains("<email>", redacted);
        Assert.Contains("0xD666FF", redacted);
        Assert.DoesNotContain("D666@example.com", redacted);

        var singleCharRedacted = DiagnosticsRedactor.Redact("User X on A1 with 0xA1B2 and X_1", singleCharCtx);
        Assert.Contains("User <user> on <host> with 0xA1B2 and X_1", singleCharRedacted);
    }

    [Fact]
    public void RedactObject_HandlesAnonymousTypesPocosJsonNodesElementsReadOnlyDictsAndKeyPaths()
    {
        var ctx = CreateTestContext();

        var jsonNode = JsonNode.Parse("""
        {
          "BiosPassword": "node-password",
          "Password on Boot": "Disabled",
          "ClassGuid": "{4d36e968-e325-11ce-bfc1-08002be10318}",
          "activeSchemeGuid": "381b4222-f694-41f0-9685-ff5bb260df2e",
          "BiosVersion": "V1.18",
          "BiosReleaseDate": "2026-01-10",
          "Model": "Nitro ANV16-41",
          "Path": "C:\\Users\\Alice Smith\\Docs\\probe.txt",
          "Items": ["NITRO-WORKSTATION", "10.20.30.40"]
        }
        """)!;

        using var jsonDoc = JsonDocument.Parse("""
        {
          "MacAddress": "AA:BB:CC:DD:EE:FF",
          "IpAddress": "10.0.0.5",
          "HostName": "NITRO-WORKSTATION",
          "UserName": "Alice Smith",
          "UserDomain": "CORP",
          "UserProfile": "C:\\Users\\Alice Smith",
          "Run As User": "CORP\\Alice Smith",
          "SafeNote": "Owner Alice Smith"
        }
        """);

        IReadOnlyDictionary<string, string> roStringDict = new ReadOnlyDictionary<string, string>(
            new Dictionary<string, string>
            {
                ["ChassisSerial"] = "CHASSIS-111",
                ["UserName"] = "Alice Smith",
                [@"C:\Users\Alice Smith\key.log"] = "Value on NITRO-WORKSTATION"
            });

        var input = new Dictionary<string, object?>
        {
            ["Scenes"] = new[]
            {
                new
                {
                    Name = @"Gaming for Alice Smith on NITRO-WORKSTATION",
                    SerialNumber = "ANON-SERIAL-1",
                    Model = "Nitro ANV16-41"
                }
            },
            ["Poco"] = new SampleDevicePoco(
                Model: "Nitro ANV16-41",
                SerialNumber: "POCO-SERIAL-2",
                Notes: @"Saved to C:\Users\Alice Smith\poco.txt",
                BiosPassword: "poco-secret-password"),
            ["Node"] = jsonNode,
            ["Element"] = jsonDoc.RootElement.Clone(),
            ["ReadOnly"] = roStringDict
        };

        var redacted = Assert.IsAssignableFrom<Dictionary<string, object?>>(
            DiagnosticsRedactor.RedactObject(input, ctx));

        var serialized = JsonSerializer.Serialize(redacted);
        Assert.DoesNotContain("Alice Smith", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("NITRO-WORKSTATION", serialized, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("ANON-SERIAL-1", serialized);
        Assert.DoesNotContain("POCO-SERIAL-2", serialized);
        Assert.DoesNotContain("poco-secret-password", serialized);
        Assert.DoesNotContain("node-password", serialized);
        Assert.DoesNotContain("CHASSIS-111", serialized);
        Assert.DoesNotContain("AA:BB:CC:DD:EE:FF", serialized);
        Assert.DoesNotContain("10.20.30.40", serialized);
        Assert.DoesNotContain("10.0.0.5", serialized);

        // Safe fields stay intact
        var nodeDict = Assert.IsAssignableFrom<Dictionary<string, object?>>(redacted["Node"]);
        Assert.Equal("Disabled", nodeDict["Password on Boot"]);
        Assert.Equal("{4d36e968-e325-11ce-bfc1-08002be10318}", nodeDict["ClassGuid"]);
        Assert.Equal("381b4222-f694-41f0-9685-ff5bb260df2e", nodeDict["activeSchemeGuid"]);
        Assert.Equal("V1.18", nodeDict["BiosVersion"]);
        Assert.Equal("2026-01-10", nodeDict["BiosReleaseDate"]);
        Assert.Equal("Nitro ANV16-41", nodeDict["Model"]);

        // Path-containing key was redacted
        var roDict = Assert.IsAssignableFrom<Dictionary<string, object?>>(redacted["ReadOnly"]);
        Assert.True(roDict.ContainsKey(@"%USERPROFILE%\key.log"));
    }

    [Fact]
    public void RedactJsonText_RedactsValidJsonAndFallsBackOnInvalidJson()
    {
        var ctx = CreateTestContext();

        var validJson = """
        {
          "machine": {
            "HostName": "NITRO-WORKSTATION",
            "UserName": "Alice Smith",
            "SerialNumber": "EC-SER-999",
            "Model": "Nitro ANV16-41"
          },
          "probePath": "C:\\Users\\Alice Smith\\ec-probe.json"
        }
        """;

        var redactedJson = DiagnosticsRedactor.RedactJsonText(validJson, ctx);
        Assert.DoesNotContain("NITRO-WORKSTATION", redactedJson);
        Assert.DoesNotContain("Alice Smith", redactedJson);
        Assert.DoesNotContain("EC-SER-999", redactedJson);
        Assert.Contains("Nitro ANV16-41", redactedJson);
        using var parsed = JsonDocument.Parse(redactedJson);
        Assert.Equal("<redacted>", parsed.RootElement.GetProperty("machine").GetProperty("SerialNumber").GetString());

        var invalidJson = @"{ broken json Password=plain-secret; C:\Users\Alice Smith\x.txt";
        var redactedFallback = DiagnosticsRedactor.RedactJsonText(invalidJson, ctx);
        Assert.DoesNotContain("plain-secret", redactedFallback);
        Assert.DoesNotContain("Alice Smith", redactedFallback);
        Assert.Contains("%USERPROFILE%", redactedFallback);
    }

    [Fact]
    public void ExportBundleFromInputs_RedactsEveryZipEntryEndToEndWithZeroCanaryLeaks()
    {
        var ctx = CreateTestContext();
        var tempOutputDir = Path.Combine(Path.GetTempPath(), $"nhelper-diag-test-{Guid.NewGuid():N}");

        var canaries = new[]
        {
            "Alice Smith",
            "NITRO-WORKSTATION",
            "nitro-workstation.corp.local",
            @"CORP\Alice Smith",
            "SN-SYSTEM-CANARY-01",
            "BB-SERIAL-CANARY-02",
            "BIOS-SERIAL-CANARY-03",
            "CHASSIS-CANARY-04",
            "DISK-SERIAL-CANARY-05",
            "12345678-1234-1234-1234-1234567890AB",
            "GPU-AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE",
            "99999999-8888-7777-6666-555555555555",
            "87654321-4321-4321-4321-BA0987654321",
            "AA:BB:CC:DD:EE:FF",
            "11-22-33-44-55-66",
            "192.168.77.88",
            "fe80::1a2b:3c4d:5e6f:7890",
            "2001:db8::8a2e:370:7334",
            "::ffff:192.0.2.128",
            "alice.canary@corp.example.com",
            "S-1-5-21-1111111111-2222222222-3333333333-1001",
            "BiosSecretCanary!99",
            "SupervisorSecretCanary!88",
            "ApiKeyCanary!77",
            "AccessTokenCanary!66"
        };

        try
        {
            var sections = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["system"] = new Dictionary<string, object?>
                {
                    ["process"] = new Dictionary<string, object?>
                    {
                        ["role"] = "UI",
                        ["processId"] = 4242,
                        ["elevated"] = false,
                        ["runtime"] = ".NET 10.0",
                        ["osDescription"] = "Windows 11",
                        ["executablePath"] = @"C:\Users\Alice Smith\AppData\Local\NHelper\NHelper.exe"
                    },
                    ["os"] = new Dictionary<string, object?>
                    {
                        ["Caption"] = "Microsoft Windows 11 Home",
                        ["Version"] = "10.0.26100",
                        ["BuildNumber"] = "26100",
                        ["OSArchitecture"] = "64-bit",
                        ["SerialNumber"] = "SN-SYSTEM-CANARY-01"
                    },
                    ["computer"] = new Dictionary<string, object?>
                    {
                        ["Manufacturer"] = "Acer",
                        ["Model"] = "Nitro ANV16-41",
                        ["SystemType"] = "x64-based PC",
                        ["TotalPhysicalMemory"] = "34359738368",
                        ["HostName"] = "NITRO-WORKSTATION"
                    },
                    ["bios"] = new Dictionary<string, object?>
                    {
                        ["SMBIOSBIOSVersion"] = "V1.18",
                        ["ReleaseDate"] = "20260110000000.000000+000",
                        ["BIOSSerialNumber"] = "BIOS-SERIAL-CANARY-03"
                    },
                    ["baseboard"] = new Dictionary<string, object?>
                    {
                        ["BaseBoardSerial"] = "BB-SERIAL-CANARY-02",
                        ["ChassisSerial"] = "CHASSIS-CANARY-04"
                    },
                    ["cpus"] = new List<Dictionary<string, object?>>
                    {
                        new()
                        {
                            ["Name"] = "AMD Ryzen 7 8845HS",
                            ["NumberOfCores"] = 8,
                            ["NumberOfLogicalProcessors"] = 16
                        }
                    },
                    ["gpus"] = new List<Dictionary<string, object?>>
                    {
                        new()
                        {
                            ["Name"] = "NVIDIA GeForce RTX 4060 Laptop GPU",
                            ["DriverVersion"] = "566.36",
                            ["DriverDate"] = "20260115000000.000000+000"
                        }
                    },
                    ["batteryPower"] = new Dictionary<string, object?>
                    {
                        ["powerOnline"] = true,
                        ["chargeRateMw"] = 0,
                        ["dischargeRateMw"] = 0
                    },
                    ["SystemUuid"] = "12345678-1234-1234-1234-1234567890AB",
                    ["MachineGuid"] = "99999999-8888-7777-6666-555555555555"
                },
                ["settings"] = new Dictionary<string, object?>
                {
                    ["ManageCpuPower"] = true,
                    ["LastPowerMode"] = "Balanced",
                    ["Password on Boot"] = "Disabled",
                    ["CustomProfilePath"] = @"C:\Users\Alice Smith\Profiles\custom.json",
                    ["SupervisorPassword"] = "SupervisorSecretCanary!88"
                },
                ["scenes"] = new Dictionary<string, object?>
                {
                    ["activeScene"] = "scene-1",
                    ["count"] = 1,
                    ["scenes"] = new[]
                    {
                        new
                        {
                            Name = @"Alice Smith on NITRO-WORKSTATION",
                            Audio = @"C:\Users\Alice Smith\audio.cfg",
                            ApiKey = "ApiKeyCanary!77"
                        }
                    }
                },
                ["acer"] = new Dictionary<string, object?>
                {
                    ["hardwareSupported"] = true,
                    ["turboSupported"] = true,
                    ["gamingClassAvailable"] = true,
                    ["batteryClassAvailable"] = true,
                    ["notes"] = @"Owner CORP\Alice Smith at fe80::1a2b:3c4d:5e6f:7890"
                },
                ["startup"] = new Dictionary<string, object?>
                {
                    ["taskExists"] = true,
                    ["exitCode"] = 0,
                    ["query"] = string.Join("\r\n", new[]
                    {
                        "HostName:                             NITRO-WORKSTATION",
                        "TaskName:                             \\N-Helper",
                        @"Author:                               CORP\Alice Smith",
                        @"Run As User:                          CORP\Alice Smith",
                        @"Task To Run:                          C:\Users\Alice Smith\AppData\Local\NHelper\NHelper.exe"
                    })
                },
                ["gpu"] = new Dictionary<string, object?>
                {
                    ["offsets"] = new Dictionary<string, object?>
                    {
                        ["coreOffsetMhz"] = 100,
                        ["memoryOffsetMhz"] = 200,
                        ["gpuUuid"] = "GPU-AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE",
                        ["error"] = @"NvAPI error at C:\Users\Alice Smith\gpu.log for 2001:db8::8a2e:370:7334"
                    },
                    ["nvml"] = new Dictionary<string, object?>
                    {
                        ["name"] = "NVIDIA GeForce RTX 4060 Laptop GPU",
                        ["architecture"] = "Ada",
                        ["pState"] = 0,
                        ["coreTemperatureC"] = 45,
                        ["currentCoreClockMhz"] = 2100,
                        ["currentMemoryClockMhz"] = 8000,
                        ["powerDrawW"] = 35
                    }
                }
            };

            var eventLogs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            {
                ["System"] = string.Join("\n", new[]
                {
                    @"Event[0]: User CORP\Alice Smith on nitro-workstation.corp.local",
                    @"Volume: \\?\Volume{87654321-4321-4321-4321-BA0987654321}\",
                    "Client IP 192.168.77.88 and ::ffff:192.0.2.128 and MAC AA:BB:CC:DD:EE:FF",
                    "SID S-1-5-21-1111111111-2222222222-3333333333-1001"
                })
            };

            var logFiles = new List<(string FileName, string Content)>
            {
                ("nhelper.log", string.Join("\n", new[]
                {
                    @"2026-12-14 17:36:40.123 [INFO] Started at C:\Users\Alice Smith\NHelper.exe on NITRO-WORKSTATION",
                    @"2026-12-14 17:36:41.000 [WARN] DiskSerial=DISK-SERIAL-CANARY-05 BiosPassword=BiosSecretCanary!99",
                    "2026-12-14 17:36:42.000 [INFO] Contact alice.canary@corp.example.com MAC 11-22-33-44-55-66"
                }))
            };

            var ecProbeFiles = new List<(string FileName, string Content)>
            {
                ("ec-probe-test.json", """
                {
                  "machine": {
                    "HostName": "NITRO-WORKSTATION",
                    "UserName": "Alice Smith",
                    "SerialNumber": "SN-SYSTEM-CANARY-01",
                    "AccessToken": "AccessTokenCanary!66"
                  },
                  "path": "C:\\Users\\Alice Smith\\ec.json",
                  "volume": "\\\\?\\Volume{87654321-4321-4321-4321-BA0987654321}\\"
                }
                """),
                ("ec-probe-test.txt", string.Join("\n", new[]
                {
                    @"EC Probe on NITRO-WORKSTATION by CORP\Alice Smith",
                    @"Path: C:/Users/Alice Smith/ec-probe-test.txt",
                    "GPU-AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE",
                    "IPv6 fe80::1a2b:3c4d:5e6f:7890"
                }))
            };

            var initialErrors = new List<string>
            {
                @"probe-error: failed on NITRO-WORKSTATION at C:\Users\Alice Smith\bad.json (alice.canary@corp.example.com)"
            };

            var exportResult = DiagnosticsCollector.ExportBundleFromInputs(
                new DiagnosticsCollector.ExportInputs(
                    OutputDirectory: tempOutputDir,
                    Sections: sections,
                    EventLogs: eventLogs,
                    LogFiles: logFiles,
                    EcProbeFiles: ecProbeFiles,
                    InitialErrors: initialErrors,
                    BootLogoSummaryOverride: @"picture=C:\Users\Alice Smith\logo.png on NITRO-WORKSTATION",
                    RedactionContext: ctx));

            Assert.True(File.Exists(exportResult.ZipPath));
            Assert.Equal(1, exportResult.ErrorCount);

            var expectedEntries = new[]
            {
                "system.json",
                "nhelper-settings.json",
                "scenes.json",
                "acer-wmi.json",
                "startup.json",
                "gpu.json",
                "events-system.txt",
                "logs/nhelper.log",
                "ec-probe/ec-probe-test.json",
                "ec-probe/ec-probe-test.txt",
                "summary.txt",
                "errors.txt",
                "README.txt",
                "manifest.json"
            };

            using var archive = ZipFile.OpenRead(exportResult.ZipPath);
            var entryNames = archive.Entries
                .Select(entry => entry.FullName.Replace('\\', '/'))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var expected in expectedEntries)
            {
                Assert.Contains(expected, entryNames);
            }

            string? summaryContent = null;
            foreach (var entry in archive.Entries)
            {
                using var stream = entry.Open();
                using var reader = new StreamReader(stream, Encoding.UTF8);
                var content = reader.ReadToEnd();

                if (entry.FullName.Equals("summary.txt", StringComparison.OrdinalIgnoreCase))
                {
                    summaryContent = content;
                }

                foreach (var canary in canaries)
                {
                    Assert.False(
                        content.Contains(canary, StringComparison.OrdinalIgnoreCase),
                        $"Entry '{entry.FullName}' leaked canary '{canary}'. Content:\n{content}");
                }
            }

            // Confirm summary.txt still renders safe hardware metadata from redacted sections.
            Assert.NotNull(summaryContent);
            Assert.Contains("Model: Acer Nitro ANV16-41", summaryContent);
            Assert.Contains("CPU: AMD Ryzen 7 8845HS (8 cores / 16 threads)", summaryContent);
            Assert.Contains("GPU: NVIDIA GeForce RTX 4060 Laptop GPU", summaryContent);
            var logEntry = archive.GetEntry("logs/nhelper.log");
            Assert.NotNull(logEntry);
            using var logStream = logEntry!.Open();
            using var logReader = new StreamReader(logStream, Encoding.UTF8);
            Assert.Contains("2026-12-14 17:36:40.123", logReader.ReadToEnd());
        }
        finally
        {
            if (Directory.Exists(tempOutputDir))
            {
                try { Directory.Delete(tempOutputDir, recursive: true); } catch { }
            }
        }
    }
}
