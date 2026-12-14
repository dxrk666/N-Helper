using System;
using System.IO;
using NHelper.Diagnostics;
using Xunit;

namespace NHelper.Tests;

[Collection("LoggerHygiene")]
public class LoggerHygieneTests
{
    [Fact]
    public void ModuleInitializer_EnablesSuppressFileOutputByDefault()
    {
        try
        {
            Assert.True(Logger.SuppressFileOutput);
            Assert.Null(Logger.LogDirectoryOverride);
            Assert.Empty(Logger.GetLogFiles());
        }
        finally
        {
            Logger.SuppressFileOutput = true;
            Logger.LogDirectoryOverride = null;
        }
    }

    [Fact]
    public void SuppressFileOutput_PreventsDirectoryCreationAndFileWrites()
    {
        var nonExistentTempDir = Path.Combine(
            Path.GetTempPath(),
            $"NHelper_LoggerHygiene_{Guid.NewGuid():N}",
            "nested-logs");

        try
        {
            Logger.SuppressFileOutput = true;
            Logger.LogDirectoryOverride = nonExistentTempDir;

            Logger.Initialize("test");
            Logger.Info("suppressed");
            Logger.Warn("suppressed");
            Logger.Error("suppressed", new InvalidOperationException("boom"));

            Assert.False(Directory.Exists(nonExistentTempDir));
            Assert.Empty(Logger.GetLogFiles());
        }
        finally
        {
            Logger.SuppressFileOutput = true;
            Logger.LogDirectoryOverride = null;

            var rootDir = Path.GetDirectoryName(nonExistentTempDir);
            if (!string.IsNullOrEmpty(rootDir) && Directory.Exists(rootDir))
                Directory.Delete(rootDir, recursive: true);
        }
    }

    [Fact]
    public void LogDirectoryOverride_WritesAndReadsFromIsolatedTempPathWithoutTouchingLiveLog()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"NHelper_LoggerHygiene_{Guid.NewGuid():N}");
        var liveLogPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            AppIdentity.DataFolderName,
            "logs",
            "nhelper.log");

        try
        {
            Logger.LogDirectoryOverride = tempDir;
            Logger.SuppressFileOutput = false;

            Logger.Info("isolated-canary");
            Logger.Error("isolated-error", new Exception("test-ex"));

            var isolatedLogPath = Path.Combine(tempDir, "nhelper.log");
            Assert.True(File.Exists(isolatedLogPath));

            var contents = File.ReadAllText(isolatedLogPath);
            Assert.Contains("isolated-canary", contents, StringComparison.Ordinal);
            Assert.Contains("isolated-error", contents, StringComparison.Ordinal);
            Assert.Contains("test-ex", contents, StringComparison.Ordinal);

            var files = Logger.GetLogFiles();
            Assert.Single(files);
            Assert.Equal(isolatedLogPath, files[0]);
            Assert.DoesNotContain(liveLogPath, files, StringComparer.OrdinalIgnoreCase);
        }
        finally
        {
            Logger.SuppressFileOutput = true;
            Logger.LogDirectoryOverride = null;

            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void SuppressFileOutput_WithoutOverride_DoesNotWriteToLiveLog()
    {
        var liveLogPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            AppIdentity.DataFolderName,
            "logs",
            "nhelper.log");

        var existedBefore = File.Exists(liveLogPath);
        var lengthBefore = existedBefore ? new FileInfo(liveLogPath).Length : 0L;
        var canary = $"hygiene-canary-{Guid.NewGuid():N}";

        try
        {
            Logger.SuppressFileOutput = true;
            Logger.LogDirectoryOverride = null;

            var exception = Record.Exception(() =>
            {
                Logger.Initialize("test");
                Logger.Info(canary);
                Logger.Warn(canary);
                Logger.Error(canary, new InvalidOperationException("suppressed-boom"));
            });

            Assert.Null(exception);
            Assert.Empty(Logger.GetLogFiles());

            if (!existedBefore)
            {
                Assert.False(File.Exists(liveLogPath));
            }
            else
            {
                Assert.Equal(lengthBefore, new FileInfo(liveLogPath).Length);
                using var stream = new FileStream(liveLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                using var reader = new StreamReader(stream);
                var content = reader.ReadToEnd();
                Assert.DoesNotContain(canary, content, StringComparison.Ordinal);
            }
        }
        finally
        {
            Logger.SuppressFileOutput = true;
            Logger.LogDirectoryOverride = null;
        }
    }
}
