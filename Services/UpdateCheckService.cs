using System;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;

namespace ElectronNative.Services;

/// <summary>
/// Ultra-lightweight one-shot GitHub release check (runs once ~4s after startup, zero background polling).
/// </summary>
public static class UpdateCheckService
{
    private const string LatestReleaseApi = "https://api.github.com/repos/zach850/Electron/releases/latest";
    private const string FallbackReleaseUrl = "https://github.com/zach850/Electron/releases/latest";

    public static string CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v != null ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "1.3.0";
        }
    }

    public static async Task<(bool HasUpdate, string LatestTag, string Url)> CheckOnceAsync()
    {
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(4) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"Electron/{CurrentVersion}");
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

            string json = await http.GetStringAsync(LatestReleaseApi).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("tag_name", out var tagEl))
                return (false, "", FallbackReleaseUrl);

            string tag = (tagEl.GetString() ?? "").Trim();
            string url = doc.RootElement.TryGetProperty("html_url", out var urlEl)
                ? (urlEl.GetString() ?? FallbackReleaseUrl)
                : FallbackReleaseUrl;

            string cleanRemote = tag.TrimStart('v', 'V');
            if (Version.TryParse(cleanRemote, out var remoteVer) &&
                Version.TryParse(CurrentVersion, out var localVer) &&
                remoteVer > localVer)
            {
                return (true, tag.StartsWith('v') || tag.StartsWith('V') ? tag : $"v{cleanRemote}", url);
            }
        }
        catch
        {
            // Offline / rate-limited -> fail silently with zero UI noise
        }
        return (false, "", FallbackReleaseUrl);
    }
}
