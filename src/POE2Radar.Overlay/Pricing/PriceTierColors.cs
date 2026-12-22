namespace POE2Radar.Overlay.Pricing;

/// <summary>Currency-relative price colors adapted from xmrea's PR #25.</summary>
public static class PriceTierColors
{
    public static uint Color(double exalted, double exaltedPerChaos, double exaltedPerDivine, bool lowConfidence = false)
    {
        if (!double.IsFinite(exalted) || exalted <= 0) return 0;
        if (lowConfidence) return 0xFF8C8C8Cu;
        if (!double.IsFinite(exaltedPerChaos) || !double.IsFinite(exaltedPerDivine) ||
            exaltedPerChaos <= 1 || exaltedPerDivine <= exaltedPerChaos) return 0;
        var jackpotDivines = Math.Clamp(Math.Round(exaltedPerDivine / exaltedPerChaos), 5, 50);
        if (exalted >= jackpotDivines * exaltedPerDivine) return 0xFFFF4DFFu;
        if (exalted >= exaltedPerDivine) return 0xFF00F0FFu;
        if (exalted >= 4 * exaltedPerChaos) return 0xFFFFD43Bu;
        if (exalted >= exaltedPerChaos) return 0xFF5BB86Au;
        return 0xFF8C8C8Cu;
    }
}
