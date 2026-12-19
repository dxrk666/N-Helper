using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security;
using System.Threading.Tasks;
using Microsoft.Win32;
using NHelper.Diagnostics;
using NHelper.Localization;
using NHelper.Managers;
using Xunit;

namespace NHelper.Tests;

[Collection("AppEventsStatic")]
public class SafetyGuardsTests
{
    private sealed class BiosRegistryGuard : IDisposable
    {
        private readonly bool _accessible;
        private readonly bool _subKeyExisted;
        private readonly Dictionary<string, (bool Exists, object? Value, RegistryValueKind Kind)> _saved = new();

        public bool IsWritable { get; }

        public BiosRegistryGuard()
        {
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(AppIdentity.RegPath, writable: false);
                _accessible = true;
                _subKeyExisted = key != null;
                foreach (var name in new[] { AcerBiosManager.AccessEnabledKey, AcerBiosManager.DangerousEnabledKey })
                {
                    var val = key?.GetValue(name, null, RegistryValueOptions.DoNotExpandEnvironmentNames);
                    _saved[name] = val != null
                        ? (true, val, key!.GetValueKind(name))
                        : (false, null, RegistryValueKind.Unknown);
                }

                var probeVal = _saved[AcerBiosManager.AccessEnabledKey].Exists
                    ? _saved[AcerBiosManager.AccessEnabledKey].Value!
                    : 0;
                IsWritable = SettingsManager.TrySave(AcerBiosManager.AccessEnabledKey, probeVal);
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException)
            {
                _accessible = false;
                IsWritable = false;
            }

            if (!IsWritable)
                AcerBiosManager.SetAccessOverrideForTest(false, false);
        }

        public void Dispose()
        {
            AcerBiosManager.SetAccessOverrideForTest(null, null);
            if (!_accessible) return;
            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(AppIdentity.RegPath, writable: true);
                if (key == null) return;
                foreach (var (name, entry) in _saved)
                {
                    if (entry.Exists && entry.Value != null)
                        key.SetValue(name, entry.Value, entry.Kind);
                    else
                        key.DeleteValue(name, throwOnMissingValue: false);
                }

                if (!_subKeyExisted && key.ValueCount == 0 && key.SubKeyCount == 0)
                {
                    key.Close();
                    Registry.CurrentUser.DeleteSubKey(AppIdentity.RegPath, throwOnMissingSubKey: false);
                }
            }
            catch (Exception ex) when (ex is SecurityException or UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public async Task EcProbe_RunAsyncWithoutConfirmation_ThrowsInvalidOperationExceptionImmediately()
    {
        var outputDirExisted = Directory.Exists(EcProbe.OutputDirectory);
        var beforeFiles = outputDirExisted
            ? Directory.GetFiles(EcProbe.OutputDirectory).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => EcProbe.RunAsync(userConfirmed: false));
        Assert.False(string.IsNullOrWhiteSpace(ex.Message));

        Assert.Equal(outputDirExisted, Directory.Exists(EcProbe.OutputDirectory));
        if (outputDirExisted)
        {
            var afterFiles = Directory.GetFiles(EcProbe.OutputDirectory);
            Assert.Equal(beforeFiles.Count, afterFiles.Length);
        }
    }

