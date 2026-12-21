using System.Text.RegularExpressions;
using WeldPointChecker.Core.Text;

namespace WeldPointChecker.Core.Analysis;

/// <summary>
/// Discovers main-program choices from the Yaskawa MAIN.JBI framework without deciding which
/// ones the site wants: top-level branches of the configured main-program variable (I001 by
/// default) that call a Pxx wrapper are catalogued, even when the CALL is commented/disabled.
/// </summary>
internal static class ScopeCatalogScanner
{
    private static readonly Regex WrapperRegex = new(
        @"^P\d+[_\-\s]+(.+)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static IReadOnlyList<ScopeModelCandidate> Discover(
        IReadOnlyList<RobotRoot> roots,
        string? mainProgramVariable = null,
        StaticAnalysisRules? rules = null)
    {
        string mainVariable = ScopeVariableNames.NormalizeVariableName(
            mainProgramVariable, ScopeVariableNames.DefaultMainProgramVariable);
        StaticAnalysisRules activeRules = (rules ?? StaticAnalysisRules.Default).CloneNormalized();
        var namesByCase = new Dictionary<string, Dictionary<string, int>>(StringComparer.Ordinal);
        foreach (RobotRoot root in roots)
        {
            string mainPath = Path.Combine(root.RootPath, "MAIN.JBI");
            if (!File.Exists(mainPath)) continue;
            string text;
            try { text = JbiParser.ReadText(mainPath); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.DecoderFallbackException)
            { continue; }

            foreach ((string mainCase, string job) in TopLevelWrapperCalls(text, mainVariable, activeRules))
            {
                string stem = Path.GetFileNameWithoutExtension(job);
                Match wrapper = WrapperRegex.Match(stem);
                if (!wrapper.Success) continue;
                string modelName = wrapper.Groups[1].Value.Trim();
                if (modelName.Length == 0) continue;
                if (!namesByCase.TryGetValue(mainCase, out Dictionary<string, int>? names))
                {
                    names = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    namesByCase[mainCase] = names;
                }
                names[modelName] = names.TryGetValue(modelName, out int count) ? count + 1 : 1;
            }
        }

        return namesByCase.Select(pair =>
        {
            string name = pair.Value
                .OrderByDescending(x => x.Value)
                .ThenBy(x => x.Key.Length)
                .ThenBy(x => x.Key, StringComparer.OrdinalIgnoreCase)
                .First().Key;
            return new ScopeModelCandidate(
                ModelIdentity.MakeKey(pair.Key, name),
                pair.Key,
                name,
                ModelIdentity.MakeDisplayName(pair.Key, name));
        }).OrderBy(m => m.MainCase, NaturalStringComparer.Instance).ToList();
    }

    private static IEnumerable<(string MainCase, string Job)> TopLevelWrapperCalls(
        string text, string mainProgramVariable, StaticAnalysisRules rules)
    {
        var callRegex = new Regex(
            $@"(?<![A-Za-z0-9_]){Regex.Escape(rules.CallKeyword)}(?![A-Za-z0-9_])\s+(?:JOB:)?(?:""([^""]+)""|'([^']+)'|([^\s]+))",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        Regex switchRegex = StaticAnalysisRules.KeywordRegex(
            rules.SwitchKeyword,
            $@"\s+(\S+)(?:\s+{Regex.Escape(rules.CaseKeyword)}\s+(\S+))?");
        Regex caseRegex = StaticAnalysisRules.KeywordRegex(rules.CaseKeyword, @"\s+(\S+)");
        var frames = new List<SwitchFrame>();
        foreach (string rawLine in text.Split('\n'))
        {
            string line = rawLine.Trim().TrimStart('\uFEFF');
            if (line.Length == 0) continue;
            // Commented/disabled calls still reveal which main-program branches exist in the
            // framework; they are catalog choices only, never active work. Strip any configured
            // prefix first so a disabled wrapper call remains discoverable.
            rules.TryStripCommentPrefix(line, out line);
            if (line.Length == 0) continue;

            Match sw = switchRegex.Match(line);
            if (sw.Success)
            {
                frames.Add(new SwitchFrame(sw.Groups[1].Value, sw.Groups[2].Success ? sw.Groups[2].Value : null));
                continue;
            }
            Match ca = caseRegex.Match(line);
            if (ca.Success)
            {
                if (frames.Count > 0) frames[^1].Case = ca.Groups[1].Value;
                continue;
            }
            if (StaticAnalysisRules.StartsWithInstruction(line, rules.EndSwitchKeyword))
            {
                if (frames.Count > 0) frames.RemoveAt(frames.Count - 1);
                continue;
            }
            if (StaticAnalysisRules.StartsWithInstruction(line, rules.DefaultKeyword))
            {
                if (frames.Count > 0) frames[^1].Case = null;
                continue;
            }
            if (frames.Count != 1 ||
                !frames[0].Variable.Equals(mainProgramVariable, StringComparison.OrdinalIgnoreCase) ||
                string.IsNullOrWhiteSpace(frames[0].Case))
                continue;
            Match call = callRegex.Match(line);
            if (!call.Success) continue;
            string? job = null;
            for (int group = 1; group <= 3; group++)
                if (call.Groups[group].Success) { job = call.Groups[group].Value; break; }
            if (string.IsNullOrWhiteSpace(job)) continue;
            if (!job.EndsWith(".JBI", StringComparison.OrdinalIgnoreCase)) job += ".JBI";
            yield return (frames[0].Case!, job);
        }
    }

    private sealed class SwitchFrame(string variable, string? caseValue)
    {
        public string Variable { get; } = variable;
        public string? Case { get; set; } = caseValue;
    }
}
