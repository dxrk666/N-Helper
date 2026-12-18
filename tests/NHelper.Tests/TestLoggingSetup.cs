using System.Runtime.CompilerServices;
using NHelper.Diagnostics;
using Xunit;

// Logger.SuppressFileOutput and Logger.LogDirectoryOverride are process-wide statics toggled by
// [Collection("LoggerHygiene")] tests; disabling cross-collection test parallelization prevents
// unrelated tests from emitting into an isolated test log directory while file logging is active.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace NHelper.Tests;

internal static class TestLoggingSetup
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        Logger.SuppressFileOutput = true;
    }
}
