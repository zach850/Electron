using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ElectronLinux.Models;

namespace ElectronLinux.Services;

/// <summary>
/// Lightweight Linux per-game GPU profile auto-switcher via /proc cmdline matching.
/// Works for both native Linux titles AND Windows games running under Steam Proton / Wine!
/// Every game defaults cleanly to Stock unless customized on the Games tab.
/// </summary>
public sealed class LinuxPerGameProfileService
{
    private readonly LinuxGpuService _gpu;
    private readonly LinuxSettingsStore _store;
    private readonly Action<string>? _onProfileApplied;

    private List<LinuxGameInfo> _games = new();
    private string? _activeGameKey;
    private string? _activeGameName;
    private string? _activeProfileId;
    private string _preGameProfileId = "stock";

    public bool IsSessionActive => !string.IsNullOrEmpty(_activeGameKey);
    public string? ActiveGameName => _activeGameName;
    public string? ActiveProfileId => _activeProfileId;

    public event Action<string>? ProfileAutoApplied;

    public LinuxPerGameProfileService(LinuxGpuService gpu, LinuxSettingsStore store, Action<string>? onProfileApplied = null)
    {
        _gpu = gpu;
        _store = store;
        _onProfileApplied = onProfileApplied;
    }

    public void UpdateGames(List<LinuxGameInfo> games) => _games = games ?? new();

    public static string GetGameKey(LinuxGameInfo game) =>
        !string.IsNullOrWhiteSpace(game.AppId) ? $"steam:{game.AppId}" : game.Name;

    public string GetAssignedProfileId(LinuxGameInfo game)
    {
        string key = GetGameKey(game);
        if (_store.Settings.PerGameProfiles.TryGetValue(key, out var prof) && !string.IsNullOrWhiteSpace(prof))
        {
            // Guard against orphaned deleted custom profile IDs
            if (prof.StartsWith("custom-", StringComparison.OrdinalIgnoreCase) &&
                !_store.Settings.CustomProfiles.Any(c => c.Id.Equals(prof, StringComparison.OrdinalIgnoreCase)))
                return "stock";
            return prof;
        }
        return "stock";
    }

    public void SetAssignedProfileId(LinuxGameInfo game, string profileId)
    {
        string key = GetGameKey(game);
        if (string.IsNullOrWhiteSpace(profileId) || profileId.Equals("stock", StringComparison.OrdinalIgnoreCase))
            _store.Settings.PerGameProfiles.Remove(key);
        else
            _store.Settings.PerGameProfiles[key] = profileId;
        _store.Save();
    }

    /// <summary>
    /// Matches a running process cmdline (native or Proton/Wine) against configured per-game profiles.
    /// </summary>
    public LinuxGameInfo? MatchCmdlineToCustomizedGame(string cmdline)
    {
        if (string.IsNullOrWhiteSpace(cmdline) || _store.Settings.PerGameProfiles.Count == 0)
            return null;

        foreach (var g in _games)
        {
            string assigned = GetAssignedProfileId(g);
            if (assigned.Equals("stock", StringComparison.OrdinalIgnoreCase)) continue;

            if (!string.IsNullOrWhiteSpace(g.InstallDir) &&
                cmdline.Contains(g.InstallDir, StringComparison.OrdinalIgnoreCase))
                return g;

            string dirName = Path.GetFileName(g.InstallDir.TrimEnd('/', '\\'));
            if (dirName.Length >= 4 && cmdline.Contains(dirName, StringComparison.OrdinalIgnoreCase))
                return g;
        }
        return null;
    }

    /// <summary>
    /// Polls /proc/[pid]/cmdline cheaply only when at least one game has a custom profile assigned.
    /// </summary>
    public void PollTick()
    {
        if (!OperatingSystem.IsLinux()) return;
        if (_store.Settings.PerGameProfiles.Count == 0 && !IsSessionActive) return;

        LinuxGameInfo? matched = null;
        try
        {
            foreach (var dir in Directory.EnumerateDirectories("/proc"))
            {
                string pidStr = Path.GetFileName(dir);
                if (pidStr.Length == 0 || !char.IsDigit(pidStr[0])) continue;
                string cmdFile = Path.Combine(dir, "cmdline");
                try
                {
                    if (!File.Exists(cmdFile)) continue;
                    string raw = File.ReadAllText(cmdFile).Replace('\0', ' ');
                    if (raw.Length < 4) continue;
                    var hit = MatchCmdlineToCustomizedGame(raw);
                    if (hit != null)
                    {
                        matched = hit;
                        break;
                    }
                }
                catch { }
            }
        }
        catch { }

        if (matched != null)
        {
            string key = GetGameKey(matched);
            if (_activeGameKey != key)
            {
                if (!IsSessionActive)
                    _preGameProfileId = _store.Settings.ActiveProfileId;

                string targetProf = GetAssignedProfileId(matched);
                ApplyProfileById(targetProf);
                _activeGameKey = key;
                _activeGameName = matched.Name;
                _activeProfileId = targetProf;
            }
        }
        else if (IsSessionActive)
        {
            // Game exited -> cleanly revert to pre-game profile (Stock by default)
            ApplyProfileById(_preGameProfileId);
            _activeGameKey = null;
            _activeGameName = null;
            _activeProfileId = null;
        }
    }

    private void ApplyProfileById(string profileId)
    {
        if (!LinuxEnvironment.IsRoot()) return;
        var res = _gpu.ApplyProfile(profileId, _store.Settings.CustomProfiles);
        if (res.Ok)
        {
            _onProfileApplied?.Invoke(profileId);
            ProfileAutoApplied?.Invoke(profileId);
        }
    }
}
