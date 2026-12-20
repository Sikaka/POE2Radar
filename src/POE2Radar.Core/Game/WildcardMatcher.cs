namespace POE2Radar.Core.Game;

/// <summary>
/// Case-insensitive glob matcher and path normalizer for PoE2 area codes and terrain tile paths.
/// Supports <c>*</c> (any sequence of characters) and <c>?</c> (single character) wildcards.
/// </summary>
public static class WildcardMatcher
{
    /// <summary>
    /// Strip coordinate/variant suffixes after <c>:</c> (e.g. <c>.tdtx:2-y:1</c>) and normalize
    /// <c>.tdtx</c> extensions to <c>.tdt</c> so tile paths from different sources compare uniformly.
    /// </summary>
    public static string NormalizeTilePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        var trimmed = path.Trim();
        var colonIdx = trimmed.IndexOf(':');
        var clean = colonIdx >= 0 ? trimmed[..colonIdx] : trimmed;
        if (clean.EndsWith(".tdtx", StringComparison.OrdinalIgnoreCase))
            clean = string.Concat(clean.AsSpan(0, clean.Length - 5), ".tdt");
        return clean;
    }

    public static bool HasWildcard(string? pattern) =>
        !string.IsNullOrEmpty(pattern) && (pattern.IndexOf('*') >= 0 || pattern.IndexOf('?') >= 0);

    /// <summary>
    /// Match <paramref name="areaCode"/> against an area key that may be exact (e.g. <c>G1_2</c>)
    /// or contain wildcards (e.g. <c>MapSunTemple*</c>, <c>Sanctum*</c>).
    /// </summary>
    public static bool MatchesArea(string areaCode, string areaPattern)
    {
        if (string.IsNullOrEmpty(areaCode) || string.IsNullOrEmpty(areaPattern)) return false;
        return HasWildcard(areaPattern)
            ? IsLikeMatch(areaCode, areaPattern)
            : string.Equals(areaCode, areaPattern, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Iterative case-insensitive wildcard match supporting <c>*</c> and <c>?</c> without regex overhead.
    /// </summary>
    public static bool IsLikeMatch(string? input, string? pattern)
    {
        if (input is null || pattern is null) return false;
        int s = 0, p = 0, starIdx = -1, matchIdx = 0;
        while (s < input.Length)
        {
            if (p < pattern.Length && (pattern[p] == '?' ||
                char.ToUpperInvariant(pattern[p]) == char.ToUpperInvariant(input[s])))
            {
                s++;
                p++;
            }
            else if (p < pattern.Length && pattern[p] == '*')
            {
                starIdx = p;
                matchIdx = s;
                p++;
            }
            else if (starIdx != -1)
            {
                p = starIdx + 1;
                matchIdx++;
                s = matchIdx;
            }
            else
            {
                return false;
            }
        }

        while (p < pattern.Length && pattern[p] == '*')
            p++;

        return p == pattern.Length;
    }
}
