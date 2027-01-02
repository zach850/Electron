using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading.Tasks;

namespace ElectronLinux.Services;

public sealed record LinuxUpdateInfo(
    bool HasUpdate,
    string LatestTag,
    string Url,
    string? LinuxTarGzUrl = null,
    string? ErrorMessage = null);

/// <summary>
/// Ultra-lightweight one-shot GitHub release check + 1-click Linux in-app self-updater
/// (runs once ~4s after startup, zero background polling).
/// Uses GitHub's rate-limit-free /releases/latest 302 redirect first, falling back to REST API.
/// </summary>
public static class LinuxUpdateCheckService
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

    internal static string? ParseTagFromRedirectUrl(string? location)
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

    public static async Task<LinuxUpdateInfo> CheckOnceAsync()
    {
        // 1. Primary: Rate-limit-free GitHub web redirect (never hits 60/hr unauthenticated API limit)
        try
        {
            using var handler = new HttpClientHandler { AllowAutoRedirect = false };
            using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"ElectronLinux/{CurrentVersion}");

            using var req = new HttpRequestMessage(HttpMethod.Head, FallbackReleaseUrl);
            using var resp = await http.SendAsync(req).ConfigureAwait(false);
            string? tag = ParseTagFromRedirectUrl(resp.Headers.Location?.ToString());
            if (!string.IsNullOrWhiteSpace(tag))
            {
                string cleanRemote = StripVersionSuffix(tag);
                if (Version.TryParse(cleanRemote, out var remoteVer) &&
                    Version.TryParse(CurrentVersion, out var localVer))
                {
                    if (remoteVer > localVer)
                    {
                        string normTag = tag.StartsWith('v') || tag.StartsWith('V') ? tag : $"v{cleanRemote}";
                        return new LinuxUpdateInfo(
                            true,
                            normTag,
                            $"https://github.com/{RepoSlug}/releases/tag/{normTag}",
                            $"https://github.com/{RepoSlug}/releases/download/{normTag}/Electron-Linux-x64.tar.gz");
                    }
                    return new LinuxUpdateInfo(false, tag, FallbackReleaseUrl);
                }
            }
        }
        catch { }

        // 2. Fallback: GitHub REST API
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd($"ElectronLinux/{CurrentVersion}");
            http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");

            string json = await http.GetStringAsync(LatestReleaseApi).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("tag_name", out var tagEl))
                return new LinuxUpdateInfo(false, "", FallbackReleaseUrl);

            string tag = (tagEl.GetString() ?? "").Trim();
            string url = doc.RootElement.TryGetProperty("html_url", out var urlEl)
                ? (urlEl.GetString() ?? FallbackReleaseUrl)
                : FallbackReleaseUrl;

            string? tarUrl = null;
            if (doc.RootElement.TryGetProperty("assets", out var assetsEl) &&
                assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var asset in assetsEl.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "") : "";
                    string dl = asset.TryGetProperty("browser_download_url", out var dEl) ? (dEl.GetString() ?? "") : "";
                    if (!string.IsNullOrWhiteSpace(dl) &&
                        name.EndsWith("Linux-x64.tar.gz", StringComparison.OrdinalIgnoreCase))
                    {
                        tarUrl = dl;
                        break;
                    }
                }
            }

            string cleanRemote = StripVersionSuffix(tag);
            if (Version.TryParse(cleanRemote, out var remoteVer) &&
                Version.TryParse(CurrentVersion, out var localVer) &&
                remoteVer > localVer)
            {
                string normTag = tag.StartsWith('v') || tag.StartsWith('V') ? tag : $"v{cleanRemote}";
                return new LinuxUpdateInfo(true, normTag, url, tarUrl);
            }
            return new LinuxUpdateInfo(false, tag, url);
        }
        catch (Exception ex)
        {
            return new LinuxUpdateInfo(false, "", FallbackReleaseUrl, ErrorMessage: $"Could not reach GitHub ({ex.Message}).");
        }
    }

    /// <summary>
    /// Downloads Electron-Linux-x64.tar.gz into /tmp, validates the ELF binary, and launches a
    /// detached POSIX updater script that waits for exit, atomically swaps the binary, and relaunches Electron.
    /// </summary>
    public static async Task<(bool Ok, string Message)> DownloadAndApplyUpdateAsync(
        LinuxUpdateInfo info,
        Action<string>? onStatus = null)
    {
        if (!OperatingSystem.IsLinux())
            return (false, "Linux in-app updater can only run on Linux.");

        if (RuntimeInformation.ProcessArchitecture != Architecture.X64)
            return (false, $"Self-updater only supports Linux x64 releases (current arch: {RuntimeInformation.ProcessArchitecture}).");

        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("APPIMAGE")))
            return (false, "AppImage installs cannot self-overwrite their read-only mount — download the new AppImage from GitHub Releases.");

        if (string.IsNullOrWhiteSpace(info.LinuxTarGzUrl))
            return (false, $"Release {info.LatestTag} does not include Electron-Linux-x64.tar.gz yet.");

        string? currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe))
            return (false, "Could not determine the current Electron executable path.");

        // Guard against running via `dotnet Electron.dll` during local dev
        if (Path.GetFileName(currentExe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
            return (false, "Running via `dotnet` — rebuild from source or install the standalone binary to self-update.");

        string appDir = Path.GetDirectoryName(currentExe)!;
        string exeName = Path.GetFileName(currentExe);
        string stageRoot = Path.Combine(Path.GetTempPath(), $"electron-update-{Guid.NewGuid():N}");
        string payloadDir = Path.Combine(stageRoot, "payload");
        Directory.CreateDirectory(payloadDir);
        bool keepStageForScript = false;

        try
        {
            onStatus?.Invoke($"Downloading {info.LatestTag}...");
            string tarPath = Path.Combine(stageRoot, "update.tar.gz");

            using (var http = new HttpClient { Timeout = TimeSpan.FromMinutes(3) })
            {
                http.DefaultRequestHeaders.UserAgent.ParseAdd($"ElectronLinux/{CurrentVersion}");
                using var resp = await http.GetAsync(info.LinuxTarGzUrl, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();

                long totalBytes = resp.Content.Headers.ContentLength ?? -1;
                await using var netStream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false);
                await using var fs = new FileStream(tarPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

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

            if (new FileInfo(tarPath).Length < 512 * 1024)
                return (false, "Downloaded Linux update archive was unexpectedly small or incomplete.");

            onStatus?.Invoke($"Extracting {info.LatestTag}...");
            using (var tarProc = Process.Start(new ProcessStartInfo
            {
                FileName = "tar",
                ArgumentList = { "-xzf", tarPath, "-C", payloadDir },
                UseShellExecute = false,
                RedirectStandardError = true,
            }))
            {
                if (tarProc == null)
                    return (false, "Failed to invoke tar to extract update.");
                var errTask = tarProc.StandardError.ReadToEndAsync();
                await tarProc.WaitForExitAsync().ConfigureAwait(false);
                _ = await errTask.ConfigureAwait(false);
                if (tarProc.ExitCode != 0)
                    return (false, $"Archive extraction failed (tar exit {tarProc.ExitCode}).");
            }

            string newBin = Path.Combine(payloadDir, "Electron");
            if (!File.Exists(newBin))
                return (false, "Downloaded archive is missing the Electron binary.");

            // Validate ELF header (0x7F 'E' 'L' 'F')
            var hdr = new byte[4];
            using (var check = File.OpenRead(newBin))
            {
                if (check.Read(hdr, 0, 4) < 4 || hdr[0] != 0x7F || hdr[1] != (byte)'E' || hdr[2] != (byte)'L' || hdr[3] != (byte)'F')
                    return (false, "Extracted Electron binary is not a valid Linux ELF executable.");
            }

            onStatus?.Invoke($"Installing {info.LatestTag}...");
            bool needsElevation = !CanWriteToDirectory(appDir);

            using (var chmod = Process.Start(new ProcessStartInfo { FileName = "chmod", ArgumentList = { "+x", newBin }, UseShellExecute = false }))
                chmod?.WaitForExit(3000);

            if (needsElevation)
            {
                // Run ONLY the privileged atomic binary install + daemon update under pkexec and wait for it,
                // then relaunch the desktop GUI as the current non-root user (preserving DISPLAY/WAYLAND_DISPLAY)!
                string installScript = Path.Combine(stageRoot, "install-elevated.sh");
                File.WriteAllText(installScript, BuildElevatedInstallScript());
                using (var chm = Process.Start(new ProcessStartInfo { FileName = "chmod", ArgumentList = { "+x", installScript }, UseShellExecute = false }))
                    chm?.WaitForExit(3000);

                var pkPsi = new ProcessStartInfo("pkexec")
                {
                    UseShellExecute = false,
                    RedirectStandardError = true,
                };
                pkPsi.ArgumentList.Add("/bin/sh");
                pkPsi.ArgumentList.Add(installScript);
                pkPsi.ArgumentList.Add(payloadDir);
                pkPsi.ArgumentList.Add(appDir);
                pkPsi.ArgumentList.Add(exeName);

                using var pk = Process.Start(pkPsi);
                if (pk == null) return (false, "Failed to start PolicyKit prompt.");
                var pkErrTask = pk.StandardError.ReadToEndAsync();
                await pk.WaitForExitAsync().ConfigureAwait(false);
                string pkErr = (await pkErrTask.ConfigureAwait(false)).Trim();
                if (pk.ExitCode is 126 or 127)
                    return (false, "Update authorization cancelled.");
                if (pk.ExitCode != 0)
                    return (false, $"Elevated update failed: {(string.IsNullOrEmpty(pkErr) ? $"exit {pk.ExitCode}" : pkErr)}");

                // Now relaunch as the current desktop user after this process exits
                string relaunchScript = Path.Combine(stageRoot, "relaunch-user.sh");
                File.WriteAllText(relaunchScript, BuildUserRelaunchScript());
                using (var chm2 = Process.Start(new ProcessStartInfo { FileName = "chmod", ArgumentList = { "+x", relaunchScript }, UseShellExecute = false }))
                    chm2?.WaitForExit(3000);

                keepStageForScript = true;
                Process.Start(new ProcessStartInfo("/bin/sh")
                {
                    ArgumentList = { relaunchScript, Environment.ProcessId.ToString(), stageRoot, Path.Combine(appDir, exeName) },
                    WorkingDirectory = Path.GetTempPath(),
                    UseShellExecute = false,
                });
                return (true, $"Installed {info.LatestTag} — restarting Electron...");
            }

            string scriptPath = Path.Combine(stageRoot, "apply-update.sh");
            File.WriteAllText(scriptPath, BuildUpdaterScript());
            using (var chmod2 = Process.Start(new ProcessStartInfo { FileName = "chmod", ArgumentList = { "+x", scriptPath }, UseShellExecute = false }))
                chmod2?.WaitForExit(3000);

            keepStageForScript = true;
            Process.Start(new ProcessStartInfo("/bin/sh")
            {
                ArgumentList = { scriptPath, Environment.ProcessId.ToString(), stageRoot, payloadDir, appDir, exeName },
                WorkingDirectory = Path.GetTempPath(),
                UseShellExecute = false,
            });
            return (true, $"Updating to {info.LatestTag} — Electron will restart in a moment...");
        }
        catch (Exception ex)
        {
            return (false, $"Update failed: {ex.Message}");
        }
        finally
        {
            if (!keepStageForScript)
            {
                try { Directory.Delete(stageRoot, recursive: true); } catch { }
            }
        }
    }

    internal static string StripVersionSuffix(string tag)
    {
        string s = (tag ?? "").Trim().TrimStart('v', 'V');
        int dash = s.IndexOfAny(new[] { '-', '+' });
        return dash > 0 ? s[..dash] : s;
    }

    private static string BuildElevatedInstallScript() =>
        """
        #!/bin/sh
        set -e
        PAYLOAD_DIR="$1"
        APP_DIR="$2"
        EXE_NAME="$3"

        TMP_TARGET="$APP_DIR/.${EXE_NAME}.new"
        cp -f "$PAYLOAD_DIR/Electron" "$TMP_TARGET"
        chmod +x "$TMP_TARGET"
        mv -f "$TMP_TARGET" "$APP_DIR/$EXE_NAME"

        if [ -f "$PAYLOAD_DIR/electron.png" ]; then
            cp -f "$PAYLOAD_DIR/electron.png" "$APP_DIR/electron.png" 2>/dev/null || true
        fi

        if [ -f /usr/local/bin/electron-daemon ] && [ -f /etc/systemd/system/electron-daemon.service ]; then
            install -m 755 "$PAYLOAD_DIR/Electron" /usr/local/bin/electron-daemon
            (chcon -t bin_t /usr/local/bin/electron-daemon 2>/dev/null || true)
            systemctl restart electron-daemon.service 2>/dev/null || true
        fi
        """;

    private static string BuildUserRelaunchScript() =>
        """
        #!/bin/sh
        TARGET_PID="$1"
        STAGE_ROOT="$2"
        TARGET_BIN="$3"

        i=0
        while [ "$i" -lt 40 ]; do
            kill -0 "$TARGET_PID" 2>/dev/null || break
            sleep 0.25
            i=$((i + 1))
        done

        nohup "$TARGET_BIN" >/dev/null 2>&1 &
        sleep 1
        rm -rf "$STAGE_ROOT" 2>/dev/null || true
        """;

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
        #!/bin/sh
        set -e
        TARGET_PID="$1"
        STAGE_ROOT="$2"
        PAYLOAD_DIR="$3"
        APP_DIR="$4"
        EXE_NAME="$5"

        i=0
        while [ "$i" -lt 40 ]; do
            kill -0 "$TARGET_PID" 2>/dev/null || break
            sleep 0.25
            i=$((i + 1))
        done

        TMP_TARGET="$APP_DIR/.${EXE_NAME}.new"
        cp -f "$PAYLOAD_DIR/Electron" "$TMP_TARGET"
        chmod +x "$TMP_TARGET"
        mv -f "$TMP_TARGET" "$APP_DIR/$EXE_NAME"

        if [ -f "$PAYLOAD_DIR/electron.png" ] && [ -w "$APP_DIR" ]; then
            cp -f "$PAYLOAD_DIR/electron.png" "$APP_DIR/electron.png" 2>/dev/null || true
        fi

        nohup "$APP_DIR/$EXE_NAME" >/dev/null 2>&1 &
        sleep 1
        rm -rf "$STAGE_ROOT" 2>/dev/null || true
        """;
}
