// language: C#, file: Services/UpdateService.cs, runtime: .NET 9, target: Windows 10/11 x64
// Checks GitHub Releases API for newer Stanza versions and opens the release page.
using System.Net;
using System.Net.Http;
using System.Text.Json;

namespace Stanza.Services;

public sealed record UpdateCheckResult(
    bool Success,
    bool UpdateAvailable,
    string LatestVersion,
    string ReleaseUrl,
    string Error);

public sealed class UpdateService
{
    public static UpdateService Instance { get; } = new();

    public const string RepoSlug = "NaxonM/Stanza";
    public const string RepoUrl = "https://github.com/NaxonM/Stanza";
    public const string ReleasesUrl = "https://github.com/NaxonM/Stanza/releases";
    public const string LatestReleaseApi = "https://api.github.com/repos/NaxonM/Stanza/releases/latest";

    private static readonly HttpClient Http = new(new SocketsHttpHandler
    {
        AutomaticDecompression = DecompressionMethods.All,
    })
    {
        Timeout = TimeSpan.FromSeconds(10),
    };

    public UpdateCheckResult LastResult { get; private set; }
    public event Action<UpdateCheckResult> ResultChanged;

    public static bool TryParseVersion(string raw, out Version parsed)
        => TryParseVersion(raw, out parsed, out _);

    public static bool TryParseVersion(string raw, out Version parsed, out string preRelease)
    {
        parsed = null;
        preRelease = "";
        if (string.IsNullOrWhiteSpace(raw)) return false;

        string s = raw.Trim();
        if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            s = s[1..];

        int plus = s.IndexOf('+');
        if (plus >= 0) s = s[..plus];

        int dash = s.IndexOf('-');
        if (dash >= 0)
        {
            preRelease = s[(dash + 1)..];
            if (preRelease.Length == 0) return false;
            s = s[..dash];
        }

        if (!Version.TryParse(s, out var v)) return false;
        parsed = new Version(v.Major, Math.Max(0, v.Minor), Math.Max(0, v.Build), Math.Max(0, v.Revision));
        return true;
    }

    public static bool IsNewerVersion(string latestTag, string currentVersion)
    {
        if (!TryParseVersion(latestTag, out var latest, out var latestPre)) return false;
        if (!TryParseVersion(currentVersion, out var current, out var currentPre)) return false;

        int cmp = latest.CompareTo(current);
        if (cmp != 0) return cmp > 0;

        return ComparePreRelease(latestPre, currentPre) > 0;
    }

    private static int ComparePreRelease(string a, string b)
    {
        bool aEmpty = string.IsNullOrEmpty(a);
        bool bEmpty = string.IsNullOrEmpty(b);
        if (aEmpty && bEmpty) return 0;
        if (aEmpty) return 1;  // stable > pre-release
        if (bEmpty) return -1; // pre-release < stable

        var aParts = a.Split('.');
        var bParts = b.Split('.');
        int len = Math.Min(aParts.Length, bParts.Length);
        for (int i = 0; i < len; i++)
        {
            bool aNum = ulong.TryParse(aParts[i], out ulong av) && IsAsciiDigits(aParts[i]);
            bool bNum = ulong.TryParse(bParts[i], out ulong bv) && IsAsciiDigits(bParts[i]);
            int partCmp;
            if (aNum && bNum)
                partCmp = av.CompareTo(bv);
            else if (aNum != bNum)
                partCmp = aNum ? -1 : 1; // numeric < alphanumeric per SemVer 2.0.0
            else
                partCmp = StringComparer.Ordinal.Compare(aParts[i], bParts[i]);

            if (partCmp != 0) return partCmp;
        }
        return aParts.Length.CompareTo(bParts.Length);
    }

    private static bool IsAsciiDigits(string s)
    {
        if (s.Length == 0) return false;
        foreach (char c in s)
        {
            if (!char.IsAsciiDigit(c)) return false;
        }
        return true;
    }

    public static bool IsSafeExternalReleaseUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return false;
        return string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(CancellationToken ct = default)
    {
        UpdateCheckResult result;
        try
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, LatestReleaseApi);
            req.Headers.TryAddWithoutValidation("User-Agent", $"Stanza/{App.VersionString}");
            req.Headers.TryAddWithoutValidation("Accept", "application/vnd.github+json");

            using var resp = await Http.SendAsync(req, ct);
            if (resp.StatusCode == HttpStatusCode.NotFound)
            {
                result = new UpdateCheckResult(true, false, App.VersionString, ReleasesUrl, "");
            }
            else if (!resp.IsSuccessStatusCode)
            {
                result = new UpdateCheckResult(false, false, "", ReleasesUrl, $"HTTP {(int)resp.StatusCode}");
            }
            else
            {
                string json = await resp.Content.ReadAsStringAsync(ct);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                string tag = root.TryGetProperty("tag_name", out var t) ? t.GetString() ?? "" : "";
                string rawUrl = root.TryGetProperty("html_url", out var u) ? u.GetString() ?? ReleasesUrl : ReleasesUrl;
                string url = IsSafeExternalReleaseUrl(rawUrl) ? rawUrl : ReleasesUrl;
                string cleanVer = tag.TrimStart('v', 'V');
                bool newer = IsNewerVersion(tag, App.VersionString);
                result = new UpdateCheckResult(true, newer, cleanVer, url, "");
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return LastResult;
        }
        catch (Exception ex)
        {
            Logger.Log($"Update check failed: {ex.Message}");
            result = new UpdateCheckResult(false, false, "", ReleasesUrl, ex.Message);
        }

        LastResult = result;
        ResultChanged?.Invoke(result);
        return result;
    }
}
