using System.Text.RegularExpressions;

namespace WeldPointChecker.Core.Analysis;

/// <summary>
/// Per-project replacement for the hard-coded JBI static-analysis vocabulary. Every role has
/// a working default (the Yaskawa syntax used so far); engineers can rename the keywords,
/// add more count instructions, and declare which line prefixes mean "commented / disabled".
/// </summary>
public sealed class StaticAnalysisRules
{
    public const string DefaultCallKeyword = "CALL";
    public const string DefaultSwitchKeyword = "SWITCH";
    public const string DefaultCaseKeyword = "CASE";
    public const string DefaultBranchKeyword = "DEFAULT";
    public const string DefaultEndSwitchKeyword = "ENDSWITCH";
    public const string DefaultCountInstruction = "SVSPOTMOV";
    public const string DefaultQuoteCommentPrefix = "'";
    public const string DefaultCommCommentPrefix = "COMM";

    public string CallKeyword { get; set; } = DefaultCallKeyword;
    public string SwitchKeyword { get; set; } = DefaultSwitchKeyword;
    public string CaseKeyword { get; set; } = DefaultCaseKeyword;
    public string DefaultKeyword { get; set; } = DefaultBranchKeyword;
    public string EndSwitchKeyword { get; set; } = DefaultEndSwitchKeyword;
    public List<string> CountInstructions { get; set; } = [DefaultCountInstruction];
    public List<string> CommentPrefixes { get; set; } = [DefaultQuoteCommentPrefix, DefaultCommCommentPrefix];

    public static StaticAnalysisRules Default => new();

    /// <summary>A detached, normalized copy safe to hand to a background analysis.</summary>
    public StaticAnalysisRules CloneNormalized()
    {
        var copy = new StaticAnalysisRules
        {
            CallKeyword = CallKeyword,
            SwitchKeyword = SwitchKeyword,
            CaseKeyword = CaseKeyword,
            DefaultKeyword = DefaultKeyword,
            EndSwitchKeyword = EndSwitchKeyword,
            CountInstructions = CountInstructions is null ? [] : [.. CountInstructions],
            CommentPrefixes = CommentPrefixes is null ? [] : [.. CommentPrefixes]
        };
        copy.Normalize();
        return copy;
    }

    public void Normalize()
    {
        CallKeyword = NormalizeKeyword(CallKeyword, DefaultCallKeyword);
        SwitchKeyword = NormalizeKeyword(SwitchKeyword, DefaultSwitchKeyword);
        CaseKeyword = NormalizeKeyword(CaseKeyword, DefaultCaseKeyword);
        DefaultKeyword = NormalizeKeyword(DefaultKeyword, DefaultBranchKeyword);
        EndSwitchKeyword = NormalizeKeyword(EndSwitchKeyword, DefaultEndSwitchKeyword);
        CountInstructions = NormalizeList(
            CountInstructions, [DefaultCountInstruction], NormalizeInstruction);
        CommentPrefixes = NormalizeList(
            CommentPrefixes, [DefaultQuoteCommentPrefix, DefaultCommCommentPrefix],
            NormalizeCommentPrefix);

        // The five keywords play different parser roles; an accidental collision is not a
        // usable configuration. Keep the other roles and restore only the collided default.
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CallKeyword = UniqueKeyword(CallKeyword, DefaultCallKeyword, used);
        SwitchKeyword = UniqueKeyword(SwitchKeyword, DefaultSwitchKeyword, used);
        CaseKeyword = UniqueKeyword(CaseKeyword, DefaultCaseKeyword, used);
        DefaultKeyword = UniqueKeyword(DefaultKeyword, DefaultBranchKeyword, used);
        EndSwitchKeyword = UniqueKeyword(EndSwitchKeyword, DefaultEndSwitchKeyword, used);
    }

    public static bool IsValidKeyword(string? value)
    {
        string text = value?.Trim() ?? "";
        return text.Length is > 0 and <= 64 && text.All(IsAsciiWordChar);
    }

    public static string NormalizeKeyword(string? value, string fallback)
    {
        string text = value?.Trim() ?? "";
        return IsValidKeyword(text) ? text.ToUpperInvariant() : fallback;
    }

    public static string? NormalizeInstruction(string? value)
    {
        string text = value?.Trim() ?? "";
        return IsValidKeyword(text) ? text.ToUpperInvariant() : null;
    }

    public static string? NormalizeCommentPrefix(string? value)
    {
        string text = value?.Trim() ?? "";
        if (text.Length is 0 or > 32 || text.Any(char.IsControl)) return null;
        return text;
    }

    /// <summary>
    /// True when the trimmed line begins with any configured comment/disable prefix.
    /// Word-like prefixes (for example COMM) must end at a word boundary, so COMMENTED is
    /// still ordinary program text. Symbol prefixes (for example ' or //) match directly.
    /// </summary>
    public bool TryStripCommentPrefix(string trimmedLine, out string remainder)
    {
        foreach (string prefix in CommentPrefixes)
        {
            if (prefix.Length == 0 ||
                !trimmedLine.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                continue;
            if (prefix.Length < trimmedLine.Length &&
                IsAsciiWordChar(prefix[^1]) &&
                IsAsciiWordChar(trimmedLine[prefix.Length]))
                continue;
            remainder = trimmedLine[prefix.Length..].TrimStart();
            return true;
        }
        remainder = trimmedLine;
        return false;
    }

    public bool IsCommentLine(string trimmedLine) => TryStripCommentPrefix(trimmedLine, out _);

    internal static Regex KeywordRegex(string keyword, string suffix) =>
        new($@"^\s*{Regex.Escape(keyword)}(?![A-Za-z0-9_]){suffix}",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool StartsWithInstruction(string trimmedLine, string instruction) =>
        trimmedLine.StartsWith(instruction, StringComparison.OrdinalIgnoreCase) &&
        (trimmedLine.Length == instruction.Length || !IsAsciiWordChar(trimmedLine[instruction.Length]));

    private static string UniqueKeyword(string value, string fallback, HashSet<string> used)
    {
        if (used.Add(value)) return value;
        if (used.Add(fallback)) return fallback;
        // The fallback can only collide if malformed input reused another role's default.
        string unique = fallback + "_";
        while (!used.Add(unique)) unique += "_";
        return unique;
    }

    private static List<string> NormalizeList(
        IEnumerable<string>? values,
        IReadOnlyList<string> defaults,
        Func<string?, string?> normalize)
    {
        var result = new List<string>();
        foreach (string? raw in values ?? [])
        {
            string? clean = normalize(raw);
            if (clean is null) continue;
            if (!result.Contains(clean, StringComparer.OrdinalIgnoreCase)) result.Add(clean);
        }
        if (result.Count == 0) result.AddRange(defaults);
        return result;
    }

    private static bool IsAsciiWordChar(char c) =>
        c is >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '0' and <= '9' or '_';
}
