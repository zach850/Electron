using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using ElectronNative.Models;

namespace ElectronNative.Services;

/// <summary>
/// Real Unreal Engine 4/5 GameUserSettings.ini Config Optimizer!
/// 100% anti-cheat safe (edits the exact user config file the in-game Settings menu uses).
/// Always saves a byte-for-byte .electron-backup.ini before editing and offers 1-click Restore.
/// </summary>
public sealed class UeConfigOptimizerService
{
    private static readonly Dictionary<string, string> FriendlyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Discovery"] = "THE FINALS",
        ["FortniteGame"] = "Fortnite",
        ["VALORANT"] = "VALORANT",
        ["b1"] = "Black Myth: Wukong",
        ["Sandfall"] = "Clair Obscur: Expedition 33",
        ["TslGame"] = "PUBG: BATTLEGROUNDS",
        ["ReadyOrNot"] = "Ready or Not",
        ["AtomicHeart"] = "Atomic Heart",
        ["DeadIsland"] = "Dead Island 2",
        ["HellbladeGame"] = "Senua's Saga: Hellblade",
        ["SwGame"] = "Star Wars Jedi",
        ["ChainedTogether"] = "Chained Together",
        ["SMITE2Alpha"] = "SMITE 2",
        ["MultiVersus"] = "MultiVersus",
        ["RogueCompany"] = "Rogue Company",
        ["PortalWars"] = "Splitgate",
        ["Indiana"] = "The Outer Worlds",
        ["Oregon"] = "High On Life",
        ["Haze1"] = "A Way Out",
        ["ItTakesTwo"] = "It Takes Two",
        ["Hk_project"] = "Stray",
        ["MidnightGhostHunt"] = "Midnight Ghost Hunt",
        ["Marvel"] = "Marvel Rivals",
    };

    private static readonly HashSet<string> SkipFolders = new(StringComparer.OrdinalIgnoreCase)
    {
        "EpicGamesLauncher", "CrashReportClient", "UnrealEngine", "UnrealEngineLauncher",
    };

    public List<UeGameConfigInfo> ScanUeConfigs()
    {
        var results = new List<UeGameConfigInfo>();
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!Directory.Exists(localAppData)) return results;

        try
        {
            foreach (var appDir in Directory.EnumerateDirectories(localAppData))
            {
                string folderKey = Path.GetFileName(appDir);
                if (string.IsNullOrEmpty(folderKey) || SkipFolders.Contains(folderKey)) continue;

                string savedConfig = Path.Combine(appDir, "Saved", "Config");
                if (!Directory.Exists(savedConfig)) continue;

                string? iniPath = null;
                foreach (var plat in new[] { "WindowsClient", "Windows", "WindowsNoEditor", "WinGDK" })
                {
                    string candidate = Path.Combine(savedConfig, plat, "GameUserSettings.ini");
                    if (File.Exists(candidate) && new FileInfo(candidate).Length > 40)
                    {
                        iniPath = candidate;
                        break;
                    }
                }
                if (iniPath == null) continue;

                var parsed = ParseConfigSummary(folderKey, iniPath);
                if (parsed != null) results.Add(parsed);
            }
        }
        catch { }

        return results
            .OrderByDescending(c => FriendlyNames.ContainsKey(c.FolderKey))
            .ThenBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public UeGameConfigInfo? FindConfigForGame(string? gameName, string? exeName, IReadOnlyList<UeGameConfigInfo> configs)
    {
        if (configs.Count == 0) return null;
        if (!string.IsNullOrWhiteSpace(gameName))
        {
            var exact = configs.FirstOrDefault(c => c.DisplayName.Equals(gameName, StringComparison.OrdinalIgnoreCase));
            if (exact != null) return exact;
        }
        if (!string.IsNullOrWhiteSpace(exeName))
        {
            string stem = exeName.Replace(".exe", "", StringComparison.OrdinalIgnoreCase)
                                 .Replace("-Win64-Shipping", "", StringComparison.OrdinalIgnoreCase)
                                 .Replace("-d", "", StringComparison.OrdinalIgnoreCase);
            var byStem = configs.FirstOrDefault(c =>
                c.FolderKey.Equals(stem, StringComparison.OrdinalIgnoreCase) ||
                c.FolderKey.StartsWith(stem, StringComparison.OrdinalIgnoreCase));
            if (byStem != null) return byStem;
        }
        return null;
    }

    private static UeGameConfigInfo? ParseConfigSummary(string folderKey, string iniPath)
    {
        try
        {
            string[] lines = File.ReadAllLines(iniPath);
            int shadow = -1, gi = -1, effects = -1, tex = -1;
            foreach (var raw in lines)
            {
                string l = raw.Trim();
                if (l.StartsWith("sg.ShadowQuality=", StringComparison.OrdinalIgnoreCase))
                    int.TryParse(l.Split('=')[1], out shadow);
                else if (l.StartsWith("sg.GlobalIlluminationQuality=", StringComparison.OrdinalIgnoreCase))
                    int.TryParse(l.Split('=')[1], out gi);
                else if (l.StartsWith("sg.EffectsQuality=", StringComparison.OrdinalIgnoreCase))
                    int.TryParse(l.Split('=')[1], out effects);
                else if (l.StartsWith("sg.TextureQuality=", StringComparison.OrdinalIgnoreCase))
                    int.TryParse(l.Split('=')[1], out tex);
            }

            string displayName = FriendlyNames.TryGetValue(folderKey, out var nice) ? nice : folderKey;
            string Q(int v) => v switch { 0 => "Low", 1 => "Med", 2 => "High", >= 3 => "Epic", _ => "—" };

            string summary = shadow >= 0 || tex >= 0
                ? $"Shadows: {Q(shadow)} • GI: {Q(gi)} • Effects: {Q(effects)} • Textures: {Q(tex)}"
                : "UE Config detected (click Apply to write ScalabilityGroups)";

            return new UeGameConfigInfo
            {
                FolderKey = folderKey,
                DisplayName = displayName,
                IniPath = iniPath,
                HasBackup = File.Exists(iniPath + ".electron-backup.ini"),
                CurrentSummary = summary,
                ShadowQuality = shadow,
                GiQuality = gi,
                EffectsQuality = effects,
                TextureQuality = tex,
            };
        }
        catch { return null; }
    }

    public (bool Ok, string Message) ApplyGoalToIni(UeGameConfigInfo config, string goal, int gpuVramMb)
    {
        if (!File.Exists(config.IniPath))
            return (false, "GameUserSettings.ini was not found on disk.");

        try
        {
            // Always preserve original backup once (never overwrite original user backup!)
            string backupPath = config.IniPath + ".electron-backup.ini";
            if (!File.Exists(backupPath))
            {
                File.Copy(config.IniPath, backupPath, overwrite: false);
            }

            bool lowVram = gpuVramMb > 0 && gpuVramMb <= 8500;
            Dictionary<string, string> updates = goal switch
            {
                "max-fps" => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["sg.ViewDistanceQuality"] = "1",
                    ["sg.AntiAliasingQuality"] = "0",
                    ["sg.ShadowQuality"] = "0",
                    ["sg.GlobalIlluminationQuality"] = "0",
                    ["sg.ReflectionQuality"] = "0",
                    ["sg.PostProcessQuality"] = "0",
                    ["sg.TextureQuality"] = "1",
                    ["sg.EffectsQuality"] = "0",
                    ["sg.FoliageQuality"] = "0",
                    ["sg.ShadingQuality"] = "0",
                    ["bUseVSync"] = "False",
                },
                "best-graphics" => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
                {
                    ["sg.ViewDistanceQuality"] = "3",
                    ["sg.AntiAliasingQuality"] = "3",
                    ["sg.ShadowQuality"] = "3",
                    ["sg.GlobalIlluminationQuality"] = "3",
                    ["sg.ReflectionQuality"] = "2",
                    ["sg.PostProcessQuality"] = "2",
                    ["sg.TextureQuality"] = lowVram ? "2" : "3",
                    ["sg.EffectsQuality"] = "3",
                    ["sg.FoliageQuality"] = "2",
                    ["sg.ShadingQuality"] = "3",
                    ["bUseVSync"] = "False",
                },
                _ => new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) // balanced
                {
                    ["sg.ViewDistanceQuality"] = "2",
                    ["sg.AntiAliasingQuality"] = "2",
                    ["sg.ShadowQuality"] = "2",
                    ["sg.GlobalIlluminationQuality"] = "1",
                    ["sg.ReflectionQuality"] = "1",
                    ["sg.PostProcessQuality"] = "1",
                    ["sg.TextureQuality"] = "2",
                    ["sg.EffectsQuality"] = "2",
                    ["sg.FoliageQuality"] = "1",
                    ["sg.ShadingQuality"] = "2",
                    ["bUseVSync"] = "False",
                },
            };

            var lines = File.ReadAllLines(config.IniPath).ToList();
            var appliedKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int scalabilityHeaderIdx = -1;

            for (int i = 0; i < lines.Count; i++)
            {
                string trimmed = lines[i].Trim();
                if (trimmed.Equals("[ScalabilityGroups]", StringComparison.OrdinalIgnoreCase))
                    scalabilityHeaderIdx = i;

                int eq = trimmed.IndexOf('=');
                if (eq <= 0) continue;
                string key = trimmed[..eq].Trim();
                if (updates.TryGetValue(key, out var newVal))
                {
                    lines[i] = $"{key}={newVal}";
                    appliedKeys.Add(key);
                }
            }

            // Append any missing sg.* keys cleanly under [ScalabilityGroups]
            var missingSg = updates.Where(kv => kv.Key.StartsWith("sg.", StringComparison.OrdinalIgnoreCase) && !appliedKeys.Contains(kv.Key)).ToList();
            if (missingSg.Count > 0)
            {
                if (scalabilityHeaderIdx < 0)
                {
                    lines.Add("");
                    lines.Add("[ScalabilityGroups]");
                    scalabilityHeaderIdx = lines.Count - 1;
                }
                int insertPos = scalabilityHeaderIdx + 1;
                foreach (var kv in missingSg)
                {
                    lines.Insert(insertPos++, $"{kv.Key}={kv.Value}");
                }
            }

            // Handle read-only attribute cleanly if user/game marked it read-only
            var attrs = File.GetAttributes(config.IniPath);
            bool wasReadOnly = attrs.HasFlag(FileAttributes.ReadOnly);
            if (wasReadOnly) File.SetAttributes(config.IniPath, attrs & ~FileAttributes.ReadOnly);

            File.WriteAllLines(config.IniPath, lines, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            if (wasReadOnly) File.SetAttributes(config.IniPath, attrs);

            string goalNice = goal == "max-fps" ? "Max FPS" : (goal == "best-graphics" ? "Best Graphics" : "Balanced");
            return (true, $"Wrote {goalNice} directly to {config.DisplayName}'s GameUserSettings.ini (original backed up — takes effect on next game launch!).");
        }
        catch (Exception ex)
        {
            return (false, $"Failed to write config: {ex.Message}");
        }
    }

    public (bool Ok, string Message) RestoreBackup(UeGameConfigInfo config)
    {
        string backupPath = config.IniPath + ".electron-backup.ini";
        if (!File.Exists(backupPath))
            return (false, $"No backup found for {config.DisplayName}.");

        try
        {
            var attrs = File.GetAttributes(config.IniPath);
            if (attrs.HasFlag(FileAttributes.ReadOnly))
                File.SetAttributes(config.IniPath, attrs & ~FileAttributes.ReadOnly);

            File.Copy(backupPath, config.IniPath, overwrite: true);
            File.Delete(backupPath);
            return (true, $"Restored original GameUserSettings.ini for {config.DisplayName}.");
        }
        catch (Exception ex)
        {
            return (false, $"Restore failed: {ex.Message}");
        }
    }
}
