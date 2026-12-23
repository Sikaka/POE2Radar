namespace POE2Radar.Core.Game;

/// <summary>Bundled Traditional &amp; Simplified Chinese item-name aliases for English market lookup.</summary>
public static class LocalizedItemNames
{
    public static string ToEnglish(string name)
    {
        var trimmed = name.Trim();
        // Typical English-client lookups need no translation table initialization.
        if (!trimmed.Any(c => c is >= '\u3400' and <= '\u9fff')) return trimmed;
        return GameLocale.ItemNameToEnglish(trimmed) ?? trimmed;
    }
}
