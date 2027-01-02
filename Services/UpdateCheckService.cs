using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;

namespace ElectronNative.Services;

public sealed record UpdateInfo(
    bool HasUpdate,
    string LatestTag,
    string Url,
    string? PortableZipUrl = null,
    string? StandaloneExeUrl = null,
    string? ErrorMessage = null);

/// <summary>
/// Ultra-lightweight one-shot GitHub release check + 1-click in-app self-updater
/// (runs once ~4s after startup, zero background polling).
/// Uses GitHub's rate-limit-free /releases/latest 302 redirect first, falling back to REST API.
/// </summary>
public static class UpdateCheckService
{
    private const string RepoSlug = "zach850/Electron";
    private const string LatestReleaseApi = $"https://api.github.com/repos/{RepoSlug}/releases/latest";
    private const string FallbackReleaseUrl = $"https://github.com/{RepoSlug}/releases/latest";

    public static string CurrentVersion
    {
        get
        {
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v != null ? $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}" : "1.3.0";
        }
    }

    public static string? ParseTagFromRedirectUrl(string? location)
    {
        if (string.IsNullOrWhiteSpace(location)) return null;
        const string marker = "/releases/tag/";
        int idx = location.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;
        string raw = location[(idx + marker.Length)..].Trim().TrimEnd('/');
        int q = raw.IndexOfAny(new[] { '?', '#' });
        if (q > 0) raw = raw[..q];
        return string.IsNullOrWhiteSpace(raw) ? null : Uri.UnescapeDataString(raw);
    }

    private static string StripVersionSuffix(string tag)
    {
        string s = (tag ?? "").Trim().TrimStart('v', 'V');
        int dash = s.IndexOfAny(new[] { '-', '+' });
        return dash > 0 ? s[..dash] : s;
    }

    public static async Task<UpdateInfo> CheckOnceAsync()
    {
        // 1. Primary: Rate-limit-free GitHub web redirect (https://github.com/<repo>/releases/latest -> /releases/tag/vX.Y.Z)
        try
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"Electron/{CurrentVersion}");

            using var req = new HttpRequestMessage(HttpMethod.Head, FallbackReleaseUrl);
            using var resp = await http.SendAsync(req).ConfigureAwait(false);
            string? loc = resp.Headers.Location?.ToString();
            string? tag = ParseTagFromRedirectUrl(loc);
            if (!string.IsNullOrWhiteSpace(tag))
            {
                string cleanRemote = StripVersionSuffix(tag);
                if (Version.TryParse(cleanRemote, out var remoteVer) &&
                    Version.TryParse(CurrentVersion, out var localVer))
                {
                    if (remoteVer > localVer)
                    {
                        string normTag = tag.StartsWith('v') || tag.StartsWith('V') ? tag : $"v{cleanRemote}";
                        string tagUrl = $"https://github.com/{RepoSlug}/releases/tag/{normTag}";
                        string dlBase = $"https://github.com/{RepoSlug}/releases/download/{normTag}";
                        return new UpdateInfo(
                            true,
                            normTag,
                            tagUrl,
                            $"{dlBase}/Electron-Portable-win-x64.zip",
                            $"{dlBase}/Electron-Standalone-win-x64.exe");
                    }
                    return new UpdateInfo(false, tag, FallbackReleaseUrl);
                }
            }
        }
        catch { }

        // 2. Fallback: GitHub REST API
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"Electron/{CurrentVersion}");
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

            string json = await http.GetStringAsync(LatestReleaseApi).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("tag_name", out var tagEl))
                return new UpdateInfo(false, "", FallbackReleaseUrl);

            string tag = (tagEl.GetString() ?? "").Trim();
            string url = doc.RootElement.TryGetProperty("html_url", out var urlEl)
                ? (urlEl.GetString() ?? FallbackReleaseUrl)
                : FallbackReleaseUrl;

            string? portableZipUrl = null;
            string? standaloneExeUrl = null;
            if (doc.RootElement.TryGetProperty("assets", out var assetsEl) &&
                assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsEl.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                    string dl = asset.TryGetProperty("browser_download_url", out var dEl) ? (dEl.GetString() ?? "") : "";
                    if (string.IsNullOrWhiteSpace(dl)) continue;

                    if (name.EndsWith("Portable-win-x64.zip", StringComparison.OrdinalIgnoreCase))
                        portableZipUrl = dl;
                    else if (name.EndsWith("Standalone-win-x64.exe", StringComparison.OrdinalIgnoreCase))
                        standaloneExeUrl = dl;
                }
            }

            string cleanRemote = StripVersionSuffix(tag);
            if (Version.TryParse(cleanRemote, out var remoteVer) &&
                Version.TryParse(CurrentVersion, out var localVer) &&
                remoteVer > localVer)
            {
                string normTag = tag.StartsWith('v') || tag.StartsWith('V') ? tag : $"v{cleanRemote}";
                return new UpdateInfo(true, normTag, url, portableZipUrl, standaloneExeUrl);
            }
            return new UpdateInfo(false, tag, url);
        }
        catch (Exception ex)
        {
            return new UpdateInfo(false, "", FallbackReleaseUrl, ErrorMessage: $"Could not reach GitHub ({ex.Message}).");
        }
    }

    /// <summary>
    /// Downloads the matching Windows release asset into a temp staging folder, validates it,
    /// and launches a hidden PowerShell updater that waits for this process to exit, swaps the
    /// binaries in-place, and relaunches Electron automatically.
    /// </summary>
    public static async Task<(bool Ok, string Message)> DownloadAndApplyUpdateAsync(
        UpdateInfo info,
        Action<string>? onStatus = null)
    {
        string? currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe))
            return (false, "Could not determine the current Electron executable path.");

        string appDir = Path.GetDirectoryName(currentExe)!;
        string exeName = Path.GetFileName(currentExe);
        bool isPortableInstall = File.Exists(Path.Combine(appDir, "Electron.dll"));

        string? downloadUrl;
        bool isZip;
        if (isPortableInstall)
        {
            downloadUrl = info.PortableZipUrl ?? info.StandaloneExeUrl;
            isZip = info.PortableZipUrl != null;
        }
        else
        {
            downloadUrl = info.StandaloneExeUrl ?? info.PortableZipUrl;
            isZip = info.StandaloneExeUrl == null && info.PortableZipUrl != null;
        }

        if (string.IsNullOrWhiteSpace(downloadUrl))
            return (false, $"Release {info.LatestTag} does not include a Windows update package yet.");

        string stageRoot = Path.Combine(Path.GetTempPath(), $"ElectronUpdate-{Guid.NewGuid():N}");
        string payloadDir = Path.Combine(stageRoot, "payload");
        Directory.CreateDirectory(payloadDir);

        try
        {
            onStatus?.Invoke($"Downloading {info.LatestTag}...");
            string downloadPath = Path.Combine(stageRoot, isZip ? "update.zip" : exeName);

            using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) })
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd($"Electron/{CurrentVersion}");
                using var resp = await http.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();

                long totalBytes = resp.Content.Headers.ContentLength ?? -1;
                await using var netStream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
                await using var fs = new FileStream(downloadPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

                var buffer = new byte[81920];
                long readTotal = 0;
                int lastPct = -1;
                int n;
                while ((n = await netStream.ReadAsync(buffer).ConfigureAwait(false)) > 0)
                {
                    await fs.WriteAsync(buffer.AsMemory(0, n)).ConfigureAwait(false);
                    readTotal += n;
                    if (totalBytes > 0)
                    {
                        int pct = (int)Math.Clamp(readTotal * 100L / totalBytes, 0, 100);
                        if (pct != lastPct && (pct % 5 == 0 || pct == 100))
                        {
                            lastPct = pct;
                            onStatus?.Invoke($"Downloading {info.LatestTag} ({pct}%)...");
                        }
                    }
                }
            }

            long downloadedSize = new FileInfo(downloadPath).Length;
            if (downloadedSize < 100 * 1024)
                return (false, "Downloaded update file was unexpectedly small or incomplete.");

            if (isZip)
            {
                onStatus?.Invoke($"Extracting {info.LatestTag}...");
                ZipFile.ExtractToDirectory(downloadPath, payloadDir, overwriteFiles: true);

                // Unwrap if the archive placed files inside a single nested folder
                if (!File.Exists(Path.Combine(payloadDir, "Electron.exe")))
                {
                    var subDirs = Directory.GetDirectories(payloadDir);
                    if (subDirs.Length == 1 && File.Exists(Path.Combine(subDirs[0], "Electron.exe")))
                    {
                        payloadDir = subDirs[0];
                    }
                }

                if (!File.Exists(Path.Combine(payloadDir, "Electron.exe")))
                    return (false, "Downloaded update archive is missing Electron.exe.");
            }
            else
            {
                // Verify valid Windows PE header ('MZ') before staging standalone EXE
                var header = new byte[2];
                using (var check = File.OpenRead(downloadPath))
                {
                    if (check.Read(header, 0, 2) < 2 || header[0] != 0x4D || header[1] != 0x5A)
                        return (false, "Downloaded standalone update is not a valid Windows executable.");
                }
                File.Move(downloadPath, Path.Combine(payloadDir, exeName), overwrite: true);
            }

            onStatus?.Invoke($"Installing {info.LatestTag}...");
            string scriptPath = Path.Combine(stageRoot, "apply-update.ps1");
            File.WriteAllText(scriptPath, BuildUpdaterScript());

            bool needsElevation = !CanWriteToDirectory(appDir);
            string psExe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
            if (!File.Exists(psExe)) psExe = "powershell.exe";

            string args = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{scriptPath}\" " +
                          $"-TargetPid {Environment.ProcessId} " +
                          $"-StageRoot \"{stageRoot}\" " +
                          $"-PayloadDir \"{payloadDir}\" " +
                          $"-AppDir \"{appDir}\" " +
                          $"-ExeName \"{exeName}\" " +
                          $"-Tag \"{info.LatestTag}\"";

            var psi = new ProcessStartInfo
            {
                FileName = psExe,
                Arguments = args,
                WorkingDirectory = Path.GetTempPath(),
                UseShellExecute = needsElevation,
                CreateNoWindow = !needsElevation,
                WindowStyle = ProcessWindowStyle.Hidden,
            };
            if (needsElevation)
                psi.Verb = "runas";

            Process.Start(psi);
            return (true, $"Updating to {info.LatestTag} — Electron will restart in a moment...");
        }
        catch (Exception ex)
        {
            try { Directory.Delete(stageRoot, recursive: true); } catch { }
            return (false, $"Update failed: {ex.Message}");
        }
    }

    private static bool CanWriteToDirectory(string dir)
    {
        try
        {
            string probe = Path.Combine(dir, $".electron-update-probe-{Guid.NewGuid():N}");
            File.WriteAllText(probe, "ok");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static string BuildUpdaterScript() =>
        """
        param(
            [int]$TargetPid,
            [string]$StageRoot,
            [string]$PayloadDir,
            [string]$AppDir,
            [string]$ExeName,
            [string]$Tag
        )
        $ErrorActionPreference = 'Stop'

        for ($i = 0; $i -lt 60; $i++) {
            if (-not (Get-Process -Id $TargetPid -ErrorAction SilentlyContinue)) { break }
            Start-Sleep -Milliseconds 250
        }
        if (Get-Process -Id $TargetPid -ErrorAction SilentlyContinue) {
            Stop-Process -Id $TargetPid -Force -ErrorAction SilentlyContinue
            Start-Sleep -Milliseconds 500
        }

        Get-Process -Name PresentMon -ErrorAction SilentlyContinue | Where-Object {
            try { $_.Path -and $_.Path.StartsWith($AppDir, [System.StringComparison]::OrdinalIgnoreCase) } catch { $false }
        } | Stop-Process -Force -ErrorAction SilentlyContinue

        $copied = $false
        for ($attempt = 1; $attempt -le 12; $attempt++) {
            try {
                Copy-Item -Path (Join-Path $PayloadDir '*') -Destination $AppDir -Recurse -Force
                $copied = $true
                break
            } catch {
                Start-Sleep -Milliseconds 500
            }
        }
        if (-not $copied) { exit 1 }

        $verFile = Join-Path $AppDir 'version.txt'
        if (Test-Path $verFile) {
            Set-Content -Path $verFile -Value $Tag -NoNewline -ErrorAction SilentlyContinue
        }

        $exePath = Join-Path $AppDir $ExeName
        if (Test-Path $exePath) {
            Start-Process -FilePath $exePath -WorkingDirectory $AppDir
        }

        Start-Sleep -Seconds 2
        if ($StageRoot -and (Test-Path $StageRoot)) {
            Remove-Item -Path $StageRoot -Recurse -Force -ErrorAction SilentlyContinue
        }
        """;
}