    [Theory]
    [InlineData(Loc.English, "keyboard", "power")]
    [InlineData(Loc.Russian, "клавиатур", "питани")]
    public async Task EcProbe_RunWithConfirmationAsync_WhenDeclined_ShowsLocalizedWarningAndSkipsProbe(
        string language,
        string expectedKeyboardTerm,
        string expectedPowerTerm)
    {
        var outputDirExisted = Directory.Exists(EcProbe.OutputDirectory);
        var beforeFiles = outputDirExisted
            ? Directory.GetFiles(EcProbe.OutputDirectory).ToHashSet(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        string? capturedTitle = null;
        string? capturedBody = null;
        bool prompted = false;

        try
        {
            Loc.SetCaptureOverride(language);
            var result = await EcProbe.RunWithConfirmationAsync((title, body) =>
            {
                prompted = true;
                capturedTitle = title;
                capturedBody = body;
                return false;
            });

            Assert.True(prompted);
            Assert.Null(result);
            Assert.False(string.IsNullOrWhiteSpace(capturedTitle));
            Assert.False(string.IsNullOrWhiteSpace(capturedBody));
            Assert.Contains(expectedKeyboardTerm, capturedBody!, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(expectedPowerTerm, capturedBody!, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Loc.SetCaptureOverride(null);
        }

        Assert.Equal(outputDirExisted, Directory.Exists(EcProbe.OutputDirectory));
        if (outputDirExisted)
        {
            var afterFiles = Directory.GetFiles(EcProbe.OutputDirectory);
            Assert.Equal(beforeFiles.Count, afterFiles.Length);
        }
    }

    [Fact]
    public async Task EcProbe_RunWithConfirmationAsync_NullPrompt_ThrowsArgumentNullException()
    {
        await Assert.ThrowsAsync<ArgumentNullException>(() => EcProbe.RunWithConfirmationAsync(null!));
    }

    [Theory]
    [InlineData(Loc.English)]
    [InlineData(Loc.Russian)]
    public void AcerBiosManager_WarningFormatters_MentionBitLockerAndSecureBoot(string language)
    {
        try
        {
            Loc.SetCaptureOverride(language);

            var dangerousSettingMsg = AcerBiosManager.FormatDangerousSettingWarning("SATA Mode", "AHCI");
            var enableDangerousMsg = AcerBiosManager.GetEnableDangerousWarning();
            var loadDefaultsMsg = AcerBiosManager.GetLoadDefaultsWarning();

            Assert.False(string.IsNullOrWhiteSpace(AcerBiosManager.GetDangerousSettingWarningTitle()));
            Assert.False(string.IsNullOrWhiteSpace(AcerBiosManager.GetLoadDefaultsWarningTitle()));

            Assert.Contains("SATA Mode", dangerousSettingMsg, StringComparison.Ordinal);
            Assert.Contains("AHCI", dangerousSettingMsg, StringComparison.Ordinal);
            Assert.Contains("BitLocker", dangerousSettingMsg, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Secure Boot", dangerousSettingMsg, StringComparison.OrdinalIgnoreCase);

            Assert.Contains("BitLocker", enableDangerousMsg, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Secure Boot", enableDangerousMsg, StringComparison.OrdinalIgnoreCase);

            Assert.Contains("BitLocker", loadDefaultsMsg, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Secure Boot", loadDefaultsMsg, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            Loc.SetCaptureOverride(null);
        }
    }

    [Fact]
    public void AcerBiosManager_TryEnableDangerousWithConfirmation_RequiresAccessAndPromptApproval()
    {
        using var _ = new BiosRegistryGuard();

        Assert.Throws<ArgumentNullException>(() => AcerBiosManager.TryEnableDangerousWithConfirmation(null!));

        AcerBiosManager.AccessEnabled = false;
        AcerBiosManager.DangerousEnabled = false;

        bool promptCalledWhenAccessDisabled = false;
        Assert.False(AcerBiosManager.TryEnableDangerousWithConfirmation((_, _) =>
        {
            promptCalledWhenAccessDisabled = true;
            return true;
        }));
        Assert.False(promptCalledWhenAccessDisabled);
        Assert.False(AcerBiosManager.DangerousEnabled);

        AcerBiosManager.AccessEnabled = true;
        AcerBiosManager.DangerousEnabled = false;

        bool promptCalledOnDecline = false;
        Assert.False(AcerBiosManager.TryEnableDangerousWithConfirmation((title, body) =>
        {
            promptCalledOnDecline = true;
            Assert.Contains("BitLocker", body, StringComparison.OrdinalIgnoreCase);
            Assert.False(string.IsNullOrWhiteSpace(title));
            return false;
        }));
        Assert.True(promptCalledOnDecline);
        Assert.False(AcerBiosManager.DangerousEnabled);

        Assert.True(AcerBiosManager.TryEnableDangerousWithConfirmation((_, _) => true));
        Assert.True(AcerBiosManager.DangerousEnabled);
    }

    [Fact]
    public async Task AcerBiosManager_LoadDefaults_RequiresBitLockerWarningConfirmation()
    {
        using var _ = new BiosRegistryGuard();

        AcerBiosManager.AccessEnabled = true;
        AcerBiosManager.DangerousEnabled = true;

        var syncOutcome = AcerBiosManager.LoadDefaults(password: "", bitlockerWarningConfirmed: false);
        Assert.Equal(BiosChangeResult.NotAllowed, syncOutcome.Result);
        Assert.Equal(Loc.Get("NH_BiosLoadDefaultsConfirmRequired"), syncOutcome.Message);

        var asyncOutcome = await AcerBiosManager.LoadDefaultsAsync(password: "", bitlockerWarningConfirmed: false);
        Assert.Equal(BiosChangeResult.NotAllowed, asyncOutcome.Result);
        Assert.Equal(Loc.Get("NH_BiosLoadDefaultsConfirmRequired"), asyncOutcome.Message);

        await Assert.ThrowsAsync<ArgumentNullException>(() => AcerBiosManager.LoadDefaultsWithConfirmationAsync(null!));

        bool prompted = false;
        var declinedOutcome = await AcerBiosManager.LoadDefaultsWithConfirmationAsync((title, body) =>
        {
            prompted = true;
            Assert.False(string.IsNullOrWhiteSpace(title));
            Assert.Contains("BitLocker", body, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("Secure Boot", body, StringComparison.OrdinalIgnoreCase);
            return false;
        });
        Assert.True(prompted);
        Assert.Equal(BiosChangeResult.NotAllowed, declinedOutcome.Result);
        Assert.Equal(Loc.Get("NH_BiosLoadDefaultsConfirmRequired"), declinedOutcome.Message);

        AcerBiosManager.DangerousEnabled = false;
        bool promptedWhenDisallowed = false;
        var blockedOutcome = await AcerBiosManager.LoadDefaultsWithConfirmationAsync((_, _) =>
        {
            promptedWhenDisallowed = true;
            return true;
        });
        Assert.False(promptedWhenDisallowed);
        Assert.Equal(BiosChangeResult.NotAllowed, blockedOutcome.Result);
    }

    [Fact]
    public void AcerBiosManager_SecretScrubbing_RedactsPasswordsAndSecretSettingsWhileExemptingPasswordOnBoot()
    {
        Assert.True(AcerBiosManager.IsSecretSettingName(AcerBiosManager.SupervisorPasswordName));
        Assert.True(AcerBiosManager.IsSecretSettingName(AcerBiosManager.UserPasswordName));
        Assert.True(AcerBiosManager.IsSecretSettingName("Admin Password"));
        Assert.True(AcerBiosManager.IsSecretSettingName("NVMe Passphrase"));
        Assert.False(AcerBiosManager.IsSecretSettingName("Password on Boot"));
        Assert.False(AcerBiosManager.IsSecretSettingName("Intel VTX"));
        Assert.False(AcerBiosManager.IsSecretSettingName(null));
        Assert.False(AcerBiosManager.IsSecretSettingName("   "));

        const string supervisorPwd = "Sup3rS3cret!";
        const string newUserPwd = "UsrP@ss99";

        var rawWmiOutput = $"0x03 Rejected: payload 'Set User Password,{newUserPwd},{supervisorPwd}' (echo {supervisorPwd.ToUpperInvariant()})";
        var scrubbedOutput = AcerBiosManager.SanitizeSecretText(rawWmiOutput, supervisorPwd, newUserPwd);

        Assert.DoesNotContain(supervisorPwd, scrubbedOutput, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(newUserPwd, scrubbedOutput, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<redacted>", scrubbedOutput, StringComparison.Ordinal);

        var rawExceptionMsg = $"WMI failure invoking MethodForPowerShell with password '{supervisorPwd}'";
        var scrubbedExMsg = AcerBiosManager.SanitizeSecretText(rawExceptionMsg, supervisorPwd);

        Assert.DoesNotContain(supervisorPwd, scrubbedExMsg, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("<redacted>", scrubbedExMsg, StringComparison.Ordinal);

        Assert.Equal(string.Empty, AcerBiosManager.SanitizeSecretText(null, supervisorPwd));
        Assert.Equal("safe output", AcerBiosManager.SanitizeSecretText("safe output", null, ""));
    }

    [Fact]
    public void BootLogo_WithoutUserInitiatedFlag_RefusesApplyAndRestoreImmediately()
    {
        var applyOk = BootLogo.Apply(@"C:\nonexistent\logo.png", out var applyError, userInitiated: false);
        Assert.False(applyOk);
        Assert.False(string.IsNullOrWhiteSpace(applyError));

        var restoreOk = BootLogo.Restore(out var restoreError, userInitiated: false);
        Assert.False(restoreOk);
        Assert.False(string.IsNullOrWhiteSpace(restoreError));
    }

    [Fact]
    public void BootLogo_ReplaceLogoFileWithRollback_SwapsFormatsAndCleansBackups()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nhelper-bootlogo-swap-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var oldJpg = Path.Combine(dir, BootLogo.JpegName);
            var staleBak = Path.Combine(dir, BootLogo.JpegName + ".bak");
            var staleTemp = Path.Combine(dir, "AcerLogo.stale.new");
            File.WriteAllBytes(oldJpg, new byte[] { 1, 2, 3, 4 });
            File.WriteAllBytes(staleBak, new byte[] { 9 });
            File.WriteAllBytes(staleTemp, new byte[] { 8 });

            var newGifBytes = new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61 };
            var ok = BootLogo.ReplaceLogoFileWithRollback(
                dir,
                BootLogo.GifName,
                newGifBytes,
                onAfterVerified: () => true,
                out var error);

            Assert.True(ok, error);
            Assert.Equal(string.Empty, error);
            Assert.False(File.Exists(oldJpg));
            Assert.False(File.Exists(staleBak));
            Assert.False(File.Exists(staleTemp));
            Assert.False(File.Exists(Path.Combine(dir, BootLogo.GifName + ".bak")));
            Assert.Equal(newGifBytes, File.ReadAllBytes(Path.Combine(dir, BootLogo.GifName)));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Fact]
    public void BootLogo_ReplaceLogoFileWithRollback_RollsBackOnReadbackOrSwitchFailure()
    {
        var dir = Path.Combine(Path.GetTempPath(), $"nhelper-bootlogo-rb-{Guid.NewGuid():N}");
        Directory.CreateDirectory(dir);
        try
        {
            var origJpg = Path.Combine(dir, BootLogo.JpegName);
            var origBytes = new byte[] { 0xFF, 0xD8, 0xAA, 0xBB };
            File.WriteAllBytes(origJpg, origBytes);

            // 1. Simulated WMI switch failure when switching .jpg -> .gif
            var gifBytes = new byte[] { 0x47, 0x49, 0x46, 0x38 };
            var switchFailOk = BootLogo.ReplaceLogoFileWithRollback(
                dir,
                BootLogo.GifName,
                gifBytes,
                onAfterVerified: () => false,
                out var switchErr);

            Assert.False(switchFailOk);
            Assert.False(string.IsNullOrWhiteSpace(switchErr));
            Assert.Equal(origBytes, File.ReadAllBytes(origJpg));
            Assert.False(File.Exists(Path.Combine(dir, BootLogo.GifName)));
            Assert.False(File.Exists(origJpg + ".bak"));
            Assert.Empty(Directory.GetFiles(dir, "AcerLogo.*.new"));

            // 2. Simulated readback verification failure
            var readbackFailOk = BootLogo.ReplaceLogoFileWithRollback(
                dir,
                BootLogo.GifName,
                gifBytes,
                onAfterVerified: () => true,
                out var readbackErr,
                readBack: _ => new byte[] { 0x00, 0x00 });

            Assert.False(readbackFailOk);
            Assert.False(string.IsNullOrWhiteSpace(readbackErr));
            Assert.Equal(origBytes, File.ReadAllBytes(origJpg));
            Assert.False(File.Exists(Path.Combine(dir, BootLogo.GifName)));
            Assert.False(File.Exists(origJpg + ".bak"));
            Assert.Empty(Directory.GetFiles(dir, "AcerLogo.*.new"));
        }
        finally
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
    }

    [Theory]
    [InlineData(0UL, true)]
    [InlineData(0x0100UL, true)]
    [InlineData(8UL, true)]
    [InlineData(0x0108UL, true)]
    [InlineData(1UL, false)]
    [InlineData(0xE1UL, false)]
    [InlineData(null, false)]
    public void BootLogo_IsSwitchWriteAccepted_AcceptsStatus0AndAnv16Status8Only(ulong? raw, bool expected)
    {
        Assert.Equal(expected, BootLogo.IsSwitchWriteAccepted(raw));
    }

    [Fact]
    public void BootLogo_RestoreCore_PreservesKbBootLogoSwitchWhenWriteSwitchFailsAndCleansOrphans()
    {
        var root = Path.Combine(Path.GetTempPath(), $"nhelper-bootlogo-restore-{Guid.NewGuid():N}");
        var folder = Path.Combine(root, "EFI", "OEM");
        Directory.CreateDirectory(folder);
        try
        {
            File.WriteAllBytes(Path.Combine(folder, BootLogo.JpegName), new byte[] { 1, 2 });
            File.WriteAllBytes(Path.Combine(folder, BootLogo.JpegName + ".bak"), new byte[] { 3, 4 });
            File.WriteAllBytes(Path.Combine(folder, "AcerLogo.orphan.new"), new byte[] { 5, 6 });

            var saved = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase)
            {
                ["KbBootLogoSwitch"] = 0
            };

            var failOk = BootLogo.RestoreCore(
                out var failError,
                userInitiated: true,
                findPartition: () => root,
                readPrevSwitch: () => (int)saved["KbBootLogoSwitch"],
                writeSwitch: _ => false,
                saveSetting: (k, v) => saved[k] = v);

            Assert.False(failOk);
            Assert.False(string.IsNullOrWhiteSpace(failError));
            Assert.Equal(0, saved["KbBootLogoSwitch"]);
            Assert.False(saved.ContainsKey("KbBootLogo"));
            Assert.Empty(Directory.GetFiles(folder));

            var ok = BootLogo.RestoreCore(
                out var okError,
                userInitiated: true,
                findPartition: () => root,
                readPrevSwitch: () => (int)saved["KbBootLogoSwitch"],
                writeSwitch: v => v == 0,
                saveSetting: (k, v) => saved[k] = v);

            Assert.True(ok, okError);
            Assert.Equal(-1, saved["KbBootLogoSwitch"]);
            Assert.Equal(0, saved["KbBootLogo"]);
            Assert.Equal(string.Empty, saved["KbBootLogoFile"]);
        }
        finally
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void BootLogo_ReadFromDirectory_FallsBackToGifWhenJpegIsUnreadable()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"nhelper-bootlogo-read-{Guid.NewGuid():N}");
        Directory.CreateDirectory(folder);
        try
        {
            var jpgPath = Path.Combine(folder, BootLogo.JpegName);
            var gifPath = Path.Combine(folder, BootLogo.GifName);
            var gifBytes = new byte[] { 0x47, 0x49, 0x46, 0x38, 0x39, 0x61 };
            File.WriteAllBytes(jpgPath, new byte[] { 0xFF, 0xD8 });
            File.WriteAllBytes(gifPath, gifBytes);

            using var lockStream = new FileStream(jpgPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            var read = BootLogo.ReadFromDirectory(folder);

            Assert.NotNull(read);
            Assert.Equal(BootLogo.GifName, read!.Value.Name);
            Assert.Equal(gifBytes, read.Value.Data);
        }
        finally
        {
            if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
        }
    }
}
