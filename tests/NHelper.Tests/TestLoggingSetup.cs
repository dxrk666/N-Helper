using System.Runtime.CompilerServices;
using NHelper.Diagnostics;

namespace NHelper.Tests;

internal static class TestLoggingSetup
{
    [ModuleInitializer]
    internal static void Initialize()
    {
        Logger.SuppressFileOutput = true;
    }
}
