using System;
using System.Collections.Generic;
using System.Linq;

namespace ElectronShared;

/// <summary>
/// Shared platform-independent statistics, empirical V/F knee solver, and game-goal helpers
/// used by both Windows (ProfileDiffService) and Linux (LinuxProfileDiffService).
/// </summary>
public static class ProfileDiffMath
{
    public readonly record struct VfBinPoint(double VoltageMv, double BaseClockMhz, double Watts);

    public readonly record struct KneedleResult(
        int KneeVoltageMv,
        int KneeBaseClockMhz,
        double KneeWatts,
        double PreKneeWattsPer15Mhz,
        double PostKneeWattsPer15Mhz,
        int PopulatedBins);

    private static readonly Dictionary<string, string> KnownGameAliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["bf6"] = "Battlefield 6",
        ["bf2042"] = "Battlefield 2042",
        ["cs2"] = "Counter-Strike 2",
        ["cod"] = "Call of Duty",
        ["overwatch"] = "Overwatch 2",
        ["r5apex"] = "Apex Legends",
        ["r5apex_dx12"] = "Apex Legends",
        ["discovery"] = "THE FINALS",
        ["discovery-d"] = "THE FINALS",
        ["cyberpunk2077"] = "Cyberpunk 2077",
        ["eldenring"] = "Elden Ring",
        ["rdr2"] = "Red Dead Redemption 2",
        ["bg3"] = "Baldur's Gate 3",
        ["bg3_dx11"] = "Baldur's Gate 3",
        ["helldivers2"] = "Helldivers 2",
        ["dota2"] = "Dota 2",
    };

    public static string CanonicalizeAlias(string normalizedToken) =>
        string.IsNullOrWhiteSpace(normalizedToken)
            ? ""
            : KnownGameAliases.TryGetValue(normalizedToken, out var title) ? title : normalizedToken;

    public static string RecommendDefaultGoal(string normalizedGame)
    {
        if (string.IsNullOrWhiteSpace(normalizedGame)) return "balanced";
        if (normalizedGame.Contains("Overwatch", StringComparison.OrdinalIgnoreCase) ||
            normalizedGame.Contains("Counter-Strike", StringComparison.OrdinalIgnoreCase) ||
            normalizedGame.Contains("CS2", StringComparison.OrdinalIgnoreCase) ||
            normalizedGame.Contains("VALORANT", StringComparison.OrdinalIgnoreCase) ||
            normalizedGame.Contains("Battlefield", StringComparison.OrdinalIgnoreCase) ||
            normalizedGame.Contains("Apex", StringComparison.OrdinalIgnoreCase) ||
            normalizedGame.Contains("Call of Duty", StringComparison.OrdinalIgnoreCase) ||
            normalizedGame.Contains("Fortnite", StringComparison.OrdinalIgnoreCase) ||
            normalizedGame.Contains("Rainbow Six", StringComparison.OrdinalIgnoreCase) ||
            normalizedGame.Contains("FINALS", StringComparison.OrdinalIgnoreCase) ||
            normalizedGame.Contains("Marvel Rivals", StringComparison.OrdinalIgnoreCase) ||
            normalizedGame.Contains("Rocket League", StringComparison.OrdinalIgnoreCase) ||
            normalizedGame.Contains("PUBG", StringComparison.OrdinalIgnoreCase))
            return "competitive";
        return "balanced";
    }

    public static string NormalizeGoal(string? goal, string normalizedGame)
    {
        if (string.IsNullOrWhiteSpace(goal)) return RecommendDefaultGoal(normalizedGame);
        return goal.Trim().ToLowerInvariant() switch
        {
            "whisper" or "quiet" or "silent" or "cool" => "whisper",
            "competitive" or "comp" or "esports" or "max" or "max-fps" => "competitive",
            "balanced" => "balanced",
            _ => RecommendDefaultGoal(normalizedGame),
        };
    }

    public static int Snap15(int mhz) => (int)(Math.Round(mhz / 15.0) * 15);

    public static string ShortGameTag(string gameName, string normalizedToken)
    {
        if (gameName.Contains("Battlefield 6", StringComparison.OrdinalIgnoreCase)) return "BF6";
        if (gameName.Contains("Overwatch", StringComparison.OrdinalIgnoreCase)) return "OW";
        if (gameName.Contains("Counter-Strike 2", StringComparison.OrdinalIgnoreCase)) return "CS2";
        if (gameName.Contains("Cyberpunk", StringComparison.OrdinalIgnoreCase)) return "CP2077";
        if (gameName.Contains("Silent Hill 2", StringComparison.OrdinalIgnoreCase)) return "SH2";
        return normalizedToken.Length <= 12 ? normalizedToken : normalizedToken[..12].Trim();
    }

    public static KneedleResult? SolveKneedleKnee(
        IReadOnlyList<VfBinPoint> orderedBins,
        double minVoltageSpanMv,
        double minWattSpan,
        double minClockSpanMhz)
    {
        if (orderedBins.Count < 3) return null;

        double minV = orderedBins[0].VoltageMv;
        double maxV = orderedBins[^1].VoltageMv;
        double minW = orderedBins.Min(b => b.Watts);
        double maxW = orderedBins.Max(b => b.Watts);
        double minF = orderedBins.Min(b => b.BaseClockMhz);
        double maxF = orderedBins.Max(b => b.BaseClockMhz);

        if ((minVoltageSpanMv > 0 && (maxV - minV) < minVoltageSpanMv) ||
            (maxW - minW) < minWattSpan ||
            (maxF - minF) < minClockSpanMhz)
            return null;

        int bestIdx = 1;
        double bestScore = double.NegativeInfinity;
        for (int i = 1; i < orderedBins.Count - 1; i++)
        {
            double xW = (orderedBins[i].Watts - minW) / (maxW - minW);
            double yF = (orderedBins[i].BaseClockMhz - minF) / (maxF - minF);
            double curvature = yF - xW;
            if (curvature > bestScore)
            {
                bestScore = curvature;
                bestIdx = i;
            }
        }

        var knee = orderedBins[bestIdx];
        var low = orderedBins[0];
        var high = orderedBins[^1];

        double preDf = Math.Max(15.0, knee.BaseClockMhz - low.BaseClockMhz);
        double preDw = Math.Max(0.0, knee.Watts - low.Watts);
        double postDf = Math.Max(15.0, high.BaseClockMhz - knee.BaseClockMhz);
        double postDw = Math.Max(0.0, high.Watts - knee.Watts);

        return new KneedleResult(
            KneeVoltageMv: (int)Math.Round(knee.VoltageMv),
            KneeBaseClockMhz: (int)Math.Round(knee.BaseClockMhz),
            KneeWatts: Math.Round(knee.Watts, 1),
            PreKneeWattsPer15Mhz: Math.Round((preDw / preDf) * 15.0, 1),
            PostKneeWattsPer15Mhz: Math.Round((postDw / postDf) * 15.0, 1),
            PopulatedBins: orderedBins.Count);
    }

    public static double? ComputeBlockWelchT(
        double meanA, double varA, int nA,
        double meanB, double varB, int nB,
        out double critT)
    {
        critT = 1.96;
        if (nA < 3 || nB < 3) return null;
        double va = varA / nA;
        double vb = varB / nB;
        double se2 = va + vb;
        if (se2 <= 1e-6)
        {
            double diffPct = Math.Abs(meanA - meanB) / Math.Max(1.0, meanB);
            return diffPct >= 0.02 ? (meanA >= meanB ? 3.5 : -3.5) : 0.0;
        }
        double dfDen = (va * va / Math.Max(1, nA - 1)) + (vb * vb / Math.Max(1, nB - 1));
        double df = dfDen > 1e-9 ? (se2 * se2) / dfDen : Math.Min(nA, nB) - 1;
        critT = TwoTailedTCrit95(df);
        return (meanA - meanB) / Math.Sqrt(se2);
    }

    public static double? ComputeEffectiveWelchT(
        double meanA, double varA, int nA,
        double meanB, double varB, int nB,
        out double critT)
    {
        critT = 1.96;
        if (nA < 15 || nB < 15) return null;
        double nEffA = Math.Max(3.0, nA / 3.0);
        double nEffB = Math.Max(3.0, nB / 3.0);
        double se2 = (varA / nEffA) + (varB / nEffB);
        if (se2 <= 1e-6)
        {
            double diffPct = Math.Abs(meanA - meanB) / Math.Max(1.0, meanB);
            return diffPct >= 0.02 ? (meanA >= meanB ? 3.0 : -3.0) : 0.0;
        }
        critT = TwoTailedTCrit95(Math.Max(4.0, Math.Min(nEffA, nEffB) - 1.0));
        return (meanA - meanB) / Math.Sqrt(se2);
    }

    public static double TwoTailedTCrit95(double df) => df switch
    {
        <= 2 => 4.30,
        <= 3 => 3.18,
        <= 4 => 2.78,
        <= 5 => 2.57,
        <= 6 => 2.45,
        <= 8 => 2.31,
        <= 10 => 2.23,
        <= 15 => 2.13,
        <= 20 => 2.09,
        <= 30 => 2.04,
        _ => 1.96,
    };
}
