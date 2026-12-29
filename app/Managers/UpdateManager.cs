using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using NHelper.Diagnostics;
using NHelper.Helpers;
using NHelper.Localization;
using NHelper.Simulation;

namespace NHelper.Managers;

public sealed record UpdateCheckResult(
    bool Succeeded,
    bool UpdateAvailable,
    string CurrentVersion,
    string? LatestVersion,
    string? ReleaseUrl,
    string? ErrorMessage = null);

/// <summary>
/// Strictly manual opt-in GitHub Releases update checker (zero background network calls).
/// Never auto-downloads or executes binaries; opens the verified GitHub Release page in the user's browser.
/// </summary>
public static class UpdateManager
{
    private static readonly HttpClient Http = CreateHttpClient();

    public static string CurrentVersion => AppVersion.Display;

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("N-Helper", CurrentVersion));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    public static Dictionary<string, object?> GetDiagnosticsSnapshot()
    {
        var result = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["product"] = AppIdentity.ProductName,
            ["currentVersion"] = CurrentVersion,
            ["edition"] = AppIdentity.EditionTag,
            ["manualUpdateCheckOnly"] = true,
            ["repository"] = AppIdentity.GitHubRepoUrl
        };

        try
        {
            var executable = Environment.ProcessPath;
            result["executablePath"] = executable;

            if (!string.IsNullOrWhiteSpace(executable) && File.Exists(executable))
            {
                var info = new FileInfo(executable);
                result["executableBytes"] = info.Length;
                result["fileVersion"] = FileVersionInfo.GetVersionInfo(executable).FileVersion;

                using var stream = File.OpenRead(executable);
                result["sha256"] = Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
            }
        }
        catch (Exception ex)
        {
            result["error"] = ex.Message;
            Logger.Warn("Updater: diagnostics snapshot failed.", ex);
        }

        return result;
    }

    /// <summary>
    /// Queries GitHub Releases API once on explicit user click. Never called automatically on startup.
    /// </summary>
    public static async Task<UpdateCheckResult> FetchLatestReleaseAsync(CancellationToken ct = default)
    {
        if (SimulationRuntime.IsActive)
            return new UpdateCheckResult(false, false, CurrentVersion, null, AppIdentity.ReleasesUrl, "Disabled in simulation mode.");

        try
        {
            using var response = await Http.GetAsync(AppIdentity.LatestReleaseApiUrl, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(
                    false, false, CurrentVersion, null, AppIdentity.ReleasesUrl,
                    $"HTTP {(int)response.StatusCode}");
            }

            var json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!TryParseReleaseJson(json, out var tag, out var htmlUrl))
            {
                return new UpdateCheckResult(
                    false, false, CurrentVersion, null, AppIdentity.ReleasesUrl,
                    "Unexpected GitHub API payload");
            }

            var cleanLatest = tag.TrimStart('v', 'V');
            bool newer = CompareSemVer(CurrentVersion, cleanLatest) < 0;
            var safeUrl = IsSafeGitHubReleaseUrl(htmlUrl) ? htmlUrl : AppIdentity.ReleasesUrl;

            return new UpdateCheckResult(true, newer, CurrentVersion, cleanLatest, safeUrl);
        }
        catch (Exception ex)
        {
            Logger.Warn("Updater: manual release check failed.", ex);
            return new UpdateCheckResult(false, false, CurrentVersion, null, AppIdentity.ReleasesUrl, ex.Message);
        }
    }

    public static async Task CheckForUpdatesInteractiveAsync(IWin32Window? owner = null)
    {
        var result = await FetchLatestReleaseAsync().ConfigureAwait(false);

        void ShowDialog()
        {
            if (!result.Succeeded)
            {
                MessageBox.Show(
                    owner,
                    Loc.Format("NH_UpdateCheckFailed", result.ErrorMessage ?? "Network error"),
                    AppIdentity.ProductName,
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                return;
            }

            if (result.UpdateAvailable && !string.IsNullOrWhiteSpace(result.LatestVersion))
            {
                var answer = MessageBox.Show(
                    owner,
                    Loc.Format("NH_UpdateAvailablePrompt", result.LatestVersion, result.CurrentVersion),
                    AppIdentity.ProductName,
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Information);

                if (answer == DialogResult.Yes)
                    OpenUrlInBrowser(result.ReleaseUrl ?? AppIdentity.ReleasesUrl);
            }
            else
            {
                MessageBox.Show(
                    owner,
                    Loc.Format("NH_UpdateUpToDate", result.CurrentVersion),
                    AppIdentity.ProductName,
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
            }
        }

        if (owner is Control ctl && !ctl.IsDisposed && ctl.InvokeRequired)
            ctl.BeginInvoke((Action)ShowDialog);
        else
            ShowDialog();
    }

    public static void OpenUrlInBrowser(string url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
            return;

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            Logger.Warn($"Updater: failed to open URL '{uri.AbsoluteUri}'.", ex);
        }
    }

    internal static bool TryParseReleaseJson(string json, out string tagName, out string htmlUrl)
    {
        tagName = string.Empty;
        htmlUrl = string.Empty;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.TryGetProperty("tag_name", out var tagEl) && tagEl.ValueKind == JsonValueKind.String)
                tagName = tagEl.GetString()?.Trim() ?? string.Empty;
            if (root.TryGetProperty("html_url", out var urlEl) && urlEl.ValueKind == JsonValueKind.String)
                htmlUrl = urlEl.GetString()?.Trim() ?? string.Empty;

            return !string.IsNullOrWhiteSpace(tagName);
        }
        catch
        {
            return false;
        }
    }

    internal static bool IsSafeGitHubReleaseUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        return uri.Scheme == Uri.UriSchemeHttps &&
               string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Compares two semantic version strings (accepts leading 'v', optional prerelease suffix, and '+build').
    /// Returns &lt; 0 if left &lt; right, 0 if equal, &gt; 0 if left &gt; right.
    /// Stable releases sort strictly higher than prereleases of the same core version (1.0.0 &gt; 1.0.0-rc1).
    /// </summary>
    public static int CompareSemVer(string? left, string? right)
    {
        var a = ParseSemVer(left);
        var b = ParseSemVer(right);

        int cmp = a.Major.CompareTo(b.Major);
        if (cmp != 0) return cmp;
        cmp = a.Minor.CompareTo(b.Minor);
        if (cmp != 0) return cmp;
        cmp = a.Patch.CompareTo(b.Patch);
        if (cmp != 0) return cmp;

        bool aPre = !string.IsNullOrEmpty(a.Prerelease);
        bool bPre = !string.IsNullOrEmpty(b.Prerelease);
        if (!aPre && !bPre) return 0;
        if (!aPre && bPre) return 1;
        if (aPre && !bPre) return -1;

        return string.Compare(a.Prerelease, b.Prerelease, StringComparison.OrdinalIgnoreCase);
    }

    private static (int Major, int Minor, int Patch, string Prerelease) ParseSemVer(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return (0, 0, 0, string.Empty);

        var s = raw.Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            s = s[1..];

        int plusIdx = s.IndexOf('+');
        if (plusIdx >= 0) s = s[..plusIdx];

        string prerelease = string.Empty;
        int dashIdx = s.IndexOf('-');
        if (dashIdx >= 0)
        {
            prerelease = s[(dashIdx + 1)..].Trim();
            s = s[..dashIdx];
        }

        var parts = s.Split('.');
        int major = parts.Length > 0 && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ma) ? ma : 0;
        int minor = parts.Length > 1 && int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var mi) ? mi : 0;
        int patch = parts.Length > 2 && int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pa) ? pa : 0;
        return (major, minor, patch, prerelease);
    }

    public static void CleanupOldFiles()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exe)) return;
            var old = exe + ".old";
            if (File.Exists(old)) File.Delete(old);
        }
        catch
        {
            // Non-fatal cleanup.
        }
    }
}
