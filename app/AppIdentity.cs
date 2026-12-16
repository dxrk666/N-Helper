namespace NHelper;

/// <summary>
/// Central identity constants for N-Helper (registry settings, logs, mutexes, and scheduled task).
/// </summary>
public static class AppIdentity
{
    public const string ProductName = "N-Helper";
    public const string EditionTag = "Universal Edition";
    public const string GitHubOwner = "dxrk666";
    public const string GitHubRepo = "N-Helper";
    public const string GitHubRepoUrl = "https://github.com/dxrk666/N-Helper";
    public const string ReleasesUrl = "https://github.com/dxrk666/N-Helper/releases";
    public const string SponsorsUrl = "https://github.com/sponsors/dxrk666";
    public const string LatestReleaseApiUrl = "https://api.github.com/repos/dxrk666/N-Helper/releases/latest";
    public const string PawnIoUrl = "https://pawnio.eu/";
    public const string DotNetRuntimeUrl = "https://dotnet.microsoft.com/en-us/download/dotnet/10.0";
    public const string RegPath = @"Software\NHelper";
    public const string DataFolderName = "NHelper";
    public const string StartupTaskName = "N-Helper";
    public const string DefaultInstallDir = @"C:\NHelper";

    public const string SingleInstanceMutex = "NHelper_SingleInstance_Mutex_Lock";
    public const string ShowWindowEvent = @"Local\NHelper.ShowMainWindow";
    public const string LogMutex = @"Local\NHelper_Log";
    public const string PowerCfgMutex = @"Local\NHelper_PowerCfg_Mutex";
}
