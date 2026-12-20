using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Text.Json;
using System.Threading.Tasks;

namespace ElectronLinux.Services;

public sealed record LinuxUpdateInfo(
    bool HasUpdate,
    string LatestTag,
    string Url,
    string? LinuxTarGzUrl = null);

/// <summary>
/// Ultra-lightweight one-shot GitHub release check + 1-click Linux in-app self-updater
/// (runs once ~4s after startup, zero background polling).
/// </summary>
public static class LinuxUpdateCheckService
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

    public static async Task<LinuxUpdateInfo> CheckOnceAsync()
    {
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

            string cleanRemote = tag.TrimStart('v', 'V');
            if (Version.TryParse(cleanRemote, out var remoteVer) &&
                Version.TryParse(CurrentVersion, out var localVer) &&
                remoteVer > localVer)
            {
                string normTag = tag.StartsWith('v') || tag.StartsWith('V') ? tag : $"v{cleanRemote}";
                return new LinuxUpdateInfo(true, normTag, url, tarUrl);
            }
        }
        catch
        {
            // Offline / rate-limited -> fail silently
        }
        return new LinuxUpdateInfo(false, "", FallbackReleaseUrl);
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
            var tarProc = Process.Start(new ProcessStartInfo
            {
                FileName = "tar",
                ArgumentList = { "-xzf", tarPath, "-C", payloadDir },
                UseShellExecute = false,
                RedirectStandardError = true,
            });
            if (tarProc == null)
                return (false, "Failed to invoke tar to extract update.");
            await tarProc.WaitForExitAsync().ConfigureAwait(false);
            if (tarProc.ExitCode != 0)
                return (false, $"Archive extraction failed (tar exit {tarProc.ExitCode}).");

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

            string scriptPath = Path.Combine(stageRoot, "apply-update.sh");
            File.WriteAllText(scriptPath, BuildUpdaterScript());

            var chmod = Process.Start(new ProcessStartInfo { FileName = "chmod", ArgumentList = { "+x", scriptPath, newBin }, UseShellExecute = false });
            chmod?.WaitForExit(3000);

            var psi = new ProcessStartInfo
            {
                FileName = needsElevation ? "pkexec" : "/bin/sh",
                WorkingDirectory = Path.GetTempPath(),
                UseShellExecute = false,
            };
            if (needsElevation)
                psi.ArgumentList.Add("/bin/sh");
            psi.ArgumentList.Add(scriptPath);
            psi.ArgumentList.Add(Environment.ProcessId.ToString());
            psi.ArgumentList.Add(stageRoot);
            psi.ArgumentList.Add(payloadDir);
            psi.ArgumentList.Add(appDir);
            psi.ArgumentList.Add(exeName);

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
