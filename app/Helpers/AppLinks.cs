using System;
using System.Diagnostics;
using NHelper.Diagnostics;

namespace NHelper.Helpers;

/// <summary>
/// External repository and documentation links for N-Helper.
/// </summary>
internal static class AppLinks
{
    public const string Repository = "https://github.com/dxrk666/n-helper";

    public const string Issues = Repository + "/issues";
    public const string Releases = Repository + "/releases";
    public const string License = Repository + "/blob/main/LICENSE";

    public static bool OpenRepository() => Open(Repository);

    public static bool Open(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;

        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            return true;
        }
        catch (Exception ex)
        {
            Logger.Warn($"Links: could not open {url}.", ex);
            return false;
        }
    }
}
