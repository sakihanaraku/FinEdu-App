namespace FinEduApp;

/// <summary>
/// Display rules for DeepSeek API keys: only the first 6 characters may ever be shown in the clear;
/// everything after them collapses into a fixed-length run of bullets so the real length stays hidden.
/// Pure functions so the rules can be checked by tests/StudyChecks.
/// </summary>
internal static class KeyMask
{
    public const int VisiblePrefix = 6;
    public const int MaskLength = 8;
    public const char MaskChar = '\u2022';

    /// <summary>Trimmed input, or null when nothing is left.</summary>
    public static string? Clean(string? raw)
    {
        if (raw == null) return null;
        var trimmed = raw.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    /// <summary>Preview of a key string: first 6 characters, then a fixed-width mask when longer.</summary>
    public static string? Preview(string? key)
    {
        var value = Clean(key);
        return value == null ? null : Preview(value.Length, i => value[i]);
    }

    /// <summary>
    /// Preview built from a character accessor so a secure buffer can be masked without ever
    /// materialising the whole secret as a string. Only indices below VisiblePrefix are read.
    /// </summary>
    public static string? Preview(int length, Func<int, char> charAt, int visiblePrefix = VisiblePrefix)
    {
        if (length <= 0) return null;
        var visible = Math.Min(length, visiblePrefix);
        var hidden = length > visiblePrefix ? MaskLength : 0;
        var chars = new char[visible + hidden];
        for (var i = 0; i < visible; i++) chars[i] = charAt(i);
        for (var i = visible; i < chars.Length; i++) chars[i] = MaskChar;
        return new string(chars);
    }
}
